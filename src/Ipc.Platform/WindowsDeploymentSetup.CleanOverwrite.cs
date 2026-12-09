using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace Ipc.Platform;

public static partial class WindowsDeploymentSetup
{
    [SupportedOSPlatform("windows")]
    public static void PreviewInstallationDataAccess(string dataRoot, string runtimeSid, bool cleanOverwrite)
    {
        if (!cleanOverwrite) { PreviewDataAccess(dataRoot, runtimeSid); return; }
        RequireCleanDataBoundary(dataRoot);
    }

    internal static bool MatchesPackagedSeed(DeploymentMedia media, IReadOnlyDictionary<string, string> seed)
    {
        var area = media.Files.Keys.Any(name => name.StartsWith("app/", StringComparison.OrdinalIgnoreCase)) ? "app" : "desktop";
        var prefix = area + "/config/";
        var packaged = media.Files.Where(file => file.Key.StartsWith(prefix, StringComparison.Ordinal)).ToArray();
        return packaged.Length == seed.Count && packaged.All(file => seed.TryGetValue(file.Key[prefix.Length..], out var hash) &&
            string.Equals(hash, file.Value, StringComparison.OrdinalIgnoreCase));
    }

    [SupportedOSPlatform("windows")]
    static string? ReadCleanOverwriteRuntimeAccount()
    {
        var path = Path.Combine(MachineRoot, "runtime-policy.json");
        try { MachineRuntimePolicy.RequireProtectedEvidence(path); }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return null; }
        return Wire.Decode<MachineRuntimePolicy>(File.ReadAllText(path)).RuntimeAccountSid;
    }

    [SupportedOSPlatform("windows")]
    static SafeDirectoryRemover.Entry[][] PlanCleanOverwrite(WindowsDeploymentRequest request, DeploymentLocation? before,
        string vendor, string data, string config, bool changingAccount)
    {
        if (changingAccount && ProductDeploymentCatalog.KnownManagedIds
            .Any(id => id != request.ApplicationId && Current(id) is { LifecycleState: "Installed" }))
            throw new InvalidOperationException("其他安装正在使用本机运行账户，不能更改此账户。");

        var oldDataRoots = before is null ? [] : CheckOwnedDataRoots(before, MachineRoot);
        var target = new DeploymentLocation(request.ApplicationId, request.SourceCommit,
            Path.Combine(vendor, "releases", request.ApplicationId + "-new"), config, data, request.RuntimeAccountSid);
        var newDataRoots = CheckOwnedDataRoots(target, MachineRoot);
        var registeredData = before is not null && SameDirectory(before.DataRoot, data);
        if (before is not null) RequireCleanDataBoundary(before.DataRoot);
        if (!registeredData && Directory.Exists(data) && Directory.EnumerateFileSystemEntries(data).Any() &&
            !SameDirectory(data, InstallationIdentity.DefaultDataRoot) && !ContainsOnlySiteData(data, request.ApplicationId))
            throw new InvalidDataException("新数据目录含有无法归属本站的文件。请选择空目录：" + data);

        var programRoots = new List<string>();
        for (var location = before; location is not null; location = location.PreviousDeployment)
        {
            if (programRoots.Count >= 32 || location.ApplicationId != request.ApplicationId || !SameDirectory(location.DataRoot, before!.DataRoot))
                throw new InvalidDataException("原程序版本不属于本站安装登记。");
            InstallationIdentity.RequireProgramRoot(location.ReleaseRoot);
            var release = InstallationIdentity.CanonicalPath(location.ReleaseRoot);
            var trusted = TrustedProgramRoots.RequireBoundary(release);
            if (!SameDirectory(Path.GetDirectoryName(release)!, Path.Combine(trusted, "releases")) ||
                !Path.GetFileName(release).StartsWith(request.ApplicationId + "-", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("原程序目录不属于本站版本：" + release);
            programRoots.Add(release);
            if (location.MaintenanceRoot is not { } cache) continue;
            cache = InstallationIdentity.CanonicalPath(cache);
            if (!SameDirectory(Path.GetDirectoryName(cache)!, Path.Combine(MaintenanceCacheRoot, request.ApplicationId)) ||
                !Guid.TryParseExact(Path.GetFileName(cache), "N", out var id) || id == Guid.Empty)
                throw new InvalidDataException("原维护缓存不属于本站版本：" + cache);
            programRoots.Add(cache);
        }
        if (programRoots.Count != 0) RequirePruneNotExecuting(programRoots);

        var roots = programRoots.Concat(oldDataRoots).Concat(newDataRoots).Select(InstallationIdentity.CanonicalPath)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        foreach (var root in roots)
        {
            if (roots.Any(other => !string.Equals(root, other, StringComparison.OrdinalIgnoreCase) && InstallationIdentity.Overlaps(root, other)) ||
                InstallationIdentity.Overlaps(root, request.MediaRoot) || InstallationIdentity.Overlaps(root, request.ConfigurationSource) ||
                TrustedProgramRoots.Contains(root, vendor))
                throw new InvalidDataException("安装介质、程序位置或清理目录重叠，请重新检查路径：" + root);
        }
        RequireExclusivePurgeRoots(request.ApplicationId, roots, MachineRoot);
        return roots.Select(root => SafeDirectoryRemover.Inspect(root, roots)).ToArray();
    }

    static bool SameDirectory(string left, string right) =>
        string.Equals(InstallationIdentity.CanonicalPath(left), InstallationIdentity.CanonicalPath(right), StringComparison.OrdinalIgnoreCase);

    [SupportedOSPlatform("windows")]
    static void RequireCleanDataBoundary(string data)
    {
        ApplicationRootOwnership.RequireWindowsStorage(data);
        RequireDataStorage(data);
        var root = InstallationIdentity.CanonicalPath(data);
        var anchor = InstallationIdentity.CanonicalPath(WindowsStoragePaths.ProtectedAnchor!);
        var infrastructure = new[] { MachineRoot, MaintenanceCacheRoot, WindowsStoragePaths.AdministratorRoot, Path.Combine(anchor, "UserData"),
            Path.Combine(anchor, "Programs"), Path.Combine(Environment.SystemDirectory, ".."),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) };
        if (TrustedProgramRoots.Contains(root, anchor) || infrastructure.Any(path => InstallationIdentity.Overlaps(root, InstallationIdentity.CanonicalPath(path))))
            throw new InvalidDataException("全新覆盖安装只能清理独立的本站数据目录：" + data);
    }

    static bool ContainsOnlySiteData(string data, string application) =>
        Directory.EnumerateFileSystemEntries(data).All(mode =>
        {
            DeploymentPaths.RequireOrdinaryAncestors(mode);
            return Enum.GetNames<RunMode>().Contains(Path.GetFileName(mode)) && Directory.Exists(mode) &&
                Directory.EnumerateFileSystemEntries(mode).All(station =>
                {
                    DeploymentPaths.RequireOrdinaryAncestors(station);
                    var site = Path.Combine(station, application);
                    DeploymentPaths.RequireOrdinaryAncestors(site);
                    return Directory.Exists(site) && Directory.EnumerateFileSystemEntries(station).All(path => path == site);
                });
        });

    [SupportedOSPlatform("windows")]
    static void ClearForCleanOverwrite(DeploymentLocation? before, SafeDirectoryRemover.Entry[][] inspected,
        Action<DeploymentLocation> removeShortcuts)
    {
        if (before is not null)
        {
            // A failed deletion must never look like a runnable installation with an empty station.
            var detached = before with { LifecycleState = "PartiallyPurged", MaintenanceOperation = null };
            WriteProtected(Registration(before.ApplicationId), detached, new SecurityIdentifier(before.RuntimeAccountSid));
            for (var location = before; location is not null; location = location.PreviousDeployment)
                removeShortcuts(location);
            ProjectInstalledApplication(detached);
            RemoveLegacyManagementService(before.DataRoot);
        }
        foreach (var entries in inspected)
        {
            var remaining = SafeDirectoryRemover.Remove(entries);
            if (remaining.Length != 0)
                throw new IOException("全新覆盖安装已停止。请关闭占用这些路径的程序，再重新执行全新覆盖安装：" +
                    Environment.NewLine + string.Join(Environment.NewLine, remaining));
        }
    }

    [SupportedOSPlatform("windows")]
    static void SwitchCleanOverwriteRuntimeAccount(SecurityIdentifier account, string vendor, string application)
    {
        WindowsStoragePaths.PrepareForInstallation(account.Value);
        foreach (var path in new[] { WindowsStoragePaths.ProtectedAnchor!, MachineRoot,
            Path.Combine(MachineRoot, "configuration"), Path.Combine(MachineRoot, "deployments"),
            MaintenanceCacheRoot, Path.Combine(MaintenanceCacheRoot, application), vendor, Path.Combine(vendor, "releases") })
        {
            if (!Directory.Exists(path)) continue;
            DeploymentPaths.RequireOrdinaryAncestors(path);
            var directory = new DirectoryInfo(path);
            MachineRuntimePolicy.RequireProtectedAcl(directory, null);
            var acl = directory.GetAccessControl();
            acl.AddAccessRule(new(account, FileSystemRights.ReadAndExecute, InheritanceFlags.None, PropagationFlags.None, AccessControlType.Allow));
            directory.SetAccessControl(acl);
        }
        var trustedRoots = new FileInfo(Path.Combine(MachineRoot, "trusted-program-roots.json"));
        if (trustedRoots.Exists)
        {
            MachineRuntimePolicy.RequireProtectedEvidence(trustedRoots.FullName);
            trustedRoots.SetAccessControl(MachineRuntimeSetup.FileAcl(account));
        }

        // The caller still holds the application and deployment leases. Keep their
        // existing path identities while switching the designated runtime writer.
        var leases = new DirectoryInfo(MachineRuntimePolicy.InstallerLeaseRoot(""));
        var originalAcl = leases.GetAccessControl();
        leases.SetAccessControl(MachineRuntimeSetup.DirectoryAcl(account, FileSystemRights.Modify));
        try
        {
            WriteProtected(Path.Combine(MachineRoot, "runtime-policy.json"),
                new MachineRuntimePolicy(1, account.Value, leases.FullName), account);
        }
        catch
        {
            leases.SetAccessControl(originalAcl);
            throw;
        }
        _ = MachineRuntimePolicy.InstallerLeaseRoot("");
    }
}
