using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Ipc.Application.ParcelFlow;
using Ipc.Application.Contracts;
using Ipc.Drivers.Hikrobot.Mvs;
using Ipc.Platform;
using Ipc.Verification;

internal static class MvsPresenceChecks
{
    const int W = 384, H = 256;
    static void Check(bool ok, string message)
    { if (!ok) throw new InvalidOperationException(message); Console.WriteLine("PASS PRESENCE " + message); }
    static byte[] Pixels(bool parcel, int exposure = 0)
    {
        var pixels = new byte[W * H];
        for (var y = 0; y < H; y++) for (var x = 0; x < W; x++)
            pixels[y * W + x] = (byte)((parcel && x > 100 && x < 250 && y > 70 && y < 190 ? 180 : 70 + (x / 20 + y / 20) % 2 * 30) + exposure);
        return pixels;
    }
    internal static async Task Run(string workspace, string root)
    {
        ReplaySamples(root);
        var model = new MvsTrayPresence(); var ticks = Stopwatch.GetTimestamp();
        TrayPresenceEvidence? Sample(bool parcel, int ms, int exposure = 0, int changedSamples = 0)
        {
            ticks += ms * Stopwatch.Frequency / 1000;
            var pixels = Pixels(parcel, exposure); var memory = Marshal.AllocHGlobal(pixels.Length);
            for (var i = 0; i < changedSamples; i++) pixels[(2 * (i / 192) + 1) * W + 2 * (i % 192) + 1] = 180;
            try { Marshal.Copy(pixels, 0, memory, pixels.Length); return model.Observe(memory, W, H, ticks); }
            finally { Marshal.FreeHGlobal(memory); }
        }
        Check(Sample(true, 100) is null, "startup with a parcel never learns a false empty reference");
        model.Teach(); Sample(false, 100); Sample(true, 100);
        for (var i = 0; i < 20; i++) Sample(true, 100);
        Check(model.Status.Contains("校准失败"), "a parcel placed during teaching cannot become a newly learned empty background");
        model.Teach(); Sample(false, 1); Sample(false, 400); Sample(false, 399);
        Check(model.Snapshot() is { Calibrating: true, Calibrated: false }, "explicit empty teaching remains unfinished at 799ms");
        Sample(false, 1);
        Check(model.Snapshot() is { Calibrating: false, Calibrated: true }, "explicit empty teaching freezes the reference at 800ms");
        Sample(false, 150); Sample(false, 150);
        Check(model.Snapshot() is { Calibrated: true, Calibrating: false, Presence: TrayPresence.Absent, ExposureValid: true, ReferenceSha256: { Length: 64 }, ChangedFraction: 0 },
            "structured model evidence identifies the calibrated reference, actual empty state and measured scene difference");
        Sample(true, 100); Sample(true, 100); Sample(true, 100);
        Check(model.Status == "包裹在位", "parcel pixels establish presence independently of barcode results");
        Check(Sample(false, 100) is { State: TrayPresence.Present, FirstPresentTicks: null },
            "first empty candidate immediately withdraws continuation evidence while retaining the occupied removal hysteresis");
        Sample(false, 100, changedSamples: 49); Sample(false, 100, changedSamples: 49);
        Check(model.Status == "包裹在位" && model.Snapshot() is { Candidate: TrayPresence.Absent, ChangedFraction: > .001 and <= .0025 },
            "200ms and three frames are insufficient, but 0.2% local disturbance preserves the empty candidate");
        Check(Sample(false, 100, changedSamples: 49) is { State: TrayPresence.Absent } absence &&
            absence.Evidence.Contains("spanMs=300;emptyMs=300") && model.Status == "空托盘已确认",
            "default runtime removal is confirmed at 300ms against the fixed reference (previously 800ms)");
        Sample(true, 100); Sample(true, 50); Sample(true, 50);
        Sample(false, 100); Sample(false, 150);
        Check(Sample(false, 501) is { State: TrayPresence.Unknown } && model.Snapshot() is { StableFrames: 1 },
            "a frame gap above 500ms immediately resets the continuous removal span");
        Sample(false, 150);
        Check(Sample(false, 150) is { State: TrayPresence.Absent }, "qualified removal requires a full new span after the gap");
        model.BreakContinuity();
        Check(model.Snapshot() is { Calibrated: true, Presence: TrayPresence.Unknown, ChangedFraction: null } && model.Status.Contains("未知"),
            "a broken frame sequence withdraws the stale empty status immediately while retaining only the reference");
        Sample(false, 100, 40);
        Check(model.Status.Contains("未知"), "large exposure changes invalidate physical inference");
        Check(model.Snapshot() is { Calibrated: true, Presence: TrayPresence.Unknown, ExposureValid: false, BrightnessShift: 40 },
            "exposure-invalid evidence remains explicitly unknown despite retaining the session's calibrated reference");
        model.Teach(); Sample(false, 1); Sample(false, 400, changedSamples: 49);
        Check(model.Status.Contains("校准失败"), "0.2% local disturbance still exceeds the 0.1% teaching threshold");
        model.Teach(); Sample(false, 1, -70);
        Check(model.Status.Contains("校准失败"), "invalid exposure cannot teach an empty reference");
        model = new MvsTrayPresence(800);
        model.Teach(); Sample(false, 1); Sample(false, 400); Sample(false, 400);
        Sample(true, 100); Sample(true, 50); Sample(true, 50);
        Sample(false, 100); Sample(false, 150); Sample(false, 150);
        Check(model.Status == "包裹在位", "an explicit 800ms runtime override remains in force after 300ms");
        Sample(false, 499);
        Check(Sample(false, 1) is { State: TrayPresence.Absent } overridden && overridden.Evidence.Contains("spanMs=800;emptyMs=800"),
            "an explicitly selected 800ms runtime span is honored");

        var schema = Wire.Decode<ParameterField[]>(File.ReadAllText(Path.Combine(workspace, "src/Ipc.Drivers.Hikrobot.Mvs/reader-parameters.json")));
        const string emptyKey = "presence.empty-ms";
        var setting = schema.Single(f => f.Key == emptyKey);
        Check(ExtensionSchema.ValidateDefinition(schema).Length == 0 &&
            setting is { Default: "300", Minimum: 150, Maximum: 2000, ApplyLevel: "GuardedLive" } &&
            SmParameterOwnership.Show(SmParameterAudience.Technical, "camera/" + emptyKey) &&
            !SmParameterOwnership.Show(SmParameterAudience.Field, "camera/" + emptyKey),
            "the 150–2000ms guarded live parameter belongs to the technical editor");
        var acquiredAbsence = new TaskCompletionSource<TrayPresenceEvidence>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using (var restarted = new MvsAcquisition(new("presence-restart", "presence-restart", new Dictionary<string, string>
        { ["device.ip"] = "192.0.2.21", ["device.serial"] = "SYNTH-OFFLINE-0", [emptyKey] = "200" }), new Camera(false), _ => new Lease(), decoder: new Decoder()))
        {
            await restarted.StartControlledAsync(Wire.Id(), observation =>
            {
                if (observation.TrayPresence is { State: TrayPresence.Absent } evidence) acquiredAbsence.TrySetResult(evidence);
                return true;
            }, _ => { }, default);
            restarted.CalibrateEmptyTray();
            Check((await acquiredAbsence.Task.WaitAsync(TimeSpan.FromSeconds(5))).Evidence.Contains("emptyMs=200"),
                "the acquisition applies the configured runtime threshold to the session presence model");
            await restarted.StopAsync(default);
            await restarted.StartControlledAsync(Wire.Id(), _ => true, _ => { }, default);
            Check(restarted.TrayPresenceStatus.Contains("未校准"), "reconnecting the actual acquisition discards its old empty reference");
            Check(restarted.ReadDiagnostics().TrayPresenceModel is { Calibrated: false, ReferenceSha256: null, Presence: TrayPresence.Unknown },
                "reconnected acquisition diagnostics cannot carry a prior session's empty-tray identity");
        }
        foreach (var native in new[] { false, true })
        {
            var camera = new Camera(native); MvsAcquisition? source = null;
            var clock = new DisplayCheckClock();
            await using var h = new ManualSupplyHarness(workspace, Path.Combine(root, "presence-" + native), false, mode: RunMode.Simulation)
            {
                StationClock = clock,
                CameraSource = binding => binding.DeviceId.EndsWith("left", StringComparison.OrdinalIgnoreCase)
                    ? CreateSource(binding)
                    : new ManualSupplyHarness.SilentCamera(binding.DeviceId)
            };
            MvsAcquisition CreateSource(DeviceBinding binding)
            {
                source = new MvsAcquisition(new(binding.DeviceId, binding.DeviceId, binding.Parameters!), camera, _ => new Lease(), decoder: native ? null : new Decoder());
                source.EnableOriginalFrames(); return source;
            }
            h.Peer.ReplyVehicleStates = true;
            await h.StartAsync();
            Check(source is not null, "actual acquisition is installed in the Application composition");
            var acquisition = source!;
            var s = await h.App.SnapshotAsync();
            await CameraRoundHarness.Until(async () =>
            {
                s = await h.App.SnapshotAsync();
                var unauthorized = await h.App.CommandAsync(new(Wire.Id(), s.Revision, "CalibrateEmptyTray", acquisition.DeviceId));
                if (unauthorized.Status == "Conflict") return false;
                Check(unauthorized.Status == "Rejected", "empty teaching requires application management authorization");
                return true;
            });
            await ManagementModeFixture.Authorize(h.App);
            var window = Wire.Id();
            await h.App.SetManagementWorkspaceAsync(window, true, default);
            await CameraRoundHarness.Until(async () =>
            {
                s = await h.App.SnapshotAsync();
                var result = await h.App.CommandAsync(new(Wire.Id(), s.Revision, "CalibrateEmptyTray", acquisition.DeviceId));
                if (result.Status == "Conflict") return false;
                if (result.Status != "Persisted") throw new InvalidOperationException(Wire.Encode(new { result, Device = s.Devices, acquisition.TrayPresenceStatus }));
                return true;
            });
            await CameraRoundHarness.Until(() => Task.FromResult(acquisition.TrayPresenceStatus == "空托盘已确认"));
            Check(h.Peer.Requests.IsEmpty, "teaching while recognition is paused creates no RCS request");
            Check(Ipc.Application.Sportmaster.Desktop.CameraAcquisitionPresentation.Describe(await h.App.ReadCameraAcquisitionAsync(acquisition.DeviceId, default)).Contains("空托盘已确认"),
                "actual camera diagnostics expose the completed calibration to the operator");
            await h.App.SetManagementWorkspaceAsync(window, false, default);
            await h.App.ExitManagementModeAsync();
            await h.App.CheckRcsHeartbeatAsync(default);
            await CameraRoundHarness.Until(async () => (await h.App.SnapshotAsync()).Positions!.Single(p => p.Id == "left").BarcodeInput!.Camera);
            // Once calibration and admission are ready, the test owns the exposure
            // sequence. Do not allow the camera to enqueue old tray pictures faster
            // than SQLite can publish their presence to the station.
            camera.Stepped = true;
            async Task UntilFrame(Func<Task<bool>> done)
            {
                await CameraRoundHarness.Until(async () =>
                {
                    var number = await camera.NextFrameAsync();
                    await CameraRoundHarness.Until(() => Task.FromResult(acquisition.Timings.Snapshot().RecentFrames.Any(f => f.Number == number)));
                    await CameraRoundHarness.Until(() => Task.FromResult(h.App.WorkerProgress().Single(w => w.Position == "left") is
                        { QueueDepth: 0, State: "Waiting" } lane && lane.Received == lane.Processed));
                    return await done();
                });
            }
            camera.Parcel = true;
            await UntilFrame(async () => (await h.App.SnapshotAsync()).Rounds.Any(r => r.OperationId is not null));
            var first = (await h.App.SnapshotAsync()).Rounds.Single(r => r.PositionId == "left");
            await UntilFrame(async () => (await h.App.OperationAsync(first.OperationId!))?.State == ParcelState.SlotResolved);
            camera.Parcel = false;
            await UntilFrame(() => Task.FromResult(acquisition.TrayPresenceStatus == "空托盘已确认"));
            await UntilFrame(async () => (await h.App.SnapshotAsync()).Positions!.Single(p => p.Id == "left") is { CurrentRoundId: null, Arrival.Submitted: false });
            var afterAbsence = await h.App.SnapshotAsync();
            Check(afterAbsence.Positions!.Single(p => p.Id == "left").Arrival?.Submitted == false && h.Peer.Requests.Count == 1, "qualified visual absence releases the completed parcel without sending another request");

            Check((await h.App.RoundHistoryAsync(search: first.Id)).Items.Single().EndReason == "TrustedRemoval",
                "qualified empty tray closes its original round and releases its accepted claim on the same vehicle");
            camera.Parcel = true;
            await UntilFrame(() => Task.FromResult(h.Peer.Requests.Count == 2));
            var second = (await h.App.SnapshotAsync()).Rounds.Single(r => r.PositionId == "left");
            Check(second.Id != first.Id,
                "same code on a new physical placement automatically starts one independent request");
            await UntilFrame(async () => (await h.App.OperationAsync(second.OperationId!))?.State == ParcelState.SlotResolved);
            // Exercise the display deadline on the second parcel. The first
            // experiment isolates the physical removal boundary from display time.
            await UntilFrame(async () => acquisition.ReadTrayPresenceModel() is { Presence: TrayPresence.Present } &&
                (await h.App.SnapshotAsync()).Positions!.Single(p => p.Id == "left") is { CurrentRoundId: { } current, PlacementRemovalOperation: null } && current == second.Id);
            var afterDisplay = await clock.ReadAtAsync(h.App, TimeSpan.FromMilliseconds(3200));
            Check(afterDisplay.Rounds.Any(r => r.Id == second.Id) && h.Peer.Requests.Count == 2,
                "reliable still-present second parcel survives the display deadline without resubmission");
            camera.Stepped = false;
            async Task Switch(string position, bool enabled)
            {
                var snapshot = await h.App.SnapshotAsync();
                var control = snapshot.Positions!.Single(p => p.Id == position).SupplyControl!;
                var result = await h.App.SetPositionEnabledAsync(new(Wire.Id(), snapshot.RuntimeId, position, control.Revision, enabled), default);
                if (result.Status != "Accepted") throw new InvalidOperationException(result.Reason);
            }
            await Switch("left", false); await Switch("right", false);
            Check((await h.App.SnapshotAsync()).Positions!.Single(p => p.Id == "left").SupplyControl?.Mode == StationPositionMode.Disabled &&
                await SmRoundFixture.CompletedHeartbeatAsync(h.App) == RcsHeartbeatResult.Received,
                "operator disable completes immediately with an occupied calibrated tray and keeps RCS heartbeat online");
            camera.Parcel = false;
            await CameraRoundHarness.Until(async () => (await h.App.SnapshotAsync()).Positions!.Single(p => p.Id == "left") is
            {
                CurrentRoundId: null, SupplyControl.Mode: StationPositionMode.Disabled, CameraConnectionSuspended: false,
                TrayPresence: { Calibrated: true, Presence: TrayPresence.Absent }, BarcodeInput: { Camera: false, Manual: false }
            });
            Check(true, "the disabled camera still observes a cleared tray without reopening production admission");
            Check((await h.App.RoundHistoryAsync(search: second.Id)).Items.Single().EndReason == "OperatorDisabledPosition",
                "operator disable ends the round without empty frames or a second confirmation");
            Check(h.Peer.Requests.Count == 2 && (await h.App.SnapshotAsync()).Positions!.All(p => p.Vehicle is null),
                "disabled lanes retain the original requests and never show an idle vehicle cue");
            await CameraRoundHarness.Until(async () => !(await h.App.SnapshotAsync()).Rounds.Any(r => r.PositionId == "left") &&
                (await h.App.SnapshotAsync()).Capacity!.ManagedExecutions == 0);
        }
    }
    static void ReplaySamples(string root)
    {
        var samples = Path.Combine(root, "presence-samples"); Directory.CreateDirectory(samples);
        var planFile = Path.Combine(samples, "manifest.json"); var reportFile = Path.Combine(root, "presence-report.json");
        List<PresenceSampleReplay.Frame> frames = [];
        foreach (var (number, ms, parcel) in new[] { (1u, 0d, false), (2u, 400d, false), (3u, 800d, false), (4u, 1200d, false), (5u, 1600d, false), (8u, 2000d, true), (9u, 2100d, true), (10u, 2200d, true) })
        {
            var name = "frame-" + number + (number == 1 ? ".pgm" : ".png"); var file = Path.Combine(samples, name);
            File.WriteAllBytes(file, number == 1 ? System.Text.Encoding.ASCII.GetBytes($"P5\n{W} {H}\n255\n").Concat(Pixels(parcel)).ToArray() : ParcelRuntime.EncodeOriginalPng(Pixels(parcel), W, H));
            frames.Add(new("session-one", number, ms, name, Wire.FileHash(file), W, H, number == 1, parcel ? TrayPresence.Present : TrayPresence.Absent));
        }
        frames.Add(frames[^1] with { SessionId = "session-two", FrameNumber = 1, HostElapsedMs = 0, ConfirmEmptyCalibration = false });
        var plan = new PresenceSampleReplay.Plan(1, new string('a', 40), "Synthetic", "synthetic-camera", "mvid-native", "Synthetic", frames.ToArray());
        ExtensionStore.AtomicWrite(planFile, plan);
        var before = Directory.GetFiles(samples).ToDictionary(f => f, Wire.FileHash);
        PresenceSampleReplay.Run(planFile, reportFile);
        using (var report = JsonDocument.Parse(File.ReadAllText(reportFile)))
        {
            var rows = report.RootElement.GetProperty("Frames");
            Check(report.RootElement.GetProperty("Status").GetString() == "SAMPLE_REPLAY_REVIEW_REQUIRED" &&
                rows[4].GetProperty("Model").GetProperty("Presence").GetString() == "Absent" &&
                rows[7].GetProperty("Model").GetProperty("Presence").GetString() == "Present" &&
                rows[8].GetProperty("Model").GetProperty("Calibrated").GetBoolean() == false &&
                report.RootElement.GetProperty("FalseEmptyAgainstDeclaredLabels").GetInt32() == 0 && before.All(f => Wire.FileHash(f.Key) == f.Value),
                "offline captured-PGM/PNG replay uses the production model, resets sessions and preserves originals without granting field qualification");
        }
        ExtensionStore.AtomicWrite(planFile, plan with { Frames = [frames[0] with { RelativeFile = "../outside.png" }] });
        var denied = Path.Combine(root, "refused-presence.json");
        try { PresenceSampleReplay.Run(planFile, denied); throw new InvalidOperationException("Traversal sample accepted"); }
        catch (InvalidDataException) { Check(!File.Exists(denied), "invalid replay source paths publish no successful report"); }
        ExtensionStore.AtomicWrite(planFile, plan);
        File.AppendAllText(Path.Combine(samples, frames[0].RelativeFile), "changed-original");
        try { PresenceSampleReplay.Run(planFile, denied); throw new InvalidOperationException("Changed sample accepted"); }
        catch (InvalidDataException) { Check(!File.Exists(denied), "changed original samples are retained and refuse before report publication"); }
    }
    sealed class DisplayCheckClock : TimeProvider
    {
        readonly DateTimeOffset utc = DateTimeOffset.UtcNow;
        readonly AsyncLocal<long> snapshotTicks = new();
        public override DateTimeOffset GetUtcNow() => utc;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => snapshotTicks.Value;

