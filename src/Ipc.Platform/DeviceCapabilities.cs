namespace Ipc.Platform;

// Transport-neutral observations. A read projection never renews a source confirmation.
public enum DeviceHealth { Connecting, Ready, Disconnected, Reconnecting, Faulted, Stopping, Stopped, Unknown }
public sealed record DeviceState(string DeviceId, string Epoch, long Sequence, DeviceHealth Health, DateTimeOffset UpdatedAt,
    DateTimeOffset? ConfirmedAt = null, DateTimeOffset? ValidUntil = null, string Source = "unconfirmed", string? Invalidity = null)
{
    public bool ResourceInUse { get; init; }
    public string? ValidityReason(DateTimeOffset now)
    {
        if (!string.IsNullOrWhiteSpace(Invalidity)) return Invalidity;
        if (Health != DeviceHealth.Ready) return "Health:" + Health;
        if (ConfirmedAt is null || ValidUntil is null || string.IsNullOrWhiteSpace(Source) || Source == "unconfirmed") return "Unconfirmed";
        if (ConfirmedAt > now || ValidUntil <= ConfirmedAt) return "InvalidConfirmationTime";
        return ValidUntil <= now ? "Expired" : null;
    }
    public bool IsValid(DateTimeOffset now) => ValidityReason(now) is null;
}
// ConfirmedAt is the source's reliable confirmation time, not queue delivery/read time.
// Unknown real validity remains null and cannot open a business guard.
public sealed record DeviceHealthConfirmation(string DeviceId, string Epoch, DeviceHealth Health,
    DateTimeOffset ConfirmedAt, DateTimeOffset? ValidUntil, string Source)
{
    public bool ResourceInUse { get; init; }
}
public sealed record Observation(string Id, string DeviceId, string Epoch, string SourceEventId, long Sequence,
    string AdmissionId, string Kind, string[] Codes, int? PackageQuantity, DateTimeOffset ObservedAt,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? CandidateIssue = null)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public long DecodedTicks { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public ObservationTiming? Timing { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public RecognitionSymbol[]? Symbols { get; init; }
    // Optional evidence fields retain the existing constructor/deconstruction ABI.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? InspectionSessionId { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? CaptureSessionId { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public OperatorInputEvidence? OperatorInput { get; init; }
    public TrayPresenceEvidence? TrayPresence { get; init; }
    public string? ArrivalGeneration { get; init; }
    public string? CaptureBoundaryId { get; init; }
    public long CaptureTicks { get; init; }
    // Continuous occupied interval measured at capture, not at decode completion.
    // Null includes empty-candidate hysteresis, invalid exposure and broken frames.
    public long? ContinuousPresenceTicks { get; init; }
    public long? FrameNumber { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public AcquisitionIdentity Acquisition => new(DeviceId, Epoch, SourceEventId, AdmissionId, ObservedAt)
    { ArrivalGeneration = ArrivalGeneration, CaptureBoundaryId = CaptureBoundaryId, CaptureTicks = CaptureTicks, FrameNumber = FrameNumber };
}
// Supplied only by a source with independently qualified physical evidence.
// Decoder absence, scene hashes and barcode changes must never populate this fact.
public enum TrayPresence { Unknown, Present, Absent }
public sealed record TrayPresenceEvidence(TrayPresence State, string Evidence)
{
    public string? ReferenceSha256 { get; init; }
    public long? FirstPresentTicks { get; init; }
}
// Same-process monotonic measurements; no camera/host clock synchronization is implied.
public sealed record ObservationTiming(double AcquireMs, double FrameCopyMs, double ReleaseMs, double DecodeQueueMs,
    double OriginalCapacityMs, double DecodeMs, double OriginalCopyMs, double HostToDecodeMs);
public sealed record OperatorInputEvidence(string CommandId, string Kind, string Actor, string? SessionId, DateTimeOffset SubmittedAt);
// Runtime owns epoch registration; callbacks cannot replace the accepted epoch.
public interface IControlledObservationSource : IAsyncDisposable
{
    string DeviceId { get; }
    string Epoch { get; }
    string ConfirmationSource { get; }
    Task StartControlledAsync(string registeredEpoch, Func<Observation, bool> receive,
        Action<DeviceHealthConfirmation> health, CancellationToken token);
    Task StopAsync(CancellationToken token);
}

// Service targets are not devices; integrations publish their own health.
public enum ServiceStatus { Ready, Unavailable, Stopping, Stopped, Unknown }
public sealed record ServiceState(string TargetId, string TargetRevision, ServiceStatus Status,
    DateTimeOffset ConfirmedAt, DateTimeOffset ValidUntil, string Source)
{
    public string? ValidityReason(DateTimeOffset now) => Status != ServiceStatus.Ready ? "Health:" + Status :
        ConfirmedAt > now || ValidUntil <= ConfirmedAt || string.IsNullOrWhiteSpace(Source) ? "InvalidConfirmation" : ValidUntil <= now ? "Expired" : null;
    public bool IsValid(DateTimeOffset now) => ValidityReason(now) is null;
}
