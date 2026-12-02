using System.Runtime.Versioning;
using System.Security.Principal;
using System.Text;

namespace Ipc.Platform;

public sealed record DeploymentRestoreCommit(string Status, string OperationId, DeploymentLocation Previous,
    DeploymentLocation Next, string HandoffSha256, string? SupervisionLedgerSha256, string OriginalSeedBase64, string RestoredSeed)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? CredentialMigrationIdentity { get; init; }
}

public static partial class WindowsDeploymentSetup
{
    static string RestoreCommitFile(string app, string id)
    {
        if (!ExtensionSchema.IsId(app) || !Guid.TryParseExact(id, "N", out var parsed) || parsed == Guid.Empty || parsed.ToString("N") != id)
            throw new InvalidDataException("恢复登记标识无效。");
        return Path.Combine(MachineRoot, "deployments", app + ".migration-" + id + ".json");
    }
    static DeploymentRestoreCommit ReadRestoreCommit(string app, string id)
    {
        var file = RestoreCommitFile(app, id); MachineRuntimePolicy.RequireProtectedEvidence(file);
        if (new FileInfo(file).Length > 4 * 1024 * 1024) throw new InvalidDataException("恢复接管记录超过预算。");
        var record = Wire.Decode<DeploymentRestoreCommit>(File.ReadAllText(file));
        ValidateRestoreCommit(record, app, file); return record;
    }
    internal static void ValidateRestoreCommit(DeploymentRestoreCommit record, string app, string file)
    {
        if (record.Status is not ("Prepared" or "CompletedIsolated") || record.OperationId is null || record.Previous is null || record.Next is null ||
            file != RestoreCommitFile(app, record.OperationId) || record.Previous.ApplicationId != app || record.Next.ApplicationId != app ||
            record.Next.MaintenanceOperation != file || record.Next.RestoreHandoffHash != record.HandoffSha256 || !ExtensionSchema.IsHash(record.HandoffSha256) ||
            record.Next.ReleaseRoot != record.Previous.ReleaseRoot || record.Next.ConfigurationDirectory != record.Previous.ConfigurationDirectory ||
            record.Next.RuntimeAccountSid != record.Previous.RuntimeAccountSid || record.Next.DataRoot == record.Previous.DataRoot ||
            string.IsNullOrWhiteSpace(record.RestoredSeed))
            throw new InvalidDataException("原恢复接管记录身份冲突，保留原件。");
        _ = Convert.FromBase64String(record.OriginalSeedBase64);
    }
    internal static string RestoreCommitState(DeploymentRestoreCommit record, DeploymentLocation? current)
        => Wire.Encode(current) == Wire.Encode(record.Next) ? record.Status == "CompletedIsolated" ? "AdoptedIsolated" : "ProjectionPending"
            : Wire.Encode(current) == Wire.Encode(record.Previous) ? "HandoffPrepared" : "Superseded";

    public static string? RestoreCommitStatus(string app, string id)
    {
        if (!File.Exists(RestoreCommitFile(app, id))) return null;
        var record = ReadRestoreCommit(app, id); var current = Current(app);
        return current is not null && RestoreDataReady(current, record) ? "AdoptedIsolated" : RestoreCommitState(record, current);
    }

    static void RequireRestoreReady(DeploymentLocation location)
    {
        var file = location.MaintenanceOperation;
        var prefix = location.ApplicationId + ".migration-";
        if (file is null || !Path.GetFileName(file).StartsWith(prefix, StringComparison.Ordinal)) return;
        var id = Path.GetFileNameWithoutExtension(file)[prefix.Length..];
        if (file != RestoreCommitFile(location.ApplicationId, id)) throw new InvalidDataException("原恢复提交范围不一致，保持隔离。");
        RequireRestoreReady(location, ReadRestoreCommit(location.ApplicationId, id));
    }
    internal static void RequireRestoreReady(DeploymentLocation location, DeploymentRestoreCommit record)
    {
        if (!RestoreDataReady(location, record))
            throw new InstallationOutcomeUnknownException("恢复登记存在，但原提交及系统入口未核对完成；从离线维护读取原恢复，不启动业务。");
    }
    static bool RestoreDataReady(DeploymentLocation location, DeploymentRestoreCommit record) =>
        location.LifecycleState == "Installed" && record.Status == "CompletedIsolated" && record.Next.DataRoot == location.DataRoot &&
        record.HandoffSha256 == location.RestoreHandoffHash && record.Next.ApplicationId == location.ApplicationId && record.Next.RuntimeAccountSid == location.RuntimeAccountSid;

    internal static bool RestoreBlocksAnotherOperation(DeploymentRestoreCommit record, DeploymentLocation? current, string? continuingOperation)
        => record.Status == "Prepared" && record.OperationId != continuingOperation && RestoreCommitState(record, current) != "Superseded";

    static void RequireNoUnresolvedRestore(string app, string? continuingOperation = null)
    {
        var directory = Path.Combine(MachineRoot, "deployments");
        if (!Directory.Exists(directory)) return;
        var files = Directory.EnumerateFiles(directory, app + ".migration-*.json").Take(129).ToArray();
        if (files.Length > 128) throw new InvalidDataException("恢复接管记录超过核对预算。");
        var current = Current(app);
        foreach (var file in files)
        {
            var id = Path.GetFileNameWithoutExtension(file)[(app.Length + ".migration-".Length)..];
            var record = ReadRestoreCommit(app, id);
            if (RestoreBlocksAnotherOperation(record, current, continuingOperation))
                throw new InstallationOutcomeUnknownException("原恢复接管尚未收口，请在离线维护读取原恢复并修复入口；不重新安装或启动。");
        }
    }
}
