using System.Diagnostics;
using Ipc.Application.Contracts;
using Ipc.Application.ParcelFlow;
using Ipc.Application.Sportmaster;
using Ipc.Platform;
using Microsoft.Data.Sqlite;

internal static class ReceiptCrashChecks
{
    const string Barcode = "SYNTH-CRASH";
    static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    public static async Task Child(string folder, string cut)
    {
        InstallationResourceBoundary.LeaseRootsForVerification = () => [Path.Combine(folder, "device-leases")];
        WindowsStoragePaths.UserRootForVerification = () => Path.Combine(folder, "synthetic-windows-user");
        var launch = new BusinessLaunch(Path.Combine(folder, "config"), Path.Combine(folder, "data"), null, null);
        await using var app = new ParcelRuntime(launch, new SportmasterFlow(), new ManualSupplyHarness.ManualFactory(launch))
            { RuntimeIdentityPreflight = () => { } };
        await app.StartAsync(default);
        await CameraRoundHarness.Until(async () => (await app.SnapshotAsync()).Positions!.All(p => p.Arrival?.Confirmed == true));
        var s = await app.SnapshotAsync();
        var lane = s.Positions!.Single(p => p.Id == "left");
        void StopAt(string point)
        {
            if (point != cut) return;
            Console.WriteLine("READY " + point);
            Console.Out.Flush();
            Console.ReadLine(); // parent owns stdin and kills us without Dispose
            throw new InvalidOperationException("Parent disconnected");
        }
        app.Boundary = StopAt;
        var send = app.SubmitParcelBarcodeAsync(new(Wire.Id(), s.RuntimeId, s.Configuration.Revision,
            "left", Barcode, ParcelBarcodeInputKind.Keyboard, null, null)
            { ExpectedArrivalGeneration = lane.Arrival!.Generation, ExpectedPlacementBoundary = lane.Arrival.PlacementBoundary }, default);
        if (cut == "PeerReceived")
        {
            Require(await Console.In.ReadLineAsync() == "RECEIVED", "No peer receipt");
            var disabled = await app.SetPositionEnabledAsync(new(Wire.Id(), s.RuntimeId, "left", lane.SupplyControl!.Revision, false), default);
            var live = await app.SnapshotAsync();
            Require(disabled.Status == "Accepted" && live.Positions!.Single(p => p.Id == "left").SupplyControl?.Mode == StationPositionMode.Disabling &&
                live.AuxiliaryReasons!.Any(r => r.Contains("CallInFlight")), "Live call must still drain");
            StopAt(cut);
        }
        var admitted = await send;
        Require(admitted.Status == "Admitted", Wire.Encode(admitted));
        await Task.Delay(Timeout.Infinite); // the admitted request runs on the position worker
    }

    static string DirectoryOf(ManualSupplyHarness h) =>
        Path.Combine(h.Launch.DataRoot, h.Config.Mode.ToString(), h.Config.StationId, h.Config.ApplicationId);

