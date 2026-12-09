using System.Runtime.Versioning;
using System.Security.Principal;

namespace Ipc.Platform;

public sealed record DeploymentRollbackPlan(string Identity, string ExpectedRegistrationHash,
    DeploymentLocation Current, DeploymentLocation? Target, bool Allowed, string Reason,
    string? CurrentVersion = null, string? TargetVersion = null);

public static partial class WindowsDeploymentSetup
{
    internal static (ApplicationRelease Release, DeploymentRuntimeCompatibility Compatibility) RuntimeCompatibility(string directory)
    {
        var releaseFile = Path.Combine(directory, "application-release.json");
        DeploymentPaths.RequireOrdinaryAncestors(releaseFile);
        if (new FileInfo(releaseFile).Length > 4 * 1024 * 1024) throw new InvalidDataException("版本声明超出读取预算。");
        var release = Wire.Decode<ApplicationRelease>(File.ReadAllText(releaseFile));
        RecoverySecurityPolicy.RequireRelease(directory);
        if (!release.Files.TryGetValue(DeploymentRuntimeCompatibility.FileName, out var hash))
            throw new InvalidDataException("此版本没有可核验的回退兼容声明。");
        var path = Path.Combine(directory, DeploymentRuntimeCompatibility.FileName);
        DeploymentPaths.RequireOrdinaryAncestors(path);
        if (new FileInfo(path).Length > 65536 || Wire.FileHash(path) != hash) throw new InvalidDataException("回退兼容声明已变化。");
        var compatibility = Wire.Decode<DeploymentRuntimeCompatibility>(File.ReadAllText(path));
        compatibility.Validate(release);
        return (release, compatibility);
    }

    [SupportedOSPlatform("windows")]
    public static DeploymentRollbackPlan PlanRollback(string application)
    {
        if (!ExtensionSchema.IsId(application)) throw new ArgumentException("Invalid application ID");
        using var lease = new FileStream(Path.Combine(MachineRoot, "deployments", application + ".lease"),
            FileMode.Open, FileAccess.Read, FileShare.None);
        return PlanRollbackCore(application);
    }

    [SupportedOSPlatform("windows")]
    static DeploymentRollbackPlan PlanRollbackCore(string application)
    {
        var current = Current(application) ?? throw new InvalidDataException("没有可核验的当前安装。");
        var beforeHash = Wire.FileHash(Registration(application));
        var target = current.PreviousDeployment;
        DeploymentRollbackPlan Denied(string reason) => new("", beforeHash, current, target, false, reason);
        if (current.LifecycleState != "Installed" || target is null) return Denied("没有可用的上一版本。");
        try
        {
            RequireInstalledReady(current);
            if (target.ApplicationId != application || target.LifecycleState != "Installed" || target.RuntimeAccountSid != current.RuntimeAccountSid ||
                !Path.GetFullPath(target.DataRoot).Equals(Path.GetFullPath(current.DataRoot), StringComparison.OrdinalIgnoreCase) ||
                Path.GetFullPath(target.ReleaseRoot).Equals(Path.GetFullPath(current.ReleaseRoot), StringComparison.OrdinalIgnoreCase))
                return Denied("上一版本不属于本站安装。");
            InstallationIdentity.RequireProgramRoot(target.ReleaseRoot);
            _ = TrustedProgramRoots.RequireBoundary(target.ReleaseRoot);
            var targetMedia = DeploymentMedia.Inspect(target.ReleaseRoot, application);
            var cache = RequireMaintenanceCache(target);
            var cachedMedia = DeploymentMedia.Inspect(cache, application);
            var targetIdentity = DeploymentMedia.InventoryIdentity(targetMedia);
            if (targetMedia.SourceCommit != target.SourceCommit || cachedMedia.SourceCommit != target.SourceCommit ||
                targetIdentity != DeploymentMedia.InventoryIdentity(cachedMedia))
                return Denied("上一版本的程序与维护库存不一致。");
            var json = File.ReadAllText(target.InventoryFile!);
            _ = ValidateInstalledInventory(target, json);
            using (var inventory = System.Text.Json.JsonDocument.Parse(json))
            {
                var expected = inventory.RootElement.GetProperty("Files");
                if (targetMedia.Files.Count != expected.EnumerateObject().Count() ||
                    targetMedia.Files.Any(f => !expected.TryGetProperty(f.Key, out var value) || !string.Equals(value.GetString(), f.Value, StringComparison.OrdinalIgnoreCase)))
                    return Denied("上一版本文件与安装清单不一致。");
            }
            var currentConsole = DeploymentMedia.ConsoleDirectory(current.ReleaseRoot);
            var targetConsole = DeploymentMedia.ConsoleDirectory(target.ReleaseRoot);
            var left = RuntimeCompatibility(currentConsole);
            var right = RuntimeCompatibility(targetConsole);
            var currentIsShared = Path.GetFileName(currentConsole) == "desktop";
            var targetIsShared = Path.GetFileName(targetConsole) == "desktop";
            var currentDesktop = currentIsShared ? left : RuntimeCompatibility(Path.Combine(current.ReleaseRoot, "desktop"));
            var targetDesktop = targetIsShared ? right : RuntimeCompatibility(Path.Combine(target.ReleaseRoot, "desktop"));
            if ((left.Compatibility with { DependencyInventorySha256 = "" }) != (currentDesktop.Compatibility with { DependencyInventorySha256 = "" }) ||
                (right.Compatibility with { DependencyInventorySha256 = "" }) != (targetDesktop.Compatibility with { DependencyInventorySha256 = "" }))
                return Denied("桌面与维护程序的兼容声明不一致。");
            var targetCompatibility = right.Compatibility;
            var targetDesktopCompatibility = targetDesktop.Compatibility;
            if (currentIsShared != targetIsShared && (currentIsShared
                ? DeploymentRuntimeCompatibility.MatchesSharedWindowsLayout(left.Release, right.Release, targetDesktop.Release)
                : DeploymentRuntimeCompatibility.MatchesSharedWindowsLayout(right.Release, left.Release, currentDesktop.Release)))
            {
                targetCompatibility = targetCompatibility with { DependencyInventorySha256 = left.Compatibility.DependencyInventorySha256 };
                targetDesktopCompatibility = targetDesktopCompatibility with { DependencyInventorySha256 = currentDesktop.Compatibility.DependencyInventorySha256 };
            }
            var reason = DeploymentRuntimeCompatibility.Incompatibility(left.Compatibility, targetCompatibility) ??
                DeploymentRuntimeCompatibility.Incompatibility(currentDesktop.Compatibility, targetDesktopCompatibility);
            if (reason is not null) return Denied(reason);
            if (!RollbackVersionAllowed(application, left.Release, right.Release))
                return Denied("上一构建不符合版本回退要求。");
            var identity = Wire.Hash(Wire.Encode(new { beforeHash, target.ReleaseRoot, targetIdentity }));
            return new(identity, beforeHash, current, target, true, "", left.Release.BusinessVersion, right.Release.BusinessVersion);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or
            System.Text.Json.JsonException or InvalidOperationException)
        { return Denied(WindowsInstallationError.Safe(error.Message)); }
    }

