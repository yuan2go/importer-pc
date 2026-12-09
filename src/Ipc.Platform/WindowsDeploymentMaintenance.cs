using System.Runtime.Versioning;
using System.Security.Principal;
using Microsoft.Win32;

namespace Ipc.Platform;

public sealed record WindowsRemovalReceipt(string Status, string[] Retained, string[] RemainingFiles, string ReleaseRoot, bool DataDeleted, bool DeleteData);

public static partial class WindowsDeploymentSetup
{
    static string SystemKey(string application) => InstallationIdentity.UninstallKeyPrefix + application;
    [SupportedOSPlatform("windows")]
    static void ProjectInstalledApplication(DeploymentLocation location)
    {
        using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        if (location.LifecycleState != "Installed") { machine.DeleteSubKeyTree(SystemKey(location.ApplicationId), false); return; }
        using var key = machine.CreateSubKey(SystemKey(location.ApplicationId), true);
        var executable = DeploymentShortcuts.UninstallTarget(location);
        var displayIcon = Path.Combine(location.ReleaseRoot, "desktop", InstallationIdentity.DesktopExecutable);
        var release = Wire.Decode<ApplicationRelease>(File.ReadAllText(Path.Combine(DeploymentMedia.ConsoleDirectory(location.ReleaseRoot), "application-release.json")));
        key.SetValue("DisplayName", ProductDeploymentCatalog.Find(location.ApplicationId)?.DisplayName ?? "菜鸟供包台 · " + location.ApplicationId);
        key.SetValue("DisplayVersion", release.BusinessVersion ?? "reference");
        key.SetValue("QuietUninstallString", "\"" + executable + "\" /quiet /uninstall /norestart");
        key.SetValue("EstimatedSize", (int)Math.Min(int.MaxValue, new DirectoryInfo(location.ReleaseRoot).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length) / 1024), RegistryValueKind.DWord);
        key.SetValue("Publisher", "Importer PC reference project"); key.SetValue("InstallLocation", location.ReleaseRoot);
        key.SetValue("DisplayIcon", displayIcon); key.SetValue("UninstallString", "\"" + executable + "\" " + InstallationIdentity.UninstallArgument);
        key.DeleteValue("ModifyPath", false);
        key.SetValue("URLInfoAbout", "https://github.com/yuan2go/importer-pc"); key.SetValue("NoModify", 1, RegistryValueKind.DWord);
        key.SetValue("Comments", "卸载不创建备份，默认保留本站数据；可选择同时删除本站数据。共享驱动保留。");
        key.Flush();
    }
    [SupportedOSPlatform("windows")]
    public static void RepairSystemRegistration(string application, string expectedHash,
        Action<DeploymentLocation>? repairShortcuts = null, MaintenanceExecution? execution = null)
    {
        execution?.Checkpoint();
        MachineRuntimePolicy.RequireExtensionInstallerAuthority();
        var observed = Current(application) ?? throw new InvalidDataException("安装登记缺失。");
        using var programUse = DeploymentProgramUse.Maintain(observed);
        using var guard = new FileStream(Path.Combine(MachineRoot, "deployments", application + ".lease"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var location = Current(application) ?? throw new InvalidDataException("安装登记缺失。");
        if (location.LifecycleState != "Installed" || Wire.Encode(observed) != Wire.Encode(location) || Wire.FileHash(Registration(application)) != expectedHash)
            throw new InvalidOperationException("安装登记已变化，请重新读取。");
        _ = DeploymentMedia.Inspect(location.ReleaseRoot, application);
        execution?.BeginCommit(MaintenanceStage.RepairingSystem);
        repairShortcuts?.Invoke(location);
        ProjectInstalledApplication(location);
    }

    [SupportedOSPlatform("windows")]
    public static WindowsRemovalReceipt Uninstall(string application, string expectedHash, bool deleteData,
        Action<DeploymentLocation> removeShortcuts, MaintenanceExecution? execution = null)
    {
        if (!ExtensionSchema.IsId(application)) throw new ArgumentException("Invalid application ID");
        MachineRuntimePolicy.RequireExtensionInstallerAuthority();
        var observed = Current(application) ?? throw new InvalidDataException("未找到安装登记。");
        var profile = ProductDeploymentCatalog.Find(application);
        using var programUse = profile?.UsesProgramUseLock == true ? DeploymentProgramUse.Maintain(observed) : null;
        using var ownership = profile?.UsesStrictWindowsStorage == true
            ? new StoppedApplicationOwnership(MachineRuntimePolicy.InstallerLeaseRoot(""), application, observed.DataRoot, execution?.Token ?? default) : null;
        using var lease = new FileStream(Path.Combine(MachineRoot, "deployments", application + ".lease"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var location = Current(application) ?? throw new InvalidDataException("未找到安装登记。");
        if (Wire.Encode(observed) != Wire.Encode(location) || Wire.FileHash(Registration(application)) != expectedHash)
            throw new InvalidOperationException("安装登记已变化，请重新打开卸载。");
        if (location.PreviousDeployment is { } savedPrevious && (savedPrevious.ApplicationId != application ||
            !Path.GetFullPath(savedPrevious.DataRoot).Equals(Path.GetFullPath(location.DataRoot), StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("上一版本与本站安装目录不匹配。");
        var dataDeleted = location.LifecycleState == "Purged";
        if (!deleteData && location.LifecycleState is "Purging" or "PartiallyPurged")
            throw new InvalidOperationException("本站数据清理尚未完成，请选择同时删除本站数据继续。");

        using var otherDeployments = deleteData && !dataDeleted ? AcquireOtherPurgeDeployments(application, MachineRoot) : null;
        var dataRoots = deleteData && !dataDeleted ? CheckOwnedDataRoots(location, MachineRoot) : [];
        var dataEntries = dataRoots.Select(root => SafeDirectoryRemover.Inspect(root, dataRoots)).ToArray();
        var sid = new SecurityIdentifier(location.RuntimeAccountSid);
        execution?.BeginCommit(MaintenanceStage.RemovingProgram);
        var detached = location with
        {
            LifecycleState = dataDeleted ? "Purged" : deleteData ? "PartiallyPurged" : "RemovedDataRetained",
            MaintenanceOperation = null
        };
        if (detached != location) WriteProtected(Registration(application), detached, sid);
        var remaining = new List<string>();
        try
        {
            removeShortcuts(location);
            if (location.PreviousDeployment is { } previous) removeShortcuts(previous);
            ProjectInstalledApplication(detached);
            if (profile?.UsesProtectedManagementPassword == true) RemoveLegacyManagementService(location.DataRoot);
            if (location.PreviousDeployment is { } previousProgram) remaining.AddRange(RemoveProgramFiles(previousProgram));
            remaining.AddRange(RemoveProgramFiles(location));
            var remainingData = dataEntries.SelectMany(SafeDirectoryRemover.Remove).ToArray();
            remaining.AddRange(remainingData);
            if (dataRoots.Length != 0 && remainingData.Length == 0)
            {
                detached = detached with { LifecycleState = "Purged" };
                WriteProtected(Registration(application), detached, sid);
                dataDeleted = true;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or System.Runtime.InteropServices.COMException)
        { throw new InstallationOutcomeUnknownException("程序已停用，请重新读取安装状态后继续清理。", error); }

        return RemovalResult(detached, remaining.ToArray(), dataDeleted, deleteData);
    }

    public static WindowsRemovalReceipt InspectRemoval(string application)
    {
        if (!ExtensionSchema.IsId(application)) throw new ArgumentException("Invalid application ID");
        using var lease = new FileStream(Path.Combine(MachineRoot, "deployments", application + ".lease"), FileMode.Open, FileAccess.Read, FileShare.None);
        var location = Current(application) ?? throw new InvalidDataException("未找到安装登记。");
        var pendingData = location.LifecycleState is "Purging" or "PartiallyPurged";
        var paths = location.LifecycleState == "Installed" ? [] : ProgramRoots(location)
            .Concat(location.PreviousDeployment is { } previous ? ProgramRoots(previous) : [])
            .Concat(pendingData ? DataPurgeRoots(location, MachineRoot) : []).Where(p => Directory.Exists(p) || File.Exists(p)).ToArray();
        return RemovalResult(location, paths, location.LifecycleState == "Purged", pendingData);
    }

    static string[] ProgramRoots(DeploymentLocation location) => location.MaintenanceRoot is { } cache
        ? [location.ReleaseRoot, cache] : [location.ReleaseRoot];

    static WindowsRemovalReceipt RemovalResult(DeploymentLocation location, string[] remaining, bool deleted, bool deleteData) =>
        new(location.LifecycleState == "Installed" ? "Installed" : remaining.Length != 0 ? "Partial" : deleted ? "Purged" : "RemovedDataRetained",
            deleted ? [] : [location.DataRoot, location.ConfigurationDirectory], remaining, location.ReleaseRoot, deleted, deleteData || deleted);

    [SupportedOSPlatform("windows")]
    static string[] RemoveProgramFiles(DeploymentLocation location)
    {
        var existing = ProgramRoots(location).Where(p => Directory.Exists(p) || File.Exists(p)).ToArray();
        if (existing.Length == 0) return [];
        try
        {
            InstallationIdentity.RequireProgramRoot(location.ReleaseRoot);
            _ = TrustedProgramRoots.RequireBoundary(location.ReleaseRoot);
            RequireDetachedUninstaller(location, AppContext.BaseDirectory);
            var names = InstalledInventory(location);
            foreach (var root in existing) _ = SafeDirectoryRemover.Inspect(root, existing);
            var files = CleanRemovalInventory(location.ReleaseRoot,
                [.. names, "deployment-location.json", "deployment-retired.json"], _ => false).Remaining;
            if (location.MaintenanceRoot is not { } cache || !Directory.Exists(cache)) return files;

            // Keep the verified helper usable until the workstation and maintenance windows are closed.
            try { RequirePruneNotExecuting([cache]); }
            catch (InvalidOperationException) { return [.. files, cache]; }
            var cacheRemaining = CleanRemovalInventory(cache, names, _ => false).Remaining.Where(item => item != cache).ToArray();
            if (cacheRemaining.Length == 0 && files.Length == 0)
                cacheRemaining = CleanRemovalInventory(cache, ["installed-inventory.json"], _ => false).Remaining;
            return [.. files, .. cacheRemaining];
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException)
        {
            System.Diagnostics.Trace.TraceWarning("Installed files retained at {0}: {1}", location.ReleaseRoot, error.Message);
            return existing;
        }
    }

    internal static string[] DataPurgeRoots(DeploymentLocation location, string machineRoot)
    {
        var roots = new[] { Path.GetFullPath(location.DataRoot), Path.GetFullPath(location.ConfigurationDirectory) };
        // The installation keys its credential store by the canonical data root. Use
        // that same mapping, never a caller-supplied credential deletion path.
        return ProductDeploymentCatalog.Find(location.ApplicationId)?.UsesProtectedManagementPassword == true
            ? [.. roots, LocalManagementMode.ProtectedRoot(location.DataRoot, Path.Combine(Path.GetDirectoryName(Path.GetFullPath(machineRoot))!, "Administrators"))]
            : roots;
    }
    internal static string[] CheckOwnedDataRoots(DeploymentLocation location, string machineRoot)
    {
        var roots = DataPurgeRoots(location, machineRoot);
        machineRoot = Path.GetFullPath(machineRoot);
        foreach (var root in roots)
        {
            InstallationIdentity.RequireIndependentPath(root);
            if (Path.GetPathRoot(root) == root || TrustedProgramRoots.Contains(root, machineRoot) ||
                TrustedProgramRoots.Contains(root, Path.Combine(machineRoot, "deployments")) || TrustedProgramRoots.Contains(Path.Combine(machineRoot, "deployments"), root) ||
                TrustedProgramRoots.Contains(root, location.ReleaseRoot) || TrustedProgramRoots.Contains(location.ReleaseRoot, root))
                throw new InvalidDataException("数据目录与磁盘根、部署记录或程序目录重叠，拒绝永久删除。");
        }
        for (var i = 0; i < roots.Length; i++)
            for (var j = i + 1; j < roots.Length; j++)
                if (TrustedProgramRoots.Contains(roots[i], roots[j]) || TrustedProgramRoots.Contains(roots[j], roots[i]))
                    throw new InvalidDataException("数据、配置或管理凭据目录互相包含，拒绝永久删除。");
        RequireExclusivePurgeRoots(location.ApplicationId, roots, machineRoot);
        return roots;
    }

    // Installation also holds these primary deployment leases. Include absent
    // supported registrations so a new installation cannot appear mid-purge.
    internal static IDisposable AcquireOtherPurgeDeployments(string application, string machineRoot)
    {
        var directory = Path.Combine(machineRoot, "deployments");
        DeploymentPaths.RequireOrdinaryAncestors(directory);
        var applications = ProductDeploymentCatalog.KnownManagedIds.Concat(
            Directory.EnumerateFiles(directory, "*.json").Select(Path.GetFileNameWithoutExtension).OfType<string>().Where(name => !name.Contains('.')))
            .Where(name => name != application).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.Ordinal).Take(129).ToArray();
        if (applications.Length > 128) throw new InvalidDataException("安装登记超过核对范围，数据保留。");
        var leases = new PurgeDeploymentLeases();
        try
        {
            foreach (var name in applications)
            {
                var path = Path.Combine(directory, name + ".lease"); DeploymentPaths.RequireOrdinaryAncestors(path);
                leases.Files.Add(new(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None));
            }
            return leases;
        }
        catch { leases.Dispose(); throw; }
    }
    sealed class PurgeDeploymentLeases : IDisposable
    {
        internal readonly List<FileStream> Files = [];
        public void Dispose() { foreach (var file in Files) file.Dispose(); }
    }

    // Primary registrations have no journal suffix. Other applications may use
    // the same storage base, but that does not authorize deleting their data.
    static void RequireExclusivePurgeRoots(string application, string[] roots, string machineRoot)
    {
        var directory = Path.Combine(machineRoot, "deployments");
        if (!Directory.Exists(directory)) return;
        DeploymentPaths.RequireOrdinaryAncestors(directory);
        var files = Directory.EnumerateFiles(directory, "*.json").Where(path => !Path.GetFileNameWithoutExtension(path).Contains('.')).Take(129).ToArray();
        if (files.Length > 128) throw new InvalidDataException("安装登记超过核对范围，数据保留。");
        foreach (var file in files)
        {
            if (Path.GetFileNameWithoutExtension(file) == application) continue;
            MachineRuntimePolicy.RequireProtectedEvidence(file);
            if (new FileInfo(file).Length > 1024 * 1024) throw new InvalidDataException("其他安装登记无法核对，数据保留。");
            var other = Wire.Decode<DeploymentLocation>(File.ReadAllText(file));
            if (other.ApplicationId != Path.GetFileNameWithoutExtension(file)) throw new InvalidDataException("其他安装登记身份无法核对，数据保留。");
            for (var version = other; version is not null; version = version.PreviousDeployment)
                if (roots.Any(root => DataPurgeRoots(version, machineRoot).Concat(ProgramRoots(version)).Any(owned =>
                    InstallationIdentity.Overlaps(InstallationIdentity.CanonicalPath(root), InstallationIdentity.CanonicalPath(owned)))))
                    throw new InvalidDataException("本站目录与其他安装共用，无法单独删除本站数据。程序可卸载，数据保留，请交实施人员处理。");
        }
    }

    internal static (bool RestartRequired, string[] Remaining) CleanRemovalInventory(string root, string[] files, Func<string, bool> scheduleDelete, int fileBudget = 16384,
        IReadOnlyDictionary<string, string>? reviewedHashes = null)
    {
        root = Path.GetFullPath(root); DeploymentPaths.RequireOrdinaryAncestors(root);
        InstallationIdentity.RequireIndependentPath(root);
        if (files.Length > fileBudget || files.Any(n => !DeploymentPaths.SafePath(n)) || files.Distinct(StringComparer.OrdinalIgnoreCase).Count() != files.Length)
            throw new InvalidDataException("Unsafe removal inventory");
        if (!Directory.Exists(root))
        {
            if (File.Exists(root)) throw new InvalidDataException("Removal directory was replaced by a file");
            return (false, []); // Completed deletion/reboot, possibly before the journal's final write.
        }
        // Validate the entire fixed inventory before deleting the first file.
        foreach (var name in files)
        {
            if (!ProductValidation.IsSafeRelativeFile(root, name, out var path)) throw new InvalidDataException("Unsafe removal inventory");
            DeploymentPaths.RequireOrdinaryAncestors(path);
        }
        var restart = false; var remaining = new List<string>();
        foreach (var name in files)
        {
            if (!ProductValidation.IsSafeRelativeFile(root, name, out var path)) throw new InvalidDataException("Unsafe removal inventory");
            DeploymentPaths.RequireOrdinaryAncestors(path);
            if (!File.Exists(path)) continue;
            try
            {
                SafeDirectoryRemover.RemoveEntry(path, directory: false, reviewedHashes?[name]);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                var sharingViolation = error is IOException && (error.HResult & 0xFFFF) is 32 or 33;
                if (sharingViolation && scheduleDelete(path)) restart = true;
                remaining.Add(Path.GetRelativePath(root, path));
            }
        }
        // Only empty, inventoried directories; no recursive delete, no shared drivers,
        // no other releases, policies, data, package consumers or arbitrary extra files.
        var directories = files.Select(n => Path.GetDirectoryName(Path.Combine(root, n))!).SelectMany(p => Parents(p, root)).Append(root).Distinct(StringComparer.OrdinalIgnoreCase).OrderByDescending(p => p.Length);
        foreach (var directory in directories)
        {
            DeploymentPaths.RequireOrdinaryAncestors(directory);
            if (!Directory.Exists(directory)) continue;
            try
            {
                SafeDirectoryRemover.RemoveEntry(directory, directory: true);
            }
            catch (IOException) { if (restart && scheduleDelete(directory)) continue; remaining.Add(directory); }
        }
        return (restart, remaining.ToArray());
    }
    static IEnumerable<string> Parents(string directory, string root)
    {
        while (TrustedProgramRoots.Contains(root, directory))
        { yield return directory; if (string.Equals(Path.GetFullPath(directory), Path.GetFullPath(root), StringComparison.OrdinalIgnoreCase)) break; directory = Path.GetDirectoryName(directory)!; }
    }

}
