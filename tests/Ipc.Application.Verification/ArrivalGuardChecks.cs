using System.Reflection;
using Ipc.Application.Contracts;
using Ipc.Application.ParcelFlow;
using Ipc.Platform;

namespace Ipc.Verification;

internal static class ArrivalGuardChecks
{
    static readonly TimeSpan Budget = TimeSpan.FromSeconds(10);
    static T Field<T>(ParcelRuntime app, string name) =>
        (T)typeof(ParcelRuntime).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(app)!;

    sealed class ArrivalClock(DateTimeOffset start) : TimeProvider
    {
        long elapsed, wall;
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => Interlocked.Read(ref elapsed);
        public override DateTimeOffset GetUtcNow() => start.AddMilliseconds(Interlocked.Read(ref wall));
        public void Advance(int ticks, int utc)
        {
            Interlocked.Add(ref elapsed, ticks);
            Interlocked.Add(ref wall, utc);
        }
    }

    // The peer has the request before we seize the gate. Release its HTTP response,
    // then wait for the real adapter to enter CompleteHeartbeatAsync behind us.
    static async Task HoldCompletion(ManualSupplyHarness h, Func<Task> whileBlocked)
    {
        var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var queued = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = Field<SemaphoreSlim>(h.App, "gate");
        h.Peer.HeartbeatGate = _ => { sent.TrySetResult(); return reply.Task; };
        h.Factory.HeartbeatCompleting = (_, confirmation, completion) =>
        {
            if (confirmation.ProtocolConfirmed && !completion.IsCompleted) queued.TrySetResult();
            else queued.TrySetException(new Exception("Expected a valid response waiting for the business gate"));
        };
        var heartbeat = h.App.CheckRcsHeartbeatAsync(default);
        try
        {
            await sent.Task.WaitAsync(Budget);
            if (!await gate.WaitAsync(Budget)) throw new TimeoutException("Could not seize the business gate");
            try
            {
                reply.TrySetResult();
                await queued.Task.WaitAsync(Budget);
                await whileBlocked();
            }
            finally { gate.Release(); }
        }
        finally { reply.TrySetResult(); h.Peer.HeartbeatGate = null; h.Factory.HeartbeatCompleting = null; }
        if (await heartbeat.WaitAsync(Budget) != RcsHeartbeatResult.Received)
            throw new Exception("Local waiting must not turn a real HTTP response into transport failure");
    }

    internal static async Task ExpiredHeartbeatCannotEndCurrentPlacement(string workspace, string root)
    {
        var failures = new List<string>();
        foreach (var (elapsed, wall, fresh) in new[] { (5999, 5999, true), (6000, 6000, false), (6001, 6001, false),
            (1, 10000, false), (1, -10000, false), (6001, 1, false) })
        {
            // The forward-jump response is also unambiguously expired against
            // the process wall clock, even on builds with no clock injection.
            var clock = new ArrivalClock(DateTimeOffset.UtcNow.AddMilliseconds(wall == 10000 ? -10000 : 0));
            await using var h = new ManualSupplyHarness(workspace, Path.Combine(root, $"age-{elapsed}-{wall}"), true, mode: RunMode.Simulation)
            { RcsHeartbeatSchedule = new SportmasterRcs.RequestClock() };
            h.Config.Wcs!.Parameters["heartbeat-interval-ms"] = "1000";
            Wire.AtomicWrite(Path.Combine(h.Launch.ConfigurationDirectory, "business.json"), h.Config);
            h.Peer.Vehicles["MANUAL-LEFT"] = "A";
            await h.StartAsync();
            await CameraRoundHarness.Until(async () => (await h.App.SnapshotAsync()).Positions!.Single(p => p.Id == "left").BarcodeInput?.Manual == true);
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            h.App.BeforeSmAttemptForVerification = _ => { entered.TrySetResult(); return release.Task; };
            try
            {
                var request = await h.App.SubmitParcelBarcodeAsync(await h.Command("left", "B04-UNSENT"), default);
                await entered.Task.WaitAsync(Budget);
                static PositionSnapshot Left(ParcelSnapshot s) => s.Positions!.Single(p => p.Id == "left");
                var before = Left(await h.App.SnapshotAsync());
                var a = before.Arrival!;
                h.Factory.Rcs.HeartbeatTimeForVerification = clock;
                h.App.HeartbeatTimeForVerification = clock;
                h.Peer.Vehicles["MANUAL-LEFT"] = "B";
                await HoldCompletion(h, () => { clock.Advance(elapsed, wall); return Task.CompletedTask; });
                var after = Left(await h.App.SnapshotAsync());
                var arrived = after.Arrival!;
                var intent = (await h.App.OperationAsync(request.OperationId!))!.Wcs!;
                var ok = fresh
                    ? arrived is { Confirmed: true, VehicleNo: "B" } && arrived.Generation != a.Generation &&
                        after.CurrentRoundId is null && intent.State == StageState.Cancelled
                    : arrived is { Confirmed: false, VehicleNo: "A" } && arrived.Generation == a.Generation &&
                        arrived.PlacementBoundary == a.PlacementBoundary && after.CurrentRoundId == before.CurrentRoundId &&
                        after.CurrentRoundId is not null && intent.State == StageState.Prepared && after.BarcodeInput?.Manual != true && after.Vehicle is null;
                var result = $"elapsed={elapsed} wall={wall} vehicle={arrived.VehicleNo} confirmed={arrived.Confirmed} intent={intent.State} attempts={intent.Attempts}";
                if (!ok || intent.Attempts != 0 || h.Peer.Requests.Count != 0) { failures.Add(result); continue; }

                release.TrySetResult();
                await CameraRoundHarness.Until(async () => (await h.App.SnapshotAsync()).Capacity!.ManagedExecutions == 0);
                if (!fresh && ((await h.App.OperationAsync(request.OperationId!))!.Wcs is not { State: StageState.Prepared, Attempts: 0 } ||
                    Left(await h.App.SnapshotAsync()).CurrentRoundId != before.CurrentRoundId || !h.Peer.Requests.IsEmpty))
                    throw new Exception("Expired arrival crossed T2 or cancelled an unsent intent");
                if (!fresh) await h.NextVehicleAsync("left", "B");
                var b = Left(await h.App.SnapshotAsync()).Arrival!;
                await h.NextVehicleAsync("left", "A");
                var again = Left(await h.App.SnapshotAsync()).Arrival!;
                if (!b.Confirmed || !again.Confirmed || b.Generation == a.Generation || again.Generation == a.Generation ||
                    again.Generation == b.Generation || h.Peer.Requests.Count != 0) throw new Exception("Fresh A/B/A did not establish three independent arrivals");
                Console.WriteLine("PASS B04 " + result + " fresh A/B/A distinct");
            }
            finally { release.TrySetResult(); h.App.BeforeSmAttemptForVerification = null; }
        }
        if (failures.Count > 0) throw new Exception("ExpiredHeartbeatCannotEndCurrentPlacement\n" + string.Join("\n", failures));
        await HeartbeatOwnership(workspace, Path.Combine(root, "arrival-ownership"));
    }

