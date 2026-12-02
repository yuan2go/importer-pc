using Ipc.Platform;

namespace Ipc.Assembly;

public static partial class ParcelStartupServices
{
    public static Task<WindowsRemovalReceipt> UninstallAsync(string expectedHash, bool deleteData,
        IProgress<MaintenanceProgress>? progress, CancellationToken token)
        => UninstallAsync(expectedHash, deleteData, progress, token, null);

    public static async Task<WindowsRemovalReceipt> UninstallAsync(string expectedHash, bool deleteData,
        IProgress<MaintenanceProgress>? progress, CancellationToken token, DeploymentMedia? media)
    {
        var current = WindowsDeploymentSetup.Current(ApplicationId) ?? throw new InvalidDataException("未找到安装信息。");
        var deployment = media is null ? null : new WindowsDeploymentRequest(media.Root, ApplicationId, media.SourceCommit,
            current.RuntimeAccountSid, current.DataRoot, current.ConfigurationDirectory, RunMode.Simulation, null, null, []);
        return Wire.Decode<WindowsRemovalReceipt>(await ElevateAsync(new(media is null ? "SimpleUninstall" : "MediaUninstall",
            ExpectedHash: expectedHash, Deployment: deployment) { DeleteData = deleteData }, maintenanceProgress: progress, cancellationToken: token)
            ?? throw new InstallationOutcomeUnknownException("请重新读取卸载结果。"));
    }

    public static WindowsRemovalReceipt InspectUninstall() => WindowsDeploymentSetup.InspectRemoval(ApplicationId);

    static WindowsRemovalReceipt SimpleUninstallCore(StartupMaintenanceRequest request, MaintenanceExecution? execution)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        return WindowsDeploymentSetup.Uninstall(ApplicationId, request.ExpectedHash!, request.DeleteData, RemoveShortcuts, execution);
    }
}
