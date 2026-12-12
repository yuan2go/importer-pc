using Ipc.Application.Contracts;
using Ipc.Application.ParcelFlow;
using Ipc.Platform;
using Microsoft.Data.Sqlite;
using System.Text.Json;
namespace Ipc.Verification;

internal static class SmRoundLifecycle
{
    static void Check(bool ok, string detail)
    { if (!ok) throw new InvalidOperationException(detail); Console.WriteLine("PASS SMROUND " + detail); }
    static SmParcelRound? Current(ParcelSnapshot s, string side = "left") => s.Rounds.SingleOrDefault(r => r.PositionId == side);
    public static async Task Run(string workspace, string root)
    {
        await VerifySuccessfulPlacement(workspace, archive: false);
        await VerifySuccessfulPlacement(workspace, archive: true);
        var clock = new ManualTimeProvider();
        await using var h = new ManualSupplyHarness(workspace, Path.Combine(root, "round-lifecycle"), deferred: false, mode: RunMode.Simulation)
        {
            StationClock = clock,
            // This fixture drives vehicle changes with real, explicit heartbeats.
            // Keep unsolicited fast probes from starting during the backup admission check.
            RcsHeartbeatSchedule = new SportmasterRcs.RequestClock()
        };
        // These scenarios hold a real reply while the other lane changes vehicle and submits.
        // Keep those steps inside the request budget, including on slower Windows runners.
        h.Config.Wcs!.Parameters["request-timeout-ms"] = "5000";
        var config = h.Config with
        {
            BarcodeFilter = new("(?:GOOD-[0-9]+|BG[0-9]+)", "BG[0-9]+"),
            ReadTimeoutMs = 1000,
            Retention = h.Config.Retention! with { HistoryDays = 7 }
        };
        Wire.AtomicWrite(Path.Combine(h.Launch.ConfigurationDirectory, "business.json"), config);
        await h.StartAsync();
        foreach (var camera in h.Factory.Cameras.Values) camera.ConfirmConnected();
        await CameraRoundHarness.Until(async () => (await h.App.SnapshotAsync()).Positions!.All(p => p.BarcodeInput?.Camera == true));
        var left = h.Factory.Cameras[h.Config.Topology!.Readers[0].DeviceId];
        JsonElement LastDisposition()
        {
            var database = Path.Combine(h.Launch.DataRoot, h.Config.Mode.ToString(), h.Config.StationId, h.Config.ApplicationId, "sportmaster.db");
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = database, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString()); db.Open();
            using var command = db.CreateCommand(); command.CommandText = "SELECT detail FROM parcel_ingress WHERE position='left' ORDER BY rowid DESC LIMIT 1";
            using var json = JsonDocument.Parse((string)command.ExecuteScalar()!); return json.RootElement.Clone();
        }
        async Task<ParcelSnapshot> Observe(string[] codes, TrayPresence? presence = null, DateTimeOffset? observedAt = null)
        {
            var beforeProgress = h.App.WorkerProgress().Single(p => p.Position == "left");
            var before = beforeProgress.Processed + beforeProgress.ObservedOnly;
            Check(left.Read(codes, presence is { } fact ? new(fact, "synthetic-qualified-presence") : null, observedAt), "controlled source hands off a complete observation");
            await CameraRoundHarness.Until(() => Task.FromResult(h.App.WorkerProgress().Single(p => p.Position == "left") is var done && done.Processed + done.ObservedOnly > before));
            return await h.App.SnapshotAsync();
        }
        async Task<ParcelOperation> Resolved(string id) => await WaitOperation(id, op => op.Wcs?.State is StageState.Accepted or StageState.Rejected or StageState.Unknown);
        async Task<ParcelOperation> WaitOperation(string id, Func<ParcelOperation, bool> ready)
        {
            ParcelOperation? result = null;
            await CameraRoundHarness.Until(async () => (result = await h.App.OperationAsync(id)) is { } op && ready(op));
            return result!;
        }
        async Task NextVehicle()
        {
            clock.Utc = DateTimeOffset.UtcNow;
            await h.NextVehicleAsync();
        }
        async Task Remove()
        {
            var snapshot = await h.App.SnapshotAsync();
            var target = snapshot.Positions!.Single(p => p.Id == "left").PlacementRemovalOperation;
            Check(Current(snapshot) is null || target is not null, "current visually unknown parcel exposes a targeted removal action");
            var id = Current(snapshot)?.Id;
            await CameraRoundHarness.Until(async () =>
            {
                var latest = await h.App.SnapshotAsync();
                if (Current(latest) is null) return true;
                if (Current(latest)?.Id != id) throw new InvalidOperationException("Removal fixture must not end a newer parcel");
                var receipt = await h.App.CommandAsync(new(Wire.Id(), latest.Revision, "ConfirmPlacementRemoval", "left", latest.Positions!.Single(p => p.Id == "left").PlacementRemovalOperation));
                return receipt.Status == "Persisted" && Current(await h.App.SnapshotAsync()) is null;
            });
            Check(Current(await h.App.SnapshotAsync()) is null, "explicit removal ends only its target round");
            var ended = (await h.App.SnapshotAsync()).Positions!.Single(p => p.Id == "left");
            if (ended.Arrival!.TargetOperation is not null)
            {
                await CameraRoundHarness.Until(async () => (await h.App.SnapshotAsync()).Capacity!.ManagedExecutions == 0);
                await SmRoundFixture.ReconcileRemoteAsync(h.App, "left", "SYNTHETIC original remote execution and binding are settled; no delayed work remains and withdrawal applied");
                await SmRoundFixture.EnableAsync(h.App, "left");
            }
            Check((await h.App.SnapshotAsync()).Positions!.Single(p => p.Id == "left").Arrival!.TargetOperation is null,
                "removal releases only the ended parcel's lane claim");
            await NextVehicle();
        }
        var s = await Observe([]);
        s = await Observe(["BG123", "ordinary-invalid"]);
        clock.Elapse(TimeSpan.FromSeconds(2));
        Check(Current(await h.App.SnapshotAsync()) is null && h.Peer.Requests.IsEmpty, "T05 unknown presence and no formal candidates create neither a parcel nor a timeout");
        Check(LastDisposition().GetProperty("Disposition").GetString() == "NoFormalCandidates", "input receipt records the real no-formal-candidate decision without inventing a rejected UI input");
        var beforeInvalid = h.App.WorkerProgress().Single(p => p.Position == "left").Processed;
        left.Emit(); // Deliberately reuses sequence 1 after newer source events.
        await CameraRoundHarness.Until(() => Task.FromResult(h.App.WorkerProgress().Single(p => p.Position == "left").Processed > beforeInvalid));
        Check(LastDisposition().GetProperty("Disposition").GetString() == "UntrustedSource" && h.Peer.Requests.IsEmpty,
            "a genuinely invalid source sequence is explicitly rejected instead of being counted as a physical observation");
        var queued = left.Capture([]);
        await Task.Delay(new Ipc.Application.Sportmaster.SportmasterFlow().QueuedObservationTimeoutMs(config) + 60);
        var queuedBefore = h.App.WorkerProgress().Single(p => p.Position == "left").Processed;
        Check(left.Deliver(queued), "controlled source delivers a genuinely queued current-arrival frame");
        await CameraRoundHarness.Until(() => Task.FromResult(h.App.WorkerProgress().Single(p => p.Position == "left").Processed > queuedBefore));
        Check(LastDisposition().GetProperty("Disposition").GetString() == "Expired", "a valid source's stale input is expired separately from source-identity rejection");

