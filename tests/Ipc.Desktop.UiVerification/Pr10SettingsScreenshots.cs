extern alias Fixture;
using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;
using Ipc.Application.Contracts;
using Ipc.Application.ParcelFlow.Desktop;
using Ipc.Application.Sportmaster.Desktop;
using Ipc.Platform;
using Ipc.Presentation.Wpf;
using CameraRoundHarness = Fixture::CameraRoundHarness;

static partial class Program
{
    static async Task VerifyPr10Settings(string root, string evidence, List<string> lines)
    {
        const string password = "SYNTH-PR10-SETTINGS";
        await using var fixture = new CameraRoundHarness(root, Path.Combine(evidence, "pr10-settings"));
        await fixture.StartAsync(waitForAllCameras: false, authorizeManagement: false);
        await fixture.App.ConfigureManagementPasswordAsync(password);
        using var theme = new WorkstationThemeBinding("sportmaster", Application.Current.Resources, Dispatcher.CurrentDispatcher,
            warning => throw new InvalidOperationException(warning));
        using var language = new WorkstationLanguageBinding("sportmaster", Application.Current.Resources, Dispatcher.CurrentDispatcher,
            warning => throw new InvalidOperationException(warning));
        var window = new SupplyStationWindow(fixture.App, null, "standard");
        await using var owner = new NativeWindowOwner(window);
        window.Show();
        var model = window.ViewModel;
        await AwaitUi(() => model.Fresh);
        Press((Button)window.FindName("StationSettingsEntry"));
        await AwaitUi(() => window.OwnedWindows.OfType<StationSettingsWindow>().Any(item => item.IsVisible));
        var station = window.OwnedWindows.OfType<StationSettingsWindow>().Single(item => item.IsVisible);
        await using var stationOwner = new NativeWindowOwner(station);
        var initial = await fixture.App.SnapshotAsync();
        var lang = ById<ComboBox>(station, "StationSettings.Language");
        var palette = ById<ComboBox>(station, "StationSettings.Theme");
        var volume = ById<Slider>(station, "StationSettings.CueVolume");
        var opening = ById<ComboBox>(station, "StationSettings.WindowMode");
        var pace = ById<CheckBox>(station, "StationSettings.Pace");
        var apply = ById<Button>(station, "StationSettings.ApplyPreferences");
        if (model.IsManagementMode || !lang.IsEnabled || !palette.IsEnabled || !volume.IsEnabled ||
            !opening.IsEnabled || !pace.IsEnabled || !ById<Button>(station, "StationSettings.EditSettings").IsVisible ||
            ((StackPanel)station.FindName("StationEditor")).IsVisible || ((StackPanel)station.FindName("LeftCameraEditor")).IsVisible ||
            ((StackPanel)station.FindName("RightCameraEditor")).IsVisible)
            throw new InvalidOperationException("Local controls must be available independently of business authorization.");
        var settingsScroll = (ScrollViewer)station.FindName("SettingsScroll");
        await Capture(station, 1220, 760, evidence, "pr10-settings-readonly-prefs-zh", lines);
        await Capture(station, 1220, 760, evidence, "settings-readonly-zh", lines);
        lang.SelectedValue = "ru-RU";
        palette.SelectedValue = WorkstationThemeManager.IndustrialDarkId;
        opening.SelectedValue = PresentationPreferences.WindowOpeningMode.FullScreen;
        pace.IsChecked = false;
        volume.Value = 40;
        await AwaitUi(() => apply.IsEnabled);
        Press(apply);
        await AwaitUi(() => !model.Busy && !model.HasUnsavedDisplayPreferences && UiText.Language == "ru-RU");
        await AssertSinglePreferenceToast(station, (WorkstationToastHost)station.FindName("ToastHost"));
        await Capture(station, 1220, 760, evidence, "pr12-settings-prefs-single-toast-ru", lines);
        var saved = new SmDisplayPreferenceDraft();
        var afterPreferences = await fixture.App.SnapshotAsync();
        if (saved.Language != "ru-RU" || saved.ThemeId != WorkstationThemeManager.IndustrialDarkId || saved.CueVolume != 40 ||
            saved.ShowPace || saved.OpeningMode != PresentationPreferences.WindowOpeningMode.FullScreen ||
            model.IsManagementMode || afterPreferences.Configuration.Revision != initial.Configuration.Revision ||
            afterPreferences.Paused != initial.Paused || Application.Current.Windows.OfType<ManagementModeWindow>().Any(item => item.IsVisible))
            throw new InvalidOperationException("Local apply must persist every changed preference without borrowing authorization or changing business state.");
        await Capture(station, 1220, 760, evidence, "pr10-settings-readonly-prefs-ru", lines);
        lang.SelectedValue = "zh-CN";
        palette.SelectedValue = WorkstationThemeManager.IndustrialLightId;
        opening.SelectedValue = PresentationPreferences.WindowOpeningMode.Window;
        pace.IsChecked = true;
        volume.Value = 80;
        await AwaitUi(() => apply.IsEnabled);
        Press(apply);
        await AwaitUi(() => !model.Busy && !model.HasUnsavedDisplayPreferences && UiText.Language == "zh-CN");
        await AssertSinglePreferenceToast(station, (WorkstationToastHost)station.FindName("ToastHost"));
        lines.Add("PASS PR10 password-free local language, theme, window mode, pace and volume leave business revision and pause state unchanged");
        await Capture(station, 1220, 760, evidence, "pr12-settings-prefs-single-toast-zh", lines);
        lines.Add("PASS PR12 readonly preferences show a success toast with an empty footer in Chinese and Russian");

        Press((Button)station.FindName("EditSettings"));
        await AwaitUi(() => Application.Current.Windows.OfType<ManagementModeWindow>().Any(item => item.IsVisible));
        var login = Application.Current.Windows.OfType<ManagementModeWindow>().Single(item => item.IsVisible);
        await AwaitUi(() => Visuals<PasswordBox>(login).Any(box => box.IsVisible && box.IsEnabled));
        Visuals<PasswordBox>(login).Single(box => box.IsVisible).Password = password;
        var enter = Visuals<Button>(login).Single(button => button.Name == "EnterManagementMode");
        await AwaitUi(() => enter.IsEnabled);
        var authority = LocalManagementMode.ForRoot(fixture.Launch.DataRoot);
        var clock = typeof(LocalManagementMode).GetProperty("Clock", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var originalClock = clock.GetValue(authority);
        try
        {
            clock.SetValue(authority, (Func<DateTimeOffset>)(() => DateTimeOffset.UtcNow.AddMinutes(-11)));
            Press(enter);
            await AwaitUi(() => !login.IsVisible && model.HasLoadedConfiguration && ((StackPanel)station.FindName("StationEditor")).IsVisible);
        }
        finally { clock.SetValue(authority, originalClock); }
        var firstGrant = model.ManagementStatus;
        await Task.Delay(TimeSpan.FromSeconds(1.2));
        if (model.ManagementStatus.ExpiresAt != firstGrant.ExpiresAt ||
            !(firstGrant.ExpiresAt - DateTimeOffset.UtcNow < TimeSpan.FromMinutes(50)))
            throw new InvalidOperationException("The editor must leave the eligible grant untouched while idle.");
        var stationCode = ById<TextBox>(station, "StationCode");
        var left = (StackPanel)station.FindName("LeftCameraEditor");
        var right = (StackPanel)station.FindName("RightCameraEditor");
        if (!ReferenceEquals(settingsScroll, station.FindName("SettingsScroll")) ||
            !ReferenceEquals(lang, ById<ComboBox>(station, "StationSettings.Language")) || !lang.IsVisible || !lang.IsEnabled ||
            !stationCode.IsVisible || stationCode.IsReadOnly || !stationCode.IsEnabled || !left.IsVisible || !right.IsVisible ||
            Visuals<ListBox>(station).Any(list => list.Name == "ParameterDirectory" && list.IsVisible))
            throw new InvalidOperationException("Authorization must edit the existing station and camera cards in the same scroll view.");
        settingsScroll.ScrollToTop();
        await Capture(station, 1220, 760, evidence, "settings-inplace-edit-zh", lines);
        lang.SelectedValue = "ru-RU";
        Press(apply);
        await AwaitUi(() => !model.Busy && !model.HasUnsavedDisplayPreferences && UiText.Language == "ru-RU");
        await AwaitUi(() => !((WorkstationToastHost)station.FindName("ToastHost")).IsVisible);
        await Capture(station, 1220, 760, evidence, "settings-inplace-edit-ru", lines);
        lang.SelectedValue = "zh-CN";
        Press(apply);
        await AwaitUi(() => !model.Busy && !model.HasUnsavedDisplayPreferences && UiText.Language == "zh-CN");
        var save = ById<Button>(station, "Parameters.Save");
        var policy = model.StructuredPolicy!;
        var originalCode = policy.StationCode;
        policy.StationCode = "";
        await AwaitUi(() => save.IsEnabled && save.IsVisible);
        Press(save);
        await AwaitUi(() => !model.Busy && Visuals<Border>(station).Any(card => card.IsVisible &&
            AutomationProperties.GetAutomationId(card) == "Settings.ErrorSummaryCard"));
        var fieldLink = ById<Button>(station, "Settings.Fix.StationCode");
        Press(fieldLink);
        await AwaitUi(() => stationCode.IsKeyboardFocused && stationCode.Text == "");
        if ((await fixture.App.SnapshotAsync()).Configuration.Revision != initial.Configuration.Revision)
            throw new InvalidOperationException("The visible, correctable rule error must leave the revision alone.");
        lines.Add("PASS PR10 invalid save pins a field error and its action focuses the invalid input");

        policy.StationCode = originalCode;
        var rcs = model.ParameterEditor!.Components.Single(ParameterOwnership.IsRcs);
        var rule = rcs.Parameters.Single(parameter => parameter.Field.Key == "no-dest-to-exp");
        if (!ById<ComboBox>(station, rcs.InstanceId + "/no-dest-to-exp").IsVisible)
            throw new InvalidOperationException("The no-destination rule is not part of the authorized station card.");

        Expander Advanced(DependencyObject host, string title) =>
            Visuals<Expander>(host).Single(expander => Equals(expander.Header, UiText.Get(title)));
        var protocol = Advanced((StackPanel)station.FindName("StationEditor"), "Param.RcsProtocol");
        var leftAcquisition = Advanced(left, "Settings.CameraAcquisition");
        var rightAcquisition = Advanced(right, "Settings.CameraAcquisition");
        var groups = new[] { protocol, leftAcquisition, rightAcquisition };
        if (groups.Any(group => !group.IsVisible || group.IsExpanded))
            throw new InvalidOperationException("All three advanced sections must be present and initially collapsed in the unlocked station settings.");
        foreach (var group in groups) group.IsExpanded = true;
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

        TextBox AdvancedInput(Expander group, CapabilityDraft draft, string key)
        {
            var input = ById<TextBox>((Panel)group.Content, draft.InstanceId + "/" + key);
            if (!input.IsVisible || input.IsReadOnly || !input.IsEnabled || input.MinHeight < 44)
                throw new InvalidOperationException("Advanced input must be directly editable in its own station card: " + key);
            return input;
        }
        var heartbeat = AdvancedInput(protocol, rcs, "heartbeat-interval-ms");
        var timeout = AdvancedInput(protocol, rcs, "request-timeout-ms");
        heartbeat.Text = "1500";
        timeout.Text = "1600";

        DeviceBinding EditCamera(Expander group, string role, DeviceBinding camera, string still, string empty, string payload)
        {
            var draft = model.ParameterEditor.Readers.Single(reader => reader.Role == role);
            AdvancedInput(group, draft, "motion.still-ms").Text = still;
            AdvancedInput(group, draft, "presence.empty-ms").Text = empty;
            AdvancedInput(group, draft, "image.maximum-payload-bytes").Text = payload;
            return camera with
            {
                Parameters = new(camera.Parameters!)
                {
                    ["image.maximum-payload-bytes"] = payload, ["motion.still-ms"] = still, ["presence.empty-ms"] = empty
                }
            };
        }
        var topology = fixture.Config.Topology!;
        var readers = new[]
        {
            EditCamera(leftAcquisition, "left", topology.Readers.Single(camera => camera.DeviceId == fixture.Left), "225", "850", "4194304"),
            EditCamera(rightAcquisition, "right", topology.Readers.Single(camera => camera.DeviceId == fixture.Right), "350", "950", "6291456")
        };
        fixture.Factory.ExpectedLiveCandidate = fixture.Config with
        {
            Reader = readers.Single(camera => camera.DeviceId == fixture.Config.Reader.DeviceId),
            Topology = topology with { Readers = readers },
            Wcs = fixture.Config.Wcs! with
            {
                Parameters = new(fixture.Config.Wcs!.Parameters)
                {
                    ["no-dest-to-exp"] = "false", ["heartbeat-interval-ms"] = "1500", ["request-timeout-ms"] = "1600"
                }
            }
        };
        rule.Value = "false";
        await AwaitUi(() => !((WorkstationToastHost)station.FindName("ToastHost")).IsVisible);
        protocol.BringIntoView();
        await Capture(station, 1220, 760, evidence, "settings-advanced-protocol-zh", lines);
        settingsScroll.ScrollToEnd();
        await Capture(station, 1220, 760, evidence, "settings-advanced-cameras-zh", lines);

        var target = rcs.Target;
        rcs.Target = "";
        heartbeat.Text = "99";
        protocol.IsExpanded = false;
        await AwaitUi(() => save.IsEnabled);
        Press(save);
        var heartbeatFix = "Settings.Fix." + rcs.InstanceId + "/heartbeat-interval-ms";
        await AwaitUi(() => !model.Busy && Visuals<Button>(station).Any(button =>
            button.IsVisible && AutomationProperties.GetAutomationId(button) == heartbeatFix));
        Press(ById<Button>(station, heartbeatFix));
        await AwaitUi(() => protocol.IsExpanded && heartbeat.IsKeyboardFocused);
        if ((await fixture.App.SnapshotAsync()).Configuration.Revision != initial.Configuration.Revision)
            throw new InvalidOperationException("An invalid heartbeat interval must leave the revision unchanged even without an RCS address.");
        heartbeat.Text = "1500";
        rcs.Target = target;
        await AwaitUi(() => save.IsEnabled && save.IsVisible);
        Press(save);
        var saveToast = ById<WorkstationToastHost>(station, "Technical.TemplateToast");
        try
        {
            await AwaitUi(() => !model.Busy && saveToast.IsVisible &&
                ById<TextBlock>(saveToast, "Workstation.ToastMessage").Text == UiText.Get("Settings.BusinessSaved"));
        }
        catch (TimeoutException)
        {
            Console.Error.WriteLine($"PR10 live save outcome: {model.ConfigurationSubmissionOutcome} / {model.ConfigurationSubmissionDetail} / {model.Message}");
            throw;
        }
        var applied = await fixture.App.SnapshotAsync();
        if (station.OwnedWindows.Cast<Window>().Any(item => item.IsVisible) ||
            applied.Configuration.Revision != initial.Configuration.Revision + 1 || RcsRequestPolicy.NoDestToExp(applied.Configuration.Effective.Wcs!) ||
            applied.Configuration.Pending is not null || applied.Paused != initial.Paused)
            throw new InvalidOperationException("The rule must take effect directly, with one revision and the original pause state.");
        var effective = applied.Configuration.Effective;
        if (RcsRequestPolicy.HeartbeatMs(effective.Wcs!) != 1500 || RcsRequestPolicy.TimeoutMs(effective.Wcs!) != 1600 ||
            readers.Any(expected => SmParameterOwnership.StationCameraAdvancedKeys.Any(key =>
                effective.Topology!.Readers.Single(camera => camera.DeviceId == expected.DeviceId).Parameters!.GetValueOrDefault(key) != expected.Parameters![key])))
            throw new InvalidOperationException("The same authorized save must apply the edited protocol and both cameras' independent advanced parameters.");
        lines.Add("PASS station advanced sections expand in place, focus invalid deferred heartbeat from the error summary, and apply both cameras and RCS in one save");
        await Capture(station, 1220, 760, evidence, "pr10-settings-direct-save-toast-zh", lines);
        await AwaitUi(() => model.ManagementStatus.SessionId == firstGrant.SessionId &&
            model.ManagementStatus.ExpiresAt > firstGrant.ExpiresAt + TimeSpan.FromMinutes(10));
        lines.Add("PASS PR10 editing and saving renew the original grant after activity without renewing while idle");
        lines.Add("PASS PR10 direct business save applies a rule with no review window and displays the success toast");

        stationCode.BringIntoView();
        stationCode.Focus();
        var priorCode = applied.Configuration.Effective.StationCode;
        policy.StationCode = "SYNTH-PR10-RESTART";
        rcs.Target = "";
        rcs.ConfigureLater = true;
        await AwaitUi(() => save.IsEnabled && save.IsVisible);
        Press(save);
        await AwaitUi(() => station.OwnedWindows.Cast<Window>().Any(item => item.IsVisible &&
            AutomationProperties.GetAutomationId(item) == "Settings.RestartPrompt"));
        var prompt = station.OwnedWindows.Cast<Window>().Single(item => item.IsVisible);
        var later = ById<Button>(prompt, "Settings.RestartLater");
        try
        {
            var pending = await fixture.App.SnapshotAsync();
            if (!later.IsEnabled || !ById<Button>(prompt, "Settings.RestartNow").IsVisible ||
                pending.Configuration.Revision != applied.Configuration.Revision + 1 ||
                pending.Configuration.Effective.StationCode != priorCode || pending.Configuration.Pending?.StationCode != policy.StationCode)
                throw new InvalidOperationException("The only save dialog must offer restart after a confirmed Pending revision.");
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            CaptureInternal(evidence, "pr10-settings-restart-prompt-zh", (FrameworkElement)prompt.Content, lines);
        }
        finally { if (prompt.IsVisible) Press(later); }
        await AwaitUi(() => !prompt.IsVisible && !model.HasUnsavedConfiguration && station.IsVisible);
        lines.Add("PASS PR10 pending configuration uses one restart prompt and deferring restart keeps the current workstation open");
    }
}
