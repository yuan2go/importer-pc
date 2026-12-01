using System.Text.Json;

namespace Ipc.Platform;

public sealed record InstallationInspection(string Status, string Detail, DeploymentLocation? Location = null, string? ChangePlanIdentity = null, DeploymentLocation? Previous = null);

public static partial class WindowsDeploymentSetup
{
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    static void RequireNoUnresolvedInstallation(string application, string? operationId, bool closeUncommitted = false)
    {
        var directory = Path.Combine(MachineRoot, "deployments");
        var current = Current(application);
        var history = ReadDeploymentHistory(application);
        foreach (var file in Directory.EnumerateFiles(directory, application + ".setup-*.json"))
        {
            MachineRuntimePolicy.RequireProtectedEvidence(file);
            if (new FileInfo(file).Length > 4 * 1024 * 1024) throw new InvalidDataException("原安装记录超出预算，须先核对。");
            using var document = JsonDocument.Parse(File.ReadAllBytes(file));
            var archiveMarker = file.LastIndexOf(".json.pre-system-repair-", StringComparison.Ordinal);
            if (archiveMarker >= 0)
            {
                var originalFile = file[..(archiveMarker + 5)];
                MachineRuntimePolicy.RequireProtectedEvidence(originalFile);
                using var original = JsonDocument.Parse(File.ReadAllBytes(originalFile));
                var value = original.RootElement;
                if (value.GetProperty("Status").GetString() == "Completed" &&
                    value.TryGetProperty("SystemRepairArchive", out var archive) && archive.GetString() == file &&
                    file == originalFile + ".pre-system-repair-" + Wire.FileHash(file)[..12] + ".json" &&
                    value.GetProperty("RequestIdentity").GetString() == document.RootElement.GetProperty("RequestIdentity").GetString())
                    continue;
            }
            var status = document.RootElement.GetProperty("Status").GetString();
            if (document.RootElement.TryGetProperty("Request", out _))
            {
                var operation = Path.GetFileName(file)[(application.Length + ".setup-".Length)..^5];
                var originalRequest = ReadInstallationRequest(application, operation, document.RootElement.GetRawText());
                var inspection = ProjectInstallation(originalRequest, document.RootElement.GetRawText(), current, history);
                if (inspection.Status == "Superseded") continue;
                var change = document.RootElement.TryGetProperty("ChangePlanIdentity", out var plan) ? plan.GetString() : null;
                if (inspection.Status == "Unknown" && current?.DeploymentPlanIdentity == Wire.Hash(Wire.Encode(originalRequest with { ChangePlanIdentity = change })))
                    throw new InstallationOutcomeUnknownException("原安装与当前登记存在冲突，须先核对原结果，不能用新安装覆盖证据。");
            }
            if (closeUncommitted && CanCloseUncommittedInstallation(document.RootElement, current))
            {
                var closed = System.Text.Json.Nodes.JsonNode.Parse(document.RootElement.GetRawText())!;
                closed["Status"] = "Failed";
                closed["RecoveredFromStatus"] = status;
                closed["RecoveryReason"] = "Exclusive installation ownership confirmed the original registration was not committed";
                var policy = Wire.Decode<MachineRuntimePolicy>(File.ReadAllText(Path.Combine(MachineRoot, "runtime-policy.json")));
                WriteProtected(file, closed, new System.Security.Principal.SecurityIdentifier(policy.RuntimeAccountSid));
                continue;
            }
            if (status is not ("Completed" or "Failed"))
                throw new InstallationOutcomeUnknownException("存在尚未核对完成的原安装，请先核对该次结果，不创建新操作。");
        }
    }

    // Called only while the real installation writer lease is held. A changed
    // registration, committed target or incomplete evidence must remain unresolved.
    internal static bool CanCloseUncommittedInstallation(JsonElement journal, DeploymentLocation? current)
    {
        if (!journal.TryGetProperty("Status", out var status) || status.GetString() is not ("Prepared" or "ReadyToCommit") ||
            !journal.TryGetProperty("RequestIdentity", out var identity) || !ExtensionSchema.IsHash(identity.GetString() ?? "") ||
            !journal.TryGetProperty("Previous", out var previous)) return false;
        var targetRecord = status.GetString() == "ReadyToCommit" && journal.TryGetProperty("Location", out var location) ? location : journal;
        if (!targetRecord.TryGetProperty("ReleaseRoot", out var release) || release.GetString() is not { } target || !Path.IsPathFullyQualified(target) ||
            !targetRecord.TryGetProperty("DataRoot", out var data) || data.GetString() is not { } dataRoot || !Path.IsPathFullyQualified(dataRoot)) return false;
        if (current is not null && string.Equals(Path.GetFullPath(current.ReleaseRoot), Path.GetFullPath(target), StringComparison.OrdinalIgnoreCase)) return false;
        if (previous.ValueKind == JsonValueKind.Null) return current is null;
        if (current is null) return false;
        var original = Wire.Decode<DeploymentLocation>(previous.GetRawText());
        return string.Equals(Path.GetFullPath(current.DataRoot), Path.GetFullPath(dataRoot), StringComparison.OrdinalIgnoreCase) &&
            Wire.Encode(original) == Wire.Encode(current);
    }