        clock.Utc = DateTimeOffset.UtcNow;
        var beforeNewManualRound = clock.Utc.AddMilliseconds(-1);
        await h.App.SubmitParcelBarcodeAsync(await h.Command("left", "ordinary-invalid"), default);
        var manualReading = Current(await h.App.SnapshotAsync())!;
        await Observe(["GOOD-099"], observedAt: beforeNewManualRound);
        Check(Current(await h.App.SnapshotAsync()) is { OperationId: null } unchanged && unchanged.Id == manualReading.Id && h.Peer.Requests.IsEmpty,
            "T10 a camera frame captured before a deliberate new manual round cannot claim that round");
        await Remove();

        s = await Observe(["ordinary-invalid", "BG123", "GOOD-100"]);
        var r = Current(s)!; var first = await Resolved(r.OperationId!);
        Check(r.FormalCodes.SequenceEqual(["GOOD-100"]) && first.ParcelCode == "GOOD-100" && h.Peer.Requests.Count == 1,
            "T01 all candidates are filtered before quantity/UI/request selection and produce one actual POST");
        var capturedBeforeRemoval = DateTimeOffset.UtcNow;
        await NextVehicle();
        await Observe(["GOOD-100"], observedAt: capturedBeforeRemoval);
        Check(Current(await h.App.SnapshotAsync()) is null && h.Peer.Requests.Count == 1,
            "T10 a previous parcel's frame finishing after qualified removal cannot create or claim a new round");
        s = await Observe([], TrayPresence.Present); var correction = Current(s)!;
        Check(LastDisposition().GetProperty("Disposition").GetString() == "PhysicalEvidenceProcessed" && LastDisposition().GetProperty("Input").ValueKind == JsonValueKind.Null,
            "qualified presence has an explicit durable disposition without a fabricated parcel-card input");
        s = await Observe(["GOOD-200", "GOOD-200"]);
        Check(Current(s) is { OperationId: null, FormalCodes.Length: 2 } duplicate && duplicate.Id == correction.Id,
            "T02 two physical same-text labels remain two candidates and do not dispatch");
        clock.Elapse(TimeSpan.FromMilliseconds(200)); s = await Observe(["bad"]);
        Check(Current(s)?.Id == correction.Id, "T03 invalid/multiple feedback remains the same round");
        s = await Observe(["GOOD-201"]); var corrected = await Resolved(Current(s)!.OperationId!);
        Check(corrected.ParcelCode == "GOOD-201" && corrected.RoundId == correction.Id && h.Peer.Requests.Count == 2,
            "T03 correction within the original window claims exactly one request");

        await NextVehicle(); s = await Observe([], TrayPresence.Present); var expiredId = Current(s)!.Id;
        clock.Elapse(TimeSpan.FromMilliseconds(999)); await Observe(["GOOD-301", "GOOD-302"]);
        clock.Elapse(TimeSpan.FromMilliseconds(2)); s = await h.App.SnapshotAsync();
        Check(Current(s) is { AutoExpired: true, State: SmRoundState.ReadException } expired && expired.Id == expiredId,
            "T04 read deadline is independent of frames and candidate changes");
        await Observe(["GOOD-303"]);
        Check(h.Peer.Requests.Count == 2, "T04 a late automatic decode cannot claim a request");
        var pda = await h.App.SubmitParcelBarcodeAsync(await h.Command("left", "GOOD-304", ParcelBarcodeInputKind.PdaKeyboard), default);
        var supplemented = await Resolved(pda.OperationId!);
        Check(pda.Status == "Admitted" && supplemented.RoundId == expiredId && supplemented.OperatorInput?.Kind == "PdaKeyboard" && h.Peer.Requests.Count == 3,
            "T04 PDA supplements the same expired round without moving the parcel");
        for (var second = 0; second < 4; second++)
        {
            clock.Elapse(TimeSpan.FromMilliseconds(1000));
            await Observe([], TrayPresence.Present);
        }
        var repeatedPda = await h.App.SubmitParcelBarcodeAsync(await h.Command("left", "GOOD-304", ParcelBarcodeInputKind.PdaKeyboard), default);
        Check(Current(await h.App.SnapshotAsync()) is { Manual: false } visual && visual.Id == expiredId && repeatedPda.Status == "Rejected" && h.Peer.Requests.Count == 3,
            "T04 reliable in-place PDA success preserves its visual round beyond 3 seconds and another same-code command cannot dispatch");
        await Observe(["GOOD-305"]);
        Check(h.Peer.Requests.Count == 3, "T06 camera cannot append another submission after PDA owns the round");
        var observedOnly = LastDisposition(); var card = await h.App.SnapshotAsync();
        Check(observedOnly.GetProperty("Disposition").GetString() == "AutoRepeatSuppressed" && observedOnly.GetProperty("OperationId").GetString() == supplemented.Id &&
            observedOnly.GetProperty("Input").ValueKind == JsonValueKind.Null && Current(card)?.SelectedCode == "GOOD-304" &&
            card.Inputs!.Single(x => x.PositionId == "left").Observation.OperatorInput?.CommandId == supplemented.OperatorInput?.CommandId &&
            h.App.WorkerProgress().Single(x => x.Position == "left").Dispositions.GetValueOrDefault("AutoRepeatSuppressed") > 0,
            "suppressed observations share receipt/log/counter semantics while retaining the PDA barcode and current parcel card: " + Wire.Encode(new
            { observedOnly, Round = Current(card), Input = card.Inputs!.Single(x => x.PositionId == "left"), Original = supplemented.OperatorInput, Worker = h.App.WorkerProgress().Single(x => x.Position == "left") }));
        await NextVehicle();

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.App.BeforeSmAttemptForVerification = _ => { entered.TrySetResult(); return ready.Task; };
        try
        {
            var prepared = await h.App.SubmitParcelBarcodeAsync(await h.Command("left", "GOOD-304"), default);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var unsent = (await h.App.OperationAsync(prepared.OperationId!))!;
            Check(prepared.Status == "Admitted" && unsent.RoundId != expiredId && unsent.Wcs is { Attempts: 0, State: StageState.Prepared },
                "T07 trusted changed vehicle allows a new same-code round; its frozen request exists before the executor's final send decision");
            clock.Utc = DateTimeOffset.UtcNow;
            var capturedBeforeClick = clock.Utc.AddMilliseconds(-1);
            await Remove(); ready.TrySetResult();
            await CameraRoundHarness.Until(async () => (await h.App.SnapshotAsync()).Capacity!.ManagedExecutions == 0);
            Check(h.Peer.Requests.Count == 3 && (await h.App.OperationAsync(unsent.Id))!.Wcs is { Attempts: 0, State: StageState.Cancelled },
                "T07 ending before first attempt closes the intent with zero external calls");
            await Observe(["GOOD-351"], observedAt: capturedBeforeClick);
            Check(Current(await h.App.SnapshotAsync()) is null && h.Peer.Requests.Count == 3,
                "T10 a fresh but pre-click camera frame cannot rearm after explicit manual removal");
        }
        finally { ready.TrySetResult(); h.App.BeforeSmAttemptForVerification = null; }

