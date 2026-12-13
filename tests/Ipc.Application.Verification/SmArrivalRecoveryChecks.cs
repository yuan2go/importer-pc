using Ipc.Application.Contracts;
using Ipc.Application.ParcelFlow;
using Ipc.Platform;
namespace Ipc.Verification;

internal static class SmArrivalRecoveryChecks
{
    static void Check(bool value, string message)
    { if (!value) throw new InvalidOperationException(message); Console.WriteLine("PASS ARRIVALRECOVERY " + message); }
    static PositionSnapshot Lane(ParcelSnapshot s, string position = "left") => s.Positions!.Single(p => p.Id == position);
    public static async Task Run(string workspace, string root)
    {
        await SameVehicle(workspace, root);
        await LateMembership(workspace, root);
        await DebugTarget(workspace, root);
        await UnconfiguredLane(workspace, root, cancelRefresh: false);
        await UnconfiguredLane(workspace, root, cancelRefresh: true);
    }
    static async Task SameVehicle(string workspace, string root)
    {
        var clock = new ManualTimeProvider();
        await using var h = new ManualSupplyHarness(workspace, Path.Combine(root, "same-car-recovery"), deferred: false, mode: RunMode.Simulation) { StationClock = clock };
        Wire.AtomicWrite(Path.Combine(h.Launch.ConfigurationDirectory, "business.json"), h.Config with { BarcodeFilter = new("", "BOTTOM-[0-9]+"), ReadTimeoutMs = 1000 });
        await h.StartAsync();
        foreach (var camera in h.Factory.Cameras.Values) camera.ConfirmConnected();
        await CameraRoundHarness.Until(async () => Lane(await h.App.SnapshotAsync()).Arrival?.CameraBoundaryReady == true);
        var left = h.Factory.Cameras[h.Config.Topology!.Readers[0].DeviceId];
        async Task Observe(string[] codes, TrayPresenceEvidence? presence = null)
        {
            var processed = h.App.WorkerProgress().Single(p => p.Position == "left").Processed;
            Check(left.Read(codes, presence), "source delivers current-generation evidence");
            await CameraRoundHarness.Until(() => Task.FromResult(h.App.WorkerProgress().Single(p => p.Position == "left").Processed > processed));
        }
        await Observe(["BOTTOM-001"]);
        Check((await h.App.SnapshotAsync()).Rounds.Length == 0 && h.Peer.Requests.IsEmpty, "excluded bottom code on an empty vehicle creates no parcel");
        await Observe([], new(TrayPresence.Present, "qualified-synthetic-placement"));
        var initial = await h.App.SnapshotAsync(); var generation = Lane(initial).Arrival!.Generation; var round = initial.Rounds.Single().Id;
        clock.Elapse(TimeSpan.FromMilliseconds(1001));
        Check((await h.App.SnapshotAsync()).Rounds.Single().AutoExpired, "original placement read window expires without being renewed by heartbeats");
        h.Peer.HeartbeatTransform = _ => "{\"invalid\":true}";
        Check(await SmRoundFixture.CompletedHeartbeatAsync(h.App) == RcsHeartbeatResult.Failed, "HTTP 200 with malformed protocol is not an acknowledgement");
        Check(!Lane(await h.App.SnapshotAsync()).Arrival!.Confirmed, "invalid protocol immediately withdraws valid vehicle confirmation");
        h.Peer.HeartbeatTransform = null;
        Check(await SmRoundFixture.CompletedHeartbeatAsync(h.App) == RcsHeartbeatResult.Received, "same vehicle can regain actual confirmation");
        Check(Lane(await h.App.SnapshotAsync()).Arrival!.Generation == generation && (await h.App.SnapshotAsync()).Rounds.Single().Id == round,
            "same unsubmitted vehicle recovery retains arrival and parcel identity");
        await Observe(["CAMERA-LATE-001"]);
        Check(h.Peer.Requests.IsEmpty, "restored confirmation does not renew expired automatic read rights");
        try { await h.App.DisposeAsync(); } catch (Exception error) { Console.WriteLine("SameVehicleStopFailure=" + error); throw; }
        await h.StartAsync(ready: false);
        await CameraRoundHarness.Until(async () => Lane(await h.App.SnapshotAsync()).Arrival?.Confirmed == true);
        var restored = (await h.App.SnapshotAsync()).Rounds.Single();
        Check(restored.Id == round && restored.AutoExpired && Lane(await h.App.SnapshotAsync()).Arrival!.Generation == generation,
            "restart restores same unsubmitted round for manual supplementation without a new generation");
        var command = await h.Command("left", "PDA-RECOVERY-002", ParcelBarcodeInputKind.PdaKeyboard);
        var admitted = await h.App.SubmitParcelBarcodeAsync(command, default);
        Check(admitted.Status == "Admitted", "camera disconnected after restart does not cancel valid same-car manual ability");
        await CameraRoundHarness.Until(async () => (await h.App.OperationAsync(admitted.OperationId!))?.Wcs?.State == StageState.Accepted);
        var replay = await h.App.SubmitParcelBarcodeAsync(command, default);
        Check(replay.OperationId == admitted.OperationId && h.Peer.Requests.Count == 1, "same command returns its original receipt without replay");
        try { await h.App.DisposeAsync(); } catch (Exception error) { Console.WriteLine("SameVehicleStopFailure=" + error); throw; }
        await h.StartAsync(ready: false);
        await CameraRoundHarness.Until(async () => Lane(await h.App.SnapshotAsync()).Arrival?.Confirmed == true);
        var duplicate = await h.App.SubmitParcelBarcodeAsync(await h.Command("left", "PDA-RECOVERY-002"), default);
        Check(duplicate.Status == "Rejected" && h.Peer.Requests.Count == 1, "same submitted vehicle remains suppressed across restart");
        await h.NextVehicleAsync();
        var next = await h.App.SubmitParcelBarcodeAsync(await h.Command("left", "PDA-RECOVERY-002"), default);
        Check(next.Status == "Admitted" && next.OperationId != admitted.OperationId, "fresh changed vehicle restores legitimate same-code manual submission");
    }
    static async Task LateMembership(string workspace, string root)
    {
        await using var h = new ManualSupplyHarness(workspace, Path.Combine(root, "late-membership"), deferred: true);
        await h.StartAsync();
        var rightGeneration = Lane(await h.App.SnapshotAsync(), "right").Arrival!.Generation;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var once = 0;
        h.Peer.HeartbeatGate = async _ =>
        {
            if (Interlocked.Increment(ref once) != 1) return;
            entered.TrySetResult(); await release.Task;
        };
        try
        {
            var old = ((IStationRcsHeartbeat)h.App).CheckRcsHeartbeatAsync(default);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var s = await h.App.SnapshotAsync();
            Check((await h.App.SetPositionEnabledAsync(new(Wire.Id(), s.RuntimeId, "left", Lane(s).SupplyControl!.Revision, false), default)).Status == "Accepted",
                "local disable can proceed while the old heartbeat is still awaiting remote application");
            Check(await old == RcsHeartbeatResult.Failed, "old heartbeat can time out before remote member application");
            await CameraRoundHarness.Until(() => Task.FromResult(!h.Peer.RemoteMembers.Contains("MANUAL-LEFT")));
            Check(Lane(await h.App.SnapshotAsync()).Arrival?.RecoveryReason is not null, "member refresh is coalesced after busy manual heartbeat and preserves old uncertainty");
            release.TrySetResult();
            await CameraRoundHarness.Until(() => Task.FromResult(h.Peer.RemoteMembers.Contains("MANUAL-LEFT")));
            s = await h.App.SnapshotAsync();
            var unsafeEnable = await h.App.SetPositionEnabledAsync(new(Wire.Id(), s.RuntimeId, "left", Lane(s).SupplyControl!.Revision, true), default);
            Check(unsafeEnable.Status == "Rejected", "a physically late old membership update cannot be mistaken for safe re-enable");
            Check(await SmRoundFixture.CompletedHeartbeatAsync(h.App) == RcsHeartbeatResult.Received && !h.Peer.RemoteMembers.Contains("MANUAL-LEFT"),
                "fresh removal is sent, but cannot prove that old remote work was cancelled");
            // A valid response settles membership before the capability monitor
            // necessarily replaces its cached timeout health. Wait for the same
            // manual admission the workstation uses; never retry a submitted input.
            await CameraRoundHarness.Until(async () => Lane(await h.App.SnapshotAsync(), "right").BarcodeInput?.Manual == true);
            var right = await h.App.SubmitParcelBarcodeAsync(await h.Command("right", "RIGHT-AFTER-LATE-003"), default);
            var rightLane = Lane(await h.App.SnapshotAsync(), "right");
            Check(right.Status == "Admitted" && rightLane.Arrival is { RecoveryReason: null } arrival && arrival.Generation == rightGeneration,
                "unchanged right membership and valid vehicle remain independent: " + Wire.Encode(right));
        }
        finally { release.TrySetResult(); h.Peer.HeartbeatGate = null; }
    }
    static async Task DebugTarget(string workspace, string root)
    {
        await using var h = new ManualSupplyHarness(workspace, Path.Combine(root, "debug-target"), deferred: true);
        await h.StartAsync();
        var first = await h.App.SubmitParcelBarcodeAsync(await h.Command("left", "PRODUCTION-CLAIM"), default);
        await CameraRoundHarness.Until(async () => (await h.App.OperationAsync(first.OperationId!))?.Wcs?.State == StageState.Accepted);
        await ManagementModeFixture.Authorize(h.App);
        var s = await h.App.SnapshotAsync();
        var command = new PrepareManualRcsRequest(Wire.Id(), s.RuntimeId, s.Configuration.Revision, "left", "DEBUG-SAME-CAR", null)
        { ExpectedArrivalGeneration = Lane(s).Arrival!.Generation };
        var prepared = await h.App.PrepareManualRcsRequestAsync(command, default);
        Check(!prepared.CanSend, "independent debug preparation cannot take a second real submission on the same physical arrival");
        var blocked = await h.App.SendCameraRoundAsync(new(Wire.Id(), s.RuntimeId, prepared.Id!, prepared.RequestHash!), default);
        Check(blocked.SendAttempts == 0 && !blocked.CanSend && h.Peer.Requests.Count == 1, "actual debug send rechecks same-position ownership before HTTP");
        await h.NextVehicleAsync();
        s = await h.App.SnapshotAsync();
        var next = await h.App.PrepareManualRcsRequestAsync(command with { CommandId = Wire.Id(), ExpectedRoundId = prepared.Id, ExpectedArrivalGeneration = Lane(s).Arrival!.Generation }, default);
        await h.App.SendCameraRoundAsync(new(Wire.Id(), s.RuntimeId, next.Id!, next.RequestHash!), default);
        var competing = await h.App.SubmitParcelBarcodeAsync(await h.Command("left", "PRODUCTION-AFTER-DEBUG"), default);
        Check(competing.Status == "Rejected" && h.Peer.Requests.Count == 2, "real debug takes this arrival's claim and production cannot bypass it");
        var right = await h.App.SubmitParcelBarcodeAsync(await h.Command("right", "RIGHT-INDEPENDENT"), default);
        Check(right.Status == "Admitted", "mandatory distinct camera identities preserve the other physical lane's independent input");
    }
    static async Task UnconfiguredLane(string workspace, string root, bool cancelRefresh)
    {
        await using var h = new ManualSupplyHarness(workspace, Path.Combine(root, cancelRefresh ? "cancelled-membership" : "unconfigured-lane"),
            deferred: false, mode: RunMode.Simulation);
        var blank = h.Config with { Wcs = h.Config.Wcs! with { Parameters = new(h.Config.Wcs.Parameters) { ["left-bcr-code"] = "" } } };
        Wire.AtomicWrite(Path.Combine(h.Launch.ConfigurationDirectory, "business.json"), blank);
        await h.StartAsync(); var s = await h.App.SnapshotAsync();
        Check(Lane(s) is { SupplyControl.Mode: StationPositionMode.Disabled, Arrival.Configured: false } && h.Factory.Cameras[h.Config.Topology!.Readers[0].DeviceId].Epoch.Length == 0,
            "empty camera code disables that lane without starting even its configured camera");
        var enabled = await h.App.SetPositionEnabledAsync(new(Wire.Id(), s.RuntimeId, "left", Lane(s).SupplyControl!.Revision, true), default);
        var input = await h.App.SubmitParcelBarcodeAsync(await h.Command("left", "NO-CODE-NO-SEND"), default);
        Check(enabled.Status == "Rejected" && input.Status == "Rejected" && h.Peer.Requests.IsEmpty,
            "unconfigured lane has no manual fallback or enable shortcut");
        Check(h.Peer.HeartbeatRequests.All(body => !body.Contains("MANUAL-LEFT", StringComparison.Ordinal)) && Lane(s, "right").Arrival?.Confirmed == true,
            "only configured lane participates in actual heartbeat and remains independent");
        await ManagementModeFixture.Authorize(h.App);
        var filled = blank with { Wcs = blank.Wcs! with { Parameters = new(blank.Wcs.Parameters) { ["left-bcr-code"] = "FILLED-LEFT" } } };
        // The fixture has no live RCS replacement. Observe the actual refresh requested
        // by the save, including the owner's completion, before the orderly restart.
        var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var completed = new TaskCompletionSource<(bool Confirmed, Task Owner)>(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Factory.HeartbeatCompleting = (_, reply, owner) => completed.TrySetResult((reply.ProtocolConfirmed, owner));
        if (cancelRefresh) h.Peer.HeartbeatGate = _ => { arrived.TrySetResult(); return release.Task; };
        var budget = TimeSpan.FromSeconds(10);
        try
        {
            var saved = await h.App.StageConfigurationAsync(s.Configuration.Revision, filled, "Configure unused lane");
            Check(saved.Status == "PendingRestart", "filling a lane without live replacement stages a restart: " + saved.Status);
            if (cancelRefresh)
            {
                await arrived.Task.WaitAsync(budget);
                await h.App.DisposeAsync();
            }
            var refresh = await completed.Task.WaitAsync(budget);
            await refresh.Owner.WaitAsync(budget);
            Check(refresh.Confirmed == !cancelRefresh, "post-save membership confirmation before restart: " + refresh.Confirmed);
            if (!cancelRefresh) await h.App.DisposeAsync();
        }
        finally { h.Peer.HeartbeatGate = null; release.TrySetResult(); h.Factory.HeartbeatCompleting = null; }
        await h.StartAsync();
        Check(await SmRoundFixture.CompletedHeartbeatAsync(h.App) == RcsHeartbeatResult.Received, "new runtime confirms current membership");
        await ManagementModeFixture.Authorize(h.App);
        s = await h.App.SnapshotAsync();
        if (cancelRefresh)
        {
            Check(s.Configuration.Status == "PendingRestart" && s.ConfigurationActivationBlock == ParcelInputBlockReason.PreviousResultUnconfirmed &&
                s.Configuration.Pending?.Wcs?.Parameters["left-bcr-code"] == "FILLED-LEFT" &&
                Lane(s) is { SupplyControl.Mode: StationPositionMode.Disabled, Arrival.Configured: false, Arrival.TargetOperation: null },
                "cancelled heartbeat keeps the old membership and pending code despite a successful new heartbeat");
            var denied = await h.App.SetPositionEnabledAsync(new(Wire.Id(), s.RuntimeId, "left", Lane(s).SupplyControl!.Revision, true), default);
            Check(denied.Status == "Rejected" && h.Peer.Requests.IsEmpty, "unconfirmed membership cannot enable or send");
            var lane = Lane(s);
            var arrival = lane.Arrival!;
            Check(arrival.MembershipReview is { PreviouslyIncluded: false, BlocksConfiguration: true, CanConfirm: true },
                "a disabled lane with no destination request exposes the exact pending membership review");
            var review = new ConfirmSmRemoteRecovery(Wire.Id(), s.RuntimeId, "left", arrival.Generation,
                "SYNTHETIC peer: delayed handler finished, left withdrawn, no queued membership updates")
            {
                ExpectedControlRevision = lane.SupplyControl!.Revision,
                ExpectedRecoveryToken = arrival.RecoveryToken
            };
            await h.App.ExitManagementModeAsync();
            try
            {
                await h.App.ConfirmRemoteRecoveryAsync(review, default);
                throw new InvalidOperationException("An ungranted review escaped the management guard");
            }
            catch (UnauthorizedAccessException) { Check(true, "membership evidence requires current authority"); }
            await ManagementModeFixture.Authorize(h.App);
            foreach (var stale in new[] { review with { ExpectedTargetOperation = Wire.Id() },
                         review with { ExpectedRecoveryToken = Wire.Id() }, review with { ExpectedControlRevision = review.ExpectedControlRevision + 1 } })
                Check((await h.App.ConfirmRemoteRecoveryAsync(stale, default)).Status == "Rejected",
                    "an unrelated request, recovery token or control revision cannot clear membership custody");
            var receipt = await h.App.ConfirmRemoteRecoveryAsync(review, default);
            Check(receipt.Status == "Accepted" && await h.App.ConfirmRemoteRecoveryAsync(review, default) == receipt,
                "authorized evidence is recorded once for the reviewed membership");
            var cleared = await h.App.SnapshotAsync();
            Check(cleared.ConfigurationActivationBlock is null && cleared.Configuration.Status == "PendingRestart" &&
                Lane(cleared).Arrival?.MembershipReview is null && Lane(cleared, "right").SupplyControl == Lane(s, "right").SupplyControl &&
                h.Peer.Requests.IsEmpty, "review clears only the activation block, without enabling, sending or applying changes");
            await h.App.DisposeAsync();
            await h.StartAsync();
            await ManagementModeFixture.Authorize(h.App);
            s = await h.App.SnapshotAsync();
        }
        Check(s.Configuration.Status == "Effective" && s.Configuration.Pending is null &&
            s.Configuration.Effective.Wcs?.Parameters["left-bcr-code"] == "FILLED-LEFT" &&
            Lane(s) is { SupplyControl.Mode: StationPositionMode.Disabled, Arrival.Configured: true },
            "restart applies the exact saved code without implicitly enabling the lane");
        enabled = await SmRoundFixture.EnableAsync(h.App, "left");
        Check(enabled.Status == "Accepted", "configured code permits deliberate enable while keeping its old disabled state until then");
        await ((IStationRcsHeartbeat)h.App).CheckRcsHeartbeatAsync(default);
        await CameraRoundHarness.Until(async () => Lane(await h.App.SnapshotAsync()).Arrival?.Confirmed == true);
        var admitted = await h.App.SubmitParcelBarcodeAsync(await h.Command("left", "FILLED-MANUAL"), default);
        Check(admitted.Status == "Admitted", "configured arrival restores legal manual input even with the physical camera disconnected");
    }
}
