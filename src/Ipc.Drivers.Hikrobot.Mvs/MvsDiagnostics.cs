using System.Diagnostics;
using Ipc.Platform;
namespace Ipc.Drivers.Hikrobot.Mvs;

internal sealed partial class MvsAcquisition : IObservationDiagnosticsSource
#if !MVS_ACQUISITION_EXTENSION
    , IObservationPerformanceSource
#endif
{
    long acquireCalls, noData, decodeStarted, decodeCompleted, decodedCandidates, rejected, lastFrameTicks;
    DateTimeOffset? lastFrameAt, lastDecodeAt;
    bool decodePaused;
    DecodeWindow decodeWindow = new();
    long rejectedFrames, rejectedDecodes, originalFrameCopies;
    bool waitingOriginalCapacity;
    string? lastFrameRejection;
    readonly Queue<long> recentFrameTicks = new(60);
    double? exposureTimeUs, gainDb, deviceFrameRateFps, measuredFrameRateFps;

    void ReadCameraTelemetry()
    {
        // The capture worker owns the SDK handle. Never hold the diagnostics gate during a native read.
        var exposure = api.TryFloatValue("ExposureTime");
        var gain = api.TryFloatValue("Gain");
        var deviceRate = api.TryFloatValue("ResultingFrameRate");
        lock (gate)
        {
            exposureTimeUs = exposure;
            gainDb = gain;
            deviceFrameRateFps = deviceRate;
        }
    }

    void RecordFrameRate(long ticks)
    {
        while (recentFrameTicks.TryPeek(out var oldest) &&
               (recentFrameTicks.Count == 60 || Stopwatch.GetElapsedTime(oldest, ticks).TotalSeconds > 2))
            recentFrameTicks.Dequeue();
        recentFrameTicks.Enqueue(ticks);
        var seconds = Stopwatch.GetElapsedTime(recentFrameTicks.Peek(), ticks).TotalSeconds;
        measuredFrameRateFps = seconds > 0 ? (recentFrameTicks.Count - 1) / seconds : null;
    }

    void ResetTelemetry()
    {
        recentFrameTicks.Clear();
        exposureTimeUs = gainDb = deviceFrameRateFps = measuredFrameRateFps = null;
    }
    void RejectFrame(uint frame, MvsFrameRejection error, bool decoding, long? scene = null)
    {
        lock (gate)
        {
            rejectedFrames++; if (decoding) rejectedDecodes++;
            lastFrameRejection = $"frame={frame}; reason={error.Reason}; {error.Message}";
        }
        PublishReadFeedback(frame, DateTimeOffset.UtcNow, Stopwatch.GetTimestamp(), 0, rejected: true, scene: scene, failureReason: error.Reason + ": " + error.Message);
    }
    void ResetDiagnostics()
    {
        decodeWindow = new();
        ResetTelemetry();
        // Called with gate held, before starting the acquisition worker for a new epoch.
        acquireCalls = noData = decodeStarted = decodeCompleted = decodedCandidates = rejected = lastFrameTicks = 0;
        lastFrameAt = lastDecodeAt = null; decodePaused = false;
        rejectedFrames = rejectedDecodes = originalFrameCopies = 0; waitingOriginalCapacity = false; lastFrameRejection = null;
        Interlocked.Exchange(ref supersededDecodeFrames, 0);
    }
    public ObservationDiagnostics ReadDiagnostics()
    {
        lock (gate)
        {
            double? age = lastFrameTicks == 0 ? null : Stopwatch.GetElapsedTime(lastFrameTicks).TotalMilliseconds;
            var state = failure.Length != 0 ? "Faulted" : phase is "stopped" or "stopping" or "not-started" ? "Stopped" :
                waitingOriginalCapacity ? "WaitingForOriginalCapacity" : decodeStarted > decodeCompleted + rejectedDecodes ? "Decoding" : frames == 0 ? "WaitingForFrame" : age > 3000 ? "FrameStale" :
                decodePaused ? "DecodePaused" : !Recognizes ? "DecoderUnavailable" : decodeCompleted == 0 ? "Acquiring" :
                decodedCandidates == 0 ? "NoBarcode" : "Reading";
            return new(DeviceId, epoch, phase, state, acquireCalls, noData, frames, decodeStarted, decodeCompleted,
                emptyFrames, decodedCandidates, recognized, rejected, decodePaused, lastFrameAt, age, lastDecodeAt,
                failure.Length == 0 ? null : failure)
            {
#if !MVS_ACQUISITION_EXTENSION
                ExposureTimeUs = exposureTimeUs,
                GainDb = gainDb,
                DeviceFrameRateFps = deviceFrameRateFps,
                MeasuredFrameRateFps = age is <= 3000 ? measuredFrameRateFps : null,
#endif
                Window = decodeWindow.Read(),
                DecodeMedianMs = Timings.Median("decode"),
                SupersededDecodeFrames = Interlocked.Read(ref supersededDecodeFrames)
#if !MVS_ACQUISITION_EXTENSION
                ,
                RejectedFrames = rejectedFrames,
                LastFrameRejection = lastFrameRejection,
                OriginalFrameCopies = originalFrameCopies,
                WaitingForOriginalCapacity = waitingOriginalCapacity,
                SdkFrameNumberGaps = skippedVideoFrames,
                SdkGapEvents = videoGapEvents,
                TrayPresenceStatus = trayPresence.Status,
                TrayPresenceModel = trayPresence.Snapshot(),
                NativeBufferBorrowed = api.HasFrame,
                RetainedNativeFrameBytes = Volatile.Read(ref retainedNativeWork)?.Length ?? 0
#endif
            };
        }
    }
#if !MVS_ACQUISITION_EXTENSION
    public object ReadPerformance()
    {
        lock (gate) return new
        {
            Epoch = epoch,
            ReaderEngine = api.ReturnsDecodedFrames ? "mvid-native" : "zxing-cpp",
            DecodeTimingScope = api.ReturnsDecodedFrames ? "GetOneFrameTimeout includes SDK frame waiting; not pure algorithm time" : "In-process decoder call; acquisition measured separately",
            Acquisition = Timings.Snapshot(),
            OriginalFrames = originals.Snapshot(),
            Decoder = DecoderTimings,
            DecoderConfiguration = (decoder as SoftwareDecoder)?.DiagnosticConfiguration
        };
    }
#endif
}
