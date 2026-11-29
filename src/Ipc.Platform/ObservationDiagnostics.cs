using System.Text.Json.Serialization;

namespace Ipc.Platform;

// Passive, bounded counters from the acquisition owner; never probes a device or grants admission.
public interface IObservationDiagnosticsSource
{
    ObservationDiagnostics ReadDiagnostics();
}

// The supervisor samples these bounded traces separately from frequently read UI counters.
public interface IObservationPerformanceSource
{
    object ReadPerformance();
}
public sealed record ObservationDiagnostics(string DeviceId, string Epoch, string Phase, string State,
    long AcquireCalls, long NoData, long Frames, long DecodeStarted, long DecodeCompleted,
    long EmptyFrames, long Candidates, long Delivered, long Rejected, bool DecodePaused,
    DateTimeOffset? LastFrameAt, double? LastFrameAgeMs, DateTimeOffset? LastDecodeAt, string? Failure)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? ExposureTimeUs { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? GainDb { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? DeviceFrameRateFps { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? MeasuredFrameRateFps { get; init; }
    public string? TrayPresenceStatus { get; init; }
    public TrayPresenceModelSnapshot? TrayPresenceModel { get; init; }
    public bool NativeBufferBorrowed { get; init; }
    public long RetainedNativeFrameBytes { get; init; }
    public DecodeWindowSnapshot? Window { get; init; }
    public long SupersededDecodeFrames { get; init; }
    public long RejectedFrames { get; init; }
    public string? LastFrameRejection { get; init; }
    public long OriginalFrameCopies { get; init; }
    public bool WaitingForOriginalCapacity { get; init; }
    public long SdkFrameNumberGaps { get; init; }
    public long SdkGapEvents { get; init; }
    // Median decode duration for a single frame in the recent sampling window.
    public double? DecodeMedianMs { get; init; }
}
public sealed record TrayPresenceModelSnapshot(string Status, bool Calibrated, bool Calibrating, string? ReferenceSha256,
    int Width, int Height, TrayPresence Presence, TrayPresence Candidate, int StableFrames, double CandidateSpanMs,
    double? ChangedFraction, int? BrightnessShift, bool? ExposureValid);
