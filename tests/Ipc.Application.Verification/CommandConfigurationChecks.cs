using Ipc.Application.Contracts;
using Ipc.Application.ParcelFlow;
using Ipc.Platform;
using Microsoft.Data.Sqlite;

internal static class CommandConfigurationChecks
{
    static void Check(bool ok, string text)
    {
        if (!ok) throw new InvalidOperationException(text);
        Console.WriteLine("PASS GUARD " + text);
    }

    static async Task<BusinessReceipt> Issue(ParcelRuntime app, string kind, string? owner = null, string? value = null)
    {
        BusinessReceipt? receipt = null;
        await CameraRoundHarness.Until(async () =>
        {
            receipt = await app.CommandAsync(new(Wire.Id(), (await app.SnapshotAsync()).Revision, kind, owner, value));
            return receipt.Status != "Conflict";
        });
        return receipt!;
    }

    sealed class Cut : Exception;
    static async Task Interrupt(ParcelRuntime app, string name, Func<Task> run)
    {
        app.Boundary = point => { if (point == "AfterBusinessCommit:" + name) throw new Cut(); };
        try { await run(); throw new InvalidOperationException("Missed " + name); }
        catch (Cut) { }
        finally { app.Boundary = null; }
    }

    sealed record Pending(string Id, string Hash);
    static Task<BusinessReceipt> Close(ParcelRuntime app, BusinessCommand original, string? hash = null) =>
        Issue(app, "CloseInterruptedCommand", original.Id,
            Wire.Encode(new { Hash = hash ?? Wire.Hash(Wire.Encode(original)), Reason = "Checked original request and handoff" }));

