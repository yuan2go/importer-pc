using Ipc.Application.Contracts;
using Ipc.Platform;

namespace Ipc.Assembly;

public static partial class ParcelStartupServices
{
    public static Task<int> RunQuietAsync(string[] args, string? mediaRoot = null)
        => WindowsQuietDeployment.RunAsync(ApplicationId, args, command => ExecuteQuietCommand(command,
            DeploymentMedia.Inspect(mediaRoot ?? throw new ArgumentException("安装或修复须使用完整安装包。"), ApplicationId)));

    static async Task<(int Code, object Result)> ExecuteQuietCommand(InstallerCommandLine command, DeploymentMedia media)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        var installed = WindowsDeploymentSetup.Current(ApplicationId);
        if (command.Action == "Repair" && installed is not { LifecycleState: "Installed" })
            throw new ArgumentException("未安装时不能选择修复。");
        var data = (command.CleanOverwrite ? command.DataRoot ?? installed?.DataRoot : installed?.DataRoot ?? command.DataRoot)
            ?? InstallationIdentity.DefaultDataRoot;
        if (command.DataRoot is not null && !Path.GetFullPath(command.DataRoot).Equals(Path.GetFullPath(data), StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("更新保留原数据根。");
        var program = installed is null ? InstallationIdentity.DefaultProgramRoot : Path.GetDirectoryName(Path.GetDirectoryName(installed.ReleaseRoot))!;
        ApplicationRootOwnership.RequireWindowsStorage(data, program);
        if (installed is { LifecycleState: "Installed" } && installed.SourceCommit == media.SourceCommit &&
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(data)).Equals(
                Path.TrimEndingDirectorySeparator(installed.DataRoot), StringComparison.OrdinalIgnoreCase) &&
            WindowsDeploymentSetup.MatchesInstalledOperation(installed, command.OperationId) &&
            DeploymentMedia.InventoryIdentity(DeploymentMedia.Inspect(installed.ReleaseRoot, ApplicationId)) == DeploymentMedia.InventoryIdentity(media))
        {
            WindowsDeploymentSetup.RepairSystemRegistration(ApplicationId, Wire.FileHash(WindowsDeploymentSetup.Registration(ApplicationId)), value => { if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException(); CreateShortcuts(value, value.PreviousDeployment); });
            return (0, new { Status = "AlreadyInstalled", Location = installed });
        }
        var seed = Path.Combine(Path.GetTempPath(), "ipc-quiet-seed-" + Wire.Id());
        try
        {
            var prepared = PrepareInstallationConfiguration(installed, seed, data, command.CleanOverwrite ? media : null);
            var account = installed?.RuntimeAccountSid ?? MachineRuntimePolicy.SharedUsersSid;
            var plan = Review(media, account, data, prepared, null, [], false, program, default, command.CleanOverwrite) with
            {
                OperationId = command.OperationId,
                Shortcuts = installed?.Shortcuts is { } shortcuts
                    ? shortcuts with { AutoStart = DeploymentShortcuts.ReadAutoStart(installed, DeploymentShortcuts.CurrentUserStartupDirectory()) }
                    : new(true, true)
            };
            var cameraRuntime = await ExecuteBatchInstall(plan).ConfigureAwait(false);
            return (0, new { Status = "Completed", Location = WindowsDeploymentSetup.Current(ApplicationId), CameraRuntime = cameraRuntime });
        }
        finally
        {
            if (Directory.Exists(seed))
            {
                DeploymentPaths.RequireOrdinaryAncestors(seed);
                File.Delete(Path.Combine(seed, "business.json"));
                Directory.Delete(seed);
            }
        }
    }
}