    public static void RequireCurrentInstallationRequest(WindowsDeploymentRequest request)
    {
        if (request.TrustFile is not null || request.TrustSha256 is not null || request.Packages is not { Count: 0 })
            throw new InvalidDataException("已移除外部动态插件加载，请使用内置驱动和组件模块。");
        if (!IsInstallationOperationId(request.OperationId) || request.Shortcuts is null)
            throw new InvalidDataException("部署计划必须包含原操作标识和明确的快捷方式选择。");
    }
    // Wire.Id is a canonical GUID and may start with a digit; extension IDs
    // have a different grammar. Retain previously accepted safe named IDs.
    public static bool IsInstallationOperationId(string? value) => value is not null &&
        (ExtensionSchema.IsId(value) || value.Length == 32 && Guid.TryParseExact(value, "N", out var parsed) && parsed != Guid.Empty && parsed.ToString("N") == value);

    public static string InstallationOperationFile(WindowsDeploymentRequest request)
    {
        if (!ExtensionSchema.IsId(request.ApplicationId) || !IsInstallationOperationId(request.OperationId))
            throw new InvalidDataException("本次安装缺少固定操作身份；保留原记录，不能猜测或重复安装。");
        return Path.Combine(MachineRoot, "deployments", request.ApplicationId + ".setup-" + request.OperationId + ".json");
    }
    static string InstallationRequestIdentity(WindowsDeploymentRequest request) => Wire.Hash(Wire.Encode(request with { ChangePlanIdentity = null }));
    // Uses only the original protected journal and registration, never file existence as success.
    public static InstallationInspection InspectInstallation(WindowsDeploymentRequest request)
    {
        var file = InstallationOperationFile(request);
        try
        {
            using var guard = new FileStream(Path.Combine(MachineRoot, "deployments", request.ApplicationId + ".lease"), FileMode.Open, FileAccess.Read, FileShare.None);
            MachineRuntimePolicy.RequireProtectedEvidence(file);
            if (new FileInfo(file).Length > 4 * 1024 * 1024) throw new InvalidDataException("安装记录超出读取预算");
            return ProjectInstallation(request, File.ReadAllText(file), Current(request.ApplicationId), ReadDeploymentHistory(request.ApplicationId));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or JsonException or KeyNotFoundException or InvalidOperationException or ArgumentException)
        { return new("Unknown", "尚未取得可核验的原操作终态。安装记录缺失或暂时无法读取；请稍后再次核对，禁止重复提交。"); }
    }
    internal static InstallationInspection ProjectInstallation(WindowsDeploymentRequest request, string journal, DeploymentLocation? current, DeploymentTransition[]? history = null)
    {
        using var document = JsonDocument.Parse(journal); var root = document.RootElement;
        if (!root.TryGetProperty("RequestIdentity", out var identity) || identity.GetString() != InstallationRequestIdentity(request))
            return new("Unknown", "操作记录与本次审阅不匹配；保留原身份，不重新安装。");
        var state = root.GetProperty("Status").GetString();
        var plan = root.TryGetProperty("ChangePlanIdentity", out var value) ? value.GetString() : null;
        var committedIdentity = Wire.Hash(Wire.Encode(request with { ChangePlanIdentity = plan }));
        DeploymentLocation? original = null;
        if (root.TryGetProperty("Location", out var installed) && installed.ValueKind == JsonValueKind.Object)
        {
            original = Wire.Decode<DeploymentLocation>(installed.GetRawText());
            if (!InstallationLocationMatches(request, root, original, committedIdentity))
                return new("Unknown", "原安装目标与请求身份冲突，保留原件，不推断取代或完成。");
        }
        else if (history is not null)
        {
            // Some current-format failure receipts retain target paths but not
            // Location. The protected successor may still contain that exact
            // committed predecessor; never reconstruct it from directory names.
            var originals = history.Select(e => e.Previous).Where(l => l.LifecycleState == "Installed" && InstallationLocationMatches(request, root, l, committedIdentity))
                .DistinctBy(DeploymentNode).ToArray();
            if (originals.Length == 1) original = originals[0];
        }
        if (state != "Failed" && history is not null && original is not null && DeploymentPrecedes(original, current, history))
            return new("Superseded", "原安装已被后续卸载、安装或恢复接管取代；原提交证据保留，不修复或启用退役程序。", original, plan);
        if (current?.DeploymentPlanIdentity == committedIdentity &&
            (!InstallationLocationMatches(request, root, current, committedIdentity) || original is not null &&
                (!string.Equals(Path.GetFullPath(current.ReleaseRoot), Path.GetFullPath(original.ReleaseRoot), StringComparison.OrdinalIgnoreCase) ||
                 !string.Equals(Path.GetFullPath(current.ConfigurationDirectory), Path.GetFullPath(original.ConfigurationDirectory), StringComparison.OrdinalIgnoreCase))))
            return new("Unknown", "原安装身份与当前程序来源冲突；保留原记录，不能推断安装完成。");
        DeploymentLocation? Previous()
        {
            if (!root.TryGetProperty("Previous", out var previous) || previous.ValueKind == JsonValueKind.Null) return null;
            var location = Wire.Decode<DeploymentLocation>(previous.GetRawText());
            if (location.ApplicationId != request.ApplicationId || location.RuntimeAccountSid != request.RuntimeAccountSid ||
                string.IsNullOrEmpty(location.DataRoot) || !string.Equals(Path.GetFullPath(location.DataRoot), Path.GetFullPath(request.DataRoot), StringComparison.OrdinalIgnoreCase) ||
                string.IsNullOrEmpty(location.ReleaseRoot) || !Path.IsPathFullyQualified(location.ReleaseRoot) ||
                location.SourceCommit is not { Length: 40 } || location.SourceCommit.Any(c => !Uri.IsHexDigit(c)))
                throw new InvalidDataException("原安装操作的前序部署身份不一致");
            return location;
        }
        if (state is "Prepared" or "ReadyToCommit")
        {
            // The caller holds the deployment lease exclusively: this writer can no
            // longer commit behind the inspection. Registration remains the sole commit.
            if (current is { LifecycleState: "Installed" } && current.DeploymentPlanIdentity == committedIdentity)
                return new("CommittedNeedsSystemRepair", "原登记已提交，但原回执未完成。请修复原系统入口，不重新安装。", current, plan, Previous());
            if (current is null && request.ExpectedRegistrationHash is null || current is not null && Wire.Hash(Wire.Encode(current)) == request.ExpectedRegistrationHash)
                return new("NotCommitted", "已取得独占部署核对权，原登记未改变；原操作在提交前中断。原暂存文件保留，可返回选项重新审阅。");
            return new("Unknown", "原登记已由其他操作改变；请核对原记录，禁止重复提交。");
        }
        if (state == "Failed")
            return current is null && request.ExpectedRegistrationHash is null || current is not null && Wire.Hash(Wire.Encode(current)) == request.ExpectedRegistrationHash
                ? new("Failed", "原操作记录为提交前失败；数据及原登记保留。检查原记录后重新审阅。")
                : new("Unknown", "原失败记录与当前登记不一致；保留原操作，不能据此重新安装。");
        if (state is not ("Completed" or "CommittedNeedsSystemRepair")) return new("Unknown", "无法识别原操作终态；保持原身份。");
        if (current is null || current.LifecycleState != "Installed" || current.DeploymentPlanIdentity != committedIdentity)
            return new("Unknown", "原操作记录与唯一部署登记不一致；请核对，不重复提交。");
        return new(state, state == "Completed" ? "原安装回执及唯一登记已核对一致。" : "原安装登记已提交，系统入口尚需按原登记修复；不要重新安装。", current, plan, Previous());
    }