    static async Task HeartbeatOwnership(string workspace, string root)
    {
        await using var h = new ManualSupplyHarness(workspace, root, true, mode: RunMode.Simulation);
        await h.StartAsync();
        await ManagementModeFixture.Authorize(h.App);
        var initial = await h.App.SnapshotAsync();
        var original = initial.Positions!.Single(p => p.Id == "left").Arrival!;
        async Task Unchanged(bool confirmed)
        {
            var left = (await h.App.SnapshotAsync()).Positions!.Single(p => p.Id == "left").Arrival!;
            if (left.Generation != original.Generation || left.Confirmed != confirmed || left.VehicleNo != original.VehicleNo)
                throw new Exception("A completion from another owner, revision or session changed arrival identity");
        }
        using var connection = new CancellationTokenSource();
        var now = DateTimeOffset.UtcNow;
        var intent = (await h.App.BeginHeartbeatAsync(101, default))!;
        var member = intent.Members.Single(m => m.PositionId == "left");
        var response = new StationHeartbeatConfirmation(true, true,
            [new(member.StationCode, member.BcrCode, "OTHER", "IDLE", now, now.AddSeconds(6))], now, now.AddSeconds(6))
        { RequestId = intent.RequestId, ReceivedTimestamp = TimeProvider.System.GetTimestamp(), ConnectionLifetime = connection.Token };
        await h.App.CompleteHeartbeatAsync(intent with { }, response);
        await h.App.CompleteHeartbeatAsync(intent, response with { RequestId = 102 });
        await Unchanged(true);
        connection.Cancel();
        await h.App.CompleteHeartbeatAsync(intent, response);
        await Unchanged(false);
        if (await SmRoundFixture.CompletedHeartbeatAsync(h.App) != RcsHeartbeatResult.Received) throw new Exception("Fresh heartbeat failed");
        await h.App.CompleteHeartbeatAsync(intent, response);
        await Unchanged(true);
        var previous = (await h.App.BeginHeartbeatAsync(103, default))!;
        // Saving requests a real refresh. Stop it before BeginHeartbeatAsync can
        // replace the old owner, then verify both sides of the handover.
        var refreshing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var refreshed = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Factory.BeforeHeartbeatIntent = token => { refreshing.TrySetResult(); return resume.Task.WaitAsync(token); };
        h.Factory.HeartbeatCompleting = (_, _, completion) => refreshed.TrySetResult(completion);
        var stale = response with { RequestId = 103, ConnectionLifetime = default };
        try
        {
            var changed = await h.App.StageConfigurationAsync(initial.Configuration.Revision,
                h.Config with { TimeoutMs = h.Config.TimeoutMs + 1 }, "Synthetic revision change during heartbeat");
            if (changed.Status != "PendingRestart") throw new Exception("Revision change failed " + changed.Status);
            await refreshing.Task.WaitAsync(Budget);
            await h.App.CompleteHeartbeatAsync(previous, stale);
            await Unchanged(false);
        }
        finally { resume.TrySetResult(); }
        await refreshed.Task.Unwrap().WaitAsync(Budget);
        await Unchanged(true);
        await h.App.CompleteHeartbeatAsync(previous, stale);
        await Unchanged(true);
        Console.WriteLine("PASS B04 foreign intent, mismatched ID, disconnected session, replay and stale configuration cannot replace a vehicle");
    }

