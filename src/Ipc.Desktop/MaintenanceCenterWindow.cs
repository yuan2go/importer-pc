using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Ipc.Application.Contracts;
using Ipc.Application.ParcelFlow.Desktop;
using Ipc.Assembly;
using Ipc.Platform;
using Microsoft.Win32;

namespace Ipc.Desktop;

public sealed class MaintenanceCenterWindow : Window
{
    public BusinessLaunch SelectedLaunch { get; private set; }
    public bool RetryRequested { get; private set; }
    public bool UninstallLaunched { get; private set; }
    internal Func<uint> LaunchUninstaller { get; set; } = () => WindowsDeploymentSetup.LaunchUninstaller(ParcelStartupServices.ApplicationId);

    public MaintenanceCenterWindow(BusinessLaunch launch)
    {
        SelectedLaunch = launch;
        Title = UiText.Get("Maintenance.Title");
        Width = 880; Height = 620; MinWidth = 620; MinHeight = 440;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        SetResourceReference(BackgroundProperty, "Background");
        SetResourceReference(ForegroundProperty, "Ink");
        ProductBrand.Apply(this); UiTypography.Apply(this); StartupAppearance.FitToWorkArea(this);

        var feedback = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new(4, 12, 4, 0) }.Themed(TextBlock.ForegroundProperty, "Muted");
        var layout = new DockPanel().Themed(Panel.BackgroundProperty, "Background");
        var footer = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
        var footerCard = new Border { Child = footer }.Themed(StyleProperty, "OperatorActionFooter");
        DockPanel.SetDock(footerCard, Dock.Bottom); layout.Children.Add(footerCard);
        var start = ActionButton("Maintenance.StartSoftware", () => { RetryRequested = true; Close(); return Task.CompletedTask; });
        start.SetResourceReference(StyleProperty, "Primary");
        var close = ActionButton("Common.Close", () => { Close(); return Task.CompletedTask; });
        close.Margin = new(8, 0, 0, 0);
        var cancelExport = new Button { MinHeight = 44, Content = UiText.Get("Common.Cancel"), Margin = new(8, 0, 0, 0), Visibility = Visibility.Collapsed };
        footer.Children.Add(start); footer.Children.Add(close); footer.Children.Add(cancelExport);