    static bool InstallationLocationMatches(WindowsDeploymentRequest request, JsonElement record, DeploymentLocation location, string committedIdentity)
    {
        if (location.ApplicationId != request.ApplicationId || location.RuntimeAccountSid != request.RuntimeAccountSid ||
            location.SourceCommit != request.SourceCommit || location.DeploymentPlanIdentity != committedIdentity ||
            !Path.GetFullPath(location.DataRoot).Equals(Path.GetFullPath(request.DataRoot), StringComparison.OrdinalIgnoreCase)) return false;
        return !record.TryGetProperty("ReleaseRoot", out var release) || release.ValueKind != JsonValueKind.String ||
            Path.GetFullPath(location.ReleaseRoot).Equals(Path.GetFullPath(release.GetString()!), StringComparison.OrdinalIgnoreCase);
    }

    public static WindowsRemovalReceipt InspectRemoval(string application)
    {
        if (!ExtensionSchema.IsId(application)) throw new InvalidDataException("无效的应用身份。");
        using var guard = new FileStream(Path.Combine(MachineRoot, "deployments", application + ".lease"), FileMode.Open, FileAccess.Read, FileShare.None);
        var location = Current(application) ?? throw new InvalidDataException("原部署登记不可读");
        if (location.LifecycleState == "Installed")
        {
            var pending = RemovalRecords(application).Where(item => item.State.Status == "Prepared").ToArray();
            if (pending.Length == 0) return new("Installed", "", [location.DataRoot, location.ConfigurationDirectory], false);
            if (pending.Length != 1) return new("Unknown", "", [location.DataRoot, location.ConfigurationDirectory], false);
            return ProjectRemoval(pending[0].State, pending[0].File, location, Wire.FileHash(Registration(application)));
        }
        var file = location.MaintenanceOperation ?? throw new InvalidDataException("退役登记缺少原卸载操作");
        MachineRuntimePolicy.RequireProtectedEvidence(file);
        if (!TrustedProgramRoots.Contains(Path.Combine(MachineRoot, "deployments"), file) || new FileInfo(file).Length > 4 * 1024 * 1024)
            throw new InvalidDataException("原卸载记录不可信");
        var plan = Wire.Decode<RemovalState>(File.ReadAllText(file)); ValidateRemovalState(plan, location);
        var receipt = ProjectRemoval(plan, file, location, Wire.FileHash(Registration(application)));
        return receipt.Status == "Unknown" ? receipt : ObserveRemoval(receipt, plan.Files);
    }
    // The journal records the original action; disk observations must never rewrite it.
    // Enumerate without following links and with a fixed budget, including unlisted
    // leftovers for visibility only. Only the original fixed inventory may be cleaned.
    internal static WindowsRemovalReceipt ObserveRemoval(WindowsRemovalReceipt recorded, string[] inventory)
    {
        if (recorded.ReleaseRoot is null || inventory.Length > 16384 || inventory.Any(n => !DeploymentPaths.SafePath(n)) ||
            inventory.Distinct(StringComparer.OrdinalIgnoreCase).Count() != inventory.Length)
            throw new InvalidDataException("原卸载清单无效，无法核对残留");
        var root = Path.GetFullPath(recorded.ReleaseRoot);
        DeploymentPaths.RequireOrdinaryAncestors(root);
        if (File.Exists(root)) throw new InvalidDataException("原程序目录已被替换为文件，无法核对残留");
        var remaining = new List<string>(); var pending = new Stack<string>();
        if (Directory.Exists(root)) pending.Push(root);
        while (pending.TryPop(out var directory))
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
            {
                if (remaining.Count >= 32768) throw new InvalidDataException("原程序目录剩余项超出核对预算；原卸载记录保留");
                DeploymentPaths.RequireOrdinaryAncestors(entry);
                var isDirectory = (File.GetAttributes(entry) & FileAttributes.Directory) != 0;
                remaining.Add(Path.GetRelativePath(root, entry) + (isDirectory ? Path.DirectorySeparatorChar.ToString() : ""));
                if (isDirectory) pending.Push(entry);
            }
        }
        var observed = remaining.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var restart = recorded.RestartRequired && inventory.Any(n => observed.Contains(n.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar)));
        var status = recorded.Status is not ("RestartRequired" or "RemovedDataRetained" or "RemovedWithRetainedFiles") ? recorded.Status
            : restart ? "RestartRequired" : remaining.Count == 0 ? "RemovedDataRetained" : "RemovedWithRetainedFiles";
        return recorded with { Status = status, RestartRequired = restart, RemainingFiles = remaining.Order(StringComparer.OrdinalIgnoreCase).ToArray() };
    }
    static void ValidateRemovalState(RemovalState plan, DeploymentLocation location)
    {
        if (plan.Location is null || plan.Files is null || plan.Location.SourceCommit is not { Length: 40 } || !plan.Location.SourceCommit.All(char.IsAsciiHexDigit) ||
            !Path.IsPathFullyQualified(plan.Location.ReleaseRoot) || !Path.IsPathFullyQualified(plan.Location.DataRoot) || !Path.IsPathFullyQualified(plan.Location.ConfigurationDirectory) ||
            plan.Location.ApplicationId != location.ApplicationId || plan.Location.ReleaseRoot != location.ReleaseRoot ||
            plan.Location.SourceCommit != location.SourceCommit || plan.Location.DataRoot != location.DataRoot || plan.Files.Length > 16384 ||
            plan.Files.Any(n => !DeploymentPaths.SafePath(n)) || plan.Files.Distinct(StringComparer.OrdinalIgnoreCase).Count() != plan.Files.Length)
            throw new InvalidDataException("Removal journal differs from authoritative registration");
    }
}
