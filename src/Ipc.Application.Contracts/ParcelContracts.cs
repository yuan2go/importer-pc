using System.Text.Json.Serialization;
using Ipc.Platform;
namespace Ipc.Application.Contracts;

public sealed record ParcelWeight(decimal Value, WeightUnit Unit, int Precision, WeightSource Source, string? MeasurementId, string Evidence, DateTimeOffset? MeasuredAt = null);
public sealed record FrozenRequest(string Id, string ApplicationId, string OperationId, string AdmissionId, string Stage,
    CapabilityBinding Binding, string ImplementationHash, string ConfigurationHash, string Payload, string PayloadHash, DateTimeOffset PreparedAt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] PreparedIntegrationRequest? IntegrationRequest = null);
public sealed record ParcelPayload(string ParcelCode, string AdmissionId, ParcelWeight? Weight, string? Slot, string? WcsRequestId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] OperatorIdentity? Operator = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ParcelImage? Image = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] AcquisitionIdentity? Acquisition = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? PositionId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DeviceBinding? ReaderBinding = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public OperatorInputEvidence? OperatorInput { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? StationCode { get; init; }
}
// Facts deliberately independent: delivery != protocol acknowledgement != business acceptance
// != physical completion. Null is unknown, never a successful fallback.
public enum SenderDeliveryEvidence { Unknown, ConnectionRefusedBeforeBody }
public sealed record StageReply(string Id, string RequestId, string PayloadHash, bool TransportSucceeded,
    bool? ProtocolAcknowledged, bool? BusinessAccepted, bool? PhysicalCompleted, string? Slot, string Evidence, DateTimeOffset At,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ParcelImage? Image = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] WcsDestinationResult? Destination = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IntegrationHttpResponse? HttpResponse = null)
{
    // Added only by the receiving Application, never supplied by a provider.
    // Null omission preserves all pre-existing serialized replies byte-for-byte.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ReceiptClockEvidence? LocalClockEvidence { get; init; }
    // Local sender evidence, never a remote business reply.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public SenderDeliveryEvidence SenderDelivery { get; init; }
}
public sealed record ReceiptClockEvidence(int Schema, Guid RuntimeId, string RequestId, DateTimeOffset PreparedAt,
    DateTimeOffset StartedAt, DateTimeOffset CompletedAt, long ElapsedTicks, int BudgetMilliseconds, string ReplySha256);
public interface IPlcPort : ICapabilityPort
{
    Task<StageReply> SubmitAsync(FrozenRequest command, CancellationToken token);
    Task<StageReply?> QueryAsync(FrozenRequest original, CancellationToken token);
}
public interface IWcsPort : ICapabilityPort
{
    Task<StageReply> ResolveSlotAsync(FrozenRequest request, CancellationToken token);
    Task<StageReply?> QueryAsync(FrozenRequest original, CancellationToken token);
}
public interface IWeightExtension { IControlledWeightSource Create(CapabilityBinding binding); }
public interface IPlcExtension { IPlcPort Create(CapabilityBinding binding); }
public interface IWcsExtension { IWcsPort Create(CapabilityBinding binding); }
public interface ISyntheticWeightInput { bool Emit(WeightMeasurement measurement); }

