using Ipc.Presentation.Wpf;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Automation;
using Ipc.Application.Contracts;
using Ipc.Assembly;
using Ipc.Platform;

namespace Ipc.Desktop;

sealed class StartupRollbackWindow : StartupWorkflowWindow
{
    readonly IManagementMode authority;
    readonly TextBox evidence = new() { IsReadOnly = true, TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, MinHeight = 140 };
    readonly Button plan, execute, inspect, repair;
    StartupRollbackReview? reviewed;
    DeploymentRollbackReceipt? receipt;
    string? originalOperation;
    internal Func<string, string, IProgress<MaintenanceProgress>?, CancellationToken, Task<StartupRollbackReview>> ReviewRollback { get; set; } = ParcelStartupServices.ReviewRollbackAsync;
    internal Func<StartupRollbackReview, string, IProgress<MaintenanceProgress>?, CancellationToken, Task<DeploymentRollbackReceipt>> ExecuteRollback { get; set; } = ParcelStartupServices.RollbackAsync;
    internal Func<string, bool, IProgress<MaintenanceProgress>?, CancellationToken, Task<DeploymentRollbackReceipt>> InspectRollback { get; set; } = ParcelStartupServices.InspectRollbackAsync;
    internal Func<string?> LastOperation { get; set; } = () => WindowsDeploymentSetup.RollbackOperationToInspect(ParcelStartupServices.ApplicationId);
    internal Func<string> RegistrationHash { get; set; } = () => Wire.FileHash(WindowsDeploymentSetup.Registration(ParcelStartupServices.ApplicationId));

