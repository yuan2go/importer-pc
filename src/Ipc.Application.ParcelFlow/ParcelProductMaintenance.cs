using Ipc.Application.Contracts;
using Ipc.Platform;
using Ipc.Platform.Storage;
using Microsoft.Data.Sqlite;

namespace Ipc.Application.ParcelFlow;

public sealed partial class ParcelStartupMaintenance
{
    // System projections never own business state. Keep the actual application
    // lease through the callback instead of treating a prior check as a lease.
    public async Task WithOfflineApplicationOwnerAsync(Func<Task> action)
    {
        Authorize(); var state = ReadState();
        using var owner = new ResourceLease(state.Directory, ["application-owner"]);
        if (ReadState().Hash != state.Hash) throw new InvalidOperationException("配置在取得所有权时变化。");
        Authorize(); await action().ConfigureAwait(false);
    }
    StartupChangePreview Preview(string purpose, string? destination, (ParcelConfiguration Seed, ConfigurationRevision<ParcelConfiguration>? Envelope, string Directory, string File, string Hash) state, string? database, MaintenanceExecution? execution = null)
    {
        if (purpose is not ("Upgrade" or "Repair" or "Uninstall" or "Rollback" or "PruneVersions")) throw new InvalidDataException("不支持的产品维护目的");
        if (database is null)
        {
            if (purpose is "Rollback" or "PruneVersions")
                return new(Wire.Hash(state.Hash + purpose + destination), purpose, false, "本站尚无可核验的业务库，不能证明新版本已正常打开；保留所有版本并先修复安装。", state.Hash, destination);
            if (new[] { definition.Id + ".db-wal", definition.Id + ".db-shm", "RESTORE-INCOMPLETE.json", "RESTORED-ISOLATED.json", "overload.json" }
                .Any(n => File.Exists(Path.Combine(state.Directory, n))))
                throw new InvalidDataException("无数据库却存在日志或恢复/过载责任标记；保留原根并核对原发布，不能按未使用部署升级");
            if (Directory.Exists(state.Directory) && new[] { "receipts", "images" }.Any(n => Directory.Exists(Path.Combine(state.Directory, n)) && Directory.EnumerateFileSystemEntries(Path.Combine(state.Directory, n)).Any()))
                throw new InvalidDataException("无数据库却存在原件；保留原根并核对原发布");
            return new(Wire.Hash(state.Hash + purpose + destination), purpose, true, "尚未创建业务库；保留原配置和数据根，未启动设备。", state.Hash, destination);
        }
        execution?.Checkpoint(); execution?.Report(MaintenanceStage.Verifying);
        var inspection = ParcelRepository.InspectMaintenanceCore(database, definition, execution?.Token ?? CancellationToken.None);
        var markers = new[] { "RESTORE-INCOMPLETE.json", "RESTORED-ISOLATED.json", "overload.json" }.Where(n => File.Exists(Path.Combine(state.Directory, n))).ToArray();
        if (purpose is "Rollback" or "PruneVersions" && ProductDeploymentCatalog.Find(definition.Id)?.RequiresRestoreHandoff == true && markers.Contains("RESTORED-ISOLATED.json"))
        {
            var c = state.Envelope?.Effective ?? state.Seed;
            using var snapshot = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = database, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString()); snapshot.Open();
            if (ParcelRestoreEvidence.ConfirmationValid(state.Directory, () => ParcelRestoreEvidence.Require(state.Directory, c, RestoreMachineEvidence.For(c)),
                (id, hash) => ParcelRepository.HasRestoreConfirmation(snapshot, id, hash)))
                markers = markers.Where(n => n != "RESTORED-ISOLATED.json").ToArray();
        }
        var allowed = purpose is "Repair" or "Uninstall" || inspection.ResponsibilitiesSettled && markers.Length == 0;
        var pruningBlocker = purpose == "PruneVersions" ? VersionPruningBlocker(state.Directory, state.Envelope) : null;
        if (pruningBlocker is not null) allowed = false;
        return new(Wire.Hash(inspection.DatabaseSha256 + inspection.WalSha256 + state.Hash + purpose + destination), purpose, allowed,
            Wire.Encode(inspection) + "\n隔离标记：" + string.Join(",", markers) + (purpose == "Repair" ? "\n仅相同冻结发布的程序修复：原责任/标记保留，不改账、不激活、不启动；装配层必须核对相同源码。" : "\n程序切换不回滚数据库；未决请求须原发布核对。") +
            (pruningBlocker is null ? "" : "\n" + pruningBlocker), state.Hash, destination)
        {
            OperatorSummary = pruningBlocker ?? (!inspection.ResponsibilitiesSettled ?
                    purpose == "Uninstall" ? "仍有未完成或结果未确认的请求。卸载只移除程序，原记录和责任保留，仍须按原记录核对。" : "仍有未完成或结果未确认的请求。请先按原记录处理，所有版本和数据保留。" :
                    markers.Length > 0 ? "仍有恢复或存储保护状态，原记录保留；程序移除不会解除这些保护。" : "原记录检查完成，业务数据和身份保留。")
        };
    }
    string? VersionPruningBlocker(string current, ConfigurationRevision<ParcelConfiguration>? configuration)
    {
        if (configuration is not { Pending: null, Status: "Effective", Confirmation.Required: false })
            return "当前配置尚未确认生效，不能清理原版本。";
        return OtherRootBlocker(current);
    }
    // A current settled DB is not evidence about a previous station/mode: another root
    // might still own frozen requests, so version cleanup and permanent deletion both stop.
    string? OtherRootBlocker(string current)
    {
        var count = 0;
        foreach (var mode in Directory.EnumerateDirectories(launch.DataRoot))
        {
            RecoveryFiles.RequireOrdinaryAncestors(mode);
            if (++count > 1024) return "历史根超过核对预算，所有版本和数据保留。";
            foreach (var station in Directory.EnumerateDirectories(mode))
            {
                RecoveryFiles.RequireOrdinaryAncestors(station);
                if (++count > 1024) return "历史根超过核对预算，所有版本和数据保留。";
                var area = Path.Combine(station, definition.Id); RecoveryFiles.RequireOrdinaryAncestors(area);
                if (Directory.Exists(area) && !Path.GetFullPath(area).Equals(Path.GetFullPath(current), OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal) &&
                    Directory.EnumerateFileSystemEntries(area).Any())
                    return "存在其他站或模式的原业务根，不能由当前已结状态证明其原实现和记录不再被引用；所有版本和数据保留。";
            }
        }
        return null;
    }
    static async Task<T> ObserveMaintenance<T>(IProgress<MaintenanceProgress>? progress, CancellationToken token, Func<MaintenanceExecution, Task<T>> operation)
    {
        using var execution = new MaintenanceExecution(progress, token);
        try { var result = await operation(execution); execution.Complete(); return result; }
        catch (OperationCanceledException) when (execution.CancellationRequested && !execution.Committing)
        { throw new MaintenanceCancelledException("维护已在提交前取消；原数据保留，准备生成的文件须核对后保管。"); }
        finally { execution.Finish(); }
    }
    public Task<StartupChangePreview> PlanChangeAsync(string purpose, string? backupDestination)
        => PlanChangeAsync(purpose, backupDestination, null, CancellationToken.None);
    public Task<StartupChangePreview> PlanChangeAsync(string purpose, string? backupDestination, IProgress<MaintenanceProgress>? progress, CancellationToken token)
        => ObserveMaintenance(progress, token, e => PlanChangeAsync(purpose, backupDestination, e));
    public Task<StartupChangePreview> PlanChangeAsync(string purpose, string? backupDestination, MaintenanceExecution execution)
    {
        execution.Checkpoint(); execution.Report(MaintenanceStage.Checking);
        Authorize(); var state = ReadState();
        using var owner = Directory.Exists(state.Directory) ? new ResourceLease(state.Directory, ["application-owner"]) : null;
        if (ReadState().Hash != state.Hash) throw new InvalidOperationException("配置在取得所有权时变化");
        var database = Path.Combine(state.Directory, definition.Id + ".db");
        Authorize(); execution.Checkpoint();
        return Task.FromResult(Preview(purpose, backupDestination, state, File.Exists(database) ? database : null, execution));
    }
    public Task<StartupChangePreview> ExecuteChangeAsync(string expectedPlan, string purpose, string backupDestination, Func<Task>? change)
        => ExecuteChangeAsync(expectedPlan, purpose, backupDestination, change, null);
    public async Task<StartupChangePreview> ExecuteChangeAsync(string expectedPlan, string purpose, string backupDestination, Func<Task>? change, MaintenanceExecution? execution)
    {
        execution?.Checkpoint(); execution?.Report(MaintenanceStage.Checking);
        Authorize(); var state = ReadState();
        using var owner = new ResourceLease(state.Directory, ["application-owner"]);
        if (ReadState().Hash != state.Hash) throw new InvalidOperationException("配置在取得所有权时变化");
        var database = Path.Combine(state.Directory, definition.Id + ".db");
        var preview = Preview(purpose, backupDestination, state, File.Exists(database) ? database : null, execution);
        if (preview.Identity != expectedPlan || !preview.Allowed) throw new InvalidOperationException("维护计划已变化或原责任未清；重新检查，不能切换发布");
        Authorize(); execution?.Checkpoint();
        if (change is not null) await change(); // Same application owner spans inspection and deployment commit.
        return preview;
    }
}
