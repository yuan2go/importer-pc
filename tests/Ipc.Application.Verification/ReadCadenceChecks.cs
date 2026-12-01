using System.Diagnostics;
using System.Text.Json;
using Ipc.Application.Contracts;
using Ipc.Platform;

static class ReadCadenceChecks
{
    static void Check(bool ok, string message) { if (!ok) throw new InvalidOperationException(message); Console.WriteLine("PASS READ-CADENCE " + message); }
    static RecognitionSymbol Symbol(string code) => new(code, "Code128", [new(20, 20), new(120, 20), new(120, 60), new(20, 60)], 0);
    static async Task SetPaused(CameraRoundHarness h, bool paused)
    {
        var id = Wire.Id();
        for (var attempt = 0; attempt < 20; attempt++)
        {
            var snapshot = await h.App.SnapshotAsync();
            var receipt = await h.App.CommandAsync(new(id, snapshot.Revision, paused ? "Pause" : "Resume", Value: "SYNTH-CADENCE"));
            // A late receipt may advance CAS after the snapshot. Conflict means
            // this command was not admitted; never retry an accepted/unknown result.
            if (receipt.Status == "Conflict") continue;
            Check(receipt.Status == "Persisted" && (await h.App.SnapshotAsync()).Paused == paused, (paused ? "pause is committed before the observation-only load; " : "resume still executes the existing command guard; ") + Wire.Encode(receipt));
            return;
        }
        throw new TimeoutException("Synthetic pause/resume did not obtain a current revision");
    }
    static Task Idle(CameraRoundHarness h, string position, long processed) => CameraRoundHarness.Until(() =>
    {
        var lane = h.App.WorkerProgress().Single(p => p.Position == position);
        return Task.FromResult(lane.Processed >= processed && lane.State == "Waiting" && lane.QueueDepth == 0);
    });
    static async Task<JsonElement[]> WaitStages(CameraRoundHarness h, params string[] stages)
    {
        JsonElement[] logs = [];
        await CameraRoundHarness.Until(async () =>
        {
            logs = await h.LogDetailsAsync("扫码阶段耗时与队列汇总");
            return stages.All(stage => logs.Any(l => l.GetProperty("MaximumStageMs").TryGetProperty(stage, out var ms) && ms.GetDouble() >= 5000));
        });
        return logs;
    }
    public static async Task Run(string workspace, string root)
    {
        await SlowPersistenceAndRepeats(workspace, Path.Combine(root, "durable"));
        await QueueAndGate(workspace, Path.Combine(root, "queued"));
    }
    static async Task<ParcelInputSnapshot> LastInput(CameraRoundHarness h)
    {
        var rows = await h.App.ReadCameraBusinessAsync(h.Left, 0, null, 100, default);
        return (await h.App.ReadCameraBusinessDetailAsync(rows.Rows.Last().Sequence, default))!;
    }
    static async Task SlowPersistenceAndRepeats(string workspace, string root)
    {
        await using var h = new CameraRoundHarness(workspace, root, timeoutMs: 1000, nativeResults: true);
        await h.StartAsync(); await h.WaitForCameraAdmissionAsync(); await SetPaused(h, true);
        var pixels = CameraRoundHarness.Barcode("SYNTH-CADENCE-A");
        using var release = new ManualResetEventSlim();
        h.HoldNextPersistence(release);
        try
        {
            h.Api(h.Left).EnqueueNative(pixels, 1, [Symbol("SYNTH-CADENCE-A")]);
            await h.WaitForPersistenceAgeAsync("left", 5500);
        }
        finally { release.Set(); h.App.Boundary = null; }
        await Idle(h, "left", 1);
        var input = await LastInput(h);
        Check(input.Reason.StartsWith("ObservationExpired;") && (input.RecordedAt - input.Observation.ObservedAt).TotalSeconds >= 5,
            "a 5.5 second durable handoff reproduces the field expired observation without an RCS request");
        var logs = await WaitStages(h, "IngressPersistence");
        var stalled = logs.First(l => l.GetProperty("MaximumStageMs").GetProperty("IngressPersistence").GetDouble() >= 5000);
        Check(stalled.GetProperty("Slowest").GetProperty("TotalMs").GetDouble() >= 5500 &&
            stalled.GetProperty("Slowest").GetProperty("Camera").GetProperty("DecodeMs").GetDouble() == 12.5,
            "key logs distinguish slow durable storage from the measured native decode duration");
        Check(stalled.GetProperty("Slowest").GetProperty("SinceDecodeMs").GetDouble() >= 5500 &&
            stalled.GetProperty("Slowest").GetProperty("IngressId").GetString() is { Length: > 0 },
            "the slow trace correlates input custody and monotonic decode-to-completion latency");
        var original = new ParcelPictureQuery(ObservationId: input.Observation.Id);
        Check((await h.App.ReadParcelPictureAsync(original, default)).Image!.Gray8.SequenceEqual(pixels.Data), "an expired paused observation retains its exact original");
        var baseline = h.App.WorkerProgress().Single(p => p.Position == "left");
        var start = Stopwatch.GetTimestamp();
        for (uint i = 2; i <= 101; i++) h.Api(h.Left).EnqueueNative(pixels, i, [Symbol("SYNTH-CADENCE-A")]);
        await CameraRoundHarness.Until(() => Task.FromResult(h.App.WorkerProgress().Single(p => p.Position == "left").ObservedOnly == baseline.ObservedOnly + 100));
        var after = h.App.WorkerProgress().Single(p => p.Position == "left");
        var burstMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        Console.WriteLine("READ-CADENCE-MEASUREMENT " + Wire.Encode(new
        {
            RepeatedFrames = 100,
            BurstMs = burstMs,
            AdditionalDurableInputs = after.Received - baseline.Received,
            after.QueueDepth
        }));
        Check(after.Received == baseline.Received && after.Processed == baseline.Processed && after.QueueDepth == 0,
            "100 repeated paused observations add zero durable inputs and zero queued business work");
        Check(h.Peer.Requests.Count == 0, "the entire repeated-observation burst sends no request");
        Check((await h.App.ReadParcelPictureAsync(original, default)).Image!.Gray8.SequenceEqual(pixels.Data), "the first exact image survives the presence-only burst");
        await SetPaused(h, false);
        await h.WaitForCameraAdmissionAsync();
        h.Peer.ReplySlot = "";
        h.Api(h.Left).EnqueueNative(pixels, 102, [Symbol("SYNTH-CADENCE-A")]);
        await Idle(h, "left", baseline.Processed + 1);
        await CameraRoundHarness.Until(async () => (await h.App.SnapshotAsync()).Operations.Any(o => o.State == ParcelState.WcsUnknown));
        var op = (await h.App.SnapshotAsync()).Operations.Single();
        Check(op.State == ParcelState.WcsUnknown && h.Peer.Requests.Count == 1, "first current read after resume creates one request and retains an unknown response");
        var frozen = Wire.Encode(op.Wcs);
        h.Api(h.Left).EnqueueNative(pixels, 103, [Symbol("SYNTH-CADENCE-A")]);
        await Idle(h, "left", baseline.Processed + 2);
        Check(h.Peer.Requests.Count == 1 && Wire.Encode((await h.App.OperationAsync(op.Id))!.Wcs) == frozen,
            "same-placement read after an unknown response preserves the original request and never resends");
        await SetPaused(h, true);
        await h.TrayAsync(h.Left, TrayPresence.Absent);
        await SmRoundFixture.NextVehicleAsync(h.App, "left");
        await CameraRoundHarness.Until(async () => (await h.App.SnapshotAsync()).Positions!
            .Single(p => p.Id == "left").Arrival?.CameraBoundaryReady == true);
        h.Api(h.Left).EnqueueNative(pixels, 104, [Symbol("SYNTH-CADENCE-B")], recognitionOnly: true);
        await Idle(h, "left", baseline.Processed + 4);
        var changed = await LastInput(h);
        Check(changed.Observation.Codes.Single() == "SYNTH-CADENCE-B" && (await h.App.ReadParcelPictureAsync(original, default)).Image is null,
            "a changed barcode remains a real input and retires the old image instead of being coalesced");
        h.Api(h.Left).EnqueueNative(pixels, 105, [Symbol("SYNTH-CADENCE-B")], recognitionOnly: true);
        await CameraRoundHarness.Until(() => Task.FromResult(h.App.WorkerProgress().Single(p => p.Position == "left").ObservedOnly == after.ObservedOnly + 1));
        Check(h.Peer.Requests.Count == 1 && Wire.Encode((await h.App.OperationAsync(op.Id))!.Wcs) == frozen,
            "paused presence coalescing cannot mutate the previous unknown request or its original response");
    }
    static async Task QueueAndGate(string workspace, string root)
    {
        await using var h = new CameraRoundHarness(workspace, root, timeoutMs: 1000, queueCapacity: 2, nativeResults: true);
        await h.StartAsync(); await h.WaitForCameraAdmissionAsync(); await SetPaused(h, true);
        var pixels = CameraRoundHarness.Barcode("SYNTH-QUEUE");
        h.Api(h.Left).EnqueueNative(pixels, 1, [Symbol("SYNTH-QUEUE-A")]);
        await Idle(h, "left", 1);
        using var entered = new ManualResetEventSlim(); using var release = new ManualResetEventSlim();
        var held = 0;
        h.App.Boundary = point =>
        {
            if (point == "BeforeIngressHandler" && Interlocked.Exchange(ref held, 1) == 0)
            { entered.Set(); if (!release.Wait(TimeSpan.FromSeconds(35))) throw new TimeoutException("Synthetic business stall not released"); }
        };
        try
        {
            h.Api(h.Left).EnqueueNative(pixels, 2, [Symbol("SYNTH-QUEUE-B")]);
            await CameraRoundHarness.Until(() => Task.FromResult(entered.IsSet));
            for (uint i = 3; i <= 5; i++) h.Api(h.Left).EnqueueNative(pixels, i, [Symbol(i == 3 ? "SYNTH-QUEUE-A" : "SYNTH-QUEUE-" + i)]);
            h.Api(h.Right).EnqueueNative(pixels, 1, [Symbol("SYNTH-OTHER-POSITION")]);
            await CameraRoundHarness.Until(() => Task.FromResult(h.App.WorkerProgress().Single(p => p.Position == "left").QueueDepth == 2 &&
                h.App.WorkerProgress().Single(p => p.Position == "left").ProducerStage == "WaitingCapacity" &&
                h.App.WorkerProgress().Single(p => p.Position == "right").State == "WaitingBusinessGate"));
            Check(h.App.WorkerProgress().Single(p => p.Position == "right").QueueDepth == 1,
                "an input waiting for the shared business gate remains visible in queue depth");
            await CameraRoundHarness.Until(() => Task.FromResult(h.App.WorkerProgress().Any(w =>
                w.Position == "left" && w.ProducerStage == "WaitingCapacity" && w.ProducerStageMs >= 5500)));
            Check(h.App.WorkerProgress().Single(p => p.Position == "left").ProducerStageMs >= 5000,
                "in-flight capacity backpressure exposes its stage and monotonic age before the blocked handoff completes");
            // The supervisor samples independently of the worker-age counter. Observe its
            // actual key-log entry while the handler is still blocked.
            await CameraRoundHarness.Until(async () =>
            {
                var logs = await h.LogDetailsAsync("扫码队列等待采样");
                return logs.Any(l => l.GetProperty("Workers").EnumerateArray().Any(w =>
                        w.GetProperty("Position").GetString() == "left" && w.GetProperty("ProducerStage").GetString() == "WaitingCapacity") &&
                    l.GetProperty("Workers").EnumerateArray().Any(w => w.GetProperty("Position").GetString() == "right" &&
                        w.GetProperty("State").GetString() == "WaitingBusinessGate" && w.GetProperty("QueueDepth").GetInt32() == 1));
            });
            Check(!release.IsSet, "default key logs expose the live stall while the business gate is still held, before completion");
        }
        finally { release.Set(); h.App.Boundary = null; }
        await Idle(h, "left", 5); await Idle(h, "right", 1);
        var logs = await WaitStages(h, "BusinessHandler", "BusinessQueue", "BusinessGate", "CapacityWait");
        Check(logs.Any(l => l.GetProperty("MaximumDepth").GetInt32() >= 2), "key logs retain queue high-water depth for the saturated lane");
        Check(logs.Select(l => l.GetProperty("Slowest")).Any(t => t.GetProperty("TotalMs").GetDouble() >= 5500),
            "the end-to-end trace includes the full controlled capacity stall");
        Check(h.App.WorkerProgress().Sum(p => p.Received) == 6 && h.App.WorkerProgress().Sum(p => p.Processed) == 6 &&
            h.App.WorkerProgress().All(p => p.Interrupted == 0 && p.QueueDepth == 0),
            "all six observations including A-to-B-to-A retain custody and finish without overwrite, loss or stuck capacity");
        Check(h.Peer.Requests.Count == 0 && (await h.App.SnapshotAsync()).Operations.Length == 0,
            "delayed expired observations never create jobs or bypass paused admission");
    }
}
