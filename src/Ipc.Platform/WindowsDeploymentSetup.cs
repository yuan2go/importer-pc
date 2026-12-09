using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace Ipc.Platform;

public sealed record WindowsDeploymentRequest(string MediaRoot, string ApplicationId, string SourceCommit,
    string RuntimeAccountSid, string DataRoot, string ConfigurationSource, RunMode Mode,
    string? TrustFile, string? TrustSha256, Dictionary<string, string> Packages, bool RepairSeed = false,
    Dictionary<string, string>? ConfigurationHashes = null, string? ProgramRoot = null, string? ExpectedRegistrationHash = null,
    string? ChangePlanIdentity = null, string? BackupDestination = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] DeploymentShortcutOptions? Shortcuts = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? OperationId = null)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public DesktopRecoveryOptions? Recovery { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool CleanOverwrite { get; init; }
}

public static partial class WindowsDeploymentSetup
{
    public static string MachineRoot => WindowsStoragePaths.MachineRoot;
    public static string Registration(string application) => Path.Combine(MachineRoot, "deployments", application + ".json");
    public static DeploymentLocation? Current(string application)
    {
        var file = Registration(application);
        try { _ = File.GetAttributes(file); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
        MachineRuntimePolicy.RequireProtectedEvidence(file);
        var current = Wire.Decode<DeploymentLocation>(File.ReadAllText(file));
        if (current.ApplicationId != application) throw new InvalidDataException("Existing deployment identity differs");
        if (ProductDeploymentCatalog.Find(application)?.UsesStrictWindowsStorage == true)
        {
            InstallationIdentity.RequireDataRoot(current.DataRoot);
            InstallationIdentity.RequireProgramRoot(current.ReleaseRoot);
            InstallationIdentity.RequireIndependentPath(current.ConfigurationDirectory);
        }
        return current;
    }
    [SupportedOSPlatform("windows")]
    public static void PreviewDataAccess(string dataRoot, string runtimeSid)
    {
        InstallationIdentity.RequireDataRoot(dataRoot);
        RequireDataStorage(dataRoot);
        var data = Path.GetFullPath(dataRoot);
        if (!Directory.Exists(data)) return; // Creation uses an explicit runtime-Modify ACL.
        var acl = new DirectoryInfo(data).GetAccessControl(); var granted = false;
        foreach (FileSystemAccessRule rule in acl.GetAccessRules(true, true, typeof(SecurityIdentifier)))
        {
            var sid = ((SecurityIdentifier)rule.IdentityReference).Value;
            if ((rule.PropagationFlags & PropagationFlags.InheritOnly) != 0) continue;
            if (rule.AccessControlType == AccessControlType.Deny && (sid is "S-1-1-0" or "S-1-5-11" || sid == runtimeSid))
                throw new UnauthorizedAccessException("原数据目录含指定账户/公共主体的拒绝规则；保留原ACL，由现场维护核对实际令牌");
            if (rule.AccessControlType == AccessControlType.Allow && sid == runtimeSid && (rule.FileSystemRights & FileSystemRights.Modify) == FileSystemRights.Modify) granted = true;
        }
        if (!granted) throw new UnauthorizedAccessException("不能静态证明指定非提权账户可修改原数据目录；请检查运行账户的目录权限：" + data);
        var systemRights = (FileSystemRights)0;
        foreach (FileSystemAccessRule rule in acl.GetAccessRules(true, true, typeof(SecurityIdentifier)))
        {
            if ((rule.PropagationFlags & PropagationFlags.InheritOnly) != 0) continue;
            var subject = ((SecurityIdentifier)rule.IdentityReference).Value;
            if (subject is not ("S-1-5-18" or "S-1-5-32-544" or "S-1-1-0" or "S-1-5-11")) continue;
            if (rule.AccessControlType == AccessControlType.Deny && (rule.FileSystemRights & FileSystemRights.Modify) != 0)
                throw new UnauthorizedAccessException("数据目录拒绝 SYSTEM 维护账户的访问；保留原 ACL，核对该拒绝规则后再安装：" + data);
            if (rule.AccessControlType == AccessControlType.Allow) systemRights |= rule.FileSystemRights;
        }
        if ((systemRights & FileSystemRights.Modify) != FileSystemRights.Modify)
            throw new UnauthorizedAccessException("SYSTEM 维护账户缺少数据目录权限，请检查 ACL：" + data);
    }
    [SupportedOSPlatform("windows")]
    public static void PrepareRestoreDataRoot(string dataRoot)
    {
        MachineRuntimePolicy.RequireExtensionInstallerAuthority();
        var policyFile = Path.Combine(MachineRoot, "runtime-policy.json"); MachineRuntimePolicy.RequireProtectedEvidence(policyFile);
        var sid = new SecurityIdentifier(Wire.Decode<MachineRuntimePolicy>(File.ReadAllText(policyFile)).RuntimeAccountSid);
        PreviewDataAccess(dataRoot, sid.Value);
        if (!Directory.Exists(dataRoot)) new DirectoryInfo(dataRoot).Create(MachineRuntimeSetup.DirectoryAcl(sid, FileSystemRights.Modify));
        PreviewDataAccess(dataRoot, sid.Value);
    }
    internal static void RequireInstallationVersion(ApplicationRelease candidate, string previousReleaseFile)
    {
        if (ProductDeploymentCatalog.Find(candidate.ApplicationId)?.MissingReleaseRepairVersion is { } repairVersion && !File.Exists(previousReleaseFile))
        {
            if (candidate.BusinessVersion != repairVersion) throw new InvalidDataException("修复安装须使用当前 1.0.0 完整安装包。");
            return;
        }
        ReleaseVersionPolicy.RequireForward(candidate, Wire.Decode<ApplicationRelease>(File.ReadAllText(previousReleaseFile)));
    }
    [SupportedOSPlatform("windows")]
    public static DeploymentLocation Install(WindowsDeploymentRequest request, Action<WindowsDeploymentRequest> validateConfiguration,
        Action<DeploymentLocation> createShortcuts, Action<WindowsInstallationStage>? progress = null)
        => Install(request, validateConfiguration, createShortcuts, progress, null);
    [SupportedOSPlatform("windows")]
    public static DeploymentLocation Install(WindowsDeploymentRequest request, Action<WindowsDeploymentRequest> validateConfiguration,
        Action<DeploymentLocation> createShortcuts, Action<WindowsInstallationStage>? progress, MaintenanceExecution? execution)
        => Install(request, validateConfiguration, createShortcuts, progress, execution, null);
    [SupportedOSPlatform("windows")]
    public static DeploymentLocation Install(WindowsDeploymentRequest request, Action<WindowsDeploymentRequest> validateConfiguration,
        Action<DeploymentLocation> createShortcuts, Action<WindowsInstallationStage>? progress, MaintenanceExecution? execution,
        Action<WindowsCameraRuntimeOutcome[]>? reportCameraRuntime, Action<DeploymentLocation>? removeShortcuts = null)
    {
        var installed = InstallCore(request, validateConfiguration, createShortcuts, progress, execution, reportCameraRuntime, removeShortcuts);
        if (installed.PreviousDeployment is not null) PruneOldVersions(request.ApplicationId);
        return installed;
    }

    [SupportedOSPlatform("windows")]
    static DeploymentLocation InstallCore(WindowsDeploymentRequest request, Action<WindowsDeploymentRequest> validateConfiguration,
        Action<DeploymentLocation> createShortcuts, Action<WindowsInstallationStage>? progress, MaintenanceExecution? execution,
        Action<WindowsCameraRuntimeOutcome[]>? reportCameraRuntime, Action<DeploymentLocation>? removeShortcuts)
    {
        execution?.Checkpoint(); execution?.Report(MaintenanceStage.Checking);
        MachineRuntimePolicy.RequireExtensionInstallerAuthority();
        RequireCurrentInstallationRequest(request);
        if (request.TrustFile is not null || request.TrustSha256 is not null || request.Packages is not { Count: 0 })
            throw new InvalidDataException("已移除外部动态插件加载，请使用内置驱动和组件模块。");
        var profile = ProductDeploymentCatalog.Find(request.ApplicationId);
        if (profile?.UsesStrictWindowsStorage == true) ApplicationRootOwnership.RequireWindowsStorage(request.DataRoot, request.ProgramRoot);
        if (request.CleanOverwrite && (profile?.UsesStrictWindowsStorage != true || request.RepairSeed || removeShortcuts is null))
            throw new ArgumentException("全新覆盖安装须使用当前完整安装包和清理入口，不能与修复同时执行。");
        request.Recovery?.Validate();
        var media = DeploymentMedia.Inspect(request.MediaRoot, request.ApplicationId, execution?.Token ?? CancellationToken.None);
        if (media.SourceCommit != request.SourceCommit) throw new InvalidDataException("Selected media changed");
        RecoverySecurityPolicy.RequireRelease(DeploymentMedia.ConsoleDirectory(media.Root));
        validateConfiguration(request);
        var sourceFiles = ConfigurationFiles(request.ConfigurationSource);
        if (request.ConfigurationHashes is null || !sourceFiles.Select(Path.GetFileName).Order().SequenceEqual(request.ConfigurationHashes.Keys.Order()) ||
            sourceFiles.Any(path => !request.ConfigurationHashes.TryGetValue(Path.GetFileName(path), out var hash) || Wire.FileHash(path) != hash))
            throw new InvalidDataException("Selected seed configuration changed after review; read and review it again");
        if (request.CleanOverwrite && !MatchesPackagedSeed(media, request.ConfigurationHashes))
            throw new InvalidDataException("全新覆盖安装须使用安装包内置的初始配置。");
        var sid = new SecurityIdentifier(request.RuntimeAccountSid);
        if (!sid.IsAccountSid() && request.RuntimeAccountSid != MachineRuntimePolicy.SharedUsersSid) throw new InvalidDataException("Choose an existing Windows account");
        _ = sid.Translate(typeof(NTAccount));
        var data = Path.GetFullPath(request.DataRoot); DeploymentPaths.RequireOrdinaryAncestors(data);
        PreviewInstallationDataAccess(data, request.RuntimeAccountSid, request.CleanOverwrite);
        var vendor = TrustedProgramRoots.Normalize(request.ProgramRoot ?? TrustedProgramRoots.Default, data);
        if (data.StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Data must be outside Program Files");
        var observed = Current(request.ApplicationId);
        using var programUse = profile?.UsesProgramUseLock == true ? DeploymentProgramUse.Maintain(observed) : null;
        if (execution is { Committing: false }) execution.BeginCommit(MaintenanceStage.InstallingMachine);
        else execution?.Report(MaintenanceStage.InstallingMachine);
        var existingAccount = request.CleanOverwrite ? ReadCleanOverwriteRuntimeAccount() : null;
        MachineRuntimeSetup.InstallForAccount(existingAccount ?? request.RuntimeAccountSid);
        var changingAccount = existingAccount is not null && existingAccount != request.RuntimeAccountSid;
        using var rootOwnership = profile?.UsesStrictWindowsStorage == true
            ? new StoppedApplicationOwnership(MachineRuntimePolicy.InstallerLeaseRoot(""), request.ApplicationId,
                request.CleanOverwrite ? observed?.DataRoot ?? data : data, execution?.Token ?? default,
                request.CleanOverwrite ? data : null)
            : null;
        ProtectedDirectory(Path.Combine(MachineRoot, "deployments"), sid);
        using var setup = new FileStream(Path.Combine(MachineRoot, "deployments", request.ApplicationId + ".lease"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var before = Current(request.ApplicationId);
        if (request.CleanOverwrite && Wire.Encode(before) != Wire.Encode(observed))
            throw new InvalidOperationException("安装登记已变化，请重新检查安装选项。");
        if (MatchInstalledRequest(request, before) is { } completed)
        {
            _ = DeploymentMedia.Inspect(completed.ReleaseRoot, request.ApplicationId);
            createShortcuts(completed);
            ProjectInstalledApplication(completed);
            return completed;
        }
        // A partial permanent deletion must never become an empty working station.
        if (!request.CleanOverwrite && before?.LifecycleState is ("Purging" or "PartiallyPurged"))
            throw new InvalidOperationException("本站数据永久删除尚未完成，不能安装；请先核对并继续原次删除。");
        if (!request.CleanOverwrite && before is { LifecycleState: "Installed" })
        {
            var candidateRelease = Wire.Decode<ApplicationRelease>(File.ReadAllText(Path.Combine(DeploymentMedia.ConsoleDirectory(media.Root), "application-release.json")));
            RequireInstallationVersion(candidateRelease, Path.Combine(DeploymentMedia.ConsoleDirectory(before.ReleaseRoot), "application-release.json"));
        }
        if ((before is null ? null : Wire.FileHash(Registration(request.ApplicationId))) != request.ExpectedRegistrationHash)
            throw new InvalidOperationException("部署登记在计划审阅后变化；重新审阅，不覆盖并行安装");
        if (!request.CleanOverwrite && before is not null && (!string.Equals(Path.GetFullPath(before.DataRoot), data, StringComparison.OrdinalIgnoreCase) || before.RuntimeAccountSid != request.RuntimeAccountSid))
            throw new InvalidDataException("升级保留原账户和数据根；位置/账户迁移须走完整恢复流程");
        using var otherDeployments = request.CleanOverwrite ? AcquireOtherPurgeDeployments(request.ApplicationId, MachineRoot) : null;
        var config = request.RepairSeed ? Path.Combine(MachineRoot, "configuration", request.ApplicationId + "-" + Wire.Id()) :
            (request.CleanOverwrite ? null : before?.ConfigurationDirectory) ?? Path.Combine(MachineRoot, "configuration", request.ApplicationId);
        var cleanRoots = request.CleanOverwrite ? PlanCleanOverwrite(request, before, vendor, data, config, changingAccount) : [];
        TrustedProgramRoots.Approve(vendor, data, sid);
        ProtectedDirectory(Path.Combine(vendor, "releases"), sid);
        var requiredBytes = checked(media.Files.Keys.Sum(n => new FileInfo(Path.Combine(media.Root, n)).Length) + 67108864);
        if (new DriveInfo(Path.GetPathRoot(vendor)!).AvailableFreeSpace < requiredBytes) throw new IOException("程序目标卷空间不足");
        var releaseRoot = Path.Combine(vendor, "releases", request.ApplicationId + "-" + media.SourceCommit[..12] + "-" + Wire.Id());
        try
        {
            progress?.Invoke(WindowsInstallationStage.CopyingFiles);
            media.CopyTo(releaseRoot, root => ProtectedDirectory(root, sid), file => new FileInfo(file).SetAccessControl(MachineRuntimeSetup.FileAcl(sid, FileSystemRights.ReadAndExecute)));
            var cameraRuntime = SmVcRuntimeSetup.Ensure(media, releaseRoot, progress);
            reportCameraRuntime?.Invoke(cameraRuntime);
            progress?.Invoke(WindowsInstallationStage.PreparingConfiguration);
            ProtectedDirectory(Path.Combine(MachineRoot, "configuration"), sid);
            if (request.CleanOverwrite)
            {
                rootOwnership!.ReleaseStationLeases();
                ClearForCleanOverwrite(before, cleanRoots, removeShortcuts!);
                before = null;
                if (changingAccount) SwitchCleanOverwriteRuntimeAccount(sid, vendor, request.ApplicationId);
            }
            if (!File.Exists(Path.Combine(config, "business.json")))
            {
                // Publish a complete seed directory once; upgrades retain it byte for byte.
                var temporary = config + "." + Wire.Id() + ".new"; ProtectedDirectory(temporary, sid);
                foreach (var source in sourceFiles)
                {
                    var target = Path.Combine(temporary, Path.GetFileName(source)); File.Copy(source, target, false);
                    new FileInfo(target).SetAccessControl(MachineRuntimeSetup.FileAcl(sid));
                    if (Wire.FileHash(target) != request.ConfigurationHashes[Path.GetFileName(source)]) throw new InvalidDataException("Configuration source changed while copying");
                }
                if (!Directory.Exists(config)) Directory.Move(temporary, config);
                else
                {
                    MachineRuntimePolicy.RequireProtectedAcl(new DirectoryInfo(config), null);
                    foreach (var staged in Directory.GetFiles(temporary))
                    {
                        var target = Path.Combine(config, Path.GetFileName(staged));
                        if (File.Exists(target)) File.Delete(staged); // Retain every existing configuration file.
                        else File.Move(staged, target);
                    }
                    Directory.Delete(temporary);
                }
                validateConfiguration(request with { ConfigurationSource = config });
            }
            else { MachineRuntimePolicy.RequireProtectedEvidence(Path.Combine(config, "business.json")); validateConfiguration(request with { ConfigurationSource = config }); }

            if (request.CleanOverwrite && Directory.Exists(data))
                throw new IOException("全新覆盖安装的数据目录在清理后重新出现：" + data);
            if (!Directory.Exists(data)) new DirectoryInfo(data).Create(MachineRuntimeSetup.DirectoryAcl(sid, FileSystemRights.Modify));
            progress?.Invoke(WindowsInstallationStage.InstallingComponents);
            var location = new DeploymentLocation(request.ApplicationId, media.SourceCommit, releaseRoot, config, data, request.RuntimeAccountSid,
                DeploymentPlanIdentity: Wire.Hash(Wire.Encode(request)), Shortcuts: request.Shortcuts)
            { Recovery = request.Recovery ?? before?.Recovery ?? (profile?.UsesRecoveryEntry == true ? new() : null) };
            var previous = before is not { LifecycleState: "Installed" } ? null :
                before.SourceCommit == location.SourceCommit ? before.PreviousDeployment : before;
            location = location with
            {
                PreviousDeployment = previous is null ? null : previous with { InstallationOperationId = null, PreviousDeployment = null }
            };
            location = CacheMaintenance(location, media, sid);
            // Older peer installations read the shared registration with strict JSON keys.
            WriteProtected(Path.Combine(releaseRoot, "deployment-location.json"), location with { InstallationOperationId = request.OperationId }, sid);
            MachineRuntimePolicy.RequireProtectedApplicationInstaller(DeploymentMedia.ConsoleDirectory(releaseRoot), ["Ipc.Assembly.exe", "Ipc.Assembly.dll", "Ipc.Platform.dll"]);
            progress?.Invoke(WindowsInstallationStage.PreparingManagementPassword);
            if (profile?.UsesProtectedManagementPassword == true) LocalManagementMode.Provision(data);
            progress?.Invoke(WindowsInstallationStage.CommittingInstallation);
            WriteProtected(Registration(request.ApplicationId), location, sid); // Sole authoritative deployment commit.
            // Stable desktop entry is a repairable projection of the committed deployment.
            // No failed pre-commit installation can switch the user's existing entry.
            progress?.Invoke(WindowsInstallationStage.CreatingShortcuts);
            createShortcuts(location);
            // ARP is a repairable projection. A crash here is recovered from this
            // registration, never by choosing a registry value as a second authority.
            progress?.Invoke(WindowsInstallationStage.RegisteringApplication);
            ProjectInstalledApplication(location);
            if (before is not null && profile?.UsesProtectedManagementPassword == true) RemoveLegacyManagementService(data);
            return location;
        }
        catch (Exception error)
        {
            if (Current(request.ApplicationId)?.ReleaseRoot == releaseRoot)
                throw new InstallationOutcomeUnknownException("程序已安装，请检查快捷方式和系统入口。", error);
            if (request.CleanOverwrite)
            {
                try
                {
                    var staged = SafeDirectoryRemover.Inspect(releaseRoot, [releaseRoot]);
                    foreach (var path in SafeDirectoryRemover.Remove(staged))
                        System.Diagnostics.Trace.TraceWarning("Could not remove staged installation file: {0}", path);
                }
                catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException or InvalidDataException)
                { System.Diagnostics.Trace.TraceWarning("Could not remove staged installation at {0}: {1}", releaseRoot, cleanup.Message); }
            }
            throw;
        }
    }

    public static void RequireCurrentInstallationRequest(WindowsDeploymentRequest request)
    {
        if (!IsInstallationOperationId(request.OperationId) || request.Shortcuts is null)
            throw new InvalidDataException("部署须包含操作标识和快捷方式选择。");
    }

    public static bool IsInstallationOperationId(string? value) => value is not null &&
        (ExtensionSchema.IsId(value) || Guid.TryParseExact(value, "N", out var id) && id != Guid.Empty && id.ToString("N") == value);

    internal static DeploymentLocation? MatchInstalledRequest(WindowsDeploymentRequest request, DeploymentLocation? current) =>
        current is { LifecycleState: "Installed" } &&
        current.ApplicationId == request.ApplicationId && current.SourceCommit == request.SourceCommit &&
        current.DeploymentPlanIdentity == Wire.Hash(Wire.Encode(request)) ? current : null;

    [SupportedOSPlatform("windows")]
    public static bool MatchesInstalledOperation(DeploymentLocation location, string operationId)
    {
        if (location.LifecycleState != "Installed" || !ExtensionSchema.IsHash(location.DeploymentPlanIdentity)) return false;
        var file = Path.Combine(location.ReleaseRoot, "deployment-location.json");
        try
        {
            MachineRuntimePolicy.RequireProtectedEvidence(file);
            if (new FileInfo(file).Length > 4 * 1024 * 1024) throw new InvalidDataException("版本描述文件超出读取预算。");
            var descriptor = Wire.Decode<DeploymentLocation>(File.ReadAllText(file));
            return descriptor.ApplicationId == location.ApplicationId && descriptor.SourceCommit == location.SourceCommit &&
                descriptor.ReleaseRoot == location.ReleaseRoot && descriptor.DeploymentPlanIdentity == location.DeploymentPlanIdentity &&
                descriptor.InstallationOperationId == operationId;
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return false; }
    }

    public static DeploymentLocation? ReadInstalledResult(WindowsDeploymentRequest request)
    {
        RequireCurrentInstallationRequest(request);
        if (!ExtensionSchema.IsId(request.ApplicationId)) throw new ArgumentException("Invalid application ID");
        try
        {
            using var guard = new FileStream(Path.Combine(MachineRoot, "deployments", request.ApplicationId + ".lease"),
                FileMode.Open, FileAccess.Read, FileShare.None);
            return MatchInstalledRequest(request, Current(request.ApplicationId));
        }
        catch (FileNotFoundException) when (Current(request.ApplicationId) is null) { return null; }
        catch (DirectoryNotFoundException) when (Current(request.ApplicationId) is null) { return null; }
    }

    [SupportedOSPlatform("windows")]
    static void WriteProtected<T>(string path, T value, SecurityIdentifier sid, bool overwrite = true)
        => WriteProtectedBytes(path, System.Text.Encoding.UTF8.GetBytes(Wire.Encode(value)), sid, overwrite);
    [SupportedOSPlatform("windows")]
    static void WriteProtectedBytes(string path, byte[] bytes, SecurityIdentifier sid, bool overwrite = true)
    {
        DeploymentPaths.RequireOrdinaryAncestors(path);
        var temporary = path + "." + Wire.Id() + ".new";
        using (var output = new FileInfo(temporary).Create(FileMode.CreateNew, FileSystemRights.FullControl, FileShare.None, 4096, FileOptions.WriteThrough, MachineRuntimeSetup.FileAcl(sid)))
        { output.Write(bytes); output.Flush(true); }
        File.Move(temporary, path, overwrite);
    }
    [SupportedOSPlatform("windows")]
    static void RemoveLegacyManagementService(string dataRoot)
    {
        var key = Wire.Hash(WindowsStoragePaths.CanonicalDirectory(dataRoot).TrimEnd(Path.DirectorySeparatorChar).ToUpperInvariant())[..24];
        foreach (var command in new[] { "stop", "delete" })
        {
            var info = new System.Diagnostics.ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "sc.exe"))
            { UseShellExecute = false, CreateNoWindow = true };
            info.ArgumentList.Add(command);
            info.ArgumentList.Add("ImporterPc.Administrator." + key);
            try
            {
                using var process = System.Diagnostics.Process.Start(info);
                if (process is not null && (!process.WaitForExit(3000) || process.ExitCode is not (0 or 1060 or 1062 or 1072)))
                    System.Diagnostics.Trace.TraceWarning("Legacy management service cleanup {0} incomplete for {1}", command, key);
            }
            catch (System.ComponentModel.Win32Exception error) { System.Diagnostics.Trace.TraceWarning("{0}", error.Message); }
        }
    }

    public static string[] ConfigurationFiles(string root)
    {
        root = Path.GetFullPath(root); DeploymentPaths.RequireOrdinaryAncestors(root);
        var files = Directory.GetFiles(root);
        if (!files.Any(f => Path.GetFileName(f) == "business.json") || files.Length > 128 || Directory.GetDirectories(root).Length != 0)
            throw new InvalidDataException("Choose a flat Application configuration directory containing business.json");
        foreach (var path in files)
        {
            DeploymentPaths.RequireOrdinaryAncestors(path);
            if (!path.EndsWith(".json", StringComparison.OrdinalIgnoreCase) || new FileInfo(path).Length > 4 * 1024 * 1024 || Path.GetFileName(path) == "extension-store.json")
                throw new InvalidDataException("Configuration contains unapproved file or portable extension overrides: " + path);
        }
        return files;
    }
    [SupportedOSPlatform("windows")]
    static void ProtectedDirectory(string path, SecurityIdentifier sid)
    {
        DeploymentPaths.RequireOrdinaryAncestors(path);
        if (Directory.Exists(path)) { MachineRuntimePolicy.RequireProtectedAcl(new DirectoryInfo(path), null); return; }
        new DirectoryInfo(path).Create(MachineRuntimeSetup.DirectoryAcl(sid, FileSystemRights.ReadAndExecute));
        MachineRuntimePolicy.RequireProtectedAcl(new DirectoryInfo(path), null);
    }
}
