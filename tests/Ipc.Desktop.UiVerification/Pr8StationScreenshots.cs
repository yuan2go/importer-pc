extern alias Fixture;
using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Threading;
using Ipc.Application.Contracts;
using Ipc.Application.ParcelFlow.Desktop;
using Ipc.Application.Sportmaster.Desktop;
using Ipc.Platform;
using Ipc.Presentation.Wpf;
using ManualSupplyHarness = Fixture::ManualSupplyHarness;

static partial class Program
{
    static async Task CaptureCameraCodeJump(string root, string evidence, List<string> lines)
    {
        const string password = "SYNTH-PR8-2345678";
        await using var fixture = new ManualSupplyHarness(root, Path.Combine(evidence, "pr8-camera-fixture"), deferred: false);
        fixture.Config.Wcs!.Parameters["left-bcr-code"] = "";
        fixture.Config.Wcs.Parameters["right-bcr-code"] = "";
        ExtensionStore.AtomicWrite(Path.Combine(fixture.Launch.ConfigurationDirectory, "business.json"), fixture.Config);
        await fixture.StartAsync(ready: false);
        await fixture.App.ConfigureManagementPasswordAsync(password);

        var window = new SupplyStationWindow(fixture.App, null, "standard", workstationPage: WorkstationPages.ToteStation);
        await using var owner = new NativeWindowOwner(window);
        window.Show();
        var model = window.ViewModel;
        await AwaitUi(() => model.Fresh && !model.Left.SupplyConfigured && !model.Right.SupplyConfigured);
        var page = Visuals<ToteSupplyStationWindow>(window).Single();
        var lanes = Visuals<ToteStationLaneControl>(page).ToDictionary(lane => ((SupplyStationPositionViewModel)lane.DataContext).PositionId);
        var left = ById<Button>(lanes["left"], "Tote.ConfigureCameraCode");
        var right = ById<Button>(lanes["right"], "Tote.ConfigureCameraCode");
        await NativeClientSize.Set(window, (FrameworkElement)window.Content, 1366, 768);
        await AwaitUi(() => left.IsVisible && right.IsVisible);
        if (model.Left.CanChangeSupply || model.Right.CanChangeSupply ||
            model.StationAlertVisibility != Visibility.Collapsed)
            throw new InvalidOperationException($"Missing camera codes changed the enable guards or global alert: left={model.Left.CanChangeSupply}, right={model.Right.CanChangeSupply}, alert={model.StationAlertVisibility}, paused={model.Snapshot?.Paused}, status={model.OperatorStatus}.");
        await Capture(window, 1366, 768, evidence, "pr8-tote-configure-camera-zh", lines);

        Press(left);
        await AwaitUi(() => window.OwnedWindows.OfType<StationSettingsWindow>().Any(settings => settings.IsVisible));
        var station = window.OwnedWindows.OfType<StationSettingsWindow>().Single();
        await using var settingsOwner = new NativeWindowOwner(station);
        var editor = (ContentControl)station.FindName("EditorHost");
        if (editor.IsVisible) throw new InvalidOperationException("The quick jump must use the existing password guard.");

        Press((Button)station.FindName("EditSettings"));
        ManagementModeWindow? login = null;
        try
        {
            await AwaitUi(() =>
            {
                login = System.Windows.Application.Current.Windows.OfType<ManagementModeWindow>().FirstOrDefault(window => window.IsVisible);
                return login is not null && Visuals<PasswordBox>(login).Any(box => box.IsEnabled && box.IsVisible);
            });
            Visuals<PasswordBox>(login!).Single(box => box.IsVisible).Password = password;
            var enter = Visuals<Button>(login!).Single(button => button.Name == "EnterManagementMode");
            await AwaitUi(() => enter.IsEnabled);
            Press(enter);
            await AwaitUi(() => !login!.IsVisible && editor.IsVisible);
        }
        finally { if (login is { IsVisible: true }) login.Close(); }
        TextBox? FocusedCode(string position) => Visuals<TextBox>(station).FirstOrDefault(box =>
            box.IsKeyboardFocused && AutomationProperties.GetAutomationId(box).EndsWith("/" + position + "-bcr-code", StringComparison.Ordinal));
        await AwaitUi(() => editor.IsVisible && FocusedCode("left") is not null);
        await Capture(station, 1220, 740, evidence, "pr8-settings-focused-camera-code-zh", lines);
        Press(right);
        await AwaitUi(() => station.IsActive && FocusedCode("right") is not null);
        if (model.HasUnsavedConfiguration || model.Left.CanChangeSupply || model.Right.CanChangeSupply)
            throw new InvalidOperationException("Camera navigation changed the draft or the enable guards.");
        lines.Add("PASS PR8 camera code quick jump uses the authorized draft and focuses the requested left or right field");
    }