    internal static async Task ConcurrentArrivalPublicationAndCameraEnqueue(string workspace, string root)
    {
        await using var h = new ManualSupplyHarness(workspace, Path.Combine(root, "publication"), false, mode: RunMode.Simulation);
        await h.StartAsync();
        var cameras = h.Factory.Cameras.Values.ToArray();
        async Task Ready()
        {
            foreach (var camera in cameras) camera.ConfirmConnected();
            await CameraRoundHarness.Until(async () => (await h.App.SnapshotAsync()).Positions!.All(p => p.BarcodeInput?.Camera == true));
        }
        await Ready();
        var old = cameras.Select(c => c.Capture(["STALE-" + c.DeviceId])).ToArray();
        async Task DeliverBoth(Observation[] observations, bool expected = true)
        {
            using var barrier = new Barrier(2);
            await Task.WhenAll(cameras.Select((camera, i) => Task.Run(() =>
            {
                if (!barrier.SignalAndWait(Budget) || camera.Deliver(observations[i]) != expected)
                    throw new Exception("Camera callback failed " + camera.DeviceId);
            }))).WaitAsync(Budget);
        }

        h.Peer.Vehicles["MANUAL-LEFT"] = "LEFT-B";
        h.Peer.Vehicles["MANUAL-RIGHT"] = "RIGHT-B";
        await HoldCompletion(h, () => DeliverBoth(old));
        await CameraRoundHarness.Until(async () => (await h.App.SnapshotAsync()).Positions!.All(p =>
            p.Arrival is { CameraBoundaryReady: true, VehicleNo: "LEFT-B" or "RIGHT-B" }) &&
            h.App.WorkerProgress().All(p => p.Processed >= 1));
        await DeliverBoth(old);
        if (h.App.WorkerProgress().Any(p => p.Dispositions.GetValueOrDefault("OldArrivalGeneration") == 0) ||
            (await h.App.SnapshotAsync()).Rounds.Length != 0 || !h.Peer.Requests.IsEmpty)
            throw new Exception("Old vehicle frames escaped the callback or T1 fence");
        Console.WriteLine("PASS B10 both queued and late prior-generation frames retired without a job");

        await ManagementModeFixture.Authorize(h.App);
        var previous = cameras.Select(c => c.Capture(["RETIRED-" + c.DeviceId])).ToArray();
        var retired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int stopped = 0;
        foreach (var camera in cameras)
            camera.StopGate = () => { if (Interlocked.Increment(ref stopped) == 2) retired.TrySetResult(); return resume.Task; };
        var reconnect = Task.WhenAll(cameras.Select(c => h.App.ReconnectDeviceAsync(c.DeviceId)));
        try
        {
            await retired.Task.WaitAsync(Budget);
            await DeliverBoth(previous, expected: false);
        }
        finally { resume.TrySetResult(); foreach (var camera in cameras) camera.StopGate = null; }
        if ((await reconnect.WaitAsync(Budget)).Any(r => r.Status != "Reconnected")) throw new Exception("Reader reconnect failed");
        await Ready();
        if (cameras.Where((c, i) => c.Deliver(previous[i])).Any()) throw new Exception("Retired reader epoch accepted");
        var current = cameras.Select(c => c.Capture(["CURRENT-" + c.DeviceId])).ToArray();
        var gate = Field<SemaphoreSlim>(h.App, "gate");
        var state = Field<SmInductionState>(h.App, "sm");
        if (!await gate.WaitAsync(Budget)) throw new TimeoutException("Could not seize the business gate");
        try
        {
            // Deterministic ownership probe. Hide only the gate-private working
            // rows while the published camera boundaries remain unchanged.
            var rows = state.Cycles.ToArray();
            var before = h.App.WorkerProgress().Sum(p => p.Received);
            state.Cycles.Clear();
            try { await DeliverBoth(current); }
            finally { foreach (var row in rows) state.Cycles.Add(row.Key, row.Value); }
            if (h.App.WorkerProgress().Sum(p => p.Received) != before + 2)
                throw new Exception("ConcurrentArrivalPublicationAndCameraEnqueue: callback read gate-private cycles and lost current frames");
        }
        finally { gate.Release(); }
        await CameraRoundHarness.Until(async () => (await h.App.SnapshotAsync()).Rounds.Count(r => r.RcsOutcome == "Accepted") == 2);
        if (h.Peer.Requests.Count != 2 || h.Peer.Requests.Any(body => !body.Contains("CURRENT-", StringComparison.Ordinal)))
            throw new Exception("Unexpected destination request across camera handoff");
        Console.WriteLine("PASS B10 reconnected readers admitted both current frames exactly once while gate-private cycles were unavailable");
    }
}