    internal static async Task InterruptedCommandRecoveryMatrix(string workspace, string root)
    {
        List<string> failures = [];
        async Task VerifyClose(ParcelRuntime app, BusinessCommand original)
        {
            try
            {
                BusinessReceipt? result = null;
                await CameraRoundHarness.Until(async () =>
                {
                    result = await Close(app, original);
                    return !result.Reason.StartsWith("Unsupported command", StringComparison.Ordinal);
                });
                Check(result!.Status == "Persisted", original.Kind + " inspected once: " + result.Reason);
                Check((await Close(app, original)).Status == "Rejected", "a second inspection is rejected");
            }
            catch (InvalidOperationException error) { failures.Add(original.Kind + ": " + error.Message); }
        }

        await using (var h = new ManualSupplyHarness(workspace, Path.Combine(root, "operator"), deferred: true))
        {
            await h.StartAsync();
            List<BusinessCommand> commands = [];
            for (var i = 0; i < 35; i++)
            {
                var request = await h.Command("left", "SYNTHETIC-" + i);
                commands.Add(new(request.CommandId, request.ConfigurationRevision, "OperatorBarcode", "left", Wire.Encode(request)));
                await Interrupt(h.App, "OperatorBarcodeSubmitted", () => h.App.SubmitParcelBarcodeAsync(request, default));
            }
            await h.App.DisposeAsync();
            // Reproduce DB14 written before unified admission. Retain the original
            // typed event and durable command hash, with no synthetic admission.
            var directory = Path.Combine(h.Launch.DataRoot, h.Config.Mode.ToString(), h.Config.StationId, h.Config.ApplicationId);
            using (var db = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(directory, "sportmaster.db"), Mode = SqliteOpenMode.ReadWrite, Pooling = false }.ToString()))
            {
                db.Open();
                using var remove = db.CreateCommand();
                remove.CommandText = "DELETE FROM parcel_audit WHERE event='CommandAdmitted' AND owner=$id";
                remove.Parameters.AddWithValue("$id", "command:" + commands[0].Id);
                Check(remove.ExecuteNonQuery() == 1, "legacy typed event fixture retains its original receipt");
            }
            await h.StartAsync();
            await Issue(h.App, "Pause");
            var first = commands[0];
            Check((await Close(h.App, first)).Status == "Rejected", "operator cannot close a command without management authority");
            await ManagementModeFixture.Authorize(h.App);
            var page = await Issue(h.App, "InterruptedCommands");
            if (page.Status == "InterruptedCommands")
            {
                var newest = Wire.Decode<Pending[]>(page.Reason);
                var oldest = Wire.Decode<Pending[]>((await Issue(h.App, "InterruptedCommands", newest[^1].Id)).Reason);
                Check(newest.Length == 32 && oldest.Length == 3 &&
                    newest.Concat(oldest).Select(x => x.Id).SequenceEqual(commands.AsEnumerable().Reverse().Select(x => x.Id)),
                    "35 commands are reachable in two strictly ordered pages");
                Check((await Close(h.App, first, new string('0', 64))).Status == "Rejected", "changed admission hash rejected");
            }
            else failures.Add("Oldest command hidden beyond snapshot 32");
            await VerifyClose(h.App, first);
            await VerifyClose(h.App, commands[1]);
            if (failures.Count == 0)
            {
                var retry = await h.App.SubmitParcelBarcodeAsync(Wire.Decode<SubmitParcelBarcode>(first.Value!), default);
                Check(retry.Status == "Interrupted", "original barcode identity never re-executes");
            }
            Check((await h.App.SnapshotAsync()).Operations.Length == 0 && h.Peer.Requests.IsEmpty, "operator interruption creates no job or POST");
        }
        await using (var h = new CameraRoundHarness(workspace, Path.Combine(root, "sdk")))
        {
            await h.StartAsync();
            await Issue(h.App, "Pause");
            var scope = await h.BeginAsync();
            var snapshot = await h.App.SnapshotAsync();
            var request = new ArmCameraRead(Wire.Id(), snapshot.RuntimeId, snapshot.Configuration.Revision, scope.SessionId!, h.Left, null);
            var arm = new BusinessCommand(request.CommandId, request.ConfigurationRevision, "ArmCameraRead", request.SessionId, Wire.Encode(request));
            var api = h.Api(h.Left);
            api.FailNextClear = true;
            api.ClearGate.Reset();
            var clears = api.Clears;
            var arming = h.App.ArmCameraReadAsync(request, default);
            try
            {
                await CameraRoundHarness.Until(() => Task.FromResult(api.Clears > clears));
                Check((await Close(h.App, arm)).Status == "Rejected", "active SDK preparation cannot be inspected away");
            }
            finally { api.ClearGate.Set(); }
            try { await arming; throw new InvalidOperationException("SDK failure not injected"); }
            catch (IOException e) when (e.Message == "Synthetic SDK cache clear failed") { }
            await VerifyClose(h.App, arm);
            Check((await h.App.ReadCameraReadRoundAsync(default)).State == "Interrupted" && h.Peer.Requests.IsEmpty, "SDK failure stays interrupted");
        }
        await using (var h = new ManualSupplyHarness(workspace, Path.Combine(root, "debug"), deferred: true))
        {
            await h.StartAsync();
            await ManagementModeFixture.Authorize(h.App);
            var s = await h.App.SnapshotAsync();
            var round = await h.App.PrepareManualRcsRequestAsync(new(Wire.Id(), s.RuntimeId, s.Configuration.Revision, "right", "0000011111", null)
            { ExpectedArrivalGeneration = s.Positions!.Single(p => p.Id == "right").Arrival!.Generation }, default);
            var send = new SendCameraRound(Wire.Id(), s.RuntimeId, round.Id!, round.RequestHash!);
            await Interrupt(h.App, "CameraDebugSendAdmitted", () => h.App.SendCameraRoundAsync(send, default));
            await Issue(h.App, "Pause");
            var prior = await h.App.OperationAsync(round.OperationId!);
            await VerifyClose(h.App, new(send.CommandId, 0, "SendCameraRound", send.RoundId, Wire.Encode(send)));
            await h.App.SendCameraRoundAsync(send, default);
            Check(h.Peer.Requests.IsEmpty && prior?.Wcs?.Attempts == 0 &&
                Wire.Encode(prior) == Wire.Encode(await h.App.OperationAsync(round.OperationId!)), "debug inspection preserves unsent original without POST");
        }
        Check(failures.Count == 0, "InterruptedCommandRecoveryMatrix " + string.Join(" | ", failures));
    }
    static ParcelConfiguration ChangeReader(ParcelConfiguration config, string key, string value)
    {
        var first = config.Reader;
        var next = first with { Parameters = new(first.Parameters!) { [key] = value } };
        return config with { Reader = next, Topology = config.Topology! with
        { Readers = config.Topology.Readers.Select(x => x.DeviceId == first.DeviceId ? next : x).ToArray() } };
    }

    internal static async Task PendingActivationWithUnsubmittedActiveRound(string workspace, string root)
    {
        List<string> activated = [];
        foreach (var scenario in new[] { "empty", "multiple", "expired", "success" })
        {
            var clock = new ManualTimeProvider();
            await using var h = new ManualSupplyHarness(workspace, Path.Combine(root, scenario), deferred: false, mode: RunMode.Simulation)
            { StationClock = clock, RcsHeartbeatSchedule = new SportmasterRcs.RequestClock() };
            Wire.AtomicWrite(Path.Combine(h.Launch.ConfigurationDirectory, "business.json"), h.Config with { ReadTimeoutMs = 1000 });
            await h.StartAsync();
            await ManagementModeFixture.Authorize(h.App);
            var lane = scenario is "multiple" or "expired" ? "right" : "left";
            if (scenario == "success")
            {
                await h.App.SubmitParcelBarcodeAsync(await h.Command(lane, "SYNTHETIC-1"), default);
                await CameraRoundHarness.Until(async () => (await h.App.SnapshotAsync()).Operations.SingleOrDefault()?.State == ParcelState.SlotResolved);
            }
            else
            {
                foreach (var source in h.Factory.Cameras.Values) source.ConfirmConnected();
                await CameraRoundHarness.Until(async () => (await h.App.SnapshotAsync()).Positions!.All(x => x.BarcodeInput?.Camera == true));
                var reader = h.Factory.Cameras[h.Config.Topology!.Positions.Single(x => x.Id == lane).ReaderDeviceId];
                Check(reader.Read([], new(TrayPresence.Present, "fixture")), scenario + " entered");
                await CameraRoundHarness.Until(async () => (await h.App.SnapshotAsync()).Rounds.Length == 1);
                if (scenario == "multiple")
                {
                    Check(reader.Read(["SYNTHETIC-1", "SYNTHETIC-2"]), "multiple candidates delivered");
                    await CameraRoundHarness.Until(async () => (await h.App.SnapshotAsync()).Rounds.Single().FormalCodes.Length == 2);
                }
                if (scenario == "expired") clock.Elapse(TimeSpan.FromMilliseconds(1001));
            }
            var before = await h.App.SnapshotAsync();
            var round = before.Rounds.Single();
            Check(scenario == "success" ? round.OperationId is not null : round.OperationId is null &&
                (scenario != "multiple" || round.FormalCodes.Length == 2) && (scenario != "expired" || round.AutoExpired), scenario + " physical responsibility established");
            var previous = before.Configuration.Effective;
            var candidate = scenario is "empty" or "expired" ? ChangeReader(previous, "device.serial", "SYNTH-REPLACED") :
                previous with { BarcodeFilter = new("^SYNTHETIC-.*$") };
            var saved = await h.App.StageConfigurationAsync(before.Configuration.Revision, candidate, "synthetic pending");
            Check(saved.Status == "PendingRestart", scenario + " staged " + saved.Status + " " + saved.Reason);
            await h.App.DisposeAsync();
            await h.StartAsync(ready: false);
            await ManagementModeFixture.Authorize(h.App);
            var after = await h.App.SnapshotAsync();
            if (after.Configuration.Pending is null || Wire.Encode(after.Configuration.Effective) != Wire.Encode(previous))
            { activated.Add(scenario); continue; }
            var position = after.Positions!.Single(x => x.Id == lane);
            Check(position.CurrentRoundId == round.Id && position.PlacementRemovalOperation is not null &&
                (scenario != "success" || position.PlacementRemovalOperation == before.Positions!.Single(x => x.Id == lane).PlacementRemovalOperation),
                scenario + " restart retains original physical round and removal");
            await h.NextVehicleAsync(lane);
            await CameraRoundHarness.Until(async () => (await h.App.SnapshotAsync()).Rounds.Length == 0);
            await h.App.DisposeAsync();
            await h.StartAsync(ready: false);
            await ManagementModeFixture.Authorize(h.App);
            var applied = (await h.App.SnapshotAsync()).Configuration;
            Check(applied.Pending is null && Wire.Encode(applied.Effective) == Wire.Encode(candidate), scenario + " activates only after physical release");
        }
        Check(activated.Count == 0, "PendingActivationWithUnsubmittedActiveRound premature activation: " + string.Join(",", activated));
    }

    sealed class Hold
    {
        readonly TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        readonly TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task Wait() => entered.Task.WaitAsync(TimeSpan.FromSeconds(15));
        public Task Pause() { entered.TrySetResult(); return release.Task.WaitAsync(TimeSpan.FromSeconds(20)); }
        public void Release() => release.TrySetResult();
    }

    internal static async Task RevokeManagementDuringOldDeviceDispose(string workspace, string root)
    {
        foreach (var phase in new[] { "Dispose", "Stop", "BeforeLiveDeviceConfigurationApplied", "AfterLiveDeviceConfigurationApplied" })
        {
            await using var h = new CameraRoundHarness(workspace, Path.Combine(root, phase))
            { ConfigureFactory = factory => factory.RcsHeartbeatSchedule = new SportmasterRcs.RequestClock() };
            await h.StartAsync(waitForRcs: false);
            var original = await h.WaitForLiveConfigurationWindowAsync();
            var candidate = ChangeReader(original.Configuration.Effective, "device.ip", "192.0.2.41");
            h.Factory.Expect(candidate);
            var barrier = new Hold();
            var old = h.Factory.Trays[h.Left];
            if (phase == "Dispose") old.Disposing = barrier.Pause;
            else if (phase == "Stop") old.Stopping = barrier.Pause;
            else h.App.Boundary = point => { if (point == phase) barrier.Pause().GetAwaiter().GetResult(); };
            var saving = Task.Run(() => h.App.StageConfigurationAsync(original.Configuration.Revision, candidate, "synthetic session switch"));
            try
            {
                await barrier.Wait();
                var management = LocalManagementMode.ForRoot(h.Launch.DataRoot);
                var session = management.Evidence!.SessionId;
                management.Exit(session);
                if (phase != "Stop") Check(management.Enter(CameraRoundHarness.Password), "new session authorized");
                Check(management.Evidence?.SessionId != session, phase + " original grant revoked");
            }
            finally { barrier.Release(); }
            var result = await saving;
            h.App.Boundary = null;
            var committed = phase == "AfterLiveDeviceConfigurationApplied";
            var directory = Path.Combine(h.Launch.DataRoot, h.Config.Mode.ToString(), h.Config.StationId, h.Config.ApplicationId);
            var ledger = ConfigurationRevisions<ParcelConfiguration>.ReadCurrentEnvelope(File.ReadAllText(Path.Combine(directory, "configuration.json")));
            if (phase == "Stop") await h.AuthorizeAsync();
            var latest = await h.App.SnapshotAsync();
            var replacement = h.Factory.Trays[h.Left];
            Check(result.Status == (committed ? "Effective" : "Rejected") &&
                ledger.Revision == latest.Configuration.Revision && ledger.Pending is null &&
                Wire.Encode(ledger.Effective) == Wire.Encode(latest.Configuration.Effective) &&
                latest.Configuration.Revision == original.Configuration.Revision + (committed ? 1 : 0) &&
                Wire.Encode(latest.Configuration.Effective) == Wire.Encode(committed ? candidate : original.Configuration.Effective) &&
                replacement.Disposals == (committed ? 0 : 1) && h.Api(h.Left).Starts == (committed ? 1 : 0),
                $"RevokeManagementDuringOldDeviceDispose {phase} result={result.Status} disposals={replacement.Disposals} starts={h.Api(h.Left).Starts}");
        }
    }
}