    static async Task CaptureLocalizedHistory(SupplyStationWindow window, string evidence, List<string> lines)
    {
        var tabs = Visuals<TabControl>(window).Single(tab => tab.IsVisible);
        try
        {
            foreach (var locale in new[] { "en-US", "ru-RU" })
            {
                PresentationPreferences.SaveLanguage("sportmaster", locale);
                await AwaitUi(() => UiText.Language == locale && window.Title ==
                    UiText.Get(InstallationIdentity.IsTest ? "Window.WorkstationTest" : "Window.Workstation"));
                if (tabs.Items.OfType<TabItem>().Select(tab => (string)tab.Header).SequenceEqual(new[] {
                    UiText.Get("HistoryRounds.Jobs"), UiText.Get("HistoryRounds.Rounds"), UiText.Get("HistoryRounds.Supply") }) == false)
                    throw new InvalidOperationException("History tabs did not follow the new language.");

                tabs.SelectedIndex = 0;
                await NativeClientSize.Set(window, (FrameworkElement)window.Content, 1366, 768);
                if (window.IsNavigationCollapsed) Press(ById<Button>(window, "Workstation.NavigationToggle"));
                await AwaitUi(() => !window.IsNavigationCollapsed);
                var settings = ById<Button>(window, "Workstation.Settings");
                var railLabel = Visuals<TextBlock>(settings).Single(text => text.Text == UiText.Get("Common.Settings"));
                await AwaitUi(() => Visuals<DataGridColumnHeader>(window).Any(header =>
                    Equals(header.Content, UiText.Get("History.InputSource"))));
                var header = Visuals<DataGridColumnHeader>(window).Single(header => Equals(header.Content, UiText.Get("History.InputSource")));
                var grid = Visuals<DataGrid>(window).Single(table => table.IsVisible);
                if (!grid.Columns.Any(column => Equals(column.Header, UiText.Get("Work.Task"))) ||
                    !FitsOneLine(railLabel, railLabel.Text, railLabel.ActualWidth) ||
                    !FitsOneLine(header, (string)header.Content, header.ActualWidth - header.Padding.Left - header.Padding.Right) ||
                    header.ActualHeight < 38 || !Visuals<TextBlock>(window).Any(text => text.IsVisible && text.Text == UiText.Get("History.InputKeyboard")))
                    throw new InvalidOperationException("History source, task column or Settings label is clipped or not translated.");
                if (locale == "ru-RU") await Capture(window, 1366, 768, evidence, "pr8-history-jobs-ru", lines);
                AssertLocalizedText((FrameworkElement)tabs.SelectedContent);

                tabs.SelectedIndex = 1;
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                AssertLocalizedText((FrameworkElement)tabs.SelectedContent);
                if (locale == "ru-RU") await Capture(window, 1366, 768, evidence, "pr8-history-rounds-ru", lines);

                tabs.SelectedIndex = 2;
                await AwaitUi(() => !window.ViewModel.Busy);
                AssertLocalizedText((FrameworkElement)tabs.SelectedContent);
                if (locale == "ru-RU") await Capture(window, 1366, 768, evidence, "pr8-history-lane-activity-ru", lines);
            }
            lines.Add("PASS PR8 History tabs, loaded rows, titles, input source column and expanded settings rail update live in English and Russian");
        }
        finally
        {
            PresentationPreferences.SaveLanguage("sportmaster", "zh-CN");
            await AwaitUi(() => UiText.Language == "zh-CN");
            tabs.SelectedIndex = 1;
            await NativeClientSize.Set(window, (FrameworkElement)window.Content, 1536, 816);
        }
    }

    static bool FitsOneLine(FrameworkElement element, string text, double availableWidth)
    {
        var typeface = new Typeface(TextElement.GetFontFamily(element), TextElement.GetFontStyle(element),
            TextElement.GetFontWeight(element), TextElement.GetFontStretch(element));
        var measurement = new FormattedText(text, CultureInfo.GetCultureInfo(UiText.Language), FlowDirection.LeftToRight,
            typeface, TextElement.GetFontSize(element), Brushes.Black, VisualTreeHelper.GetDpi(element).PixelsPerDip);
        return measurement.WidthIncludingTrailingWhitespace <= availableWidth + 1 && measurement.Height <= element.ActualHeight + 1;
    }

    static void AssertLocalizedText(FrameworkElement root)
    {
        var untranslated = Visuals<TextBlock>(root).FirstOrDefault(text => text.IsVisible && text.Text.Any(c => c is >= '\u3400' and <= '\u9fff'));
        if (untranslated is not null) throw new InvalidOperationException("Untranslated history text: " + untranslated.Text);
    }
}
