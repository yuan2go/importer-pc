using System.Text.Json;

namespace Ipc.Platform;

public sealed record DeploymentPurgedRestoreSource(DeploymentLocation Retired, string ReceiptFile, string ReceiptSha256,
    string SourceDirectory, string ConfigurationSha256, string MachineOriginSha256, string DatabaseSha256, string? WalSha256);

public static partial class WindowsDeploymentSetup
{
    // Read-only evidence for stations restored before database restore was retired.
    sealed record LegacyPurgePlan(string Identity, string OperationId, string ApplicationId, string ExpectedRegistrationHash, bool Allowed, DeploymentVersionFiles[] Delete);
    sealed record LegacyPurgeRecord(int SchemaVersion, LegacyPurgePlan Plan, string Status, string[] Remaining);
    internal static DeploymentPurgedRestoreSource ProjectPurgedRestoreSource(DeploymentLocation retired, string path, string json, string receiptHash,
        string sourceDirectory, string configurationHash, string originHash, string? machineRoot = null)
    {
        var record = Wire.Decode<LegacyPurgeRecord>(json);
        if (ProductDeploymentCatalog.Find(retired.ApplicationId)?.RequiresRestoreHandoff != true || retired.LifecycleState != "Purged" || record.Status != "Purged" || record.Remaining.Length != 0 ||
            record.Plan.Identity != Wire.Hash(Wire.Encode(new { record.Plan.ApplicationId, operation = record.Plan.OperationId, registrationHash = record.Plan.ExpectedRegistrationHash, delete = record.Plan.Delete })) ||
            record.SchemaVersion != 2 || !record.Plan.Allowed || record.Plan.ApplicationId != retired.ApplicationId ||
            retired.MaintenanceOperation != path || Path.GetFileName(path) != retired.ApplicationId + ".purge-" + record.Plan.OperationId + ".json" ||
            !record.Plan.Delete.Select(area => Path.GetFullPath(area.Root)).Order(StringComparer.OrdinalIgnoreCase)
                .SequenceEqual(DataPurgeRoots(retired, machineRoot ?? MachineRoot).Order(StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase) ||
            !ExtensionSchema.IsHash(receiptHash))
            throw new InvalidDataException("来源数据删除没有明确终态，不能代替原机退役证据。");
        sourceDirectory = Path.GetFullPath(sourceDirectory);
        if (!TrustedProgramRoots.Contains(retired.DataRoot, sourceDirectory) || sourceDirectory == Path.GetFullPath(retired.DataRoot) || Path.GetFileName(sourceDirectory) != retired.ApplicationId)
            throw new InvalidDataException("备份来源不属于原数据清理范围。");
        var area = record.Plan.Delete.Single(a => Path.GetFullPath(a.Root) == Path.GetFullPath(retired.DataRoot));
        var prefix = Path.GetRelativePath(retired.DataRoot, sourceDirectory).Replace(Path.DirectorySeparatorChar, '/') + "/";
        if (!area.Files.TryGetValue(prefix + "configuration.json", out var config) || config != configurationHash ||
            !area.Files.TryGetValue(prefix + "machine-origin.bin", out var origin) || origin != originHash ||
            !area.Files.TryGetValue(prefix + retired.ApplicationId + ".db", out var database) || !ExtensionSchema.IsHash(database))
            throw new InvalidDataException("备份配置或原机器身份与受保护清理库存不一致，保持隔离。");
        area.Files.TryGetValue(prefix + retired.ApplicationId + ".db-wal", out var wal);
        return new(retired, path, receiptHash, sourceDirectory, configurationHash, originHash, database, wal);
    }

    public static void VerifyPurgedRestoreSource(DeploymentPurgedRestoreSource proof)
    {
        var expectedDirectory = Path.Combine(MachineRoot, "deployments");
        if (Path.GetDirectoryName(proof.ReceiptFile) != expectedDirectory) throw new InvalidDataException("来源清理回执不在本机受保护范围。");
        MachineRuntimePolicy.RequireProtectedEvidence(proof.ReceiptFile);
        if (new FileInfo(proof.ReceiptFile).Length > 8 * 1024 * 1024 || Wire.FileHash(proof.ReceiptFile) != proof.ReceiptSha256)
            throw new InvalidDataException("原来源清理回执缺失或变化，保持隔离。");
        var actual = ProjectPurgedRestoreSource(proof.Retired, proof.ReceiptFile, File.ReadAllText(proof.ReceiptFile), proof.ReceiptSha256,
            proof.SourceDirectory, proof.ConfigurationSha256, proof.MachineOriginSha256);
        if (actual != proof) throw new InvalidDataException("恢复中的清理来源与原回执不一致。");
    }
}