    static string Scalar(ManualSupplyHarness h, string sql)
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(DirectoryOf(h), h.Config.ApplicationId + ".db"),
            Mode = SqliteOpenMode.ReadOnly, Pooling = false
        }.ToString());
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar()?.ToString() ?? throw new InvalidDataException(sql);
    }

    static async Task<string> KillAt(ManualSupplyHarness h, string cut)
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var child = new Process
        {
            StartInfo = new("dotnet")
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true,
                ArgumentList = { typeof(ReceiptCrashChecks).Assembly.Location, "--receipt-crash-child",
                    Path.GetDirectoryName(h.Launch.DataRoot)!, cut }
            }
        };
        if (cut == "PeerReceived")
        {
            h.Config.Wcs!.Parameters["request-timeout-ms"] = "5000";
            Wire.AtomicWrite(Path.Combine(h.Launch.ConfigurationDirectory, "business.json"), h.Config);
            h.Peer.ResponseGate = async _ =>
            {
                await child.StandardInput.WriteLineAsync("RECEIVED");
                await release.Task;
            };
        }
        child.Start();
        try
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            string? line;
            while ((line = await child.StandardOutput.ReadLineAsync(limit.Token)) != "READY " + cut)
            {
                if (line is null) throw new InvalidOperationException("Child exited before " + cut);
                Console.WriteLine(line);
            }
            child.Kill(entireProcessTree: true);
            await child.WaitForExitAsync(limit.Token);
        }
        finally
        {
            if (!child.HasExited) { child.Kill(entireProcessTree: true); await child.WaitForExitAsync(); }
            h.Peer.ResponseGate = null;
            release.TrySetResult();
        }
        Require(child.ExitCode != 0, "Expected abrupt termination");
        if (cut == "BeforeBusinessCommit:Dispatching")
        {
            Require(h.Peer.Requests.IsEmpty && Scalar(h, "SELECT count(*) FROM parcel_receipts") == "0" &&
                Scalar(h, "SELECT json_extract(body,'$.Wcs.Attempts') FROM parcel_operations") == "0", "T2 rollback");
            return "";
        }
        Require(h.Peer.Requests.Count == (cut == "AfterReceiptAwaitingDurable" ? 0 : 1), cut + " peer count");
        return Scalar(h, """
            WITH dispatch AS MATERIALIZED (SELECT owner,detail FROM parcel_audit WHERE event='Dispatching')
            SELECT r.id FROM parcel_receipts r JOIN parcel_operations o ON o.id=r.operation
            JOIN dispatch a ON a.owner=o.id
            WHERE r.state='Awaiting' AND r.raw_hash IS NULL AND r.source='Submit' AND json_extract(o.body,'$.Wcs.Attempts')=1
              AND json_extract(a.detail,'$.OccurrenceId')=r.id AND json_extract(o.body,'$.Wcs.Request.Id')=r.request
            """);
    }

    public static async Task Run(string workspace, string root)
    {
        await using (var rollback = new ManualSupplyHarness(workspace, Path.Combine(root, "rollback"), false))
        {
            await KillAt(rollback, "BeforeBusinessCommit:Dispatching");
            Console.WriteLine("PASS RECEIPT T2 rollback leaves zero attempts and zero occurrences");
        }
        foreach (var cut in new[] { "AfterReceiptAwaitingDurable", "PeerReceived", "BeforeRawFileWrite" })
            await CrashAfterBeginReceiptBeforeRaw_NoReplayAndRecoverable(workspace, root, cut);
        foreach (var scenario in new[] { "zero", "truncated", "complete", "published", "conflict", "two-temps", "wrong-body", "wrong-slot", "unknown", "orphan" })
            await RawReceiptCrashMatrix(workspace, root, scenario);
    }

    static async Task OtherLane(ManualSupplyHarness h)
    {
        var result = await h.App.SubmitParcelBarcodeAsync(await h.Command("right", "SYNTH-OTHER"), default);
        Require(result.Status == "Admitted", Wire.Encode(result));
        await CameraRoundHarness.Until(async () => (await h.App.OperationAsync(result.OperationId!))?.Wcs?.State == StageState.Accepted);
        Require(h.Peer.Requests.Count(body => body.Contains("SYNTH-OTHER")) == 1,
            "Other lane must deliver once: " + Wire.Encode(result));
    }

    static async Task CrashAfterBeginReceiptBeforeRaw_NoReplayAndRecoverable(string workspace, string root, string cut)
    {
        await using var h = new ManualSupplyHarness(workspace, Path.Combine(root, cut), false);
        var occurrence = await KillAt(h, cut);
        var attempts = h.Peer.Requests.Count;
        await h.StartAsync(ready: false);
        await CameraRoundHarness.Until(async () => (await h.App.SnapshotAsync()).Positions!.Single(p => p.Id == "right").BarcodeInput?.Manual == true);
        await OtherLane(h);
        var s = await h.App.SnapshotAsync();
        var lane = s.Positions!.Single(p => p.Id == "left");
        var owner = lane.Arrival!.TargetOperation!;
        Require(owner is not null && !s.Paused && s.Capacity?.ExecutingRequests == 0 &&
            s.AuxiliaryReasons!.Any(r => r.Contains(occurrence) && r.Contains("OriginalRawMissing")), "Missing submit classification");
        if (lane.SupplyControl!.Mode == StationPositionMode.Enabled)
        {
            var disabled = await h.App.SetPositionEnabledAsync(new(Wire.Id(), s.RuntimeId, "left", lane.SupplyControl.Revision, false), default);
            Require(disabled.Status == "Accepted", disabled.Reason);
        }
        await CameraRoundHarness.Until(async () => (await h.App.SnapshotAsync()).Positions!.Single(p => p.Id == "left").SupplyControl!.Mode == StationPositionMode.Disabled);
        await SmRoundFixture.CompletedHeartbeatAsync(h.App);
        s = await h.App.SnapshotAsync();
        lane = s.Positions!.Single(p => p.Id == "left");
        Require((await h.App.SetPositionEnabledAsync(new(Wire.Id(), s.RuntimeId, "left", lane.SupplyControl!.Revision, true), default)).Status == "Rejected",
            "No re-enable before review");
        var arrival = lane.Arrival!;
        var command = new ConfirmSmRemoteRecovery(Wire.Id(), s.RuntimeId, "left", arrival.Generation, "Synthetic original reconciled with peer")
        { ExpectedControlRevision = lane.SupplyControl.Revision, ExpectedTargetOperation = owner, ExpectedRecoveryToken = arrival.RecoveryToken };
        try
        {
            await h.App.ConfirmRemoteRecoveryAsync(command, default);
            throw new InvalidOperationException("Unauthorised review");
        }
        catch (UnauthorizedAccessException) { }
        await ManagementModeFixture.Authorize(h.App);
        foreach (var stale in new[] { command with { ExpectedRecoveryToken = Wire.Id() }, command with { ExpectedTargetOperation = Wire.Id() },
            command with { PositionId = "right" }, command with { ExpectedGeneration = Wire.Id() } })
            Require((await h.App.ConfirmRemoteRecoveryAsync(stale with { CommandId = Wire.Id() }, default)).Status == "Rejected", "Stale review");
        BusinessReceipt? confirmed = null;
        await CameraRoundHarness.Until(async () =>
        {
            await SmRoundFixture.CompletedHeartbeatAsync(h.App);
            confirmed = await h.App.ConfirmRemoteRecoveryAsync(command, default);
            return confirmed.Status == "Accepted";
        });
        Require(await h.App.ConfirmRemoteRecoveryAsync(command, default) == confirmed, "Duplicate review changed its result");
        await SmRoundFixture.EnableAsync(h.App, "left");
        await h.App.DisposeAsync();
        await h.StartAsync();
        var restored = await h.App.SnapshotAsync();
        Require(restored.Positions!.Single(p => p.Id == "left").Arrival?.TargetOperation is null &&
            (await h.App.OperationAsync(owner!))?.Wcs is { Attempts: 1, State: StageState.Unknown } &&
            h.Peer.Requests.Count(body => body.Contains(Barcode)) == attempts, "No replay or reconstructed target");
        await h.NextVehicleAsync("left", "SYNTH-NEW-VEHICLE");
        var next = await h.App.SubmitParcelBarcodeAsync(await h.Command("left", "SYNTH-NEXT"), default);
        Require(next.Status == "Admitted" && next.OperationId != owner, Wire.Encode(next));
        await CameraRoundHarness.Until(async () => (await h.App.OperationAsync(next.OperationId!))?.Wcs?.State == StageState.Accepted);
        Require(h.Peer.Requests.Count(body => body.Contains(Barcode)) == attempts &&
            h.Peer.Requests.Count(body => body.Contains("SYNTH-NEXT")) == 1, "New placement must use its own identity");
        Require(Scalar(h, """
            WITH review AS MATERIALIZED (SELECT owner,detail FROM parcel_audit WHERE event='RemoteTargetRecoveryConfirmed')
            SELECT count(*) FROM parcel_receipts r JOIN review a ON a.owner=r.operation
            JOIN parcel_operations o ON o.id=r.operation
            WHERE r.state='Awaiting' AND r.raw_hash IS NULL
              AND json_extract(a.detail,'$.MissingOriginal.OccurrenceId')=r.id
              AND json_extract(a.detail,'$.MissingOriginal.RequestId')=r.request
              AND json_extract(a.detail,'$.MissingOriginal.OperationId')=r.operation
              AND json_extract(a.detail,'$.MissingOriginal.PositionId')='left'
              AND json_extract(a.detail,'$.MissingOriginal.ConfigurationHash')=json_extract(o.body,'$.ConfigurationHash')
              AND json_extract(a.detail,'$.Actor') IS NOT NULL AND json_extract(a.detail,'$.request.ExternalEvidence') IS NOT NULL
            """) == "1", "Original custody, actor and external evidence must survive restart");
        Console.WriteLine($"PASS RECEIPT CrashAfterBeginReceiptBeforeRaw_NoReplayAndRecoverable {cut} original calls={attempts}");
    }

    static async Task RawReceiptCrashMatrix(string workspace, string root, string scenario)
    {
        await using var h = new ManualSupplyHarness(workspace, Path.Combine(root, scenario), false);
        var occurrence = await KillAt(h, scenario == "published" ? "AfterRawFilePublish" : "BeforeRawFilePublish");
        var final = Path.Combine(DirectoryOf(h), "receipts", occurrence + ".json");
        var file = scenario == "published" ? final : Directory.GetFiles(Path.GetDirectoryName(final)!, occurrence + ".json.*.new").Single();
        var bytes = File.ReadAllBytes(file);
        var reply = Wire.Decode<StageReply>(System.Text.Encoding.UTF8.GetString(bytes));
        switch (scenario)
        {
            case "zero": File.WriteAllBytes(file, []); break;
            case "truncated": File.WriteAllBytes(file, bytes[..(bytes.Length / 2)]); break;
            case "conflict": File.WriteAllText(final, Wire.Encode(reply with { Slot = "SYNTH-CONFLICT" })); break;
            case "two-temps": File.WriteAllText(final + "." + Wire.Id() + ".new", Wire.Encode(reply with { Id = Wire.Id() })); break;
            case "wrong-slot": File.WriteAllText(file, Wire.Encode(reply with { Slot = "SYNTH-CONFLICT" })); break;
            case "wrong-body": File.WriteAllText(file, Wire.Encode(reply with { HttpResponse = reply.HttpResponse! with { BodyHash = Wire.Hash("other") } })); break;
            case "unknown": File.WriteAllBytes(final + ".invalid.new", []); break;
            case "orphan": File.WriteAllBytes(Path.Combine(Path.GetDirectoryName(final)!, Wire.Id() + ".json." + Wire.Id() + ".new"), []); break;
        }
        var evidence = Directory.GetFiles(Path.GetDirectoryName(final)!).ToDictionary(f => f, f => Wire.FileHash(f));
        var station = ParcelStationDirectory.Inspect(DirectoryOf(h), h.Config.ApplicationId, h.Config);
        Require(station.DatabasePath is not null && station.Envelope is not null &&
            evidence.All(pair => Wire.FileHash(pair.Key) == pair.Value),
            "B05 existing station preflight leaves receipt classification to B03 " + scenario);
        if (scenario is "unknown" or "orphan")
        {
            try { await h.StartAsync(); throw new InvalidOperationException("Unknown inventory accepted"); }
            catch (InvalidDataException error) when (error.Message.StartsWith("Unknown", StringComparison.Ordinal)) { }
        }
        else
        {
            await h.StartAsync();
            var state = await h.App.SnapshotAsync();
            var op = state.Operations.Single(o => o.ParcelCode == Barcode);
            if (scenario is "complete" or "published")
            {
                Require(op.Wcs is { Attempts: 1, State: StageState.Accepted } && op.Slot == h.Peer.ReplySlot &&
                    File.ReadAllBytes(final).SequenceEqual(bytes) &&
                    Scalar(h, "SELECT raw_hash FROM parcel_receipts WHERE state='Committed'") == Wire.FileHash(final), "Exact recovered raw " + scenario);
                await h.App.DisposeAsync();
                await h.StartAsync();
            }
            else
            {
                Require(op.Wcs is { Attempts: 1, State: StageState.Unknown } && op.Slot is null &&
                    state.AuxiliaryReasons!.Contains("InterruptedRawQuarantined:" + occurrence) &&
                    state.Positions!.Single(p => p.Id == "left").Arrival?.TargetOperation == op.Id &&
                    Scalar(h, "SELECT count(*) FROM parcel_receipts WHERE state='Awaiting' AND raw_hash IS NULL") == "1",
                    "Disputed bytes must not supply an outcome " + scenario);
                await OtherLane(h);
            }
        }
        if (scenario is not ("complete" or "published"))
            Require(evidence.All(pair => File.Exists(pair.Key) && Wire.FileHash(pair.Key) == pair.Value), "Lost interrupted evidence");
        Require(h.Peer.Requests.Count(body => body.Contains(Barcode)) == 1, "Replayed crash original " + scenario);
        Console.WriteLine("PASS RECEIPT RawReceiptCrashMatrix " + scenario);
    }
}