        var body = new StackPanel { Margin = new(24, 20, 24, 20) };
        body.Children.Add(new TextBlock { Text = Title, FontSize = UiTypography.PageTitle, FontWeight = UiTypography.Emphasis });
        var cards = new Grid { Margin = new(0, 12, 0, 0) };
        for (var i = 0; i < 2; i++)
        {
            cards.ColumnDefinitions.Add(new ColumnDefinition());
            cards.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        }
        body.Children.Add(cards); body.Children.Add(feedback);
        layout.Children.Add(new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        Content = layout;

        CancellationTokenSource? export = null;
        var handingOff = false;
        Closing += (_, e) => { if (handingOff || export is not null) e.Cancel = true; };
        cancelExport.Click += (_, _) => export?.Cancel();
        AddCard("Maintenance.RepairConfig", "Maintenance.RepairConfigHelp",
            ActionButton("Maintenance.CheckStartup", () => { Repair(false); return Task.CompletedTask; }));
        var restore = ActionButton("Maintenance.RestoreBackup", () => { Repair(true); return Task.CompletedTask; });
        if (ProductDeploymentCatalog.Require(ParcelStartupServices.ApplicationId).UsesProgramUseLock)
            AddCard("Maintenance.RestoreOrRollback", "Maintenance.RestoreOrRollbackHelp", restore,
                ActionButton("Maintenance.RollbackPrevious", () => WithAuthorization(authority =>
                {
                    new StartupRollbackWindow(authority, SelectedLaunch.DataRoot) { Owner = this }.ShowDialog();
                    return Task.CompletedTask;
                })));
        else AddCard("Maintenance.RestoreOrRollback", "Maintenance.RestoreBackupHelp", restore);
        AddCard("Maintenance.ExportLogs", "Maintenance.ExportLogsHelp", ActionButton("Maintenance.ExportZip", async () =>
        {
            var picker = new SaveFileDialog { FileName = "offline-diagnostics-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".zip", DefaultExt = ".zip", Filter = "ZIP (*.zip)|*.zip" };
            if (picker.ShowDialog(this) != true) return;
            try
            {
                await WithAuthorization(async _ =>
                {
                    using var cancellation = new CancellationTokenSource();
                    export = cancellation;
                    cards.IsEnabled = start.IsEnabled = close.IsEnabled = false;
                    cancelExport.Visibility = Visibility.Visible;
                    feedback.Text = UiText.Get("Maintenance.Exporting");
                    await Task.Run(() => ParcelStartupServices.ExportOfflineDiagnosticsAsync(SelectedLaunch, picker.FileName, cancellation.Token));
                    feedback.Text = UiText.Get("Maintenance.Exported");
                });
            }
            catch (OperationCanceledException) { feedback.Text = UiText.Get("Maintenance.ExportCancelled"); }
            finally
            {
                export = null; cancelExport.Visibility = Visibility.Collapsed;
                cards.IsEnabled = start.IsEnabled = close.IsEnabled = true;
            }
        }));
        AddCard("Maintenance.Uninstall", "Maintenance.UninstallHelp", ActionButton("Maintenance.OpenUninstaller", async () =>
        {
            handingOff = true;
            cards.IsEnabled = start.IsEnabled = close.IsEnabled = false;
            feedback.Text = UiText.Get("Maintenance.OpeningUninstaller");
            try
            {
                await Task.Run(LaunchUninstaller);
                UninstallLaunched = true;
                handingOff = false;
                Close();
            }
            finally { handingOff = false; cards.IsEnabled = start.IsEnabled = close.IsEnabled = true; }
        }));

        Button ActionButton(string key, Func<Task> action)
        {
            var button = new Button
            {
                Content = new TextBlock { Text = UiText.Get(key), TextWrapping = TextWrapping.Wrap },
                MinHeight = 44, Padding = new(12, 6, 12, 6), HorizontalContentAlignment = HorizontalAlignment.Center
            };
            AutomationProperties.SetAutomationId(button, key == "Maintenance.OpenUninstaller" ? "Maintenance.Uninstall" : key);
            AutomationProperties.SetName(button, UiText.Get(key));
            button.Click += async (_, _) =>
            {
                try { await action(); }
                catch (Exception error) { feedback.Text = UiText.Format("Maintenance.ActionFailed", DiagnosticText.Protect(error.Message)); }
            };
            return button;
        }
        void AddCard(string key, string help, params Button[] buttons)
        {
            var content = new DockPanel();
            var actions = new WrapPanel { Margin = new(0, 12, 0, 0) };
            foreach (var button in buttons) { button.Margin = new(0, 0, 8, 4); actions.Children.Add(button); }
            DockPanel.SetDock(actions, Dock.Bottom); content.Children.Add(actions);
            var copy = new StackPanel();
            var heading = new TextBlock { Text = UiText.Get(key), FontSize = UiTypography.Body, FontWeight = UiTypography.Emphasis, TextWrapping = TextWrapping.Wrap };
            if (key == "Maintenance.Uninstall") heading.SetResourceReference(TextBlock.ForegroundProperty, "Danger");
            copy.Children.Add(heading);
            copy.Children.Add(new TextBlock { Text = UiText.Get(help), Margin = new(0, 4, 0, 0), TextWrapping = TextWrapping.Wrap }.Themed(TextBlock.ForegroundProperty, "Muted"));
            content.Children.Add(copy);
            var card = new Border { Child = content, Margin = new(4) }.Themed(StyleProperty, "WorkstationCard");
            AutomationProperties.SetAutomationId(card, "MaintenanceCard." + key["Maintenance.".Length..]);
            Grid.SetRow(card, cards.Children.Count / 2);
            Grid.SetColumn(card, cards.Children.Count % 2);
            cards.Children.Add(card);
        }
    }

    async Task WithAuthorization(Func<IManagementMode, Task> action)
    {
        var authority = ParcelStartupServices.ManagementMode(SelectedLaunch);
        var openedHere = !(await authority.ManagementModeStatusAsync()).Authorized;
        if (openedHere)
        {
            new ManagementModeWindow(authority) { Owner = this }.ShowDialog();
            if (!(await authority.ManagementModeStatusAsync()).Authorized) return;
        }
        try { await action(authority); }
        finally { if (openedHere) await authority.ExitManagementModeAsync(); }
    }

    void Repair(bool recovery)
    {
        var window = new StartupRepairWindow(SelectedLaunch) { Owner = this, OpenRecoveryScenario = recovery };
        window.ShowDialog();
        SelectedLaunch = window.SelectedLaunch;
        if (window.RestoreAdopted) { Close(); return; }
        if (window.RetryRequested) { RetryRequested = true; Close(); }
    }
}