        h.Peer.Hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Peer.HoldWhen = body => body.Contains("GOOD-400", StringComparison.Ordinal);
        try
        {
            var a = await h.App.SubmitParcelBarcodeAsync(await h.Command("left", "GOOD-400"), default);
            await CameraRoundHarness.Until(() => Task.FromResult(h.Peer.Requests.Count == 4));
            var snapshot = await h.App.SnapshotAsync(); var oldTarget = snapshot.Positions!.Single(p => p.Id == "left").PlacementRemovalOperation;
            await NextVehicle();
            await Observe(["GOOD-401"]);
            Check(Current(await h.App.SnapshotAsync()) is null && h.Peer.Requests.Count == 4,
                "T08 replacement vehicle cannot admit the next parcel before the old binding is confirmed");
            var right = await h.App.SubmitParcelBarcodeAsync(await h.Command("right", "GOOD-402"), default);
            var rightResult = await Resolved(right.OperationId!);
            Check(h.Peer.Requests.Count == 5, "T13 right-position B completes while departed left A still owns its original call");
            h.Peer.Hold.TrySetResult(); await Resolved(a.OperationId!);
            Check(Current(await h.App.SnapshotAsync()) is null && (await h.App.OperationAsync(rightResult.Id))!.Slot == rightResult.Slot,
                "T09 late departed A result does not claim the new left vehicle or overwrite independently completed right B");
            await CameraRoundHarness.Until(async () =>
                (await h.App.SnapshotAsync()).Positions!.Single(p => p.Id == "left").BarcodeInput?.Camera == true);
            s = await Observe(["GOOD-401"]); var b = Current(s)!;
            var bResult = await Resolved(b.OperationId!);
            Check(h.Peer.Requests.Count == 6 && bResult.Slot is not null,
                "T08 same-position B receives a result only after departed A's binding is confirmed");

            var before = await h.App.SnapshotAsync();
            var stale = await h.App.CommandAsync(new(Wire.Id(), before.Revision, "ConfirmPlacementRemoval", "left", oldTarget));
            Check(stale.Status != "Persisted" && Current(await h.App.SnapshotAsync())?.Id == b.Id, "T10 an old removal button cannot end B");

        }
        finally { h.Peer.Hold?.TrySetResult(); h.Peer.Hold = null; h.Peer.HoldWhen = null; }
        await Remove();

        var command = await h.Command("left", "GOOD-500");
        var success = await h.App.SubmitParcelBarcodeAsync(command, default); await Resolved(success.OperationId!);
        var count = h.Peer.Requests.Count;
        clock.Elapse(TimeSpan.FromMilliseconds(2999)); Check(Current(await h.App.SnapshotAsync())?.OperationId == success.OperationId, "T11 manual result retains its own display before 3000 ms");
        clock.Elapse(TimeSpan.FromMilliseconds(1)); Check(Current(await h.App.SnapshotAsync())?.OperationId == success.OperationId, "T11 manual success remains occupied at 3000 ms");
        await Observe(["GOOD-500"]);
        Check(Current(await h.App.SnapshotAsync())?.OperationId == success.OperationId && h.Peer.Requests.Count == count, "T11 continued camera reads remain suppressed after display reset");
        var capturedBeforeIdleRemoval = DateTimeOffset.UtcNow;
        await NextVehicle();
        await Observe(["GOOD-500"], observedAt: capturedBeforeIdleRemoval);
        Check(Current(await h.App.SnapshotAsync()) is null && h.Peer.Requests.Count == count,
            "T10 qualified removal after display reset also fences late frames when no current round exists");
        var replay = await h.App.SubmitParcelBarcodeAsync(command, default);
        Check(replay.OperationId == success.OperationId && h.Peer.Requests.Count == count, "T15 original CommandId replay returns its durable receipt without resending");
        var sameCodeNew = await h.App.SubmitParcelBarcodeAsync(await h.Command("left", "GOOD-500"), default); await Resolved(sameCodeNew.OperationId!);
        Check(sameCodeNew.OperationId != success.OperationId && h.Peer.Requests.Count == count + 1, "T11 same-code submission on the explicitly advanced vehicle is a distinct round");
        await Remove();