public enum WeightValidity { UntilDispatch, AtAssociation }
public sealed record ParcelConfiguration(int SchemaVersion, string ApplicationId, string StationId, RunMode Mode,
    WeightPolicy Weight, DeviceBinding Reader, CapabilityBinding? Scale, CapabilityBinding? Wcs, CapabilityBinding? Plc,
    DeploymentExtensions? Extensions = null, int QueueCapacity = SystemParameterDefaults.QueueCapacity, int TimeoutMs = SystemParameterDefaults.TimeoutMs, int MaximumOperations = SystemParameterDefaults.MaximumOperations,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] CapabilityBinding? Login = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ImagePolicy? Images = null, int SessionLifetimeMs = 28800000,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] CapabilityBinding[]? CapabilityInstances = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] CapabilityBinding? MaintenanceLogin = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] WeightValidity? WeightValidity = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ParcelTopology? Topology = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ParcelRetentionPolicy? Retention = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ParcelBackupSchedule? BackupSchedule = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? StationCode = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] BarcodeFilterPolicy? BarcodeFilter = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ParcelWeightRange? WeightRange = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public StationOperationsPolicy? OperationsPolicy { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string[]? DeferredConnections { get; init; }
    // Preserve omission in original configuration and frozen-request bytes. The
    // runtime default must not change the identity of an already confirmed document.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? ReadTimeoutMs { get; init; }

    // Omitted in legacy schema3 configs; null falls back to the build-time default page.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? WorkstationPage { get; init; }
    [JsonIgnore]
    public int EffectiveReadTimeoutMs => ReadTimeoutMs ?? SystemParameterDefaults.ReadTimeoutMs;
}
public enum ParcelState { WaitingWeight, Prepared, ResolvingWcs, WcsUnknown, WcsRejected, SlotResolved, SubmittingPlc, PlcUnknown, PlcRejected, PlcAccepted, PhysicalCompleted, Blocked, CapturingImage, UploadingImage, ImageUnknown, ImageRejected, WeightTimedOut, Abandoned, UnpackRequired }
public enum StageState { Prepared, Dispatching, Unknown, Rejected, Accepted, Conflict, Cancelled }
public enum RequestLocalFailure { DeadlineExpired }
public sealed record StageFact(FrozenRequest Request, StageState State, int Attempts, StageReply[] Replies, string? Failure = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RequestLocalFailure? LocalFailure { get; init; }
}
public sealed record ParcelOperation(string Id, string AdmissionId, string ParcelCode, string ObservationId,
    DateTimeOffset ObservedAt, string ConfigurationHash, ParcelConfiguration FrozenConfiguration, Dictionary<string, string> ImplementationHashes, WeightPolicy WeightPolicy, ParcelWeight? Weight,
    ParcelState State, string? Slot, StageFact? Wcs, StageFact? Plc, string? Reason,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] OperatorIdentity? Operator = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ParcelImage? Image = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] StageFact? Capture = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] StageFact? Upload = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool ImageReleased = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] AcquisitionIdentity? Acquisition = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? PositionId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DeviceBinding? ReaderBinding = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool RecoveryRequired = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] BarcodeFilterResult? BarcodeSelection = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] OriginalFrameArchive? OriginalFrame = null)
{
    public string? ArrivalGeneration { get; init; }
    public string? VehicleNo { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public OperatorInputEvidence? OperatorInput { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CameraDebugRequestEvidence? DebugRequest { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public OperatorDebugRequestEvidence? OperatorDebugRequest { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? RoundId { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? IngressId { get; init; }
}

public sealed record ParcelSnapshot(Guid RuntimeId, string ApplicationId, long Revision, string State, bool Paused,
    string[] BlockingReasons, ParcelOperation[] Operations, CapabilityHealth[] Health,
    ConfigurationRevision<ParcelConfiguration> Configuration, OperatorIdentity? CurrentOperator = null, ParcelAvailability? Availability = null, PositionSnapshot[]? Positions = null, DeviceState[]? Devices = null, ParcelCapacity? Capacity = null, IdentityConflict[]? IdentityConflicts = null, string[]? AuxiliaryReasons = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ParcelInputSnapshot[]? Inputs = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ParcelBackupScheduleStatus? BackupScheduleStatus = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? HasPendingConfiguration = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ParcelInputBlockReason? ConfigurationActivationBlock { get; init; }
    [JsonIgnore] public long PublishedTicks { get; init; }
    public ParcelCameraReadFeedback[] CameraReads { get; init; } = [];
    public ParcelReadFeedback[] ReadFeedbacks { get; init; } = [];
    public SmParcelRound[] Rounds { get; init; } = [];
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, long>? CurrentShiftAssignments { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public StationCleanupStatus? AutomaticCleanup { get; init; }
}
public sealed record ParcelAvailability(bool Admit, bool Resume, bool Configure, string[] ContinuePrepared, string[] ContinueUpload, string[] AbandonUnsubmitted);
public interface IParcelApplication : IBusinessApplication
{
    Task<SmRoundHistoryPage> RoundHistoryAsync(string? position = null, int limit = 100, string? search = null, DateTimeOffset? from = null, DateTimeOffset? to = null) => throw new NotSupportedException("Round history unavailable");
    Task<DiscoveredCamera[]> DiscoverCamerasAsync(string readerEngine) => throw new NotSupportedException("当前窗口无法扫描相机。");
    Task<string> ReadCameraSerialAsync(string ip, string readerEngine) => throw new NotSupportedException("相机身份读取不可用");
    Task<BarcodeFilterResult> TestBarcodeFilterAsync(BarcodeFilterPolicy? policy, string[] candidates) => throw new NotSupportedException("Barcode filter preview unavailable");
    Task<ConfigurationSubmissionResult> InspectConfigurationSubmissionAsync(Guid runtimeId, long expectedRevision, ParcelConfiguration candidate) => throw new NotSupportedException("Configuration submission inspection unavailable");
    Task<ParcelSnapshot> SnapshotAsync();
    Task<ParcelHistoryPage> HistoryAsync(long beforeSequence = long.MaxValue, int limit = 50);
    Task<ParcelOperation?> OperationAsync(string id);
    Task<BusinessReceipt> LoginAsync(string subject, string proof);
    Task<BusinessReceipt> LogoutAsync();
    Task<BusinessReceipt> AuthorizeMaintenanceAsync(string proof);
    Task<CapabilityCatalog> CapabilitiesAsync();
    Task<BusinessReceipt> ManageCapabilityAsync(string action, string identity);
    Task<BusinessReceipt> InstallCapabilityAsync(string file, string sha256);
    Task<BusinessReceipt> ValidateConfigurationAsync(ParcelConfiguration candidate);
    Task<BusinessReceipt> StageConfigurationAsync(long expectedRevision, ParcelConfiguration candidate, string? reason = null);
    Task<BusinessReceipt> ReconcileAsync(string operationId, string? stage = null);
    Task<BusinessReceipt> ReconnectAsync();
    Task<BusinessReceipt> BackupAsync(string destination);
    bool EmitReference(string admissionId, string code, string sourceEventId);
    bool EmitReferenceWeight(WeightMeasurement measurement);
    bool EmitReferenceAt(string positionId, string admissionId, string code, string sourceEventId);
    Task<BusinessReceipt> ReconnectDeviceAsync(string deviceId);
}
