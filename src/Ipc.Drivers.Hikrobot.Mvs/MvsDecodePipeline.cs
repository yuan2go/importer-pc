using System.Buffers;
using System.Diagnostics;
using Ipc.Platform;

namespace Ipc.Drivers.Hikrobot.Mvs;

internal sealed partial class MvsAcquisition
{
    sealed record DecodeWork(byte[] Pixels, int Length, MvsFrame Frame, DateTimeOffset ObservedAt, long DeliveredTicks,
        double CopyMs, double ReleaseMs, long SkippedBefore, InspectionRegistration? Registration)
    {
        internal MvsFrameLatency? Trace { get; set; }
        internal long? Scene { get; init; }
        internal string? ArrivalGeneration { get; init; }
        internal string? CaptureBoundaryId { get; init; }
        internal long? ContinuousPresenceTicks { get; init; }
        internal double AcquireMs { get; init; }
    }

    DecodeWork? retainedNativeWork;

    void ReturnWork(DecodeWork work)
    {
        if (ReferenceEquals(retainedNativeWork, work))
        {
            if (Undelivered is not null) return; // Preserve this already decoded image until explicit disposal.
            retainedNativeWork = null;
        }
        var started = Stopwatch.GetTimestamp();
        ArrayPool<byte>.Shared.Return(work.Pixels, true);
        var clearMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds; Timings.Record("image.clear-return", clearMs);
        if (work.Trace is { } trace) Timings.Frame(trace with { ClearMs = clearMs, Width = work.Frame.Width, Height = work.Frame.Height });
    }
    void ReleaseNativeCustody()
    {
        if (retainedNativeWork is not { } work) return;
        ArrayPool<byte>.Shared.Return(work.Pixels, true); retainedNativeWork = null;
    }
    void ProcessDecode(DecodeWork work, CancellationToken token)
    {
        var pixels = work.Pixels; var length = work.Length; var frame = work.Frame;
        var observedAt = work.ObservedAt; var deliveredTicks = work.DeliveredTicks; var skippedBefore = work.SkippedBefore;
        var registration = work.Registration;
        long decodedTicks = 0;
        double originalCapacityMs = 0, originalCopyMs = 0;
        MvsOriginalFrames.Frame? original = null;
        string[] codes;
        RecognitionSymbol[] symbols;
        Exception? feedbackFailure = null;
        byte[]? inspectionOriginal = null;
        Observation? nativeObservation = null;
        if (frame.NativeRejection is null && frame.NativeSymbols is { Length: > 0 } nativeSymbols)
        {
            var nativeSource = FramePrefix + ".frame." + frame.Number;
            nativeObservation = new(Wire.Id(), DeviceId, Epoch, nativeSource, Interlocked.Increment(ref sequence),
                FramePrefix + ".read." + Wire.Hash(DeviceId + ":" + Epoch + ":" + nativeSource)[..40].ToLowerInvariant(),
                entityMode == "read-result" ? "Read" : "UncorrelatedRead", nativeSymbols.Select(s => s.Text).ToArray(), null, observedAt)
            {
                DecodedTicks = deliveredTicks, ArrivalGeneration = work.ArrivalGeneration, CaptureBoundaryId = work.CaptureBoundaryId, CaptureTicks = deliveredTicks, FrameNumber = frame.Number,
                Symbols = nativeSymbols,
                InspectionSessionId = registration is { Isolated: true } nativeIsolated ? nativeIsolated.Id : null,
                CaptureSessionId = registration is { CaptureImages: true } nativeCapture ? nativeCapture.Id : null
            };
            // This result already exists before waiting for image capacity.
            // Cancellation must keep its identity and pixels and fence restart, not discard it.
            Undelivered = nativeObservation; retainedNativeWork = work;
        }
        try
        {
            if (registration?.Isolated != true)
            {
                lock (gate) waitingOriginalCapacity = true;
                try
                {
                    using (Timings.Measure("image.original-capacity-wait"))
                        original = originals.Reserve(length, checked((int)frame.Width), checked((int)frame.Height), token);
                }
                finally { originalCapacityMs = Timings.LastMs("image.original-capacity-wait"); lock (gate) waitingOriginalCapacity = false; }
            }
            void CopyOriginal()
            {
                if (original is null) return;
                var copyStarted = Stopwatch.GetTimestamp();
                pixels.AsSpan(0, length).CopyTo(original.Pixels);
                originalCopyMs += Stopwatch.GetElapsedTime(copyStarted).TotalMilliseconds;
                Timings.Record("image.original-copy", originalCopyMs);
                lock (gate) originalFrameCopies++;
            }
            using (Timings.Measure("inspection.original-copy"))
                if (registration is { CaptureImages: true } demand && demand.CaptureAllowed?.Invoke(DeviceId) != false) inspectionOriginal = pixels.AsSpan(0, length).ToArray();
            PhaseTo("decode");
            lock (gate) decodeStarted++;
            Timings.Record("decode", frame.NativeRecognitionMs);
            if (frame.NativeRejection is { } rejection) throw rejection;
            symbols = frame.NativeSymbols ?? throw new MvsFrameRejection("MissingNativeResult", "Native frame omitted its complete barcode list");
            decodedTicks = Stopwatch.GetTimestamp();
            codes = symbols.Select(symbol => symbol.Text).ToArray();
            if (codes.Length > 0) CopyOriginal();
            lock (gate) { decodeCompleted++; decodedCandidates += codes.Length; decodeWindow.Decoded(codes.Length > 0); lastDecodeAt = DateTimeOffset.UtcNow; }
            try { PublishReadFeedback(frame.Number, observedAt, decodedTicks, codes.Length, scene: work.Scene, formats: symbols.Select(s => s.Format).ToArray(), codes: codes); }
            catch (Exception error) { feedbackFailure = error; }
        }
        catch { original?.Dispose(); throw; }
        var observationIdentity = nativeObservation?.Id;
        var sourceEvent = codes.Length == 0 ? null : FramePrefix + ".frame." + frame.Number;
        var admissionIdentity = sourceEvent is null ? null : FramePrefix + ".read." + Wire.Hash(DeviceId + ":" + Epoch + ":" + sourceEvent)[..40].ToLowerInvariant();
        var acquisitionIdentity = sourceEvent is null ? null : new AcquisitionIdentity(DeviceId, Epoch, sourceEvent, admissionIdentity!, observedAt)
        { ArrivalGeneration = work.ArrivalGeneration, CaptureBoundaryId = work.CaptureBoundaryId, CaptureTicks = deliveredTicks, FrameNumber = frame.Number };
        if (registration is not null && inspectionOriginal is not null)
            PublishInspection(registration, new(DeviceId, Epoch, frame.Number, observedAt, checked((int)frame.Width), checked((int)frame.Height),
                inspectionOriginal, symbols, Timings.LastMs("decode"), observationIdentity,
                sourceEvent, registration.Isolated ? registration.Id : null, skippedBefore, physicalSerial, ip)
            { Acquisition = acquisitionIdentity });
        if (codes.Length == 0)
        {
            original?.Dispose();
            lock (gate) emptyFrames++;
            work.Trace = new(frame.Number, observedAt, frame.DeviceTimestampRaw, frame.HostTimestampRaw,
                work.CopyMs, work.ReleaseMs, Timings.LastMs("decode"), 0, 0, 0, 0, false)
            {
                DecodeAttempted = true,
                OriginalCopyMs = Timings.LastMs("image.original-copy"),
                HostDeliveryToDecodeMs = Stopwatch.GetElapsedTime(deliveredTicks, decodedTicks).TotalMilliseconds
            };
        }

        else
        {
            var observation = nativeObservation! with { DecodedTicks = decodedTicks,
                ContinuousPresenceTicks = work.ContinuousPresenceTicks, Timing = new(work.AcquireMs, work.CopyMs, work.ReleaseMs, 0,
                originalCapacityMs, Timings.LastMs("decode"), originalCopyMs,
                Stopwatch.GetElapsedTime(deliveredTicks, decodedTicks).TotalMilliseconds) };
            try { originals.Publish(acquisitionIdentity!, original); }
            catch { original?.Dispose(); throw; }

            Undelivered = observation;
            if (token.IsCancellationRequested)
                throw new IOException("Stop requested during decoding; original decoded observation retained; source fenced");
            Timings.Record("host.observed-to-receiver", Stopwatch.GetElapsedTime(deliveredTicks).TotalMilliseconds);
            var delivered = false;
            try
            {
                using (Timings.Measure("application.durable-handoff"))
                    delivered = DeliverObservation(observation);
                if (!delivered) throw new IOException("Application rejected decoded input; original decoded observation retained; source fenced");
            }
            finally
            {
                if (!delivered) { lock (gate) rejected++; }
                work.Trace = new(frame.Number, observedAt, frame.DeviceTimestampRaw, frame.HostTimestampRaw,
                    work.CopyMs, work.ReleaseMs, Timings.LastMs("decode"), 0,
                    Timings.LastMs("host.observed-to-receiver"), Timings.LastMs("application.durable-handoff"), codes.Length, delivered)
                {
                    DecodeAttempted = true,
                    ObservationId = observationIdentity,
                    OriginalCopyMs = Timings.LastMs("image.original-copy"),
                    HostDeliveryToDecodeMs = Stopwatch.GetElapsedTime(deliveredTicks, decodedTicks).TotalMilliseconds
                };
            }
            Timings.Record("host.observed-to-handoff-complete", Stopwatch.GetElapsedTime(deliveredTicks).TotalMilliseconds);
            Undelivered = null;
            lock (gate) { recognized++; candidates += codes.Length; }
        }
        if (feedbackFailure is not null) throw new IOException("Read-feedback callback failed after preserving the original recognition handoff", feedbackFailure);
    }
}
