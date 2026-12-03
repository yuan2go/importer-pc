extern alias Fixture;
using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using Ipc.Application.Contracts;
using Ipc.Application.ParcelFlow;
using Ipc.Application.ParcelFlow.Desktop;
using Ipc.Application.Sportmaster;
using Ipc.Application.Sportmaster.Desktop;
using Ipc.Assembly;
using Ipc.Platform;
using Ipc.Presentation.Wpf;
using ManagementModeFixture = Fixture::ManagementModeFixture;
using ManualSupplyHarness = Fixture::ManualSupplyHarness;

static partial class Program
{
    static async Task VerifyFirstConfigErrorVisibility(string evidence, List<string> lines)
    {
        var launch = new BusinessLaunch(Path.Combine(evidence, "pr9-first-config"), Path.Combine(evidence, "pr9-first-data"), null, null);
        ManagementModeFixture.AuthorizeRoot(launch.DataRoot);
        var type = Assembly.Load("Ipc.Desktop").GetType("Ipc.Desktop.StartupRepairWindow", throwOnError: true)!;
        var wizard = (Window)Activator.CreateInstance(type, [launch, null, true])!;
        type.GetProperty("ConfirmDiscardInputs", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(wizard, (Func<bool>)(() => true));
        await using var owner = new NativeWindowOwner(wizard);
        var modal = wizard.Dispatcher.InvokeAsync(() => wizard.ShowDialog());
        ParameterSettingsControl? editor = null;
        await AwaitUi(() => (editor = Visuals<ParameterSettingsControl>(wizard).FirstOrDefault()) is { IsVisible: true, IsEnabled: true, Model: not null });
        await NativeClientSize.Set(wizard, (FrameworkElement)wizard.Content, 1080, 700);
        editor!.ShowReview();
        await AwaitUi(() => Visuals<Border>(wizard).Any(item => AutomationProperties.GetAutomationId(item) == "Settings.ReadinessCard"));
        var model = editor.Model!;
        var rcs = model.Components.Single(ParameterOwnership.IsRcs);
        var field = rcs.InstanceId + "/Target";
        var submit = ById<Button>(wizard, "Startup.SaveAndStart");
        var footer = ById<TextBlock>(wizard, "Startup.SaveState");
        var card = ById<Border>(wizard, "Settings.ErrorSummaryCard");
        var readiness = ById<Border>(wizard, "Settings.ReadinessCard");
        var scroll = Visuals<ScrollViewer>(editor).First(s => s.Content is StackPanel stack && stack.Children.Contains(card));
        scroll.ScrollToBottom();
        await AwaitUi(() => scroll.VerticalOffset > 0);
        rcs.Target = "http://127.0.0.1:18849/wrong-path";
        Press(submit);
        var expected = UiText.Get("Settings.RcsTargetInvalid");
        await AwaitUi(() => card.IsVisible && footer.Text.Contains(expected, StringComparison.Ordinal) && scroll.VerticalOffset == 0);
        var viewport = scroll.TranslatePoint(new Point(0, 0), (UIElement)wizard.Content).Y;
        var position = card.TranslatePoint(new Point(0, 0), (UIElement)wizard.Content).Y;
        var reviewChildren = ((StackPanel)scroll.Content).Children;
        if (!editor.IsReviewPage || position < viewport || position + card.ActualHeight > viewport + scroll.ViewportHeight ||
            reviewChildren.IndexOf(card) + 1 != reviewChildren.IndexOf(readiness) || !Equals(footer.ToolTip, footer.Text))
            throw new InvalidOperationException("First configuration failure is not fully visible above readiness with a reason in the footer.");
        await Capture(wizard, 1080, 700, evidence, "pr9-first-config-error-pinned-zh", lines);
        wizard.Activate();
        Press(ById<Button>(card, "Settings.Fix." + field));
        await AwaitUi(() => editor.PageProgress == UiText.Format("Param.FirstStep", 1, 4) &&
            Visuals<TextBox>(wizard).Any(box => AutomationProperties.GetAutomationId(box) == field && box.IsKeyboardFocused));
        lines.Add("PASS PR9 first setup keeps step four visible, explains the error in the footer, and jumps to the focused RCS input");

        model.ClearIssues();
        model.ReportBackendFailure("Fixture validation", "Target is invalid");
        if (model.Issues.Single().Path != field || editor.FirstIssueReason != expected)
            throw new InvalidOperationException("Backend RCS check did not map to the same input and display reason.");
        var endpoint = "http://127.0.0.1:18849/rcs/sorter/api";
        var peerConfig = Directory.CreateDirectory(Path.Combine(evidence, "pr9-peer-config")).FullName;
        var peer = new DeploymentLocation("sportmaster", new string('a', 40), Path.Combine(evidence, "pr9-peer-release"),
            peerConfig, Path.Combine(evidence, "pr9-peer-data"), "S-1-5-32-545");
        var seed = new SportmasterFlow().InitialConfiguration();
        Wire.AtomicWrite(Path.Combine(peerConfig, "business.json"), seed with { Wcs = seed.Wcs! with { Target = endpoint } });
        var original = InstallationResourceBoundary.OtherInstallationForVerification;
        try
        {
            InstallationResourceBoundary.OtherInstallationForVerification = () => peer;
            rcs.Target = endpoint;
            if (!model.ValidateFields()) throw new InvalidOperationException("Valid RCS address did not clear the errors.");
            editor.ShowReview();
            var notice = ById<TextBlock>(readiness, "Settings.PeerSharedTargetNotice");
            await AwaitUi(() => notice.IsVisible && submit.IsVisible && submit.IsEnabled);
            if (card.Visibility != Visibility.Collapsed || !Equals(notice.Foreground, notice.FindResource("Muted")))
                throw new InvalidOperationException("The shared-target notice is presented as a validation failure.");
            await Capture(wizard, 1080, 700, evidence, "pr9-first-config-shared-notice-zh", lines);
            // Use the actual maintenance implementation inside this fixture process.
            // The registered Windows helper belongs to a different, installed build.
            var maintenanceField = type.GetField("maintenance", BindingFlags.Instance | BindingFlags.NonPublic)!;
            if (maintenanceField.GetValue(wizard) is IStartupMaintenance installed) await installed.DisposeAsync();
            maintenanceField.SetValue(wizard, new ParcelStartupMaintenance(launch, new SportmasterFlow(), () => new ParcelCapabilityFactory(launch), () => { }));
            Press(submit);
            await AwaitUi(() => !wizard.IsVisible || footer.Text.StartsWith(UiText.Format("Settings.SaveFailedReason", ""), StringComparison.Ordinal) ||
                footer.Text.StartsWith(UiText.Format("Settings.CheckFailedReason", ""), StringComparison.Ordinal));
            if (wizard.IsVisible)
            {
                var details = type.GetField("diagnosticDetails", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(wizard);
                throw new InvalidOperationException($"The shared configuration was not saved. {footer.Text}\n{details}");
            }
            if (await modal.Task != true || !File.Exists(Path.Combine(launch.ConfigurationDirectory, "business.json")))
                throw new InvalidOperationException("The shared-target warning prevented the startup configuration from saving.");
            lines.Add("PASS PR9 a stopped peer with a matching RCS address produces a neutral notice and permits Save and Enter");
        }
        finally { InstallationResourceBoundary.OtherInstallationForVerification = original; }
    }

    static async Task CaptureRcsLeaseConflict(string root, string evidence, List<string> lines)
    {
        await using var fixture = new ManualSupplyHarness(root, Path.Combine(evidence, "pr9-rcs-fixture"), deferred: true);
        var binding = fixture.Config.Wcs!;
        binding.Parameters["heartbeat-interval-ms"] = "500";
        Wire.AtomicWrite(Path.Combine(fixture.Launch.ConfigurationDirectory, "business.json"), fixture.Config);
        using var held = RcsEndpointOwnership.Acquire(new UriBuilder(binding.Target) { Host = "localhost" }.Uri);
        await fixture.StartAsync(ready: false);
        var window = new SupplyStationWindow(fixture.App, null, "standard", workstationPage: WorkstationPages.ToteStation);
        await using var owner = new NativeWindowOwner(window);
        window.Show();
        await NativeClientSize.Set(window, (FrameworkElement)window.Content, 1366, 768);
        var notice = ById<TextBlock>(window, "Workstation.RcsInUseNotice");
        var status = ById<Button>(window, "Workstation.RcsStatus");
        var resources = System.Windows.Application.Current.Resources;
        var language = new WorkstationLocalizationManager();
        var previousLanguage = UiText.Language;
        try
        {
            foreach (var (locale, suffix) in new[] { ("zh-CN", "zh"), ("ru-RU", "ru") })
            {
                language.Apply(resources, locale);
                await AwaitUi(() => UiText.Language == locale && window.ViewModel.Fresh && notice.IsVisible &&
                    notice.Text == UiText.Get("Work.RcsInUse") && Equals(status.ToolTip, notice.Text));
                await Capture(window, 1366, 768, evidence, "pr9-workstation-rcs-in-use-" + suffix, lines);
                var statusViewport = (ScrollViewer)window.FindName("StatusDiagnostics");
                if (notice.TranslatePoint(new Point(0, notice.ActualHeight), statusViewport).Y > statusViewport.ActualHeight + 1)
                    throw new InvalidOperationException("The full lease-conflict guidance must fit in the common status bar.");
            }
            held.Dispose();
            await AwaitUi(() => window.ViewModel.RcsState == SupplyStationViewModel.RcsConnectionState.Online && !notice.IsVisible);
            lines.Add("PASS PR9 leased RCS shows the conflict in Chinese and Russian, then recovers without reopening the workstation");
        }
        finally
        {
            language.Apply(resources, previousLanguage);
        }
    }
}
