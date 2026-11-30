using System.Buffers;
using System.Runtime.InteropServices;
using System.Diagnostics;
using System.Net;
using Ipc.Platform;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("Ipc.Drivers.Hikrobot.Probe")]
[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("Ipc.Application.Verification")]
[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("Ipc.Desktop.UiVerification")]
namespace Ipc.Drivers.Hikrobot.Mvs;

public sealed class MvsAcquisitionModule : IObservationExtension
{
    public IControlledObservationSource Create(ExtensionContext context) => new MvsAcquisition(context, new MvsApi());
}

// One capture session supplies preview frames and, when enabled, software or native barcode candidates.
internal sealed partial class MvsAcquisition : IAutomaticReconnectObservationSource, IOriginalFrameSource, IObservationPreviewSource, IObservationPreviewLeaseSource
#if !MVS_ACQUISITION_EXTENSION
    , ITrayPresenceSource
#endif

{
    readonly MvsPreview preview = new();
    public ObservationPreview? ReadPreview() => disposeRequested ? null : preview.Read();
    public ObservationPreviewLease? ReadPreviewLease() => disposeRequested ? null : preview.ReadLease();
    readonly ExtensionContext context;
    readonly IMvsApi api;
    internal Action<uint, byte[]>? FrameCopiedForVerification { get; set; }
    readonly IMonoBarcodeDecoder? decoder;
    bool Recognizes => decoder is not null || api.ReturnsDecodedFrames;
    string FramePrefix => api.ReturnsDecodedFrames ? "mvid" : "mvs";
    readonly bool diagnosticVideoSampling;
    readonly MvsOriginalFrames originals = new();
    public void EnableOriginalFrames()
    {
        lock (gate) { if (worker is not null || !Recognizes) throw new InvalidOperationException("Bind original frames before software reader startup"); originals.Enable(); }
    }
    public IOriginalFrameLease RetainOriginalFrame(AcquisitionIdentity identity) => originals.Retain(identity);
    public void ReleaseOriginalFrame(AcquisitionIdentity identity) => originals.Release(identity);
    internal int RetainedOriginalFrames => originals.Count;
    internal MvsTimings Timings { get; } = new();
    internal MvsTimingSnapshot? DecoderTimings => decoder?.TimingSnapshot;
    readonly string entityMode;
    Func<Observation, bool>? receiver;
    internal Observation? Undelivered { get; private set; }
    long recognized, candidates, sequence, skippedVideoFrames, videoGapEvents, emptyFrames;
    readonly Func<string, IDisposable> acquireLease;
    readonly Action<string>? phaseChanged;
    readonly SemaphoreSlim lifecycle = new(1, 1);
    readonly object gate = new();
    readonly object observationPublication = new();
    readonly string ip, serial, triggerRequirement;
    readonly int nodes, maximumPayload, stillMs;
    MvsStillness stillness = new(0, 0);
    MvsTrayPresence trayPresence = new();
    public string TrayPresenceStatus => trayPresence.Status;
    public TrayPresenceModelSnapshot ReadTrayPresenceModel() => trayPresence.Snapshot();
    public void CancelEmptyTrayCalibration() => trayPresence.CancelTeaching();
    public void CalibrateEmptyTray()
    {
        lock (gate)
        {
            if (!Recognizes || worker is null || failure.Length != 0 || disposeRequested) throw new InvalidOperationException("Camera is not ready for empty-tray teaching");
            trayPresence.Teach();
        }
    }
    readonly int emptyConfirmMs;
    long movingFrames, movingPreviewFrames, fallbackDecodes;
    IDisposable? lease;
    CancellationTokenSource? cancel;
    Task? worker, stopping, disposal;
    Action<DeviceHealthConfirmation>? health;
    bool initialized, created, opened, grabbing, disposed;
    volatile bool disposeRequested;
    string phase = "not-started", epoch = "not-started", failure = "", physicalSerial = "", teardown = "";
    long frames, bytes;
    uint? priorFrame;
    public string DeviceId => context.DeviceId;
    public string Epoch { get { lock (gate) return epoch; } }
    public string Phase { get { lock (gate) return phase; } }
    public long Frames { get { lock (gate) return frames; } }
    public string Failure { get { lock (gate) return failure; } }
    // SDK errors from StopGrabbing/CloseDevice in the last teardown that did complete; empty when clean.
    public string TeardownNotes { get { lock (gate) return teardown; } }
    public string ConfirmationSource { get { lock (gate) return $"SDK:{(api.ReturnsDecodedFrames ? "hikrobot-mvid-native" : !Recognizes ? "hikrobot-mvs" : "hikrobot-mvs-reader")}; phase={phase}; frames={frames}; bytes={bytes}; decoder={(!Recognizes ? "Unavailable" : api.ReturnsDecodedFrames ? "MVIDCodeReader-1.1.4.0" : "ZXingCpp-3.1.1")}; businessReady={(!Recognizes ? "false" : "ApplicationGuardsRequired")}; readResults={recognized}; candidates={candidates}; emptyFrames={emptyFrames}; skippedVideoFrames={skippedVideoFrames}; videoGapEvents={videoGapEvents}; rejectedFrames={rejectedFrames}; lastFrameRejection={lastFrameRejection}; stillMs={stillMs}; movingFrames={movingFrames}; movingPreviewFrames={movingPreviewFrames}; fallbackDecodes={fallbackDecodes}; trayPresence={TrayPresenceStatus}; failure={failure}; teardown={teardown}"; } }
    internal MvsAcquisition(ExtensionContext context, IMvsApi api, Func<string, IDisposable>? acquireLease = null, Action<string>? phaseChanged = null, IMonoBarcodeDecoder? decoder = null, bool diagnosticVideoSampling = false)
    {
        this.context = context; this.api = api; this.phaseChanged = phaseChanged; this.decoder = decoder;
        if (api.ReturnsDecodedFrames && decoder is not null) throw new ArgumentException("One recognition engine must own a frame");
        this.diagnosticVideoSampling = diagnosticVideoSampling;
        if (diagnosticVideoSampling && Recognizes) throw new ArgumentException("Raw throughput diagnostic must not contain a decoder");
        entityMode = context.Parameters.GetValueOrDefault("entity.mode", !Recognizes ? "observe-only" : "read-result");
        this.acquireLease = acquireLease ?? PhysicalCameraOwnership.Acquire;
        ip = context.Parameters.GetValueOrDefault("device.ip", ""); serial = context.Parameters.GetValueOrDefault("device.serial", "");
        if (!IPAddress.TryParse(ip, out var address) || address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork || address.ToString() != ip || ip is "0.0.0.0" or "255.255.255.255")
            throw new InvalidDataException("device.ip: explicit canonical IPv4 required");
        if (!Recognizes && entityMode != "observe-only" || Recognizes && entityMode is not ("read-result" or "observe-only"))
            throw new InvalidDataException("DecoderUnavailable: acquisition cannot create parcel admissions; entity.mode must be observe-only");
        triggerRequirement = context.Parameters.GetValueOrDefault("acquisition.trigger", "existing");
        if (triggerRequirement is not ("existing" or "on" or "off")) throw new InvalidDataException("Unknown trigger requirement");
        nodes = int.Parse(context.Parameters.GetValueOrDefault("image.nodes", "3"), System.Globalization.CultureInfo.InvariantCulture);
        maximumPayload = int.Parse(context.Parameters.GetValueOrDefault("image.maximum-payload-bytes", "8388608"), System.Globalization.CultureInfo.InvariantCulture);
        if (nodes is < 1 or > 4 || maximumPayload is < 1048576 or > 33554432) throw new InvalidDataException("Image nodes must be 1..4 and payload budget 1..32 MiB");
        // The stillness gate controls both software decoding and native decoded-frame acquisition.
        stillMs = !Recognizes ? 0 : int.Parse(context.Parameters.GetValueOrDefault("motion.still-ms", "150"), System.Globalization.CultureInfo.InvariantCulture);
        if (stillMs is < 0 or > 2000) throw new InvalidDataException("motion.still-ms must be 0..2000");
        emptyConfirmMs = MvsTrayPresence.DefaultEmptyConfirmMs;
        if (context.Parameters.TryGetValue("presence.empty-ms", out var emptyText) &&
            (!int.TryParse(emptyText, System.Globalization.CultureInfo.InvariantCulture, out emptyConfirmMs) ||
                emptyConfirmMs is < MvsTrayPresence.MinimumEmptyConfirmMs or > MvsTrayPresence.MaximumEmptyConfirmMs))
            throw new InvalidDataException("presence.empty-ms must be 150..2000");
    }
    void PhaseTo(string value) { lock (gate) phase = value; phaseChanged?.Invoke(value); }
    readonly object healthPublication = new();
    void Publish(DeviceHealth state)
    {
        lock (healthPublication)
        {
            if (state == DeviceHealth.Ready && Failure.Length != 0) return;
            // No SDK callback exists. All host work runs on lifecycle/acquisition tasks,
            // outside the metadata lock and after returning any acquired image buffer.
            var now = DateTimeOffset.UtcNow;
            health?.Invoke(new(DeviceId, Epoch, state, now, state == DeviceHealth.Ready ? now.AddSeconds(3) : null, ConfirmationSource));
        }
    }
    public async Task StartControlledAsync(string registeredEpoch, Func<Observation, bool> receive, Action<DeviceHealthConfirmation> onHealth, CancellationToken token)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(registeredEpoch);
        ObjectDisposedException.ThrowIf(disposeRequested, this);
        await lifecycle.WaitAsync(token).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed || disposeRequested, this);
            if (initialized || created || worker is not null || lease is not null || Undelivered is not null) throw new InvalidOperationException("Original acquisition owner retained; stop before restart");
            Timings.Reset();
            lock (gate) { epoch = registeredEpoch; failure = ""; teardown = ""; frames = bytes = recognized = candidates = sequence = skippedVideoFrames = videoGapEvents = emptyFrames = movingFrames = movingPreviewFrames = fallbackDecodes = 0; receiver = receive; priorFrame = null; health = onHealth; stopping = null; ResetDiagnostics(); }
            // A new session starts from a new reference frame; nothing from the old stream is compared.
            stillness = new(stillMs, Math.Max(800, 4 * stillMs));
            trayPresence = new(emptyConfirmMs);
            try
            {
                preview.Clear();
                Publish(DeviceHealth.Connecting);
                await Task.Run(() =>
                {
                    if (decoder is not null) { PhaseTo("initialize-recognition"); decoder.Prepare(); token.ThrowIfCancellationRequested(); }
                    PhaseTo("initialize"); initialized = true; api.Initialize(); token.ThrowIfCancellationRequested();
                    PhaseTo("enumerate");
                    var devices = api.Enumerate();
                    var matches = devices.Where(d => d.Ip == ip && (serial.Length == 0 || serial == d.Serial)).ToArray();
                    token.ThrowIfCancellationRequested();
                    if (matches.Length != 1 || string.IsNullOrWhiteSpace(matches[0].Serial))
                        throw new ObservationConnectionException("配置的相机未发现或设备身份不匹配；连接保持离线，原参数保留。",
                            new InvalidDataException($"Camera discovery: engine={(api.ReturnsDecodedFrames ? "MVID" : "MVS")}, discovered={devices.Length}, " +
                                $"ipMatches={devices.Count(d => d.Ip == ip)}, serialMatches={devices.Count(d => serial.Length > 0 && d.Serial == serial)}, pairMatches={matches.Length}"));
                    if (physicalSerial.Length != 0 && physicalSerial != matches[0].Serial)
                        throw new InvalidDataException("Original MVS physical serial changed; revise the approved device binding before replacement");
                    PhaseTo("lease");
                    try { lease = acquireLease(matches[0].Serial); }
                    catch (PhysicalCameraInUseException error) { throw new ObservationConnectionException(error.Message, error); }
                    physicalSerial = matches[0].Serial;
                    PhaseTo("create"); created = true; api.Create(matches[0]); token.ThrowIfCancellationRequested();
                    PhaseTo("open-exclusive");
                    try { api.Open(); }
                    catch (IOException error) { throw new ObservationConnectionException("MVS相机暂时无法取得独占连接。", error); }
                    opened = true; token.ThrowIfCancellationRequested();
                    PhaseTo("read-parameters");
                    if (Recognizes)
                    {
                        // Current standalone station has no PLC/trigger dependency.
                        // Set only when necessary and verify actual device readback.
                        foreach (var (key, value) in new[] { ("TriggerMode", 0u), ("AcquisitionMode", 2u) })
                        {
                            if (api.EnumValue(key) != value) api.SetEnumValue(key, value);
                            if (api.EnumValue(key) != value) throw new InvalidDataException("Continuous acquisition readback mismatch: " + key);
                        }
                    }
                    var trigger = api.EnumValue("TriggerMode");
                    if (!Recognizes && (triggerRequirement == "on" && trigger != 1 || triggerRequirement == "off" && trigger != 0))
                        throw new InvalidDataException("Configured trigger requirement differs from device; no trigger settings were written");
                    if (api.EnumValue("PixelFormat") != MvsNative.Mono8) throw new InvalidDataException("Current target acquisition requires existing Mono8; pixel format was not changed");
                    var payload = api.PayloadSize();
                    if (payload <= 0 || payload > maximumPayload) throw new InvalidDataException("PayloadSize exceeds configured image byte budget");
                    token.ThrowIfCancellationRequested(); PhaseTo("configure-sdk-buffers"); api.ConfigureBuffers((uint)nodes, !Recognizes ? 0u : 1u);
                    token.ThrowIfCancellationRequested(); PhaseTo("start-grabbing"); grabbing = true; api.Start(); token.ThrowIfCancellationRequested();
                    cancel = new(); PhaseTo(!Recognizes ? "acquiring-decoder-unavailable" : "reading"); Publish(!Recognizes ? DeviceHealth.Unknown : DeviceHealth.Ready);
                    // Run blocking acquisition on a dedicated thread to keep the shared pool available for
                    // preview and shutdown.
                    var captureToken = cancel.Token;
                    StartDecodePipeline(captureToken);
                    worker = Task.Factory.StartNew(() => Capture(captureToken), CancellationToken.None,
                        TaskCreationOptions.LongRunning, TaskScheduler.Default);
                }, token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                lock (gate) failure = ex.GetType().Name + ": " + ex.Message;
                try { await StopCore().ConfigureAwait(false); }
                catch (Exception stop) { throw new AggregateException("MVS startup/cleanup failed; original owner retained", ex, stop); }
                if (ex is ObservationConnectionException)
                {
                    // Only after successful native/decoder cleanup may this be a
                    // recoverable position dependency. Configuration and other
                    // capabilities remain active; no frame or Ready is invented.
                    PhaseTo("disconnected");
                    var now = DateTimeOffset.UtcNow;
                    onHealth(new(DeviceId, registeredEpoch, DeviceHealth.Disconnected, now, null, ConfirmationSource)
                    { ResourceInUse = ex.InnerException is PhysicalCameraInUseException });
                }
                throw;
            }
        }
        finally { lifecycle.Release(); }
    }
    void Capture(CancellationToken token)
    {
        var poll = Stopwatch.StartNew(); long healthFrames = 0, previousDelivery = 0, lastRecognition = 0;
        try
        {
            if (!token.IsCancellationRequested) ReadCameraTelemetry();
            while (!token.IsCancellationRequested)
            {
                ApplyInspectionCacheCutover();
                var inspected = BeginInspectedCycle();
                var arrival = productionArrival;
                try
                {
                    PhaseTo("get-image-buffer"); MvsFrame? frame; DateTimeOffset observedAt; long deliveredTicks;
                    var interval = inspected.Registration?.MinimumDecodeIntervalMs?.Invoke(DeviceId) ?? 0;
                    var decodeRequested = inspected.Registration?.DecodeAllowed?.Invoke(DeviceId) != false &&
                        (interval <= 0 || lastRecognition == 0 || Stopwatch.GetElapsedTime(lastRecognition).TotalMilliseconds >= interval);
                    var captureCanDecode = arrival is not null || inspected.Registration?.CutoverKey is not null;
                    var baseDecodeEligible = (captureCanDecode || trayPresence.CanDecode) && decodeRequested;
                    var native = api.ReturnsDecodedFrames;
                    var acquiredDecodedFrame = native && baseDecodeEligible && stillness.IsReadyForNativeDecode(Stopwatch.GetTimestamp());
                    var acquireStarted = Stopwatch.GetTimestamp();
                    try
                    {
                        lock (gate) acquireCalls++;
                        frame = !native || acquiredDecodedFrame ? api.Acquire() : api.AcquirePreview();
                        observedAt = DateTimeOffset.UtcNow; deliveredTicks = Stopwatch.GetTimestamp();
                        if (acquiredDecodedFrame && frame is not null) lastRecognition = deliveredTicks;
                    }
                    catch (IOException error)
                    {
                        // Any SDK error from GetImageBuffer (GigE packet loss, UDP receive failure,
                        // device loss) ends this stream. Reconnect re-verifies IP and serial.
                        throw new ObservationConnectionException("MVS相机图像流中断。", error);
                    }
                    finally { Timings.Record("sdk.acquire", Stopwatch.GetElapsedTime(acquireStarted).TotalMilliseconds); }
                    if (acquiredDecodedFrame) Timings.Record("sdk.acquire.native-decode", Timings.LastMs("sdk.acquire"));
                    Timings.Record(frame is null ? "sdk.acquire.no-data" : "sdk.acquire.frame", Timings.LastMs("sdk.acquire"));
                    if (frame is null) { lock (gate) noData++; }
                    else
                    {
                        byte[]? pixels = null; var length = 0; long skippedBefore = 0; double copyMs = 0, releaseMs; long? scene = null;
                        TrayPresenceEvidence? presence = null;
                        if (previousDelivery != 0) Timings.Record("host.delivery-interval", Stopwatch.GetElapsedTime(previousDelivery, deliveredTicks).TotalMilliseconds);
                        previousDelivery = deliveredTicks;
                        try
                        {
                            if (Recognizes && frame.LostPackets != 0)
                                throw new MvsFrameRejection("LostPackets", "Incomplete GigE frame discarded; SDK buffer will be returned");
                            ValidateFrame(frame, maximumPayload);
                            if (Recognizes && (ulong)frame.Width * frame.Height != frame.Length)
                                throw new InvalidDataException("MVS software decoding requires a verified tight Mono8 stride");
                            lock (gate)
                            {
                                if (priorFrame is { } prior)
                                {
                                    if (Recognizes && frame.Number <= prior)
                                        throw new ObservationConnectionException("MVS帧号回退；须清理原采集并建立新周期。", new IOException("MVS frame sequence reset"));
                                    if (frame.Number <= prior || !Recognizes && !diagnosticVideoSampling && frame.Number - prior != 1)
                                        throw new IOException("MVS frame sequence gap/reset; inspect original source before restart");
                                    skippedBefore = frame.Number - prior - 1; skippedVideoFrames += skippedBefore;
                                    if (skippedBefore > 0) videoGapEvents++;
                                }
                                priorFrame = frame.Number; frames++; decodeWindow.Frame(); bytes += checked((long)frame.Length);
                                lastFrameAt = observedAt; lastFrameTicks = deliveredTicks;
                                RecordFrameRate(deliveredTicks);
                            }
                            preview.Offer(frame.Data, checked((int)frame.Width), checked((int)frame.Height), DeviceId, Epoch, frame.Number, observedAt);
                            if (Recognizes)
                            {
                                if (skippedBefore > 0) trayPresence.BreakContinuity();
                                presence = trayPresence.Observe(frame.Data, checked((int)frame.Width), checked((int)frame.Height), deliveredTicks);
                            }
                            // A raw preview acquired while paused never becomes an
                            // empty recognition fact when readiness changes mid-call.
                            var allowDecode = (captureCanDecode || trayPresence.CanDecode) && decodeRequested && inspected.Registration?.DecodeAllowed?.Invoke(DeviceId) != false;
                            lock (gate) decodePaused = !allowDecode;
                            if (Recognizes && (baseDecodeEligible || allowDecode))
                            {
                                var sampled = Stopwatch.GetTimestamp();
                                var canDecode = allowDecode && (!native || acquiredDecodedFrame);
                                // A preview can cross the fallback deadline during acquisition.
                                // Keep the fallback due until an actual decode can use it.
                                var settled = stillness.Observe(frame.Data, checked((int)frame.Width), checked((int)frame.Height), deliveredTicks, canDecode);
                                Timings.Record("motion.sample", Stopwatch.GetElapsedTime(sampled).TotalMilliseconds);
                                if (native && !acquiredDecodedFrame && baseDecodeEligible)
                                {
                                    lock (gate) movingPreviewFrames++;
                                    Timings.Record("motion.moving-preview", Timings.LastMs("sdk.acquire"));
                                }
                                lock (gate) { if (settled == StillnessDecision.Moving) movingFrames++; else if (canDecode && settled == StillnessDecision.Fallback) fallbackDecodes++; }
                                allowDecode = canDecode && settled != StillnessDecision.Moving;
                                scene = stillness.Scene;
                            }
                            if (Recognizes && allowDecode)
                            {
                                if (!native) lastRecognition = deliveredTicks;
                                var copyStarted = Stopwatch.GetTimestamp();
                                length = checked((int)(frame.Width * frame.Height)); pixels = ArrayPool<byte>.Shared.Rent(length);
                                Marshal.Copy(frame.Data, pixels, 0, length);
                                FrameCopiedForVerification?.Invoke(frame.Number, pixels);
                                copyMs = Stopwatch.GetElapsedTime(copyStarted).TotalMilliseconds; Timings.Record("image.rent-copy", copyMs);
                            }
                        }
                        catch (MvsFrameRejection error)
                        {
                            trayPresence.BreakContinuity();
                            if (pixels is not null) { ArrayPool<byte>.Shared.Return(pixels, true); pixels = null; }
                            RejectFrame(frame.Number, error, false);
                        }
                        catch { if (pixels is not null) { ArrayPool<byte>.Shared.Return(pixels, true); pixels = null; } throw; }
                        finally
                        {
                            Exception? phaseFailure = null;
                            try { PhaseTo("free-image-buffer"); }
                            catch (Exception error) { phaseFailure = error; if (pixels is not null) { ArrayPool<byte>.Shared.Return(pixels, true); pixels = null; } }
                            var releaseStarted = Stopwatch.GetTimestamp();
                            try { api.Release(); }
                            catch (Exception error)
                            {
                                if (pixels is not null) { ArrayPool<byte>.Shared.Return(pixels, true); pixels = null; }
                                if (phaseFailure is not null) throw new AggregateException(phaseFailure, error);
                                throw;
                            }
                            finally { releaseMs = Stopwatch.GetElapsedTime(releaseStarted).TotalMilliseconds; Timings.Record("sdk.release", releaseMs); }
                            if (phaseFailure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(phaseFailure).Throw();
                        }
                        // Release the borrowed SDK image before calling Application. Presence
                        // continues while recognition is paused, including drain/management.
                        if (presence is not null)
                        {
                            var source = FramePrefix + ".presence." + frame.Number;
                            var observation = new Observation(Wire.Id(), DeviceId, Epoch, source, Interlocked.Increment(ref sequence),
                                Wire.Hash(DeviceId + ":" + Epoch + ":" + source), "TrayPresence", [], null, observedAt) { TrayPresence = presence, ArrivalGeneration = arrival?.ArrivalGeneration, CaptureBoundaryId = arrival?.BoundaryId, CaptureTicks = deliveredTicks, FrameNumber = frame.Number };
                            try
                            {
                                if (!DeliverObservation(observation)) throw new IOException("Application rejected physical evidence; source fenced");
                            }
                            catch { if (pixels is not null) ArrayPool<byte>.Shared.Return(pixels, true); throw; }
                        }
                        if (pixels is not null)
                        {
                            var work = new DecodeWork(pixels, length, frame with { Data = 0 }, observedAt, deliveredTicks, copyMs, releaseMs, skippedBefore, inspected.Registration)
                            { Scene = scene, ArrivalGeneration = arrival?.ArrivalGeneration, CaptureBoundaryId = arrival?.BoundaryId, ContinuousPresenceTicks = trayPresence.ContinuousPresenceTicks, AcquireMs = Timings.LastMs("sdk.acquire") };
                            if (api.ReturnsDecodedFrames)
                            {
                                // Native recognition already happened. Do not replace a decoded result with a newer frame.
                                try { ProcessDecode(work, token); }
                                catch (MvsFrameRejection error)
                                {
                                    RejectFrame(frame.Number, error, true, scene);
                                    work.Trace = new(frame.Number, observedAt, frame.DeviceTimestampRaw, frame.HostTimestampRaw,
                                        copyMs, releaseMs, frame.NativeRecognitionMs, 0, 0, 0, 0, false)
                                    { DecodeAttempted = true, RejectedFrame = true };
                                }
                                finally { ReturnWork(work, false); }
                            }
                            else OfferDecode(work);
                        }
                        else Timings.Frame(new(frame.Number, observedAt, frame.DeviceTimestampRaw, frame.HostTimestampRaw, 0, releaseMs, 0, 0, 0, 0, 0, false));
                        Timings.Record("host.capture-work", Stopwatch.GetElapsedTime(deliveredTicks).TotalMilliseconds);
                    }
                    if (token.IsCancellationRequested) break;
                    if (poll.Elapsed >= TimeSpan.FromSeconds(1))
                    {
                        PhaseTo("connection-check"); using var check = Timings.Measure("health.total");
                        // The exclusive SDK handle was bound to the verified physical serial at startup.
                        // Fresh, validated frames on that handle prove liveness; global discovery is for idle/recovery.
                        if (!Recognizes || Frames == healthFrames)
                        {
                            bool connected; using (Timings.Measure("health.connected")) connected = api.Connected();
                            if (!connected) throw new ObservationConnectionException("MVS原相机断开。", new IOException("Original camera unavailable"));
                            bool matches; using (Timings.Measure("health.enumerate")) matches = api.Enumerate().Count(d => d.Ip == ip && d.Serial == physicalSerial) == 1;
                            if (!matches) throw new ObservationConnectionException("MVS原相机身份不匹配。", new IOException("Original camera unavailable"));
                        }
                        using (Timings.Measure("health.trigger-readback"))
                            if (!api.ReturnsDecodedFrames && (Recognizes ? api.EnumValue("TriggerMode") != 0 : triggerRequirement == "on" && api.EnumValue("TriggerMode") != 1 || triggerRequirement == "off" && api.EnumValue("TriggerMode") != 0))
                                throw new IOException("MVS device trigger setting changed");
                        ReadCameraTelemetry();
                        healthFrames = Frames;
                        PhaseTo(!Recognizes ? "acquiring-decoder-unavailable" : "reading"); Publish(!Recognizes ? DeviceHealth.Unknown : DeviceHealth.Ready); poll.Restart();
                    }
                }
                finally { EndInspectedCycle(inspected.Generation); }
            }
        }
        catch (Exception error) { CaptureFailed(error); }
        finally { lock (gate) ResetTelemetry(); CompleteDecodePipeline(); }
    }
    bool DeliverObservation(Observation observation)
    {
        lock (observationPublication)
            return receiver?.Invoke(observation with { Sequence = Interlocked.Increment(ref sequence) }) == true;
    }
    void CaptureFailed(Exception error)
    {
        cancel?.Cancel(); preview.Clear();
        lock (gate) { if (failure.Length == 0) failure = DiagnosticText.Protect(error.ToString()); }
        try { Publish(error is ObservationConnectionException ? DeviceHealth.Disconnected : DeviceHealth.Faulted); }
        catch (Exception host) { lock (gate) failure += "; health receiver=" + host.GetType().Name; }
    }
    internal static void ValidateFrame(MvsFrame frame, int limit)
    {
        if (frame.Data == 0 || frame.Width == 0 || frame.Height == 0 || frame.PixelType != MvsNative.Mono8 || frame.Length == 0 || frame.Length > (ulong)limit ||
            (ulong)frame.Width * frame.Height > frame.Length || frame.LostPackets != 0 || frame.ExtraType != 0 || frame.SubImages != 0)
            throw new InvalidDataException($"MVS image missing/oversized/incomplete or incompatible with current Mono8 single-image acquisition: " +
                $"buffer={(frame.Data == 0 ? "null" : "present")}; width={frame.Width}; height={frame.Height}; pixel=0x{frame.PixelType:X8}; " +
                $"length={frame.Length}; limit={limit}; lostPackets={frame.LostPackets}; extraType={frame.ExtraType}; subImages={frame.SubImages}");
    }
    public Task StopAsync(CancellationToken token)
    {
        Task owned;
        lock (gate)
        {
            if (disposed) return Task.CompletedTask;
            if (stopping is null || stopping.IsFaulted || stopping.IsCanceled)
            {
                stopping = Task.Run(async () =>
                {
                    await lifecycle.WaitAsync().ConfigureAwait(false);
                    try { await StopCore().ConfigureAwait(false); }
                    catch (Exception ex) { lock (gate) failure = ex.GetType().Name + ": " + ex.Message; throw; }
                    finally { lifecycle.Release(); }
                });
                _ = stopping.ContinueWith(t => { _ = t.Exception; }, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
            owned = stopping;
        }
        return owned.WaitAsync(token);
    }
    async Task StopCore()
    {
        List<Exception> terminatedFailures = [];
        void Phase(string value) { try { PhaseTo(value); } catch (Exception error) { terminatedFailures.Add(error); } }
        preview.Clear();
        cancel?.Cancel();
        Phase("stop-requested");
        // Wait for the actual GetImageBuffer/health call, not a cancelled wrapper.
        CompleteDecodePipeline();
        foreach (var owned in new[] { worker, decodeWorker }.OfType<Task>())
        {
            try { await owned.ConfigureAwait(false); }
            catch (Exception error) { terminatedFailures.Add(error); }
        }
        preview.Clear();
        var healthReportFailed = false;
        void Report(DeviceHealth state)
        {
            try { Publish(state); }
            catch (Exception ex) { healthReportFailed = true; terminatedFailures.Add(ex); }
        }
        // A failed host notification must not prevent native teardown. Native
        // errors still retain the original owner and stop at the failed step.
        Report(DeviceHealth.Stopping);
        if (api.HasFrame) { Phase("retry-free-original-buffer"); await Task.Run(api.Release).ConfigureAwait(false); }
        // A broken GigE stream can reject StopGrabbing or CloseDevice (0x80000214 or 0x80000003).
        // Record the errors and continue teardown. Ownership ends after DestroyHandle and Finalize succeed.
        List<string> transitions = [];
        async Task Transition(string stage, Action call)
        {
            try { await Task.Run(call).ConfigureAwait(false); }
            catch (IOException error) { transitions.Add(stage + ": " + error.Message); }
        }
        if (grabbing) { Phase("stop-grabbing"); await Transition("StopGrabbing", api.Stop).ConfigureAwait(false); grabbing = false; }
        if (opened) { Phase("close"); await Transition("CloseDevice", api.Close).ConfigureAwait(false); opened = false; }
        if (transitions.Count != 0) lock (gate) teardown = string.Join("; ", transitions);
        if (created) { Phase("destroy"); await Task.Run(api.Destroy).ConfigureAwait(false); created = false; }
        if (initialized) { Phase("finalize"); await Task.Run(api.Shutdown).ConfigureAwait(false); initialized = false; }
        decoder?.Release();
        lease?.Dispose(); lease = null; worker = null; decodeWorker = null; cancel?.Dispose(); cancel = null;
        Phase("stopped"); Report(DeviceHealth.Stopped); health = null;
        if (terminatedFailures.Count != 0)
            throw new IOException("MVS native teardown completed; " + (healthReportFailed ? "health receiver failed; " : "") +
                "original worker/health errors retained", new AggregateException(terminatedFailures));
    }
    public ValueTask DisposeAsync()
    {
        lock (gate)
        {
            // Fence Start immediately, including while a prior native call is
            // blocked. A failed dispose retains ownership and can be retried.
            disposeRequested = true;
            if (disposal is null || disposal.IsFaulted || disposal.IsCanceled)
                disposal = Task.Run(async () =>
                {
                    await lifecycle.WaitAsync().ConfigureAwait(false);
                    try { await StopCore().ConfigureAwait(false); originals.Dispose(); ReleaseNativeCustody(); decodeWake.Dispose(); decodeIdle.Dispose(); disposed = true; }
                    catch (Exception ex) { lock (gate) failure = ex.GetType().Name + ": " + ex.Message; throw; }
                    finally { lifecycle.Release(); }
                });
            return new(disposal);
        }
    }
}
