using Ipc.Platform;

namespace Ipc.Application.Contracts;

public sealed record StartupMaintenanceDocument(ParcelConfiguration? Candidate, CapabilityCatalog Catalog,
    string ConfigurationHash, long Revision, bool ExistingConfiguration, string? RuntimeDirectory, string[] Diagnostics, string ConfigurationStatus = "Unknown");
public sealed record StartupClassification(bool ExistingConfiguration, bool Readable, string[] Diagnostics);
public sealed record StartupEditorState(Dictionary<string, string> Values);
public sealed record StartupSavedDraft(string BaseConfigurationHash, string DraftHash, DateTimeOffset At, StartupEditorState Editor, bool BaseChanged, string? SourceIdentity = null);
public sealed record StartupCheck(string Layer, string Status, string Reason);
public sealed record StartupCheckReport(string CandidateHash, DateTimeOffset At, StartupCheck[] Checks);
public sealed record StartupChangePreview(string Identity, string Purpose, bool Allowed, string Summary, string ConfigurationHash, string? BackupDestination)
{
    public string? OperatorSummary { get; init; }
}
public sealed record StartupRollbackReview(DeploymentRollbackPlan Deployment, StartupChangePreview? Business);
public sealed record StartupVersionPruneReview(DeploymentPrunePlan Deployment, StartupChangePreview? Business);
public sealed record ProgramUninstallResult(WindowsRemovalReceipt? Removal, DeploymentPurgeReceipt? DataDeletion, bool DeleteData)
{
    public UninstallAssetsReceipt? Assets { get; init; }
}
public sealed record StartupSiteTemplate(int SchemaVersion, string Application, string SourceIdentity, StartupEditorState Defaults);
public sealed record StartupRestoreHandoff(string Id, string SourceDirectory, string TargetDirectory, string BackupIdentity,
    string SourceConfigurationHash, string TargetManifestHash, string MachinePolicyHash, DateTimeOffset At)
{
    public DeploymentPurgedRestoreSource? PurgedSource { get; init; }
    public long MinimumIntegrationId { get; init; }
}
public sealed record RestoreNumberFloor(string Identity, long Value);
// Independent of IBusinessRuntime: no device/session is required to inspect or repair startup.
public interface IStartupMaintenance : IAsyncDisposable
{
    ValueTask IAsyncDisposable.DisposeAsync() => ValueTask.CompletedTask;
    Task<DiscoveredCamera[]> DiscoverCamerasAsync(string readerEngine) => throw new NotSupportedException("当前窗口无法扫描相机。");
    Task<string> ReadCameraSerialAsync(string ip, string readerEngine) => throw new NotSupportedException("相机身份读取不可用");
    Task<StartupClassification> ClassifyAsync() => throw new NotSupportedException("Startup routing metadata unavailable");
    Task<BarcodeFilterResult> TestBarcodeFilterAsync(BarcodeFilterPolicy? policy, string[] candidates) => throw new NotSupportedException("Barcode filter preview unavailable");
    string? FindLastGoodConfiguration() => null;
    Task RestoreLastGoodConfigurationAsync(string expected) => throw new NotSupportedException();
    Task<StartupMaintenanceDocument> ReadAsync();
    Task<BusinessReceipt> ValidateAsync(ParcelConfiguration candidate);
    Task<StartupCheckReport> CheckAsync(ParcelConfiguration candidate);
    Task<StartupMaintenanceDocument> StageAsync(string expectedHash, ParcelConfiguration candidate, string reason);
    Task<StartupMaintenanceDocument> RepairInitialAsync(string expectedHash, ParcelConfiguration candidate, string reason);
    Task<StartupMaintenanceDocument> ResetToStartupBaselineAsync(string expectedHash) => throw new NotSupportedException("Startup baseline reset is unavailable.");
    Task<StartupSavedDraft?> ReadDraftAsync();
    Task<StartupSavedDraft> SaveDraftAsync(string expectedConfigurationHash, string? expectedDraftHash, StartupEditorState editor);
    Task<StartupChangePreview> PlanChangeAsync(string purpose, string? backupDestination);
    Task<StartupChangePreview> PlanChangeAsync(string purpose, string? backupDestination, IProgress<MaintenanceProgress>? progress, CancellationToken token)
        => throw new NotSupportedException("此维护实现不支持真实进度与取消");
}
