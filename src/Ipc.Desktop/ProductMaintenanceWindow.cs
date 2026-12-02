using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Ipc.Application.Contracts;
using Ipc.Application.ParcelFlow.Desktop;
using Ipc.Assembly;
using Ipc.Platform;

namespace Ipc.Desktop;

sealed class ProductMaintenanceWindow : StartupWorkflowWindow
{
    internal Func<string> RegistrationIdentity { get; set; } = () => Wire.FileHash(WindowsDeploymentSetup.Registration(ParcelStartupServices.ApplicationId));
    internal Func<string> RegistrationScope { get; set; } = () =>
    {
        var current = WindowsDeploymentSetup.Current(ParcelStartupServices.ApplicationId) ?? throw new InvalidDataException(UiText.Get("Uninstall.Missing"));
        return Wire.Hash(Wire.Encode(current with { LifecycleState = "", MaintenanceOperation = null }));
    };
    internal Func<string, bool, IProgress<MaintenanceProgress>?, CancellationToken, Task<WindowsRemovalReceipt>> ExecuteUninstall { get; set; } = ParcelStartupServices.UninstallAsync;
    internal Func<WindowsRemovalReceipt> InspectUninstall { get; set; } = ParcelStartupServices.InspectUninstall;
    readonly RadioButton keepData = new() { Content = UiText.Get("Uninstall.KeepData"), GroupName = "StationData", IsChecked = true, MinHeight = 44 };
    readonly RadioButton deleteData = new() { Content = UiText.Get("Uninstall.DeleteData"), GroupName = "StationData", MinHeight = 44 };
    string? originalRegistration;
    string? originalScope;

    // Installer cleanup uses the protected installation inventory, not new media.
    internal ProductMaintenanceWindow(DeploymentMedia media) : this()
        => ExecuteUninstall = (hash, delete, progress, token) => ParcelStartupServices.UninstallAsync(hash, delete, progress, token, media);
    public ProductMaintenanceWindow() : base(UiText.Get("Uninstall.WindowTitle"), applicationId: Ipc.Assembly.ParcelStartupServices.ApplicationId)
    {
        Width = 680; Height = 420; MinHeight = 380;
        RenderOptions();
        Loaded += (_, _) =>
        {
            try { originalScope ??= RegistrationScope(); originalRegistration ??= RegistrationIdentity(); }
            catch (Exception error) { OperationFailed(error); }
        };
    }

    void RenderOptions()
    {
        Title = UiText.Get("Uninstall.WindowTitle"); WorkflowHeading.Text = UiText.Get("Uninstall.Heading");
        Body.Children.Clear(); Actions.Children.Clear(); SessionActions.Children.Clear();
        Body.Children.Add(keepData);
        var retained = new TextBlock { Text = UiText.Get("Uninstall.KeepDetail"), FontSize = UiTypography.Label, TextWrapping = TextWrapping.Wrap, Margin = new(24, 0, 0, 16) };
        retained.SetResourceReference(TextBlock.ForegroundProperty, "Muted"); Body.Children.Add(retained);
        Body.Children.Add(deleteData);
        var warning = new TextBlock { Text = UiText.Get("Uninstall.DeleteDetail"), FontSize = UiTypography.Label, TextWrapping = TextWrapping.Wrap, Margin = new(24, 0, 0, 8) };
        warning.SetResourceReference(TextBlock.ForegroundProperty, "Warning"); Body.Children.Add(warning);
        // An unknown outcome routes this same action to inspection below. Only
        // RunMaintenance may start an actual uninstall after that guard clears.
        var uninstall = Action(UiText.Get("Uninstall.Action"), Uninstall, readOnly: true);
        AutomationProperties.SetAutomationId(uninstall, "Uninstall.Execute");
        CloseAction(UiText.Get("Common.Cancel"));
        Message(UiText.Get("Uninstall.CloseFirst"));
    }

    async Task Uninstall()
    {
        if (UnknownOutcome) { await InspectResult(); return; }
        RequireOriginalScope();
        var hash = RegistrationIdentity();
        if (originalRegistration is null || originalRegistration != hash)
            throw new InvalidOperationException(UiText.Get("Uninstall.RecordChanged"));
        var deletionRequested = deleteData.IsChecked == true;
        var context = deletionRequested ? UiText.Get("Uninstall.DeletePreview") : UiText.Get("Uninstall.KeepPreview");
        var result = await RunMaintenance(context, (progress, token) => ExecuteUninstall(hash, deletionRequested, progress, token));
        // The operation itself changes registration. A verified result may retry
        // that retired installation; an unconfirmed result must first be inspected.
        RefreshOriginalRegistration();
        ShowResult(result);
    }

    async Task InspectResult()
    {
        RequireOriginalScope();
        var result = await Task.Run(InspectUninstall);
        RefreshOriginalRegistration();
        if (result.Status == "Installed")
        {
            ResolveKnownMaintenanceOutcome(); RenderOptions();
            Message(UiText.Get("Uninstall.StillInstalled")); return;
        }
        ResolveKnownMaintenanceOutcome(); ShowResult(result with { DeleteData = result.DeleteData || deleteData.IsChecked == true });
    }

    void RequireOriginalScope()
    {
        if (originalScope is null || RegistrationScope() != originalScope)
            throw new InvalidOperationException(UiText.Get("Uninstall.RecordChanged"));
    }

    void RefreshOriginalRegistration()
    {
        RequireOriginalScope();
        var hash = RegistrationIdentity();
        RequireOriginalScope();
        originalRegistration = hash;
    }

    void ShowResult(WindowsRemovalReceipt result)
    {
        Title = UiText.Get("Uninstall.ResultTitle");
        WorkflowHeading.Text = UiText.Get("Uninstall.Result");
        HideCompletedMaintenanceProgress();
        Body.Children.Clear(); Actions.Children.Clear(); SessionActions.Children.Clear();
        var complete = result.Status is "Purged" or "RemovedDataRetained";
        Message(result.Status == "Partial" ? UiText.Get("Uninstall.PartialCleanup")
            : UiText.Get(result.DataDeleted ? "Uninstall.CompleteWithPurge" : "Uninstall.CompleteKept"));
        var details = new TextBox
        {
            Text = UiText.Get("Uninstall.ProgramPath") + result.ReleaseRoot +
                (result.Retained.Length == 0 ? "" : UiText.Get("Uninstall.DataPath") + string.Join("\n", result.Retained)) +
                (result.RemainingFiles.Length == 0 ? "" : UiText.Get("Uninstall.Remaining") + string.Join("\n", result.RemainingFiles)),
            IsReadOnly = true,
            TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            MaxHeight = 170
        };
        Body.Children.Add(details);
        if (!complete)
        {
            deleteData.IsChecked = result.DeleteData || deleteData.IsChecked == true;
            keepData.IsChecked = deleteData.IsChecked != true;
            Action(UiText.Get("Uninstall.Retry"), Uninstall, readOnly: true);
        }
        CloseAction(UiText.Get("Common.Close"));
    }

    void CloseAction(string caption)
    {
        var close = new Button { Content = caption, IsCancel = true, MinHeight = 44, MinWidth = 100, Margin = new(0, 12, 10, 0), Padding = new(12, 6, 12, 6) };
        close.Click += (_, _) => Close(); Actions.Children.Add(close);
    }

    protected override void OperationFailed(Exception error)
    {
        base.OperationFailed(error);
        if (UnknownOutcome)
            Status.Text = UiText.Get("Uninstall.UnknownNoReplay") + ChineseInterfaceText.ParameterMessage(error.Message);
    }
}
