using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Globalization;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Ipc.Application.Contracts;
using Ipc.Application.ParcelFlow.Desktop;
using Ipc.Application.Sportmaster.Desktop;
using Ipc.Operations;
using Ipc.Operations.Desktop;
using Ipc.Platform;
using Ipc.Presentation.Wpf;

internal static partial class Program
{
    static IEnumerable<DependencyObject> Visuals(DependencyObject root)
    {
        yield return root;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            foreach (var node in Visuals(VisualTreeHelper.GetChild(root, i))) yield return node;
    }
    static async Task WaitForCalibrationPreview(ICameraDiagnostics camera, string device, Func<string> describe)
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        ObservationPreview? previous = null;
        var consecutive = 0;
        try
        {
            while (consecutive < 3)
            {
                var preview = await camera.ReadCameraPreviewAsync(device, budget.Token);
                var now = DateTimeOffset.UtcNow;
                if (preview.Frame is { } frame && frame.DeviceId == device && frame.CapturedAt <= now &&
                    now - frame.CapturedAt <= TimeSpan.FromMilliseconds(500) &&
                    (previous is null || frame.Epoch != previous.Epoch || frame.FrameNumber != previous.FrameNumber))
                {
                    var continuing = previous is not null && frame.Epoch == previous.Epoch &&
                        frame.FrameNumber > previous.FrameNumber && frame.CapturedAt > previous.CapturedAt &&
                        frame.CapturedAt - previous.CapturedAt <= TimeSpan.FromMilliseconds(500);
                    consecutive = continuing ? consecutive + 1 : 1;
                    previous = frame;
                }
                if (consecutive < 3) await Task.Delay(40, budget.Token);
            }
        }
        catch (OperationCanceledException error) when (budget.IsCancellationRequested)
        {
            throw new TimeoutException($"Calibration preview never warmed for {device}. Live frames={consecutive}/3, last frame={previous?.FrameNumber}. {describe()}", error);
        }
        Console.WriteLine($"PASS OPERATIONS warmed calibration preview with {consecutive} distinct live frames for {device}");
    }

    static bool IsCalibrationContinuityFailure(string? status) =>
        status is "校准失败，画面不连续。请保持空托盘后重试。" or "校准失败，未连续收到画面。请检查相机连接后重试。";

    static void ControlUi(bool loseOwner, bool smoke)
    {
        // Same isolated personal-storage boundary as the existing native UI
        // suite; never read/write the developer's installed preferences/ACLs.
        WindowsStoragePaths.UserRootForVerification = () => Path.Combine(root, "isolated-user-root");
        typeof(PresentationPreferences).GetField("UserRootForVerification", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!
            .SetValue(null, (Func<string>)(() => Path.Combine(root, "user-preferences")));
        using var use = new OperationsToolLease(Installation());
        var app = new System.Windows.Application();
        app.Resources.MergedDictionaries.Add(new() { Source = new Uri("/Ipc.Presentation.Wpf;component/Themes/Workstation.xaml", UriKind.Relative) });
        var installation = Installation();
        if (!smoke) PresentationPreferences.SaveTheme(installation.Location.ApplicationId, WorkstationThemeManager.IndustrialDarkId);
        var window = new OperationsWindow(installation);
        if (!smoke)
        {
            var expected = (Color)ColorConverter.ConvertFromString("#0F1722");
            Check(app.Resources["Background"] is SolidColorBrush palette && palette.Color == expected,
                "operations loads the saved dark palette at application scope so its dialogs inherit the same theme");
        }
        async Task Until(Func<bool> condition, Func<string>? describe = null)
        {
            var started = Stopwatch.GetTimestamp();
            while (!condition())
            {
                if (Stopwatch.GetElapsedTime(started) > TimeSpan.FromSeconds(20)) throw new TimeoutException(describe?.Invoke() ?? "Native operations condition not reached");
                await Task.Delay(30); await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            }
        }
        Button FindButton(string id) => Visuals(window).OfType<Button>().Single(b => AutomationProperties.GetAutomationId(b) == id);
        Button AuthorizeButton() => FindButton("Operations.Authorize");
        void Press(Button button) => window.Dispatcher.BeginInvoke(new Action(() => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent))));
        void SelectLogMode(RadioButton mode)
        {
            mode.IsChecked = true;
            mode.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        }
        void Capture(string name, FrameworkElement? popup = null)
        {
            window.UpdateLayout();
            var client = (FrameworkElement)window.Content;
            var dpi = VisualTreeHelper.GetDpi(client);
            if (Environment.GetEnvironmentVariable("IPC_EXPECTED_DPI") is { } expected &&
                Math.Abs(dpi.DpiScaleX - double.Parse(expected, CultureInfo.InvariantCulture)) > 0.001)
                throw new InvalidOperationException($"Expected DPI scale {expected}, actual {dpi.DpiScaleX}.");
            var clientRect = new Rect(client.RenderSize);
            var popupRect = popup is null ? Rect.Empty : new Rect(client.PointFromScreen(popup.PointToScreen(new Point())), popup.RenderSize);
            var bounds = Rect.Union(clientRect, popupRect);
            var picture = new RenderTargetBitmap((int)Math.Ceiling(bounds.Width * dpi.DpiScaleX), (int)Math.Ceiling(bounds.Height * dpi.DpiScaleY), dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
            if (popup is null) picture.Render(client);
            else
            {
                var layer = new DrawingVisual();
                using (var drawing = layer.RenderOpen())
                {
                    drawing.PushTransform(new TranslateTransform(-bounds.X, -bounds.Y));
                    drawing.DrawRectangle(new VisualBrush(client), null, clientRect);
                    drawing.DrawRectangle(new VisualBrush(popup), null, popupRect);
                    drawing.Pop();
                }
                picture.Render(layer);
            }
            var png = new PngBitmapEncoder();
            png.Frames.Add(BitmapFrame.Create(picture));
            using var output = File.Create(Path.Combine(root, name + ".png"));
            png.Save(output);
            Console.WriteLine($"CAPTURE {name}: client {client.ActualWidth:0.##}x{client.ActualHeight:0.##} DIP, {dpi.PixelsPerInchX} DPI");
        }
        app.Startup += async (_, _) =>
        {
            try
            {
                window.Show(); var tabs = (TabControl)window.FindName("Pages");
                await NativeClientSize.Set(window, (FrameworkElement)window.Content, 1280, 760);
                await Until(() => Visuals(window).OfType<TextBlock>().Any(text => AutomationProperties.GetAutomationId(text) == "Operations.ConnectionStatus" && text.Text == UiText.Get("Ops.Connected")));
                await Until(() => Visuals(window).OfType<Border>().Count(border =>
                    AutomationProperties.GetAutomationId(border).StartsWith("Operations.Chain.", StringComparison.Ordinal) && border.IsVisible) == 12);
                Capture("operations-overview");
                if (smoke) Capture("pr19-ops-overview-chain-zh");
                var reconnect = FindButton("Operations.ReconnectNow");
                var offlineLogMode = (RadioButton)window.FindName("OfflineLogMode");
                var onlineLogMode = (RadioButton)window.FindName("OnlineLogMode");
                Check(!reconnect.IsVisible, "a connected observer hides its manual reconnect action");
                tabs.SelectedIndex = 1;
                await Until(() => onlineLogMode.IsChecked == true && ((FrameworkElement)window.FindName("OnlineLogs")).IsVisible);
                Check(offlineLogMode.IsChecked == false, "an observer connected on entry selects the live log source");
                tabs.SelectedIndex = 0;
                if (smoke)
                {
                    var connection = (TextBlock)window.FindName("ConnectionText");
                    var connectionDetails = (TextBlock)window.FindName("ConnectionDetails");
                    File.WriteAllText(Path.Combine(root, "pr12-request-stale"), "fixture");
                    await Until(() => connection.Text == UiText.Get("Ops.StatusExpired") &&
                        connectionDetails.Text == UiText.Get("Ops.Reconnecting") && reconnect.IsVisible && reconnect.IsEnabled);
                    Check(Equals(reconnect.Content, UiText.Get("Ops.ReconnectNow")),
                        "a disconnected observer shows the localized manual reconnect action");
                    Capture("pr12-ops-reconnecting-zh");
                    tabs.SelectedIndex = 1;
                    await Until(() => offlineLogMode.IsChecked == true && ((FrameworkElement)window.FindName("OfflineLogs")).IsVisible);
                    Check(onlineLogMode.IsChecked == false, "entering logs during an interruption selects the offline source");
                    await Until(() => reconnect.IsEnabled);
                    File.WriteAllText(Path.Combine(root, "pr12-request-reconnect"), "fixture");
                    reconnect.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Check(!reconnect.IsEnabled || !reconnect.IsVisible, "a requested reconnect temporarily disables duplicate clicks");
                    await Until(() => connection.Text == UiText.Get("Ops.Connected") && !reconnect.IsVisible && onlineLogMode.IsChecked == true);
                    Check(connectionDetails.Text != UiText.Get("Ops.Reconnecting"),
                        "manual reconnect restores live status, hides the action and returns an automatic log view to its live source");
                    tabs.SelectedIndex = 0;

                    PresentationPreferences.SaveLanguage(installation.Location.ApplicationId, "ru-RU");
                    await Until(() => connection.Text == UiText.Get("Ops.Connected"));
                    Capture("operations-overview-ru");
                    PresentationPreferences.SaveLanguage(installation.Location.ApplicationId, "zh-CN");
                    await Until(() => Visuals(window).OfType<TextBlock>().Any(text => AutomationProperties.GetAutomationId(text) == "Operations.ConnectionStatus" && text.Text == UiText.Get("Ops.Connected")));
                }
                tabs.SelectedIndex = 1;
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                if (smoke)
                {
                    SelectLogMode(offlineLogMode);
                    tabs.SelectedIndex = 0;
                    tabs.SelectedIndex = 1;
                    Check(offlineLogMode.IsChecked == true && onlineLogMode.IsChecked == false,
                        "a manual choice of offline logs remains selected after returning while connected");
                    await Until(() => ((FrameworkElement)window.FindName("OfflineLogs")).IsVisible);
                    var query = (Button)window.FindName("QueryButton");
                    await Until(() => query.IsVisible && query.IsEnabled && ((ComboBox)window.FindName("LogAreas")).SelectedItem is not null);
                    Press(query);
                    var grid = (DataGrid)window.FindName("LogGrid");
                    await Until(() => grid.Items.Count > 0 && query.IsEnabled);
                    var levels = (ComboBox)window.FindName("Level");
                    var keyword = (TextBox)window.FindName("Keyword");
                    PresentationPreferences.SaveLanguage(installation.Location.ApplicationId, "ru-RU");
                    await Until(() => UiText.Language == "ru-RU");
                    ((CheckBox)window.FindName("KeyEvents")).IsChecked = false;
                    keyword.Text = "PR19-LEVEL-";
                    levels.SelectedItem = levels.Items.OfType<ComboBoxItem>().Single(item => Equals(item.Tag, "Error"));
                    Press(query);
                    await Until(() => grid.Items.OfType<SoftwareLogEntry>().Any(entry => entry.Text.Contains("PR19-LEVEL-ERROR", StringComparison.Ordinal)) && query.IsEnabled);
                    Check(grid.Items.Count == 1, "Russian error level filters by the exact canonical code");
                    Button VisiblePreset(string id) => Visuals(window).OfType<Button>().Single(button =>
                        button.IsVisible && AutomationProperties.GetAutomationId(button) == "Operations.LogPreset." + id);
                    Press(VisiblePreset("RecentErrors"));
                    await Until(() => grid.Items.OfType<SoftwareLogEntry>().Any(entry => entry.Text.Contains("PR19-LEVEL-WARNING", StringComparison.Ordinal)) && query.IsEnabled);
                    Check(!grid.Items.OfType<SoftwareLogEntry>().Any(entry => entry.Text.Contains("PR19-LEVEL-INFO", StringComparison.Ordinal)),
                        "recent errors includes warning and excludes information");
                    Capture("pr19-ops-log-presets-ru");
                    Press(VisiblePreset("RcsFaults"));
                    await Until(() => grid.Items.OfType<SoftwareLogEntry>().Any(entry => entry.Text.Contains("PR19-LEVEL-ERROR", StringComparison.Ordinal)) &&
                        !grid.Items.OfType<SoftwareLogEntry>().Any(entry => entry.Text.Contains("PR19-LEVEL-WARNING", StringComparison.Ordinal)) && query.IsEnabled);
                    Press(VisiblePreset("CameraDrops"));
                    await Until(() => grid.Items.OfType<SoftwareLogEntry>().Any(entry => entry.Text.Contains("PR19-LEVEL-WARNING", StringComparison.Ordinal)) &&
                        !grid.Items.OfType<SoftwareLogEntry>().Any(entry => entry.Text.Contains("PR19-LEVEL-ERROR", StringComparison.Ordinal)) && query.IsEnabled,
                        () => $"Camera preset: keyword={keyword.Text}; query={query.IsEnabled}; " +
                            ((TextBlock)window.FindName("LogStatus")).Text + "; events=" + string.Join(", ", grid.Items.OfType<SoftwareLogEntry>().Select(entry => entry.EventCode)));
                    Press(VisiblePreset("Reset"));
                    await Until(() => ((CheckBox)window.FindName("KeyEvents")).IsChecked == true && query.IsEnabled &&
                        grid.Items.OfType<SoftwareLogEntry>().Any(entry => entry.Text.Contains("PR19-LEVEL-ERROR", StringComparison.Ordinal)));
                    Check(keyword.Text.Length == 0 && levels.SelectedIndex == 0 &&
                        Equals(((ComboBoxItem)((ComboBox)window.FindName("TimeRange")).SelectedItem).Tag, "hour"),
                        "reset restores the standard recent key events");
                    PresentationPreferences.SaveLanguage(installation.Location.ApplicationId, "zh-CN");
                    await Until(() => UiText.Language == "zh-CN");
                }
                Capture("operations-logs");
                tabs.SelectedItem = tabs.Items.OfType<TabItem>().Single(tab => Equals(tab.Tag, "parameters"));
                await Until(() => Visuals(window).OfType<OperationsWorkspaceControl>().Any());
                Capture("operations-parameters-locked");
                Check(Equals(AuthorizeButton().Content, UiText.Get("Ops.VerifyPassword")), "unauthorized action has the full password label");
                Press(AuthorizeButton());
                await Until(() => app.Windows.OfType<ManagementModeWindow>().Any(w => w.IsVisible));
                var login = app.Windows.OfType<ManagementModeWindow>().Single(w => w.IsVisible);
                await Until(() => Visuals(login).OfType<PasswordBox>().Any(p => p.Name == "ManagementPassword" && p.IsVisible && p.IsEnabled));
                Visuals(login).OfType<PasswordBox>().Single(p => p.Name == "ManagementPassword").Password = OperationsPassword;
                var enter = Visuals(login).OfType<Button>().Single(b => b.Name == "EnterManagementMode");
                await Until(() => enter.IsVisible && enter.IsEnabled); Press(enter);
                var workspace = Visuals(window).OfType<OperationsWorkspaceControl>().Single();
                var model = (SupplyStationViewModel)workspace.DataContext;
                try { await Until(() => !login.IsVisible && model.HasLoadedConfiguration && model.Fresh && model.IsManagementMode); }
                catch (Exception error)
                {
                    throw new InvalidOperationException($"Native login/load state: login={login.IsVisible}; loaded={model.HasLoadedConfiguration}; fresh={model.Fresh}; grant={model.IsManagementMode}; message={model.Message}; diagnostic={Visuals(window).OfType<TextBox>().FirstOrDefault(b => AutomationProperties.GetAutomationId(b) == "Operations.Failure")?.Text}", error);
                }
                Check(!model.HasUnsavedConfiguration && !model.HasUnsavedDisplayPreferences,
                    "opening professional parameters creates no phantom dirty draft; business=" + model.HasUnsavedConfiguration + "; preferences=" + model.HasUnsavedDisplayPreferences);
                await Until(() => Equals(AuthorizeButton().Content, UiText.Get("Ops.Permissions")) && AuthorizeButton().IsEnabled);
                if (smoke)
                {
                    Press(AuthorizeButton());
                    var options = (System.Windows.Controls.Primitives.Popup)window.FindName("AuthorizationOptions");
                    await Until(() => options.IsOpen);
                    var grantBefore = model.ManagementStatus;
                    var renew = Visuals(options.Child).OfType<Button>().Single(button => AutomationProperties.GetAutomationId(button) == "Operations.RenewAuthorization");
                    Check(renew.IsVisible && renew.IsEnabled && grantBefore.ExpiresAt - DateTimeOffset.UtcNow > TimeSpan.FromMinutes(59),
                        "the active 60-minute grant offers renewal immediately");
                    Capture("pr10-operations-auth-60min-zh", (FrameworkElement)options.Child);
                    Press(renew);
                    await Until(() => model.ManagementStatus.ExpiresAt > grantBefore.ExpiresAt);
                    Check(model.ManagementStatus.SessionId == grantBefore.SessionId,
                        "early renewal through the operations UI extends the same active grant");
                    options.IsOpen = false;
                }
                var editor = Visuals(window).OfType<MaintenancePage>().Single();
                Check(editor.Audience == Ipc.Application.Contracts.SmParameterAudience.Technical, "operations reuses the existing complete editor in technical scope");
                if (smoke)
                {
                    var rcs = model.ParameterEditor!.Components.Single(ParameterOwnership.IsRcs);
                    Check(editor.NavigateToParameter(rcs.InstanceId + "/heartbeat-interval-ms"), "technical heartbeat settings and the live RCS card are reachable");
                    foreach (var locale in new[] { "zh-CN", "ru-RU" })
                    {
                        PresentationPreferences.SaveLanguage(installation.Location.ApplicationId, locale);
                        TextBlock? runtime = null;
                        await Until(() => UiText.Language == locale && model.Fresh &&
                            (runtime = Visuals(editor).OfType<TextBlock>().SingleOrDefault(text => text.IsVisible &&
                                AutomationProperties.GetAutomationId(text) == rcs.InstanceId + "/RuntimeSummary")) is not null);
                        var scroll = Visuals(editor).OfType<ScrollViewer>().First(view => view.IsVisible && Visuals(view).Contains(runtime!));
                        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                        scroll.ScrollToTop();
                        await Until(() => scroll.VerticalOffset == 0);
                        var runtimeText = UiText.Format("Runtime.ConnectionStatus", UiText.Get("Runtime.ServiceReady"), "");
                        await Until(() => runtime!.Text == runtimeText && Visuals(scroll).OfType<TextBlock>()
                            .Any(text => text.IsVisible && text.Text == UiText.Get("Runtime.CheckServiceHeartbeat")));
                        var caption = Visuals(scroll).OfType<TextBlock>().Single(text => text.IsVisible && text.Text == UiText.Get("Runtime.CheckServiceHeartbeat"));
                        Check(caption.TranslatePoint(new Point(0, caption.ActualHeight), scroll).Y <= scroll.ViewportHeight &&
                            Visuals(scroll).OfType<TextBox>().Any(box => box.Text == UiText.Format("Runtime.Address", rcs.Target)) &&
                            Visuals(scroll).OfType<Button>().Any(button => Equals(button.Content, UiText.Get("Runtime.ConnectionDiagnostics"))),
                            $"{locale} shows the live RCS address, status and diagnostics within the initial viewport");
                        Capture("pr12-ops-params-rcs-runtime-" + locale[..2]);
                    }
                    PresentationPreferences.SaveLanguage(installation.Location.ApplicationId, "zh-CN");
                    await Until(() => UiText.Language == "zh-CN");
                }
                bool PageChoiceVisible() => Visuals(window).OfType<ComboBox>().Any(choice =>
                    AutomationProperties.GetAutomationId(choice) == "Technical.WorkstationPage" && choice.IsVisible);
                ComboBox PageChoice() => Visuals(window).OfType<ComboBox>().Single(choice =>
                    AutomationProperties.GetAutomationId(choice) == "Technical.WorkstationPage" && choice.IsVisible);
                Check(editor.NavigateToParameter("WorkstationPage"), "technical page selector is reachable");
                await Until(PageChoiceVisible);
                var directory = Visuals(editor).OfType<ListBox>().Single(list => list.Name == "ParameterDirectory");
                var groups = directory.Items.Groups!.OfType<System.Windows.Data.CollectionViewGroup>().ToArray();
                Check(groups.Select(group => (string)group.Name).SequenceEqual(new[] { "本站接入", "相机", "分拣规则", "系统维护" }) &&
                    groups.Single(group => Equals(group.Name, "系统维护")).Items.Contains(directory.SelectedItem),
                    "professional parameters have four groups and the selected workstation page belongs to system maintenance");
                Check(!Visuals(editor).OfType<TabControl>().Any(control => control.Name == "TechnicalTabs"),
                    "professional parameters use the shared form with no engineering tab shell");
                var toolMenu = Visuals(editor).OfType<MenuItem>().Single(item => item.Name == "AdvancedToggle" && item.IsVisible);
                Check(toolMenu.Items.OfType<MenuItem>().Select(AutomationProperties.GetAutomationId)
                    .SequenceEqual(new[] { "Technical.ImportTemplate", "Technical.ExportTemplate", "ReconnectAllDevices" }) &&
                    toolMenu.Items.Count == 3, "More tools has only station template import/export and reconnect");
                if (smoke)
                {
                    toolMenu.IsSubmenuOpen = true;
                    var popup = (System.Windows.Controls.Primitives.Popup)toolMenu.Template.FindName("PART_Popup", toolMenu);
                    await Until(() => popup?.Child is FrameworkElement { IsVisible: true, ActualHeight: > 0 });
                    Capture("pr11-ops-params-clean-nav-and-tools-zh", (FrameworkElement)popup!.Child);
                    toolMenu.IsSubmenuOpen = false;
                }
                var pageChoice = PageChoice();
                var originalPage = pageChoice.SelectedValue;
                var originalPolicyPage = model.StructuredPolicy!.WorkstationPage;
                Check(pageChoice.IsEnabled && pageChoice.Items.Count == 3 && pageChoice.ActualHeight >= 44,
                    "professional parameters offer both workstation pages and the installer default");
                var alternatePage = Equals(originalPage, "tote-station") ? "supply-station" : "tote-station";
                pageChoice.SelectedValue = alternatePage;
                await Until(() => model.HasUnsavedConfiguration);
                pageChoice.SelectedValue = originalPage;
                await Until(() => !model.HasUnsavedConfiguration);
                if (smoke)
                {
                    Capture("operations-workstation-page-switch-zh");
                    Check(editor.NavigateToParameter("HistoryDays") && !editor.NavigateToParameter("BackupEnabled"),
                        "storage parameters retain the history policy without a scheduled-backup page");
                    await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                    Capture("pr15-ops-storage-zh");
                    PresentationPreferences.SaveLanguage(installation.Location.ApplicationId, "ru-RU");
                    await Until(() => UiText.Language == "ru-RU");
                    Check(editor.NavigateToParameter("WorkstationPage"), "localized technical page selector is reachable");
                    await Until(PageChoiceVisible);
                    var localeDefault = UiText.Format("Page.FollowPackage", UiText.Get("Page.Supply"));
                    await Until(() => Visuals(PageChoice()).OfType<TextBlock>().Any(text => text.Text == localeDefault) &&
                        Visuals(window).OfType<TextBlock>().Any(text => text.IsVisible && text.Text == UiText.Get("Page.WhenIdle")));
                    Capture("operations-workstation-page-switch-ru");
                    Check(editor.NavigateToParameter("HistoryDays"), "localized history policy remains reachable");
                    await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                    Capture("pr15-ops-storage-ru");
                    Check(editor.NavigateToParameter("WorkstationPage"), "return to the workstation page preference");
                    await Until(PageChoiceVisible);
                    var footer = Visuals(window).OfType<TextBlock>().Single(text =>
                        AutomationProperties.GetAutomationId(text) == "Parameters.FooterStatus");
                    var searchHint = Visuals(window).OfType<TextBlock>().Single(text =>
                        AutomationProperties.GetAutomationId(text) == "ParameterSearch.Placeholder");
                    var authorization = Visuals(window).OfType<TextBlock>().Single(text =>
                        AutomationProperties.GetAutomationId(text) == "Operations.AuthorizationStatus");
                    await Until(() => footer.Text == UiText.Get("Param.AllApplied") &&
                        searchHint.Text == UiText.Get("Param.SearchPlaceholder") &&
                        authorization.Text.StartsWith(UiText.Format("Ops.GrantExpires", ""), StringComparison.Ordinal));
                    Check(searchHint.TextWrapping == TextWrapping.NoWrap &&
                        !new[] { footer.Text, searchHint.Text, authorization.Text }.Any(text => text.Any(c => c is >= '\u3400' and <= '\u9fff')),
                        "Russian search, authorization and clean footer use single-language strings");
                    Check(Visuals(AuthorizeButton()).OfType<System.Windows.Shapes.Path>().Any(icon => icon.Data is not null),
                        "the authorization button renders an unlock icon with the localized action");
                    Capture("pr7a-operations-params-clean-ru");
                    var menu = Visuals(window).OfType<MenuItem>().Single(item => item.Name == "AdvancedToggle" && item.IsVisible);
                    menu.IsSubmenuOpen = true;
                    var menuPopup = (System.Windows.Controls.Primitives.Popup)menu.Template.FindName("PART_Popup", menu);
                    await Until(() => menuPopup?.Child is FrameworkElement { IsVisible: true, ActualHeight: > 0 });
                    var menuBody = (FrameworkElement)menuPopup!.Child;
                    foreach (var (id, label) in new[] { ("Technical.ExportTemplate", "Field.ExportTemplate"), ("Technical.ImportTemplate", "Field.ImportTemplate") })
                    {
                        var item = Visuals(menuBody).OfType<MenuItem>().Single(row => AutomationProperties.GetAutomationId(row) == id);
                        Check(item.IsVisible && Equals(item.Header, UiText.Get(label)), "Russian station template action is visible: " + id);
                    }
                    Capture("pr7b-operations-template-menu-ru", menuBody);
                    menu.IsSubmenuOpen = false;
                    var revision = model.Snapshot!.Configuration.Revision;
                    PageChoice().SelectedValue = alternatePage;
                    await Until(() => model.HasUnsavedConfiguration && FindButton("Parameters.Discard").IsVisible);
                    Check(footer.Text == UiText.Format("Param.DirtyCount", 1),
                        $"footer counts the actual edited field ({footer.Text}; {string.Join(", ", model.GetConfigurationChangeItems().Select(change => change.TechnicalPath))})");
                    Check(Equals(FindButton("Parameters.Save").Content, UiText.Get("Param.SaveApply")) && FindButton("Parameters.Save").IsEnabled,
                        "a single parameter change displays the dirty count and available Save and Apply action");
                    Capture("pr7a-operations-params-dirty-ru");
                    _ = window.Dispatcher.BeginInvoke(new Action(window.Close));
                    Button? keepEditing = null;
                    await Until(() => (keepEditing = window.OwnedWindows.OfType<Window>().Where(child => child.IsVisible)
                        .SelectMany(child => Visuals(child).OfType<Button>()).FirstOrDefault(button =>
                            AutomationProperties.GetAutomationId(button) == "Parameters.Leave.KeepEditing")) is not null);
                    Press(keepEditing!);
                    await Until(() => window.IsEnabled && model.HasUnsavedConfiguration && FindButton("Parameters.Discard").IsEnabled);
                    Press(FindButton("Parameters.Discard"));
                    try { await Until(() => !model.HasUnsavedConfiguration && footer.Text == UiText.Get("Param.AllApplied")); }
                    catch (TimeoutException error)
                    {
                        throw new InvalidOperationException($"Discard did not clear the draft: {footer.Text}; selected page={model.StructuredPolicy?.WorkstationPage}; draft={model.HasUnsavedConfiguration}", error);
                    }
                    Check(model.StructuredPolicy?.WorkstationPage == originalPolicyPage && model.Snapshot.Configuration.Revision == revision &&
                        !FindButton("Parameters.Discard").IsVisible,
                        "continuing to edit retains the draft and discard restores the saved form without a revision");
                    Check(editor.NavigateToParameter("WorkstationPage"), "the restored form remains reachable after discard");
                    await Until(PageChoiceVisible);
                    Check(Equals(PageChoice().SelectedValue, originalPage), "the restored form displays the saved workstation page");
                    PresentationPreferences.SaveLanguage(installation.Location.ApplicationId, "zh-CN");
                    await Until(() => UiText.Language == "zh-CN");
                }
                Check(editor.NavigateToParameter("ReadTimeoutMs"), "technical read deadline is reachable in the real operations editor");
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                Check(!editor.NavigateToParameter("StationCode"), "technical editor cannot navigate to the removed field-owned station code");
                Check(!editor.NavigateToParameter("ThemeId") && !Visuals(window).OfType<ComboBox>().Any(choice =>
                    AutomationProperties.GetAutomationId(choice) == "StationSettings.Theme"), "technical editor does not expose the per-user theme selector");
                Check(!model.Snapshot!.Paused && (loseOwner ? model.Snapshot.Positions!.Single(p => p.Id == "right").Admit : model.Snapshot.Positions!.All(p => p.Admit)), "native login and professional page leave legitimate admission open; existing parcel ownership is retained");
                tabs.SelectedItem = tabs.Items.OfType<TabItem>().Single(tab => Equals(tab.Tag, "debug"));
                await Until(() => Visuals(window).OfType<Button>().Any(button =>
                    AutomationProperties.GetAutomationId(button) == "Operations.DeviceView" && button.IsVisible));
                Press(FindButton("Operations.DeviceView"));
                await Until(() => Visuals(window).OfType<UserControl>().Any(c => c.IsVisible && c.GetType().Name == "StationDebugControl"));
                Check(!(await model.Application.SnapshotAsync()).Paused && !FindButton("Operations.EnterDebug").IsVisible,
                    "opening the camera segment leaves production running");
                Press(FindButton("Operations.DebugRecords"));
                await Until(() => System.Windows.Controls.Primitives.Selector.GetIsSelected(FindButton("Operations.DebugRecords")));
                Check(!(await model.Application.SnapshotAsync()).Paused, "opening debug records leaves production running");
                Press(FindButton("Operations.DebugScan"));
                await Until(() => FindButton("Operations.EnterDebug") is { IsEnabled: true, IsVisible: true });
                Check(!(await model.Application.SnapshotAsync()).Paused, "selecting scanning only offers the explicit station-wide pause entry");
                Capture("pr18-operations-debug-segments-zh");
                var confirm = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
                confirm.Tick += (_, _) =>
                {
                    var dialog = FindWindow("#32770", UiText.Get("Ops.ConfirmDebugTitle"));
                    if (dialog == IntPtr.Zero) return;
                    GetWindowThreadProcessId(dialog, out var process);
                    if (process == Environment.ProcessId) { SendMessage(dialog, 0x111, new IntPtr(1), IntPtr.Zero); confirm.Stop(); }
                };
                confirm.Start(); Press(FindButton("Operations.EnterDebug"));
                await Until(() => FindButton("Operations.ExitDebug").IsEnabled && Visuals(window).OfType<UserControl>().Any(c => c.GetType().Name == "StationDebugControl"));
                await Until(() => model.Snapshot!.Positions!.All(p => !p.Admit));
                if (smoke)
                {
                    var debugView = Visuals(window).OfType<UserControl>().Single(c => c.GetType().Name == "StationDebugControl");
                    var calibration = Visuals(debugView).OfType<Button>().Single(button => AutomationProperties.GetAutomationId(button) == "CameraPreview.CalibrateEmptyTray");
                    var calibrationStatus = Visuals(debugView).OfType<TextBlock>().Single(text => AutomationProperties.GetAutomationId(text) == "Debug.CalibrationStatus");
                    PositionSnapshot? LeftPosition() => model.Snapshot?.Positions?.SingleOrDefault(p => p.Id == "left");
                    TrayPresenceModelSnapshot? Tray() => LeftPosition()?.TrayPresence;
                    string DescribeCalibration()
                    {
                        var tray = Tray();
                        return $"Calibration label='{calibrationStatus.Text}', tray status='{tray?.Status}', " +
                            $"continuous frames={tray?.StableFrames}, spanMs={tray?.CandidateSpanMs}, " +
                            $"calibrating={tray?.Calibrating}, calibrated={tray?.Calibrated}, presence={tray?.Presence}.";
                    }
                    bool Confirmed() => calibrationStatus.Text == UiText.Get("Debug.TrayConfirmed") &&
                        Tray() is { Calibrated: true, Calibrating: false, Presence: TrayPresence.Absent };

                    await Until(() => calibration.IsEnabled && calibrationStatus.Text == UiText.Get("Debug.Uncalibrated"), DescribeCalibration);
                    var device = LeftPosition()!.ReaderDeviceId;
                    for (var attempt = 1; attempt <= 2; attempt++)
                    {
                        await WaitForCalibrationPreview((ICameraDiagnostics)model.Application, device, DescribeCalibration);
                        await Until(() => calibration.IsEnabled, DescribeCalibration);
                        var previousFailure = Tray()?.Status;
                        var observedTeaching = false;
                        Press(calibration);
                        await Until(() =>
                        {
                            var tray = Tray();
                            observedTeaching |= tray?.Calibrating == true;
                            return Confirmed() || tray is { Calibrating: false, Status: var status } &&
                                status.StartsWith("校准失败", StringComparison.Ordinal) &&
                                (observedTeaching || status != previousFailure);
                        }, DescribeCalibration);
                        if (Confirmed()) break;

                        if (attempt != 1 || !IsCalibrationContinuityFailure(Tray()?.Status))
                            throw new InvalidOperationException(DescribeCalibration());
                        Console.WriteLine("RETRY OPERATIONS calibration stopped for a discontinuous frame stream. " + DescribeCalibration());
                    }
                    Check(Confirmed(), "the real driver confirms an empty tray after explicit calibration");
                    var surface = (FrameworkElement)window.Content;
                    Check(calibration.TranslatePoint(new Point(0, calibration.ActualHeight), surface).Y <= surface.ActualHeight - 48,
                        "calibration action fits below the live picture without scrolling");
                    Capture("operations-debug-calibration");
                    var request = (TextBox)debugView.FindName("requestBarcode");
                    request.Text = "6950123456789";
                    await Until(() => ((Button)debugView.FindName("prepare")).IsEnabled);
                    Press((Button)debugView.FindName("prepare"));
                    var send = (Button)debugView.FindName("send");
                    await Until(() => ((TextBox)debugView.FindName("requestBody")).Text.Length > 0 && send.IsEnabled);
                    Press(send);
                    await Until(() => ((TextBox)debugView.FindName("responseBody")) is { IsVisible: true, Text.Length: > 0 });
                }
                Capture("operations-debug-authorized");
                if (smoke)
                {
                    var debugView = Visuals(window).OfType<UserControl>().Single(c => c.GetType().Name == "StationDebugControl");
                    var surface = (FrameworkElement)window.Content;
                    foreach (var part in new[] { "requestBody", "responseBody" })
                    {
                        var box = (TextBox)debugView.FindName(part);
                        var bottom = box.TranslatePoint(new Point(0, box.ActualHeight), surface).Y;
                        Check(box.ActualHeight >= 6 * box.FontSize * box.FontFamily.LineSpacing && bottom <= surface.ActualHeight - 32,
                            $"{part} keeps six full lines in view at 1280×760 DIP (box {box.ActualHeight}, bottom {bottom})");
                    }
                    var telemetry = Visuals(debugView).OfType<Border>().Single(item => AutomationProperties.GetAutomationId(item) == "Debug.CameraTelemetry");
                    await Until(() => telemetry.IsVisible && Visuals(telemetry).OfType<TextBlock>().Count(text =>
                        text.Text.EndsWith(" FPS", StringComparison.Ordinal) || text.Text.EndsWith(" μs", StringComparison.Ordinal) ||
                        text.Text.EndsWith(" dB", StringComparison.Ordinal)) == 4);
                    Capture("pr7b-operations-debug-telemetry-zh");
                    PresentationPreferences.SaveLanguage(installation.Location.ApplicationId, "ru-RU");
                    await Until(() => UiText.Language == "ru-RU" && Visuals(telemetry).OfType<TextBlock>().Any(text =>
                        text.Text.StartsWith(UiText.Format("Debug.MeasuredFps", ""), StringComparison.Ordinal) &&
                        text.Text.EndsWith(" FPS", StringComparison.Ordinal)));
                    var culture = System.Globalization.CultureInfo.CurrentCulture;
                    var opticLabels = new[]
                    {
                        UiText.Format("Debug.DeviceFps", 20d.ToString("N1", culture) + " FPS"),
                        UiText.Format("Debug.ExposureTime", 4500d.ToString("N0", culture) + " μs"),
                        UiText.Format("Debug.CameraGain", 6d.ToString("N1", culture) + " dB")
                    };
                    var visibleMetrics = Visuals(telemetry).OfType<TextBlock>().Select(text => text.Text).ToArray();
                    Check(opticLabels.All(label => visibleMetrics.Contains(label, StringComparer.Ordinal)),
                        "Russian telemetry retains the exact simulated camera values");
                    var calibration = (Button)debugView.FindName("calibrate");
                    Check(calibration.IsVisible && calibration.TranslatePoint(new Point(0, calibration.ActualHeight), surface).Y <= surface.ActualHeight - 36,
                        "Russian calibration stays above the workspace footer");
                    await Until(() => model.Fresh);
                    Check(!Visuals(telemetry).OfType<TextBlock>().Any(text => text.Text.Any(c => c is >= '\u3400' and <= '\u9fff')) &&
                        telemetry.TranslatePoint(new Point(0, telemetry.ActualHeight), surface).Y <= surface.ActualHeight - 36,
                        "Russian telemetry is localized and fully above the workspace footer");
                    foreach (var part in new[] { "requestBody", "responseBody" })
                    {
                        var box = (TextBox)debugView.FindName(part);
                        var bottom = box.TranslatePoint(new Point(0, box.ActualHeight), surface).Y;
                        var minimum = 6 * box.FontSize * box.FontFamily.LineSpacing;
                        Check(box.ActualHeight >= minimum && bottom <= surface.ActualHeight - 32,
                            $"{part} still fits after switching to Russian (height {box.ActualHeight:F1}, minimum {minimum:F1}, bottom {bottom:F1})");
                    }
                    Capture("pr7b-operations-debug-telemetry-ru");
                    PresentationPreferences.SaveLanguage(installation.Location.ApplicationId, "zh-CN");
                    await Until(() => UiText.Language == "zh-CN");
                }
                if (loseOwner)
                {
                    Console.WriteLine("READY");
                    await Task.Run(() => Console.ReadLine());
                    var channel = (OperationsControlClient)typeof(OperationsWindow).GetField("control", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(window)!;
                    await Until(() => !channel.Connected);
                    window.Close(); return;
                }
                Press(FindButton("Operations.ExitDebug"));
                await Until(() => model.Snapshot is { Paused: false, Positions: { } positions } &&
                    (smoke ? positions.Single(p => p.Id == "right").Admit : positions.All(p => p.Admit)) &&
                    FindButton("Operations.EnterDebug").IsEnabled);
                tabs.SelectedItem = tabs.Items.OfType<TabItem>().Single(tab => Equals(tab.Tag, "maintenance"));
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                Capture("operations-maintenance");
                var banner = Visuals(window).OfType<Border>().Single(item =>
                    AutomationProperties.GetAutomationId(item) == "Operations.Maintenance.ActiveExceptions");
                var actionIds = new[] { "Operations.Maintenance.Diagnostics", "Operations.Maintenance.Supply", "Operations.Maintenance.Offline" };
                Check(banner.Visibility == Visibility.Collapsed && actionIds.All(id => Visuals(window).OfType<FrameworkElement>()
                    .Count(item => item.IsVisible && AutomationProperties.GetAutomationId(item) == id) == 1) &&
                    !Visuals(window).OfType<FrameworkElement>().Any(item => item.IsVisible &&
                        AutomationProperties.GetAutomationId(item) is "Operations.Maintenance.Responsibilities" or "Settings.FaultGuide" or "Operations.Maintenance.Backups"),
                    "normal maintenance shows three direct actions and collapses exception responsibility");
                foreach (var locale in new[] { "zh-CN", "en-US", "ru-RU" })
                {
                    PresentationPreferences.SaveLanguage(installation.Location.ApplicationId, locale);
                    await Until(() => UiText.Language == locale && window.Title ==
                        UiText.Get(InstallationIdentity.IsTest ? "Window.OperationsTest" : "Ops.Title"));
                    await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                    var offline = FindButton("Operations.Maintenance.Offline");
                    var view = Visuals(window).OfType<ScrollViewer>().Single(scroll =>
                        scroll.Content is Panel group && Visuals(group).Contains(offline));
                    var footerText = Visuals(offline).OfType<TextBlock>().ToArray();
                    if (smoke)
                    {
                        Capture("pr8-operations-maintenance-" + locale);
                        if (locale is "zh-CN" or "ru-RU")
                        {
                            Capture("pr11-ops-maintenance-clean-" + locale[..2]);
                            Capture("pr15-ops-maintenance-" + locale[..2]);
                        }
                    }
                    Check(view.VerticalOffset == 0 && offline.ActualHeight >= 64 && footerText.Length == 2 &&
                        footerText[0].Text == UiText.Get("Ops.OpenOfflineAction") && footerText[1].Text == UiText.Get("Ops.OfflineMaintenanceScope") &&
                        footerText.All(text => text.TextWrapping == TextWrapping.Wrap &&
                            text.TranslatePoint(new Point(0, text.ActualHeight), view).Y <= view.ViewportHeight - 2),
                        $"{locale} maintenance shows the full offline title and description at 1280×760 DIP " +
                        $"(viewport {view.ViewportHeight:F1}, button {offline.ActualHeight:F1}, bottom {offline.TranslatePoint(new Point(0, offline.ActualHeight), view).Y:F1}).");
                }
                PresentationPreferences.SaveLanguage(installation.Location.ApplicationId, "zh-CN");
                await Until(() => UiText.Language == "zh-CN");
                if (smoke)
                {
                    File.WriteAllText(Path.Combine(root, "pr11-request-unknown"), "fixture");
                    await Until(() => model.Fresh && banner.IsVisible && model.Snapshot?.Operations.Any(operation =>
                        operation.PositionId == "right" && operation.State == Ipc.Application.Contracts.ParcelState.WcsUnknown) == true);
                    var recover = FindButton("Operations.Maintenance.RecoverRight");
                    Check(recover.IsVisible && recover.IsEnabled && !FindButton("Operations.Maintenance.RecoverLeft").IsVisible &&
                        !Visuals(window).OfType<FrameworkElement>().Any(item => item.IsVisible && AutomationProperties.GetAutomationId(item) == "Operations.Maintenance.ConfirmRestore"),
                        "one real Unknown target displays only its own direct recovery action");
                    Check(Visuals(window).OfType<TextBlock>().Single(text => AutomationProperties.GetAutomationId(text) ==
                        "Operations.Maintenance.PendingRight").Text == UiText.Format("Ops.DebugPendingItems", 1) &&
                        Visuals(window).OfType<TextBlock>().Single(text => AutomationProperties.GetAutomationId(text) ==
                        "Operations.Maintenance.StateRight").Text == UiText.Get("Ops.ReviewLaneRunning"),
                        "the active exception displays one pending item and the actual lane stop prerequisite");
                    Capture("pr11-ops-maintenance-exception-banner-zh");
                    Press(recover);
                    Window? recovery = null;
                    try
                    {
                        await Until(() => (recovery = window.OwnedWindows.OfType<Window>().SingleOrDefault(child => child.IsVisible &&
                            child.Title == UiText.Get("Ops.ReviewRightTitle"))) is not null);
                    }
                    catch (TimeoutException error)
                    {
                        throw new InvalidOperationException("Original-request evidence did not open: " + model.Message +
                            " / " + string.Join(", ", window.OwnedWindows.OfType<Window>().Where(child => child.IsVisible).Select(child => child.Title)), error);
                    }
                    var disable = Visuals(recovery!).OfType<Button>().Single(button =>
                        AutomationProperties.GetAutomationId(button) == "Ops.DisableLaneForReview");
                    var record = Visuals(recovery!).OfType<Button>().Single(button => Equals(button.Content, UiText.Get("Ops.RecordRemoteReview")));
                    Check(Visuals(recovery!).OfType<TextBox>().Single().MaxLength == 2048 && disable.IsVisible && disable.IsEnabled && !record.IsEnabled &&
                        Visuals(recovery!).OfType<TextBlock>().Any(text => text.Text == UiText.Get("Ops.DisableLaneReviewHelp")),
                        "exception review explains the lane stop prerequisite and blocks evidence submission until then");
                    Press(disable);
                    await Until(() => record.IsEnabled && !disable.IsVisible && model.Snapshot?.Positions?.Single(position =>
                        position.Id == "right").SupplyControl?.Mode == StationPositionMode.Disabled);
                    Check(model.Snapshot is { Paused: false, Positions: { } maintained } &&
                        maintained.Single(position => position.Id == "left").SupplyControl?.Mode == StationPositionMode.Enabled &&
                        maintained.Single(position => position.Id == "right").Arrival?.TargetOperation is not null,
                        "authorized remote stop changes only the target lane and retains its original dispatch fence");
                    recovery!.Close();

                    File.WriteAllText(Path.Combine(root, "request-membership"), "fixture");
                    var reviewLeft = FindButton("Operations.Maintenance.RecoverLeft");
                    await Until(() => reviewLeft.IsVisible && reviewLeft.IsEnabled && model.Snapshot?.Positions?.Single(p =>
                        p.Id == "left").Arrival is { TargetOperation: null, MembershipReview: { PreviouslyIncluded: true, CanConfirm: true } });
                    Capture("ops-membership-only-zh");
                    Press(reviewLeft);
                    Window? memberDialog = null;
                    await Until(() => (memberDialog = window.OwnedWindows.OfType<Window>().SingleOrDefault(child =>
                        child.IsVisible && child.Title == UiText.Get("Ops.MembershipLeft"))) is not null);
                    var entry = Visuals(memberDialog!).OfType<TextBox>().Single(box => AutomationProperties.GetAutomationId(box) == "Ops.ReviewEvidence");
                    var submitReview = Visuals(memberDialog!).OfType<Button>().Single(button => Equals(button.Content, UiText.Get("Ops.RecordRemoteReview")));
                    var status = Visuals(memberDialog!).OfType<TextBlock>().Single(block => AutomationProperties.GetAutomationId(block) == "Ops.ReviewFeedback");
                    void VerifyFeedback(string key)
                    {
                        memberDialog!.UpdateLayout();
                        var origin = status.TranslatePoint(new Point(), submitReview);
                        Check(status.Text == UiText.Get(key) && status.IsVisible && status.ActualHeight > 0 &&
                            status.Parent is DockPanel && origin.Y + status.ActualHeight <= 0 &&
                            status.TranslatePoint(new Point(), memberDialog).Y >= 0,
                            $"review feedback {key} is fully visible above the actions outside the scrolling form");
                    }
                    Check(submitReview.IsEnabled && Visuals(memberDialog!).OfType<TextBlock>().Any(t => t.Text == UiText.Get("Ops.MembershipIncluded")),
                        "membership-only review shows the old member and confirmed withdrawal without a fictitious parcel");
                    VerifyFeedback("Ops.MembershipReady");
                    Capture("ops-membership-dialog-zh", (FrameworkElement)memberDialog!.Content);
                    Press(submitReview);
                    await Until(() => entry.IsKeyboardFocused && memberDialog.IsVisible);
                    VerifyFeedback("Ops.RemoteReviewEvidenceRequired");
                    entry.Text = "SYNTHETIC: peer completed all previous handlers and confirmed removal of the left position";
                    Press(submitReview);
                    await Until(() => !memberDialog.IsVisible && !reviewLeft.IsVisible && recover.IsVisible && recover.IsEnabled);
                    Check(model.Snapshot?.Positions?.Single(p => p.Id == "left") is
                        { SupplyControl.Mode: StationPositionMode.Disabled, Arrival.MembershipReview: null } &&
                        model.Snapshot.Positions.Single(p => p.Id == "right").Arrival?.TargetOperation is not null,
                        "authorized IPC review clears the membership alone and preserves the other lane's original");

                    tabs.SelectedItem = tabs.Items.OfType<TabItem>().Single(tab => Equals(tab.Tag, "rounds"));
                    await Until(() => Visuals(window).OfType<ParcelRoundHistoryControl>().Any(control => control.IsVisible));
                    Press(FindButton("PositionHistory.QueryRounds"));
                    await Until(() => Visuals(window).OfType<DataGrid>().Any(table =>
                        AutomationProperties.GetAutomationId(table) == "PositionHistory.RoundRows" && table.IsVisible && table.Items.Count > 0));
                    Check(!(await model.Application.SnapshotAsync()).Paused, "authorized parcel rounds open across IPC without a supply pause");
                    Capture("pr19-ops-rounds-zh");
                }
                tabs.SelectedIndex = 1;
                SelectLogMode(onlineLogMode);
                await Until(() => onlineLogMode.IsChecked == true && offlineLogMode.IsChecked == false &&
                    !((FrameworkElement)window.FindName("OfflineLogs")).IsVisible && Visuals(window).OfType<SoftwareLogControl>().Any());
                var fullLogs = Visuals(window).OfType<SoftwareLogControl>().Single();
                await Until(() => !(bool)typeof(SoftwareLogControl).GetField("busy", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(fullLogs)! &&
                    Visuals(fullLogs).OfType<DataGrid>().Any(g => g.Items.Count > 0));
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle); window.UpdateLayout();
                Check(!model.HasUnsavedConfiguration && !model.HasUnsavedDisplayPreferences, "ordinary page navigation does not modify the retained parameter draft");
                window.Close();
            }
            catch (Exception error) { Console.Error.WriteLine(error); Environment.Exit(1); }
        };
        app.Run();
        if (Environment.ExitCode != 0) throw new InvalidOperationException("Stage2 native operations verification failed");
    }
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindWindow(string kind, string title);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr window, out int process);
    [DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr window, uint message, IntPtr wparam, IntPtr lparam);
}
