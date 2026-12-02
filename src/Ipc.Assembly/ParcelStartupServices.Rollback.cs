using Ipc.Platform;

namespace Ipc.Assembly;

public static partial class ParcelStartupServices
{
    public static Task<DeploymentRollbackPlan> ReviewRollbackAsync() => Task.Run(() =>
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        return WindowsDeploymentSetup.PlanRollback(ApplicationId);
    });

    public static async Task<DeploymentLocation> RollbackAsync(DeploymentRollbackPlan review,
        IProgress<MaintenanceProgress>? progress, CancellationToken token)
        => Wire.Decode<DeploymentLocation>(await ElevateAsync(new("Rollback") { RollbackPlan = review },
            maintenanceProgress: progress, cancellationToken: token) ?? throw new IOException("请重新读取当前安装版本。"));

    static string ExecuteRollbackCore(StartupMaintenanceRequest request, MaintenanceExecution? execution)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        var plan = request.RollbackPlan ?? throw new InvalidDataException("缺少上一版本信息。");
        if (plan.Current.ApplicationId != ApplicationId) throw new InvalidDataException("回退不属于本机安装。");
        return Wire.Encode(WindowsDeploymentSetup.Rollback(plan, location =>
        {
            if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
            CreateShortcuts(location, location.PreviousDeployment);
        }, execution));
    }
}