    public StartupRollbackWindow(IManagementMode authority, string dataRoot) : base(UiText.Get("Maintenance.RollbackPrevious"), applicationId: Ipc.Assembly.ParcelStartupServices.ApplicationId)
    {
        this.authority = authority;
        Width = 780; Height = 590; MinHeight = 420;
        WorkflowHeading.Text = UiText.Get("Maintenance.RollbackPrevious");
        Note(UiText.Get("Maintenance.RollbackHelp"));
        Body.Children.Add(evidence);
        plan = Action(UiText.Get("Maintenance.CheckRollback"), async () =>
        {
            await RequireAuthority();
            reviewed = await RunMaintenance("检查上一部署及原运行责任，不切换程序。",
                (progress, token) => ReviewRollback(RegistrationHash(), "", progress, token), readOnly: true);
            receipt = null; originalOperation = null;
            var deployment = reviewed.Deployment;
            evidence.Text = Describe(deployment) + "\n运行责任：" + reviewed.Business?.OperatorSummary;
            Message(deployment.Allowed && reviewed.Business?.Allowed == true ? "检查通过。请核对当前和目标构建后明确回滚。" : "尚不能回滚，原程序和数据保留，请查看检查结果。");
        });
        execute = Action(UiText.Get("Maintenance.RollbackPrevious"), async () =>
        {
            await RequireAuthority();
            var review = reviewed ?? throw new InvalidOperationException("先检查回滚条件。");
            if (!review.Deployment.Allowed || review.Business?.Allowed != true)
                throw new InvalidOperationException("当前条件无法回退，请重新检查。");
            originalOperation = review.Deployment.OperationId;
            receipt = await RunMaintenance("正在切换到已核验的上一部署。",
                (progress, token) => ExecuteRollback(review, "", progress, token));
            ShowReceipt();
        });
        inspect = Action(UiText.Get("Setup.CheckRollback"), async () => await InspectOriginal(false), readOnly: true);
        repair = Action("修复原系统入口", async () => await InspectOriginal(true), readOnly: true);
        var close = Action(UiText.Get("Common.Close"), () => { Busy = false; Close(); return Task.CompletedTask; }, readOnly: true);
        close.IsCancel = true;
        foreach (var (button, name) in new[] { (plan, "Review"), (execute, "Execute"), (inspect, "Inspect"), (repair, "Repair"), (close, "Close") })
            AutomationProperties.SetAutomationId(button, "Rollback." + name);
        UpdateActions();
        Loaded += async (_, _) => await Run(async () =>
        {
            await RequireAuthority();
            originalOperation = LastOperation();
            if (originalOperation is not null) await InspectOriginal(false);
            else Message(UiText.Get("Maintenance.RollbackReady"));
        });
    }
    async Task RequireAuthority()
    {
        if (!(await authority.ManagementModeStatusAsync()).Authorized) throw new UnauthorizedAccessException("管理授权已结束，请关闭本窗口后重新授权。原回滚记录保留。");
    }
    async Task InspectOriginal(bool repairOriginal)
    {
        await RequireAuthority();
        if (originalOperation is null) throw new InvalidOperationException("没有可核对的原回滚。");
        if (repairOriginal)
        {
            var observed = await InspectRollback(originalOperation, false, null, default);
            if (observed.Status is not ("CommittedNeedsSystemRepair" or "NotCommitted")) throw new InvalidOperationException("原回滚状态已变化，请先核对结果。");
            ResolveKnownMaintenanceOutcome();
        }
        receipt = await RunMaintenance(UiText.Get(repairOriginal ? "Setup.RepairRollbackEntry" : "Setup.ReadRollbackResult"),
            (progress, token) => InspectRollback(originalOperation, repairOriginal, progress, token), readOnly: !repairOriginal);
        if (receipt.Status is "Completed" or "NotCommitted" or "CommittedNeedsSystemRepair" or "SupersededByRemoval") ResolveKnownMaintenanceOutcome();
        ShowReceipt();
    }
    void ShowReceipt()
    {
        if (receipt is null) return;
        var originalPlan = receipt.Plan ?? reviewed?.Deployment;
        evidence.Text = (originalPlan is null ? "" : Describe(originalPlan) + "\n\n") + "原操作：" + receipt.OperationId + "\n" + receipt.Detail + "\n回执：" + receipt.OperationFile;
        Message(receipt.Detail);
        if (!UnknownOutcome) HideCompletedMaintenanceProgress();
    }
    static string Describe(DeploymentRollbackPlan plan) => "原当前部署：" + plan.CurrentVersion + "\n" + plan.Current.SourceCommit +
        "\n原目标部署：" + (plan.TargetVersion ?? "不可用") + "\n" + plan.Target?.SourceCommit + "\n\n程序检查：" + plan.Reason;
    void UpdateActions()
    {
        if (plan is null) return; // Field callback can run while constructing the form.
        var ready = reviewed is { Deployment.Allowed: true, Business.Allowed: true };
        var originalClosed = receipt?.Status is "Completed" or "SupersededByRemoval" || receipt?.ClosedWithoutCommit == true;
        plan.Visibility = (!ready || originalClosed) && !UnknownOutcome && receipt?.Status is not ("CommittedNeedsSystemRepair" or "Unknown") ? Visibility.Visible : Visibility.Collapsed;
        execute.Visibility = ready && originalOperation is null && receipt is null && !UnknownOutcome ? Visibility.Visible : Visibility.Collapsed;
        inspect.Visibility = originalOperation is not null ? Visibility.Visible : Visibility.Collapsed;
        repair.Visibility = receipt?.Status == "CommittedNeedsSystemRepair" || receipt is { Status: "NotCommitted", ClosedWithoutCommit: false } ? Visibility.Visible : Visibility.Collapsed;
        repair.Content = receipt?.Status == "NotCommitted" ? "结束原次回滚" : "修复原系统入口";
        foreach (var button in new[] { plan, execute, inspect, repair })
        {
            button.SetResourceReference(StyleProperty, button == repair && repair.Visibility == Visibility.Visible || button == execute && execute.Visibility == Visibility.Visible || button == plan && plan.Visibility == Visibility.Visible ? "Primary" : typeof(Button));
            button.IsDefault = false; // No program switch or repair from default Enter.
        }
    }
    protected override void OperationCompleted() => UpdateActions();
}