        h.Peer.Mode = "reject";
        var refused = await h.App.SubmitParcelBarcodeAsync(await h.Command("left", "GOOD-600"), default); await Resolved(refused.OperationId!);
        var failedRound = Current(await h.App.SnapshotAsync())!;
        s = await Observe([], TrayPresence.Absent);
        Check(Current(s) is null && s.Positions!.Single(p => p.Id == "left").Arrival!.TargetOperation is null, "T12 reliable absence ends manual failure and releases its placement claim");
        await Remove();
        s = await Observe(["GOOD-601"]);
        await Resolved(Current(s)!.OperationId!);
        var degradedFailure = Current(await h.App.SnapshotAsync())!;
        s = await Observe([], TrayPresence.Absent);
        Check(!degradedFailure.Manual && Current(s) is null && s.Positions!.Single(p => p.Id == "left").Arrival!.TargetOperation is null,
            "T12 fresh reliable absence automatically ends a formerly degraded camera failure and releases its claim");
        await Remove(); h.Peer.Mode = "assigned";

        await Observe([], TrayPresence.Present);
        clock.Elapse(TimeSpan.FromMilliseconds(1001));
        _ = await h.App.SnapshotAsync();
        h.Peer.Mode = "reject";
        var visualPdaFailure = await h.App.SubmitParcelBarcodeAsync(await h.Command("left", "GOOD-602", ParcelBarcodeInputKind.PdaKeyboard), default);
        await Resolved(visualPdaFailure.OperationId!);
        var visualFailureRound = Current(await h.App.SnapshotAsync())!;
        s = await Observe([], TrayPresence.Absent);
        Check(!visualFailureRound.Manual && Current(s) is null && s.Positions!.Single(p => p.Id == "left").Arrival!.TargetOperation is null,
            "T12 PDA origin does not require another click after reliable empty evidence ends its round");
        await Remove(); h.Peer.Mode = "assigned";

        clock.Utc = DateTimeOffset.UtcNow;
        var beforeOldPresence = Current(await Observe([], TrayPresence.Present))!;
        await Observe([], TrayPresence.Absent, beforeOldPresence.StartedAt.AddMilliseconds(-1));
        Check(Current(await h.App.SnapshotAsync())?.Id == beforeOldPresence.Id,
            "T10 an older physical frame delivered after a newer round cannot end that round or rearm automatic submission");
        clock.Elapse(TimeSpan.FromMilliseconds(1001));
        s = await h.App.SnapshotAsync();
        await Observe([], TrayPresence.Unknown);
        await Remove();
        Check(Current(s) is { OperationId: null, AutoExpired: true } && (await h.App.RoundHistoryAsync()).Items.Any(x => x.OperationId is null && x.EndReason == "OperatorConfirmedRemoval"),
            "T04 an unread round can be manually ended as unsent after visual evidence becomes unknown");
        var final = await h.App.SnapshotAsync();
        Check(Current(final) is null && Current(final, "right")?.SelectedCode == "GOOD-402" &&
            final.Capacity is { CurrentRounds: 1, ManagedExecutions: 0, ExecutingRequests: 0 },
            "T17 only the successful right parcel remains occupied with zero executing requests");
        await SmRoundFixture.ConfirmRemovedAsync(h.App, "right");
        Check((await h.App.SnapshotAsync()).Capacity?.CurrentRounds == 0, "T17 explicit right removal releases the last placement");
        Check((await h.App.RoundHistoryAsync()).Items.All(x => x.OperationId is null || x.AttemptStarted || x.EndReason == "OperatorConfirmedRemoval"),
            "T17 round history distinguishes attempted requests from locally closed unsent intents");