    internal static bool RollbackVersionAllowed(string application, ApplicationRelease current, ApplicationRelease target) =>
        ProductDeploymentCatalog.Find(application)?.AllowsSameVersionRollback(current.BusinessVersion!, target.BusinessVersion!) == true
            ? current.SourceCommit != target.SourceCommit
            : ReleaseVersionPolicy.Compare(target.BusinessVersion!, current.BusinessVersion!) < 0;

    [SupportedOSPlatform("windows")]
    public static DeploymentLocation Rollback(DeploymentRollbackPlan reviewed,
        Action<DeploymentLocation> projectShortcuts, MaintenanceExecution? execution = null)
    {
        MachineRuntimePolicy.RequireExtensionInstallerAuthority();
        var application = reviewed.Current.ApplicationId;
        if (!ExtensionSchema.IsId(application)) throw new ArgumentException("Invalid application ID");
        var observed = Current(application) ?? throw new InvalidDataException("安装登记缺失。");
        var profile = ProductDeploymentCatalog.Find(application);
        using var programUse = profile?.UsesProgramUseLock == true ? DeploymentProgramUse.Maintain(observed) : null;
        using var ownership = profile?.UsesStrictWindowsStorage == true
            ? new StoppedApplicationOwnership(MachineRuntimePolicy.InstallerLeaseRoot(""), application, observed.DataRoot, execution?.Token ?? default) : null;
        using var lease = new FileStream(Path.Combine(MachineRoot, "deployments", application + ".lease"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var actual = PlanRollbackCore(application);
        if (Wire.Encode(actual.Current) != Wire.Encode(observed) || !actual.Allowed || actual.Identity != reviewed.Identity || actual.Target is not { } target)
            throw new InvalidOperationException("安装登记或上一版本已变化，请重新打开回退窗口。");

        var after = target with
        {
            ConfigurationDirectory = actual.Current.ConfigurationDirectory,
            MaintenanceOperation = actual.Current.MaintenanceOperation,
            Shortcuts = actual.Current.Shortcuts is { } options
                ? options with { AutoStart = DeploymentShortcuts.ReadAutoStart(actual.Current, DeploymentShortcuts.CurrentUserStartupDirectory()) } : null,
            Recovery = actual.Current.Recovery,
            PreviousDeployment = actual.Current with { PreviousDeployment = null },
            LifecycleOperation = null,
            DeploymentPlanIdentity = actual.Identity
        };
        execution?.BeginCommit(MaintenanceStage.RepairingSystem);
        WriteProtected(Registration(application), after, new SecurityIdentifier(after.RuntimeAccountSid));
        try { projectShortcuts(after); ProjectInstalledApplication(after); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or System.Runtime.InteropServices.COMException)
        { throw new InstallationOutcomeUnknownException("程序版本已切换。请运行安装修复以刷新快捷方式。", error); }
        System.Diagnostics.Trace.TraceInformation("Deployment {0} returned to {1}", application, after.SourceCommit);
        return after;
    }

    public static void RequireInstalledReady(DeploymentLocation location)
    {
        if (location.LifecycleState != "Installed") throw new InvalidOperationException("当前程序已卸载。");
    }
}
