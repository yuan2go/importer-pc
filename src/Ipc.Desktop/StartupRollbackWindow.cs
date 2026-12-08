using Ipc.Application.Contracts;
using Ipc.Application.ParcelFlow.Desktop;
using Ipc.Assembly;
using Ipc.Platform;
using Ipc.Presentation.Wpf;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace Ipc.Desktop;

sealed class StartupRollbackWindow : StartupWorkflowWindow
{
    readonly Button execute;
    DeploymentRollbackPlan? previous;

    public StartupRollbackWindow(IManagementMode authority) : base(UiText.Get("Maintenance.RollbackPrevious"), applicationId: ParcelStartupServices.ApplicationId)
    {
        Width = 620;
        Height = 410;
        WorkflowHeading.Text = UiText.Get("Maintenance.RollbackPrevious");
        Note(UiText.Get("Maintenance.RollbackHelp"));
        var builds = new TextBox { IsReadOnly = true, TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        Body.Children.Add(builds);

        execute = Action(UiText.Get("Maintenance.RollbackPrevious"), async () =>
        {
            await RequireAuthority();
            if (previous is not { Allowed: true } target) return;
            var restored = await RunMaintenance(UiText.Get("Maintenance.RollbackPrevious"),
                (progress, token) => ParcelStartupServices.RollbackAsync(target, progress, token));
            execute!.Visibility = Visibility.Collapsed;
            HideCompletedMaintenanceProgress();
            Message(UiText.Format("Maintenance.RollbackCompleted", restored.SourceCommit));
        });
        StartupAppearance.Primary(execute);
        AutomationProperties.SetAutomationId(execute, "Rollback.Execute");
        execute.IsEnabled = false;
        var close = Action(UiText.Get("Common.Close"), () => { Busy = false; Close(); return Task.CompletedTask; }, readOnly: true);
        AutomationProperties.SetAutomationId(close, "Rollback.Close");
        close.IsCancel = true;

        Loaded += (_, _) => UiAsyncGuard.Run(() => Run(async () =>
        {
            await RequireAuthority();
            previous = await ParcelStartupServices.ReviewRollbackAsync();
            builds.Text = UiText.Format("Maintenance.RollbackBuilds", previous.Current.SourceCommit, previous.Target?.SourceCommit ?? "—");
            execute.IsEnabled = previous.Allowed;
            Message(previous.Allowed ? UiText.Get("Maintenance.RollbackReady") : previous.Reason);
        }), "StartupRollbackWindow.Loaded");

        async Task RequireAuthority()
        {
            if (!(await authority.ManagementModeStatusAsync()).Authorized)
                throw new UnauthorizedAccessException(UiText.Get("Maintenance.PasswordRequiredAgain"));
        }
    }
}