        // Ending a parcel does not decide its remote outcome or release an
        // unknown binding. Confirm it before admitting the replacement parcel.
        foreach (var mode in new[] { "reject", "malformed", "timeout" })
        {
            var baseline = h.Peer.Requests.Count;
            h.Peer.Hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
            h.Peer.HoldWhen = body => body.Contains("GOOD-700", StringComparison.Ordinal);
            try
            {
                var old = await h.App.SubmitParcelBarcodeAsync(await h.Command("left", "GOOD-700"), default);
                await CameraRoundHarness.Until(() => Task.FromResult(h.Peer.Requests.Count == baseline + 1));
                await NextVehicle();
                var blocked = await h.App.SubmitParcelBarcodeAsync(await h.Command("left", "GOOD-701"), default);
                Check(blocked.Status == "Rejected" && h.Peer.Requests.Count == baseline + 1,
                    "replacement parcel remains fenced while the old " + mode + " outcome is pending");
                h.Peer.Mode = mode == "timeout" ? "assigned" : mode;
                if (mode == "timeout") await Resolved(old.OperationId!);
                h.Peer.Hold.TrySetResult(); var oldResult = await Resolved(old.OperationId!);
                h.Peer.Mode = "assigned";
                await Remove();
                var newer = await h.App.SubmitParcelBarcodeAsync(await h.Command("left", "GOOD-701"), default);
                await Resolved(newer.OperationId!);
                var newerRound = Current(await h.App.SnapshotAsync())!;
                var after = Current(await h.App.SnapshotAsync())!;
                Check(after.Id == newerRound.Id && !after.RequireRemoval && h.Peer.Requests.Count == baseline + 2 &&
                    (await h.App.OperationAsync(old.OperationId!))!.Wcs!.State == oldResult.Wcs!.State,
                    "T09/T12 ended " + mode + " outcome stays original while a proven-safe replacement uses its own round");
            }
            finally { h.Peer.Hold?.TrySetResult(); h.Peer.Hold = null; h.Peer.HoldWhen = null; h.Peer.Mode = "assigned"; }
            await Remove();
        }
        var reset = await h.App.SubmitParcelBarcodeAsync(await h.Command("left", "GOOD-800"), default); await Resolved(reset.OperationId!);
        clock.Elapse(TimeSpan.FromMilliseconds(3000)); _ = await h.App.SnapshotAsync();
        var beforeRestart = h.Peer.Requests.Count;
        await h.App.DisposeAsync(); await h.StartAsync(ready: false);
        left = h.Factory.Cameras[h.Config.Topology!.Readers[0].DeviceId]; left.ConfirmConnected();
        await CameraRoundHarness.Until(async () => (await h.App.SnapshotAsync()).Positions!.Single(p => p.Id == "left").Arrival?.CameraBoundaryReady == true);
        await Observe(["GOOD-800"]);
        var recovered = await h.App.SnapshotAsync();
        Check(Current(recovered)?.OperationId == reset.OperationId && h.Peer.Requests.Count == beforeRestart &&
            recovered.Positions!.Single(p => p.Id == "left") is { AutomaticSuppressed: true, ResultDisplayExpired: true, PlacementRemovalOperation: not null },
            "T16 restart preserves occupancy without redisplaying or resending the successful request");
        await Remove();
        await NextVehicle();
        h.Peer.Mode = "reject";
        var requiring = await h.App.SubmitParcelBarcodeAsync(await h.Command("left", "GOOD-801"), default); await Resolved(requiring.OperationId!);
        var requiredId = Current(await h.App.SnapshotAsync())!.Id;
        await h.App.DisposeAsync(); await h.StartAsync(ready: false);
        Check(Current(await h.App.SnapshotAsync()) is { RequireRemoval: true } restored && restored.Id == requiredId && h.Peer.Requests.Count == beforeRestart + 1 &&
            (await h.App.RoundHistoryAsync(search: "ReadWindowExpired")).Items.All(r => r.Id != requiredId),
            "T15/T16 restart restores the exact current manual-removal responsibility without a second call");
        await Remove(); h.Peer.Mode = "assigned";
        left = h.Factory.Cameras[h.Config.Topology!.Readers[0].DeviceId]; left.ConfirmConnected();
        await CameraRoundHarness.Until(async () => (await h.App.SnapshotAsync()).Positions!.Single(p => p.Id == "left").Arrival?.CameraBoundaryReady == true);
        var baselineCompetition = h.Peer.Requests.Count;
        var competingCommand = await h.Command("left", "GOOD-901", ParcelBarcodeInputKind.PdaKeyboard);
        await Task.WhenAll(Observe(["GOOD-900"]), h.App.SubmitParcelBarcodeAsync(competingCommand, default));
        var competed = Current(await h.App.SnapshotAsync())!;
        var winner = await Resolved(competed.OperationId!);
        Check(h.Peer.Requests.Count == baselineCompetition + 1 && winner.RoundId == competed.Id && winner.ParcelCode is "GOOD-900" or "GOOD-901",
            "T06 competing actual camera handoff and PDA command share one durable submission claim");
        await Remove();
        var imageEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        string? readEvidenceRound = null;
        var imageRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.App.BeforeSmRoundImageForVerification = _ => { imageEntered.TrySetResult(); return imageRelease.Task; };
        try
        {
            await Observe([], TrayPresence.Present);
            var oldImageRound = Current(await Observe(["GOOD-910", "GOOD-911"]))!.Id;
            readEvidenceRound = oldImageRound;
            var pictureQuery = new ParcelPictureQuery(ObservationId: Current(await h.App.SnapshotAsync())!.Observation!.Id);
            var returnedImage = (await h.App.ReadParcelPictureAsync(pictureQuery, default)).Image!;
            var originalByte = returnedImage.Gray8[0]; returnedImage.Gray8[0] ^= 255;
            Check((await h.App.ReadParcelPictureAsync(pictureQuery, default)).Image!.Gray8[0] == originalByte,
                "T10 a caller cannot mutate the current round's retained original pixels");
            await imageEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await NextVehicle();
            var nextImageRound = Current(await Observe(["GOOD-912"]))!;
            await Resolved(nextImageRound.OperationId!); imageRelease.TrySetResult();
            await CameraRoundHarness.Until(async () => (await h.App.RoundHistoryAsync()).Items.Single(r => r.Id == oldImageRound).OriginalFrame?.State == "Saved");
            Check(Current(await h.App.SnapshotAsync())?.Id == nextImageRound.Id && (await h.App.ReadParcelPictureAsync(new(RoundId: oldImageRound), default)).Archived?.RoundId == oldImageRound,
                "T10 late image completion updates only its ended original round and remains exactly queryable");
            var historyRound = (await h.App.RoundHistoryAsync(search: "GOOD-910")).Items.Single();
            Check(historyRound.Id == oldImageRound && (await h.App.RoundHistoryAsync("left", search: "GOOD-910",
                from: historyRound.StartedAt.AddMilliseconds(-1).ToOffset(TimeSpan.FromHours(8)),
                to: historyRound.StartedAt.AddMilliseconds(1).ToOffset(TimeSpan.FromHours(8)))).Items.Single().Id == oldImageRound,
                "T17 formal-candidate and local-time date search find an unsubmitted multi-code round without inventing a selected barcode");
        }
        finally { imageRelease.TrySetResult(); h.App.BeforeSmRoundImageForVerification = null; }
        await Remove();
        h.Peer.Hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Peer.HoldWhen = body => body.Contains("GOOD-930", StringComparison.Ordinal);
        var beforeCapacity = h.Peer.Requests.Count;
        try
        {
            var held = await h.App.SubmitParcelBarcodeAsync(await h.Command("left", "GOOD-930"), default);
            await WaitOperation(held.OperationId!, op => op.Wcs?.State == StageState.Dispatching);
            await SmRoundFixture.ConfirmRemovedAsync(h.App, "left");
            await NextVehicle();
            var blocked = await h.App.SubmitParcelBarcodeAsync(await h.Command("left", "GOOD-932"), default);
            Check(blocked.Status == "Rejected" && Current(await h.App.SnapshotAsync()) is null && h.Peer.Requests.Count == beforeCapacity + 1,
                "an ended in-flight parcel retains its remote fence instead of allowing multiple unresolved targets on the lane");
            await h.NextVehicleAsync("right");
            var other = await h.App.SubmitParcelBarcodeAsync(await h.Command("right", "GOOD-933"), default);
            await Resolved(other.OperationId!);
            Check(h.Peer.Requests.Count == beforeCapacity + 2 && !h.Peer.Hold.Task.IsCompleted,
                "a fenced left request cannot consume the right position's submission opportunity");
            h.Peer.Hold.TrySetResult();
            Check((await Resolved(held.OperationId!)).Wcs?.State == StageState.Accepted,
                "the held reply is accepted before the lane can admit another parcel");
            await CameraRoundHarness.Until(async () => (await h.App.SnapshotAsync()).Capacity!.ManagedExecutions == 0);
            var rightRemoval = await h.App.SnapshotAsync();
            var capacitySubmission = await h.App.SubmitParcelBarcodeAsync(await h.Command("left", "GOOD-934", ParcelBarcodeInputKind.PdaKeyboard), default);
            Check(capacitySubmission is { Status: "Admitted", OperationId: not null },
                "the next left parcel is admitted after its original remote responsibility ends: " + capacitySubmission.Detail);
            var completed = await Resolved(capacitySubmission.OperationId!);
            Check(completed.Id != held.OperationId && h.Peer.Requests.Count == beforeCapacity + 3,
                "the original accepted reply releases the independent fence and permits one new PDA task");
            Check((await h.App.CommandAsync(new(Wire.Id(), rightRemoval.Revision, "ConfirmPlacementRemoval", "right",
                rightRemoval.Positions!.Single(p => p.Id == "right").PlacementRemovalOperation))).Status == "Persisted" &&
                Current(await h.App.SnapshotAsync())?.Id == completed.RoundId,
                "T10 another lane's receipt revision cannot invalidate an exact round/version removal or clear its neighbor");
            await Remove();
        }
        finally { h.Peer.Hold.TrySetResult(); h.Peer.Hold = null; h.Peer.HoldWhen = null; }
        await h.App.DisposeAsync();
        var directory = Path.Combine(h.Launch.DataRoot, h.Config.Mode.ToString(), h.Config.StationId, "sportmaster");
        using (var repo = new ParcelRepository(directory, "sportmaster"))
        {
            var evidence = repo.Round(readEvidenceRound!)!;
            repo.Commit(null, "SyntheticRoundAge", "Isolated retention chronology only", round: evidence with
            {
                Version = evidence.Version + 1,
                StartedAt = DateTimeOffset.UtcNow.AddDays(-10),
                EndedAt = DateTimeOffset.UtcNow.AddDays(-10).AddSeconds(1)
            });
            repo.ExpireHistoryCore(new Ipc.Application.Sportmaster.SportmasterFlow(), 7, DateTimeOffset.UtcNow);
            Check(repo.Round(readEvidenceRound!) is { Observation: null, OriginalFrame.State: "Retired", EndedAt: not null },
                "T17 verified stopped retention compacts expired unsubmitted evidence while preserving round identity/outcome");
            Check(!File.Exists(Path.Combine(directory, "images", "original-frames", "round." + readEvidenceRound + ".png")),
                "T17 expired round image is removed after record cleanup");
        }
        await VerifySlowReaders(workspace, root);
        await VerifyAdmissionDeadline(workspace, root);
    }

    static string PlacementRoot(Guid id) => Path.Combine(Path.GetTempPath(), "ipc-sm-placement-" + id.ToString("N"));

    static async Task VerifySuccessfulPlacement(string workspace, bool archive)
    {
        var fixtureId = Guid.NewGuid();
        var root = PlacementRoot(fixtureId);
        var clock = new ManualTimeProvider();
        await using var h = new ManualSupplyHarness(workspace, root, deferred: true, mode: RunMode.Simulation) { StationClock = clock };
        await h.StartAsync();
        static PositionSnapshot Left(ParcelSnapshot s) => s.Positions!.Single(p => p.Id == "left");
        async Task<SmParcelRound> Submit()
        {
            var receipt = await h.App.SubmitParcelBarcodeAsync(await h.Command("left", "SAME-505"), default);
            if (receipt.OperationId is null) throw new InvalidOperationException(receipt.Detail);
            await CameraRoundHarness.Until(async () => (await h.App.OperationAsync(receipt.OperationId))?.State == ParcelState.SlotResolved);
            return Current(await h.App.SnapshotAsync())!;
        }
        var first = await Submit();
        var before = Left(await h.App.SnapshotAsync());
        var token = first.Id + ":" + first.Version;
        foreach (var ms in new[] { 2999, 3000, 3001 })
        {
            clock.Elapse(TimeSpan.FromMilliseconds(ms == 2999 ? 2999 : 1));
            var snapshot = await h.App.SnapshotAsync();
            var lane = Left(snapshot);
            Check(lane.ResultDisplayExpired == (ms >= 3000) && lane.PlacementStillOccupied &&
                lane.CurrentRoundId == first.Id && lane.RoundVersion == first.Version && lane.PlacementRemovalOperation == token &&
                lane.AutomaticSuppressed && lane.BarcodeInput is { Manual: false, Camera: false } && lane.Arrival?.PlacementBoundary == before.Arrival?.PlacementBoundary &&
                lane.PlacementClearedAt is null && Current(snapshot)?.EndedAt is null && h.Peer.Requests.Count == 1,
                $"B06 {ms} ms keeps the same occupied round, version, removal token and both admission fences");
        }
        var duplicate = await h.App.SubmitParcelBarcodeAsync(await h.Command("left", "SAME-505"), default);
        var held = await h.App.SnapshotAsync();
        Task<BusinessReceipt> Remove(string value) => h.App.CommandAsync(new(Wire.Id(), held.Revision, "ConfirmPlacementRemoval", "left", value));
        Check(duplicate.Status == "Rejected" && (await Remove(first.Id + ":" + (first.Version + 1))).Status != "Persisted" &&
            Left(await h.App.SnapshotAsync()).CurrentRoundId == first.Id && h.Peer.Requests.Count == 1,
            "B06 a new Enter and a wrong version cannot release a successful parcel");
        Check((await Remove(token)).Status == "Persisted" && Left(await h.App.SnapshotAsync()) is
            { CurrentRoundId: null, AutomaticSuppressed: false, BarcodeInput.Manual: true } free &&
            free.Arrival?.Generation == before.Arrival?.Generation && free.Arrival?.PlacementBoundary != before.Arrival?.PlacementBoundary,
            "B06 explicit removal releases the placement on the same vehicle without a camera");
        var second = await Submit();
        Check(second.Id != first.Id && second.OperationId != first.OperationId && second.RequestId != first.RequestId &&
            second.ArrivalGeneration == first.ArrivalGeneration && second.SelectedCode == first.SelectedCode &&
            (await Remove(token)).Status != "Persisted" && Current(await h.App.SnapshotAsync())?.Id == second.Id && h.Peer.Requests.Count == 2,
            "B06 the same barcode on the same vehicle succeeds twice only across removal, with stale tokens rejected");

        // Restart immediately after success. Only the loopback peer survives.
        await h.App.DisposeAsync();
        var directory = Path.Combine(h.Launch.DataRoot, h.Config.Mode.ToString(), h.Config.StationId, h.Config.ApplicationId);
        using (var repo = new ParcelRepository(directory, h.Config.ApplicationId))
        {
            if (archive) repo.Archive([second.OperationId!], "Synthetic occupied placement across archive boundary");
            var owners = repo.Load().Select(o => o.Id).ToArray();
            Check(owners.Contains(second.OperationId!) == !archive && repo.ReadReleasedPlacements(owners).SetEquals([first.OperationId!]) &&
                !repo.PlacementWasReleased(second.OperationId!) && repo.ReadOperation(second.OperationId!)?.RoundId == second.Id &&
                repo.Round(second.Id) is { EndedAt: null } active && active.OperationId == second.OperationId && active.Version == second.Version,
                $"H03/B06 only the first placement is released before restart (archived={archive})");
        }
        var start = new System.Diagnostics.ProcessStartInfo("dotnet") { UseShellExecute = false, CreateNoWindow = true };
        start.ArgumentList.Add(typeof(SmRoundLifecycle).Assembly.Location);
        start.ArgumentList.Add("--sm-placement-restart-child");
        start.ArgumentList.Add(fixtureId.ToString("N"));
        start.ArgumentList.Add(second.Id + ":" + second.Version);
        using var child = System.Diagnostics.Process.Start(start) ?? throw new InvalidOperationException("No restart child");
        await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
        Check(child.ExitCode == 0 && h.Peer.Requests.Count == 2, "B06 a separate process restores and removes the original placement without replay");
        using (var repo = new ParcelRepository(directory, h.Config.ApplicationId))
            Check(repo.PlacementWasReleased(second.OperationId!) && repo.Round(second.Id)?.EndedAt is not null,
                $"H03/B06 original placement release is durable after restart (archived={archive})");
    }

    internal static async Task ResumePlacement(Guid id, string token)
    {
        var root = PlacementRoot(id);
        InstallationResourceBoundary.LeaseRootsForVerification = () => [Path.Combine(root, "leases")];
        WindowsStoragePaths.UserRootForVerification = () => Path.Combine(root, "user");
        var launch = new BusinessLaunch(Path.Combine(root, "config"), Path.Combine(root, "data"), null, null);
        await using var app = new ParcelRuntime(launch, new Ipc.Application.Sportmaster.SportmasterFlow(), new ManualSupplyHarness.ManualFactory(launch))
        { RuntimeIdentityPreflight = () => { } };
        await app.StartAsync(default);
        static PositionSnapshot Left(ParcelSnapshot s) => s.Positions!.Single(p => p.Id == "left");
        await CameraRoundHarness.Until(async () => Left(await app.SnapshotAsync()).Arrival?.Confirmed == true);
        var snapshot = await app.SnapshotAsync();
        Check(Left(snapshot) is { ResultDisplayExpired: true, AutomaticSuppressed: true, Admit: false, BarcodeInput: { Manual: false, Camera: false } } held &&
            held.PlacementRemovalOperation == token && Current(snapshot)?.SuccessClockRuntime != snapshot.RuntimeId &&
            (await app.CommandAsync(new(Wire.Id(), snapshot.Revision, "ConfirmPlacementRemoval", "left", token))).Status == "Persisted" &&
            Left(await app.SnapshotAsync()) is { CurrentRoundId: null, BarcodeInput.Manual: true },
            "B06 restored success awaits original round/version removal without rearming the chute");
    }

    static async Task VerifyAdmissionDeadline(string workspace, string root)
    {
        var clock = new ManualTimeProvider();
        await using var h = new ManualSupplyHarness(workspace, Path.Combine(root, "admission-deadline"), deferred: false, mode: RunMode.Simulation) { StationClock = clock };
        Wire.AtomicWrite(Path.Combine(h.Launch.ConfigurationDirectory, "business.json"), h.Config with
        { BarcodeFilter = new("", MultiCodeSeparator: "|"), ReadTimeoutMs = 1000 });
        await h.StartAsync();
        foreach (var camera in h.Factory.Cameras.Values) camera.ConfirmConnected();
        await CameraRoundHarness.Until(async () => (await h.App.SnapshotAsync()).Positions!.All(p => p.BarcodeInput?.Camera == true));
        var left = h.Factory.Cameras[h.Config.Topology!.Readers[0].DeviceId];
        await ManagementModeFixture.Authorize(h.App);
        var preview = await h.App.TestBarcodeFilterAsync(null, ["GOOD-960", "bad\0code"]);
        var debug = new Ipc.Application.Sportmaster.SportmasterFlow().SelectBarcode(h.Config with { BarcodeFilter = null },
            new(Wire.Id(), left.DeviceId, left.Epoch, Wire.Id(), 1, Wire.Id(), "Read", ["GOOD-960", "bad\0code"], null, DateTimeOffset.UtcNow));
        await h.App.ExitManagementModeAsync();
        Check(preview.SelectedCode == "GOOD-960" && debug.SelectedCode == preview.SelectedCode && debug.Candidates!.SequenceEqual(preview.Candidates!),
            "T01 SM diagnostic and settings previews share production legality filtering even without an allow/exclude policy");
        async Task<SmParcelRound?> Observe(string[] codes, TrayPresence? presence = null)
        {
            var beforeProgress = h.App.WorkerProgress().Single(p => p.Position == "left");
            var before = beforeProgress.Processed + beforeProgress.ObservedOnly;
            if (!left.Read(codes, presence is { } fact ? new(fact, "synthetic-qualified-presence") : null)) throw new InvalidOperationException("Source handoff refused");
            await CameraRoundHarness.Until(() => Task.FromResult(h.App.WorkerProgress().Single(p => p.Position == "left") is var done && done.Processed + done.ObservedOnly > before));
            return Current(await h.App.SnapshotAsync());
        }
        var selected = (await Observe(["GOOD-960", "bad\0code"]))!;
        await CameraRoundHarness.Until(async () => (await h.App.OperationAsync(selected.OperationId!))?.State == ParcelState.SlotResolved);
        Check(selected.FormalCodes.SequenceEqual(["GOOD-960"]) && selected.SelectedCode == "GOOD-960" && h.Peer.Requests.Count == 1,
            "T01 an inactive custom separator cannot bypass legality filtering in the actual SM admission chain");
        await h.NextVehicleAsync();
        var multiple = (await Observe(["GOOD-961", "GOOD-961"]))!;
        Check(multiple is { OperationId: null, FormalCodes.Length: 2, ReadOutcome: "AmbiguousCodes" } && h.Peer.Requests.Count == 1,
            "T02 the same configuration retains two physical same-text labels without a second POST");
        clock.Elapse(TimeSpan.FromMilliseconds(999));
        var crossed = false;
        left.BeforeRetainOriginalFrame = () =>
        {
            left.BeforeRetainOriginalFrame = null;
            clock.Elapse(TimeSpan.FromMilliseconds(2)); crossed = true;
        };
        var expired = (await Observe(["GOOD-962"]))!;
        Check(crossed && expired.Id == multiple.Id && expired is { AutoExpired: true, OperationId: null, ReadOutcome: "ReadWindowExpired" } && h.Peer.Requests.Count == 1,
            "T04 expiry during original-frame retention is rechecked immediately before the durable claim; zero late POSTs");
        Check((await h.App.RoundHistoryAsync(search: "ReadWindowExpired")).Items.Single().Id == expired.Id,
            "T17 automatic expiry is queryable while the unsubmitted round is current");
        var supplemented = await h.App.SubmitParcelBarcodeAsync(await h.Command("left", "GOOD-963", ParcelBarcodeInputKind.PdaKeyboard), default);
        await CameraRoundHarness.Until(async () => (await h.App.OperationAsync(supplemented.OperationId!))?.State == ParcelState.SlotResolved);
        Check(supplemented.Status == "Admitted" && Current(await h.App.SnapshotAsync())?.Id == expired.Id && h.Peer.Requests.Count == 2,
            "T04 the refused late automatic claim leaves exactly one PDA supplementation opportunity in the same round");
        clock.Elapse(TimeSpan.FromMilliseconds(3000));
        var occupied = await h.App.SnapshotAsync();
        Check(Current(occupied)?.Id == expired.Id && occupied.Positions!.Single(p => p.Id == "left").ResultDisplayExpired &&
            (await h.App.RoundHistoryAsync(search: "ReadWindowExpired")).Items.Single().Id == expired.Id &&
            (await h.App.RoundHistoryAsync(search: "SuccessDisplayElapsed")).Items.Length == 0,
            "T17 display expiry retains the supplemented round without fabricating an ending");
        Check((await h.App.RoundHistoryAsync(search: "VehicleChanged")).Items.Single().Id == selected.Id &&
            (await h.App.RoundHistoryAsync(search: "OperatorConfirmedRemoval")).Items.Length == 0,
            "T17 trusted vehicle change is searchable and is not conflated with an operator confirmation or display expiry");
        await SmRoundFixture.ConfirmRemovedAsync(h.App, "left");
        Check((await h.App.RoundHistoryAsync("left", search: "OperatorConfirmedRemoval")).Items.Single().Id == expired.Id &&
            (await h.App.RoundHistoryAsync("right", search: "OperatorConfirmedRemoval")).Items.Length == 0,
            "T17 only physical confirmation records a searchable ending on the selected side");
    }

    // A controlled qualified presence producer decorates the real acquisition
    // source; it does not classify pixels or change the driver's SDK/decoder.
    sealed class PresenceSource(IControlledObservationSource inner) : IControlledObservationSource, IOriginalFrameSource, IProductionArrivalSource
    {
        ProductionArrivalCapture? arrival;
        public async Task SetArrivalAsync(ProductionArrivalCapture boundary, CancellationToken token)
        { await ((IProductionArrivalSource)inner).SetArrivalAsync(boundary, token); arrival = boundary; }
        Func<Observation, bool>? receiver; long sequence;
        public string DeviceId => inner.DeviceId; public string Epoch => inner.Epoch; public string ConfirmationSource => inner.ConfirmationSource;
        public Task StartControlledAsync(string epoch, Func<Observation, bool> receive, Action<DeviceHealthConfirmation> health, CancellationToken token)
        {
            receiver = receive; sequence = 0;
            return inner.StartControlledAsync(epoch, observation => receive(observation with { Sequence = Interlocked.Increment(ref sequence) }), health, token);
        }
        public bool Present()
        {
            var id = Wire.Id();
            return receiver!(new(id, DeviceId, Epoch, "presence." + id, Interlocked.Increment(ref sequence), "presence." + id, "Presence", [], null, DateTimeOffset.UtcNow)
            { TrayPresence = new(TrayPresence.Present, "synthetic-qualified-presence-before-decode"), ArrivalGeneration = arrival?.ArrivalGeneration, CaptureBoundaryId = arrival?.BoundaryId, CaptureTicks = System.Diagnostics.Stopwatch.GetTimestamp() });
        }
        public void EnableOriginalFrames() => ((IOriginalFrameSource)inner).EnableOriginalFrames();
        public IOriginalFrameLease RetainOriginalFrame(AcquisitionIdentity identity) => ((IOriginalFrameSource)inner).RetainOriginalFrame(identity);
        public void ReleaseOriginalFrame(AcquisitionIdentity identity) => ((IOriginalFrameSource)inner).ReleaseOriginalFrame(identity);
        public Task StopAsync(CancellationToken token) => inner.StopAsync(token);
        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }
    static async Task VerifySlowReaders(string workspace, string root)
    {
        {
            var sources = new Dictionary<string, PresenceSource>();
            await using var h = new CameraRoundHarness(workspace, Path.Combine(root, "slow-native"))
            { ConfigureFactory = factory => factory.DecorateReader = inner => sources[inner.DeviceId] = new PresenceSource(inner) };
            await h.StartAsync(); await h.WaitForCameraAdmissionAsync();
            Check(sources[h.Left].Present(), "T18 qualified presence arrives before the slow native decode");
            await CameraRoundHarness.Until(async () => Current(await h.App.SnapshotAsync()) is not null);
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void Hold() { entered.TrySetResult(); try { release.Task.GetAwaiter().GetResult(); } finally { exited.TrySetResult(); } }
            h.Api(h.Left).BeforeAcquireReturn = Hold;
            try
            {
                var pixels = CameraRoundHarness.Barcode("SYNTH-SLOW-ROUND");
                h.Api(h.Left).EnqueueNative(pixels, 1, [new("SYNTH-SLOW-ROUND", "Code128", [new(10, 10), new(400, 10), new(400, 100), new(10, 100)], 0)]);
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Check(true, "T18 actual acquisition/decoder enters the controlled slow boundary");
                await CameraRoundHarness.Until(async () => Current(await h.App.SnapshotAsync())?.AutoExpired == true);
                release.TrySetResult();
                await CameraRoundHarness.Until(() => Task.FromResult(h.App.WorkerProgress().Single(w => w.Position == "left").Processed >= 2));
                var round = Current(await h.App.SnapshotAsync());
                Check(round is { AutoExpired: true, OperationId: null } && h.Peer.Requests.IsEmpty,
                    "T18 deadline advances without another decoded frame and rejects the late native result");
            }
            finally
            {
                release.TrySetResult(); h.Api(h.Left).BeforeAcquireReturn = null;
                if (entered.Task.IsCompleted) await exited.Task.WaitAsync(TimeSpan.FromSeconds(5));
            }
        }
    }
}