        public async Task<ParcelSnapshot> ReadAtAsync(ParcelRuntime app, TimeSpan elapsed)
        {
            // Only the display check sees the advanced time. Background expiry
            // must not race the separate operator-disable assertion.
            snapshotTicks.Value = elapsed.Ticks;
            try { return await app.SnapshotAsync(); }
            finally { snapshotTicks.Value = 0; }
        }
    }

    sealed class Lease : IDisposable { public void Dispose() { } }
    sealed class Decoder : IMonoBarcodeDecoder
    {
        public void Prepare() { }
        public void Release() { }
        public string[] Decode(byte[] p, int length, int w, int h) => p[100 * w + 150] > 140 ? ["PRESENCE-123456"] : [];
    }
    sealed class Camera(bool native) : IMvsApi
    {
        public volatile bool Parcel;
        public volatile bool Stepped;
        TaskCompletionSource<uint>? requested;

        public Task<uint> NextFrameAsync()
        {
            var signal = new TaskCompletionSource<uint>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (Interlocked.CompareExchange(ref requested, signal, null) is not null)
                throw new InvalidOperationException("A synthetic exposure is already queued");
            return signal.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        nint data; uint number;
        PeriodicTimer? frames;
        public bool HasFrame => data != 0;
        public bool ReturnsDecodedFrames => native;
        public void Initialize() { }
        public MvsDevice[] Enumerate() => [new("192.0.2.21", "SYNTH-OFFLINE-0", "synthetic", "synthetic", [])];
        public void Create(MvsDevice device) { }
        public void Open() { }
        public uint EnumValue(string key) => key == "PixelFormat" ? MvsNative.Mono8 : key == "AcquisitionMode" ? 2u : 0u;
        public long PayloadSize() => W * H;
        public void ConfigureBuffers(uint nodes, uint strategy = 0) { }
        public void ClearBuffers() { }
        public void Start() => frames = new PeriodicTimer(TimeSpan.FromMilliseconds(80));
        public MvsFrame? Acquire()
        {
            // This fixture exercises physical evidence and removal at a bounded frame rate.
            // Saturating the SQLite handoff would measure ingress load instead.
            if (frames?.WaitForNextTickAsync().AsTask().GetAwaiter().GetResult() != true) return null;
            var exposure = Interlocked.Exchange(ref requested, null);
            if (Stepped && exposure is null) return null;
            var parcel = Parcel; var p = Pixels(parcel); data = Marshal.AllocHGlobal(p.Length); Marshal.Copy(p, 0, data, p.Length);
            number++;
            exposure?.TrySetResult(number);
            return new(data, W, H, MvsNative.Mono8, (ulong)p.Length, number, 0, 0)
            { NativeSymbols = parcel ? [new("PRESENCE-123456", "Code128", [], 0)] : [] };
        }
        public void Release() { Marshal.FreeHGlobal(data); data = 0; }
        public bool Connected() => true;
        public void Stop() { frames?.Dispose(); frames = null; }
        public void Close() { }
        public void Destroy() { }
        public void Shutdown() { }
    }
}
