using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Ipc.Application.Contracts;
using Ipc.Diagnostics;
using Ipc.Platform;
using Ipc.Presentation.Wpf;
using Ipc.Application.Sportmaster;
using Ipc.Application.Sportmaster.Desktop;
using Ipc.Application.ParcelFlow.Desktop;

namespace Ipc.Operations.Desktop;

public partial class OperationsWindow : Window
{
    readonly OperationsInstallation installation;
    readonly OperationsClient client;
    readonly OperationsControlClient control;
    readonly OperationsWorkspaceControl workspace;
    ContentControl? workspaceHost;
    readonly CancellationTokenSource lifetime = new();
    readonly SemaphoreSlim reconnectSignal = new(0, 1);
    bool manualLogMode;
    readonly DispatcherTimer freshness = new() { Interval = TimeSpan.FromMilliseconds(250) };
    Task observation = Task.CompletedTask, discovery = Task.CompletedTask, queryTask = Task.CompletedTask;
    CancellationTokenSource? queryStop;
    SoftwareLogReader? logs;
    SoftwareLogQuery? applied;
    SoftwareLogPreset? preset;
    string? selection, logDirectory;
    int offset;
    bool canClose, closing;
    long observedTicks;
    readonly List<string> installationNotices = [];
    OperationsOverview? current;
    sealed record Area(string Directory, string Station, bool Production);
    sealed record PositionCard(string Title, string Status, bool AllowsSupply,
        string Vehicle, string Round, string Operation, string Manual, string Notice)
    {
        public ChainCard[] Chain { get; init; } = [];
    }
    sealed record ChainCard(string AutomationId, string Label, string State, string Help);
    sealed record DeviceCard(string Title, string Status, string Detail, bool Confirmed = false);

    public OperationsWindow(OperationsInstallation installation)
    {
        InitializeComponent(); UiTypography.Apply(this);
        SetResourceReference(TitleProperty, InstallationIdentity.IsTest ? "Window.OperationsTest" : "Ops.Title");
        this.installation = installation; client = new(installation);
        control = new(installation);
        workspace = new(new OperationsRemoteApplication(control, new(installation.Location.ConfigurationDirectory, installation.Location.DataRoot)),
            () => control.ConnectAsync(lifetime.Token), () => control.Connected, OfflineMaintenance);
        AuthorizationStatusHost.Content = workspace.AuthorizationStatus;
        AuthorizationActionHost.Content = workspace.AuthorizationAction;
        AuthorizationDetailsHost.Content = workspace.AuthorizationDetails;
        TechnicalFailureHost.Content = workspace.TechnicalFailure;
        workspace.AuthorizationOptionsRequested += (_, _) => AuthorizationOptions.IsOpen = true;
        workspace.AuthorizationOptionsClosed += (_, _) => AuthorizationOptions.IsOpen = false;
        WorkspaceNoticeHost.Content = workspace.Feedback;
        workspace.NavigationRequested += (_, target) =>
        {
            Pages.SelectedItem = Pages.Items.OfType<TabItem>().First(tab => Equals(tab.Tag, target));
        };
        OnlineLogMode.Checked += (_, _) => ShowOnlineLogs();
        OfflineLogMode.Checked += (_, _) =>
        {
            OnlineLogs.Visibility = Visibility.Collapsed;
            OfflineLogs.Visibility = Visibility.Visible;
        };
        ConnectionDetails.Text = UiText.Get("Ops.CheckConnection");
        ShowDeviceCards(null, DateTimeOffset.UtcNow);
        LogPresets.Content = LogTroubleshootingPresets.Create(SportmasterLogPresets.All, ApplyLogPreset);
        LogAreas.SelectionChanged += FiltersChanged; TimeRange.SelectionChanged += FiltersChanged; Level.SelectionChanged += FiltersChanged;
        SourceFilter.TextChanged += FiltersChanged; Keyword.TextChanged += FiltersChanged;
        KeyEvents.Checked += FiltersChanged; KeyEvents.Unchecked += FiltersChanged;
        Loaded += (_, _) =>
        {
            if (closing) return;
            observation = Observe();
            freshness.Tick += (_, _) =>
            {
                if (current is not null && (Stopwatch.GetElapsedTime(observedTicks) > OperationsProtocol.Freshness ||
                    DateTimeOffset.UtcNow - current.CapturedAt > OperationsProtocol.Freshness ||
                    current.Devices.Any(d => d.Ready && d.ValidUntil <= DateTimeOffset.UtcNow)))
                    Invalidate("Ops.StatusExpired", "Ops.Reconnecting");
            };
            freshness.Start();
            discovery = DiscoverLogs();
        };
        Closing += ClosingWindow;
        var hostResources = System.Windows.Application.Current?.Resources ?? Resources;
        var theme = new WorkstationThemeBinding(installation.Location.ApplicationId, hostResources, Dispatcher,
            ReportInstallationNotice);
        var language = new WorkstationLanguageBinding(installation.Location.ApplicationId, hostResources, Dispatcher,
            ReportInstallationNotice, watchOtherProcesses: true);
        PropertyChangedEventManager.AddHandler(UiText.Current, LanguageUpdated, "Item[]");
        LanguageUpdated(this, new("Item[]"));
        Closed += (_, _) =>
        {
            PropertyChangedEventManager.RemoveHandler(UiText.Current, LanguageUpdated, "Item[]");
            language.Dispose(); theme.Dispose(); reconnectSignal.Dispose(); lifetime.Dispose();
        };
    }

    void LanguageUpdated(object? sender, PropertyChangedEventArgs args)
    {
        RenderInstallation();
        if (current is { } overview) ShowOverview(overview);
        else ShowDeviceCards(null, DateTimeOffset.UtcNow);
    }

    void ReportInstallationNotice(string message)
    {
        Trace.TraceWarning(message);
        installationNotices.Add(message);
        RenderInstallation();
    }

    void RenderInstallation()
    {
        var location = installation.Location;
        var version = string.IsNullOrWhiteSpace(installation.BusinessVersion)
            ? typeof(OperationsWindow).Assembly.GetName().Version?.ToString(3) ?? "—"
            : installation.BusinessVersion;
        var source = string.IsNullOrWhiteSpace(location.SourceCommit) ? UiText.Get("Ops.SourceUnrecorded") : location.SourceCommit;
        VersionText.Text = UiText.Format("Ops.Version", version);
        InstallationText.Text = UiText.Format("Ops.BuildDetails", VersionText.Text, source, location.DataRoot, location.ConfigurationDirectory);
        if (installationNotices.Count > 0) InstallationText.Text += "\n" + string.Join("\n", installationNotices);
    }

    void AttachWorkspace(ContentControl host, string page)
    {
        if (workspaceHost is not null && workspaceHost != host) workspaceHost.Content = null;
        workspaceHost = host; host.Content = workspace; workspace.ShowPage(page);
    }
    void PageChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!ReferenceEquals(e.Source, Pages) || workspace is null) return;
        if (Pages.SelectedIndex == 1)
        {
            SelectLogSource();
            if (OnlineLogMode.IsChecked == true && workspaceHost != OnlineLogs) ShowOnlineLogs();
            return;
        }
        if (Pages.SelectedItem is not TabItem { Tag: string page }) return;
        AttachWorkspace(page switch
        {
            "rounds" => RoundHistoryPage,
            "debug" => DeviceDebugPage,
            "parameters" => ProfessionalPage,
            _ => MaintenancePage
        }, page);
    }
    void LogMode_Click(object sender, RoutedEventArgs args) => manualLogMode = true;

    void SelectLogSource()
    {
        if (closing || manualLogMode || Pages.SelectedIndex != 1) return;
        if (current is null) OfflineLogMode.IsChecked = true;
        else OnlineLogMode.IsChecked = true;
    }

    void ShowOnlineLogs()
    {
        OnlineLogs.Visibility = Visibility.Visible; OfflineLogs.Visibility = Visibility.Collapsed;
        AttachWorkspace(OnlineLogs, "logs");
    }
    async Task OfflineMaintenance()
    {
        if (MessageBox.Show(this, UiText.Get("Ops.OfflineConfirm"), UiText.Get("Ops.OfflineMaintenanceTitle"),
            MessageBoxButton.OKCancel, MessageBoxImage.Information, MessageBoxResult.Cancel) != MessageBoxResult.OK) return;
        await workspace.CloseAsync(activeHandoff: true);
        try { await Task.Run(() => WindowsDeploymentSetup.LaunchOperationsMaintenance(installation.Location.ApplicationId)); }
        catch { workspace.ResumeAfterFailedHandoff(); throw; }
        _ = Dispatcher.BeginInvoke(new Action(Close));
    }

    async Task DiscoverLogs()
    {
        try
        {
            var directories = await Task.Run(installation.LogDirectories, lifetime.Token);
            if (closing) return;
            LogAreas.ItemsSource = directories.Select(p =>
            {
                var parts = System.IO.Path.GetRelativePath(installation.Location.DataRoot, p).Split(System.IO.Path.DirectorySeparatorChar);
                return new Area(p, parts[1], parts[0] == "Production");
            }).ToArray();
            if (directories.Length > 0) LogAreas.SelectedIndex = 0;
            else LogStatus.Text = UiText.Get("Ops.NoStoredLogs");
        }
        catch (OperationCanceledException) when (closing) { }
        catch (Exception error) { LogStatus.Text = UiText.Format("Ops.LogScopeFailed", DiagnosticText.Protect(error.Message)); }
    }

    void ReconnectNow_Click(object sender, RoutedEventArgs args)
    {
        if (closing || !ReconnectNow.IsVisible || !ReconnectNow.IsEnabled) return;
        ReconnectNow.IsEnabled = false;
        reconnectSignal.Release();
    }

    async Task Observe()
    {
        try
        {
            while (!lifetime.IsCancellationRequested)
            {
                ReconnectNow.IsEnabled = false;
                try
                {
                    var value = await Task.Run(() => client.ReadAsync(lifetime.Token), lifetime.Token);
                    if (!closing)
                    {
                        current = value;
                        observedTicks = Stopwatch.GetTimestamp();
                        ShowOverview(value);
                    }
                }
                catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { return; }
                catch (Exception error)
                {
                    if (!closing)
                    {
                        if (observedTicks == 0) Invalidate("Ops.NotConnected", "Ops.OfflineExplanation");
                        else Invalidate("Ops.StatusExpired", "Ops.Reconnecting");
                        TechnicalText.Text = UiText.Get("Ops.LocalDiagnostic") + DiagnosticText.Protect(error.ToString());
                    }
                }
                ReconnectNow.IsEnabled = true;
                await reconnectSignal.WaitAsync(TimeSpan.FromSeconds(1), lifetime.Token);
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
    }
    void SetConnectionStatus(string label, string detail, bool verified)
    {
        ConnectionText.Text = label;
        ConnectionText.ToolTip = ConnectionDetails.Text = detail;
        ConnectionText.SetResourceReference(TextBlock.ForegroundProperty, verified ? "Success" : "Warning");
        ConnectionPill.SetResourceReference(Border.BackgroundProperty, verified ? "SuccessBackground" : "WarningBackground");
    }

    void Invalidate(string labelKey, string reasonKey)
    {
        current = null;
        ReconnectNow.Visibility = labelKey is "Ops.NotConnected" or "Ops.StatusExpired" ? Visibility.Visible : Visibility.Collapsed;
        SelectLogSource();
        SetConnectionStatus(UiText.Get(labelKey), UiText.Get(reasonKey), verified: false);
        WorkstationLocalizationManager.Bind(ConnectionText, TextBlock.TextProperty, labelKey);
        WorkstationLocalizationManager.Bind(ConnectionText, ToolTipProperty, reasonKey);
        WorkstationLocalizationManager.Bind(ConnectionDetails, TextBlock.TextProperty, reasonKey);
        WorkstationLocalizationManager.Bind(StationText, TextBlock.TextProperty, "Ops.VerifyStation");
        StationText.ClearValue(ToolTipProperty);
        WorkstationLocalizationManager.Bind(OverviewStatus, TextBlock.TextProperty, "Ops.StatusUnavailable");
        OverviewStatus.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        foreach (var field in new[] { VisibleOperationsText, UnconfirmedOperationsText, PendingOverviewText })
            WorkstationLocalizationManager.Bind(field, TextBlock.TextProperty, "Common.Pending");
        ExecutingRequestsText.Text = "";
        PositionCards.ItemsSource = null;
        ShowDeviceCards(null, DateTimeOffset.UtcNow);
        WorkstationLocalizationManager.Bind(TechnicalText, TextBox.TextProperty, reasonKey);
    }

    void ShowOverview(OperationsOverview value)
    {
        ReconnectNow.Visibility = Visibility.Collapsed;
        SelectLogSource();
        SetConnectionStatus(UiText.Get("Ops.Connected"), UiText.Format("Ops.VerifiedTime", value.CapturedAt.ToLocalTime().ToString("HH:mm:ss")), verified: true);
        StationText.Text = UiText.Format("Ops.StationName", value.Station);
        StationText.ToolTip = StationText.Text;
        OverviewStatus.Text = UiText.Get(value.Paused ? "Ops.SoftwarePaused" : "Ops.Running");
        OverviewStatus.SetResourceReference(TextBlock.ForegroundProperty, value.Paused ? "Warning" : "Ink");
        VisibleOperationsText.Text = UiText.Format("Ops.TaskCount", value.VisibleOperations);
        UnconfirmedOperationsText.Text = $"{value.UnconfirmedOperations} / {value.HistoricalUnknown?.ToString() ?? UiText.Get("Common.Pending")}";
        PendingOverviewText.Text = value.PendingConfiguration ? UiText.Get("Ops.PendingYes") : UiText.Get("Ops.PendingNo");
        ExecutingRequestsText.Text = UiText.Format("Ops.Executing", value.ExecutingRequests?.ToString() ?? UiText.Get("Common.Pending"));

        PositionCards.ItemsSource = new[]
        {
            MakePositionCard(value, "left", UiText.Get("Ops.LeftPosition")),
            MakePositionCard(value, "right", UiText.Get("Ops.RightPosition"))
        };
        var now = DateTimeOffset.UtcNow;
        ShowDeviceCards(value, now);
        TechnicalText.Text = UiText.Format("Ops.RuntimeInfo", value.RuntimeId, value.Revision) + "\n" + string.Join("\n", value.Reasons) +
            string.Join("", value.Positions.Select(p => "\n" + UiText.Get(p.Id == "left" ? "Work.LeftLane" : "Work.RightLane") + " · " + string.Join(" · ", p.Reasons.Select(UiText.Authored)))) +
            string.Join("", value.Devices.Where(d => d.Name is not ("左相机" or "右相机" or "RCS")).Select(d =>
                "\n" + UiText.Authored(d.Name) + " · " + UiText.Get(HasCurrentConfirmation(d, now) ? "Ops.DeviceConfirmed" : "Ops.DevicePending") +
                " · " + UiText.Format("Ops.ConfirmedTime", d.ConfirmedAt.ToLocalTime().ToString("HH:mm:ss"))));
    }

    static PositionCard MakePositionCard(OperationsOverview overview, string id, string title)
    {
        var position = overview.Positions.FirstOrDefault(p => p.Id == id);
        if (position is null) return new(title, UiText.Get("Ops.VehiclePending"), false, UiText.Get("Common.Pending"), UiText.Get("Common.Pending"), UiText.Get("Common.Pending"), UiText.Get("Common.Pending"), UiText.Get("Ops.NoPosition"));
        var status = position.Control switch
        {
            "Disabled" => UiText.Get("Work.Disabled"),
            "Disabling" => UiText.Get("Work.DisablePending"),
            _ => position.Admit ? UiText.Get("Ops.CanInduct") : UiText.Get("Ops.CannotInduct")
        };
        return new(title, status, position.Admit && position.Control is not ("Disabled" or "Disabling"),
            (position.Vehicle ?? UiText.Get("Common.Pending")) + " · " + VehicleStatus(position.VehicleStatus),
            position.RoundId ?? UiText.Get("Ops.NoCurrent"), position.OperationId ?? UiText.Get("Ops.NoCurrent"), position.Manual ? UiText.Get("Ops.ManualAllowed") : UiText.Get("Ops.ManualLimited"), PositionNotice(position, overview.Devices.Any(device =>
                device.Name == (id == "left" ? "左相机" : "右相机") && HasCurrentConfirmation(device, overview.CapturedAt))))
        {
            Chain = (position.Chain ?? []).Where(node =>
                node.Key is "Camera" or "EmptyTray" or "ReadRule" or "Vehicle" or "Fence" or "Rcs" &&
                node.State is "Ok" or "Warning" or "Fault" or "Muted").Select(node =>
            {
                var label = UiText.Get("Ops.Chain." + node.Key);
                var detail = node.Detail is "Ready" or "Disabled" or "CameraOffline" or "Simulation" or "Calibrating" or
                    "NeedsCalibration" or "InvalidRule" or "Overload" or "MultipleCodes" or "ReadWaiting" or "VehicleBusy" or
                    "VehicleWaiting" or "ReviewRequired" or "Disabling" or "RemoveParcel" or "RequestPending" or "Paused" or
                    "NotConfigured" or "RcsOffline" or "RcsWaiting" ? UiText.Get("Ops.Chain.Detail." + node.Detail) : UiText.Get("Common.Pending");
                return new ChainCard("Operations.Chain." + id + "." + node.Key, label, node.State,
                    UiText.Format("Ops.Chain.Help", label, UiText.Get("Ops.Chain.State." + node.State), detail));
            }).ToArray()
        };
    }

    void ShowDeviceCards(OperationsOverview? overview, DateTimeOffset now)
    {
        DeviceCard Connection(string name)
        {
            var device = overview?.Devices.FirstOrDefault(d => d.Name == name);
            if (device is null) return new(UiText.Authored(name), UiText.Get("Ops.DeviceDisconnected"), UiText.Get("Ops.NoDetection"));
            var confirmed = HasCurrentConfirmation(device, now);
            return new(UiText.Authored(name), confirmed ? UiText.Get("Ops.Online") : UiText.Get("Ops.DeviceDisconnected"),
                UiText.Format("Ops.LastChecked", device.ConfirmedAt.ToLocalTime().ToString("HH:mm:ss")), confirmed);
        }

        var storage = overview?.FreeStorageBytes is { } free
            ? new DeviceCard(UiText.Get("Ops.Storage"), UiText.Format("Ops.StorageOnDisk", free / (1024d * 1024 * 1024)),
                UiText.Format("Ops.StorageFloor", overview.MinimumFreeBytes / (1024d * 1024 * 1024)))
            : new DeviceCard(UiText.Get("Ops.Storage"), UiText.Get("Ops.WaitStorage"), "");
        DeviceRows.ItemsSource = new[] { Connection("左相机"), Connection("右相机"), Connection("RCS"), storage };
    }

    static bool HasCurrentConfirmation(OperationsDevice device, DateTimeOffset now) =>
        device.Ready && device.ValidUntil > now && device.ConfirmedAt <= now;

    static string VehicleStatus(string? value) => value switch { "IDLE" => UiText.Get("Ops.VehicleIdle"), "TASKING" => UiText.Get("Ops.VehicleTasking"), _ => UiText.Get("Ops.VehiclePending") };
    static string PositionNotice(OperationsPosition position, bool cameraOnline)
    {
        var notices = position.Reasons.Select(r => Enum.TryParse<ParcelInputBlockReason>(r, out var reason) ? ParcelInputReasons.ActionableNotice(reason) : null)
            .OfType<string>().Select(UiText.Authored).Distinct().ToArray();
        if (position.Admit && position.Control is not ("Disabled" or "Disabling"))
            return position.Manual ? cameraOnline ? UiText.Get("Ops.PrepareBoth") : UiText.Get("Ops.ManualScan") : UiText.Get("Ops.PrepareAutomatic");
        return notices.Length > 0 ? string.Join("\n", notices) : UiText.Get("Ops.CheckLane");
    }

    async Task ApplyLogPreset(SoftwareLogPreset? value)
    {
        if (!queryTask.IsCompleted || closing) return;
        preset = value;
        TimeRange.SelectedIndex = value?.Minutes == 15 ? 3 : 0;
        Level.SelectedIndex = 0;
        Keyword.Clear();
        SourceFilter.Clear();
        KeyEvents.IsChecked = value is null;
        await RunQuery(0, fresh: true);
    }

    void QueryClick(object sender, RoutedEventArgs e) => UiAsyncGuard.Run(() => RunQuery(0, fresh: true), ReportUnhandledAction);
    void PreviousClick(object sender, RoutedEventArgs e) => UiAsyncGuard.Run(() => RunQuery(Math.Max(0, offset - 200), fresh: false), ReportUnhandledAction);
    void NextClick(object sender, RoutedEventArgs e) => UiAsyncGuard.Run(() => RunQuery(offset + 200, fresh: false), ReportUnhandledAction);
    void CancelClick(object sender, RoutedEventArgs e) => queryStop?.Cancel();
    void FiltersChanged(object sender, RoutedEventArgs e)
    {
        if (selection is null || !queryTask.IsCompleted) return;
        logs?.Release(selection); selection = null; applied = null;
        LogGrid.ItemsSource = null; LogDetail.Clear(); LogNotices.Clear(); PageText.Text = "";
        PreviousButton.IsEnabled = NextButton.IsEnabled = false;
        LogStatus.Text = UiText.Get("Ops.FilterUnapplied");
    }
    async Task RunQuery(int requestedOffset, bool fresh)
    {
        if (!queryTask.IsCompleted || closing) return;
        queryTask = Query(requestedOffset, fresh); await queryTask;
    }
    async Task Query(int requestedOffset, bool fresh)
    {
        if (LogAreas.SelectedItem is not Area area) { LogStatus.Text = UiText.Get("Ops.NoLogScope"); return; }
        QueryButton.IsEnabled = PreviousButton.IsEnabled = NextButton.IsEnabled = false; CancelQuery.IsEnabled = true;
        Filters.IsEnabled = LogAreas.IsEnabled = false;
        LogGrid.ItemsSource = null; LogDetail.Clear(); LogNotices.Clear(); PageText.Text = ""; LogStatus.Text = UiText.Get("Ops.ReadingLogs");
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token); queryStop = stop;
        try
        {
            if (fresh)
            {
                logs?.Dispose(); logs = null; selection = null; logDirectory = area.Directory;
                var now = DateTimeOffset.Now;
                applied = new(((TimeRange.SelectedItem as ComboBoxItem)?.Tag as string) switch
                    { "today" => new DateTimeOffset(now.Date, now.Offset), "day" => now.AddHours(-24), "quarter" => now.AddMinutes(-15), _ => now.AddHours(-1) },
                    now, Keyword.Text, Level: (Level.SelectedItem as ComboBoxItem)?.Tag as string ?? "", Source: SourceFilter.Text)
                {
                    KeyEvents = KeyEvents.IsChecked == true,
                    KeyEventSources = SportmasterLogPresets.KeyEventSources,
                    Levels = Level.SelectedIndex == 0 ? preset?.Levels ?? [] : [],
                    AnyOf = preset?.Filters ?? []
                };
                logs = SoftwareLogReader.OperationalReadOnly(logDirectory, installation.RequireRead);
            }
            if (logs is null || applied is null) throw new InvalidOperationException(UiText.Get("Ops.SearchLogsFirst"));
            var reader = logs;
            var fixedQuery = applied; var fixedSelection = selection;
            var page = await Task.Run(() => reader.QueryAsync(fixedQuery, fixedSelection, requestedOffset, stop.Token), stop.Token);
            if (stop.IsCancellationRequested) reader.Release(page.Selection);
            stop.Token.ThrowIfCancellationRequested();
            selection = page.Selection; offset = requestedOffset;
            LogGrid.ItemsSource = page.Entries.Select(entry => entry with { At = entry.At?.ToLocalTime() }).ToArray();
            PageText.Text = UiText.Format("Ops.LogPage", offset / 200 + 1);
            PreviousButton.IsEnabled = offset > 0; NextButton.IsEnabled = page.HasMore;
            LogStatus.Text = UiText.Format("Ops.LogPageStatus", page.Entries.Length, applied.ToExclusive.ToLocalTime());
            if (preset is not null) LogStatus.Text += " · " + UiText.Get("Ops.LogPreset." + preset.Key);
            LogNotices.Text = UiText.Format("Ops.LogScope", logDirectory) + "\n" + string.Join("\n", page.Notices);
        }
        catch (OperationCanceledException) { LogStatus.Text = UiText.Get("Ops.LogCancelled"); }
        catch (Exception error) { LogStatus.Text = UiText.Format("Ops.LogReadFailed", DiagnosticText.Protect(error.Message)); }
        finally { queryStop = null; CancelQuery.IsEnabled = false; QueryButton.IsEnabled = Filters.IsEnabled = LogAreas.IsEnabled = !closing; }
    }
    void LogSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        LogDetail.Text = string.Join(Environment.NewLine, LogGrid.SelectedItems.OfType<SoftwareLogEntry>().Select(r => r.Text));
        LogDetail.Visibility = string.IsNullOrEmpty(LogDetail.Text) ? Visibility.Collapsed : Visibility.Visible;
    }
    void CopyClick(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(LogDetail.Text)) return;
        try { Clipboard.SetText(LogDetail.Text); }
        catch (System.Runtime.InteropServices.COMException) { LogStatus.Text = UiText.Get("Work.ClipboardUnavailable"); }
    }
    void ClosingWindow(object? sender, CancelEventArgs e)
    => UiAsyncGuard.Run(async () =>
    {
        if (canClose) return;
        e.Cancel = true; if (closing) return;
        closing = true; IsEnabled = false;
        try
        {
            await workspace.CloseAsync();
            freshness.Stop(); lifetime.Cancel(); queryStop?.Cancel();
            await Task.WhenAll(observation, discovery, queryTask);
            await control.DisposeAsync();
            logs?.Dispose(); canClose = true;
            // Even an already-completed drain must return from the first Closing
            // event before WPF accepts another Close (e.g. before Loaded ran).
            await Dispatcher.InvokeAsync(Close);
        }
        catch (OperationCanceledException) when (!lifetime.IsCancellationRequested)
        {
            closing = false; IsEnabled = true;
        }
        catch (Exception error)
        {
            canClose = false; closing = false; IsEnabled = true;
            Invalidate("Ops.ReadStopped", "Ops.ReleaseUnconfirmed");
            TechnicalText.Text = DiagnosticText.Protect(error.ToString());
        }
    }, ReportUnhandledAction);

    void ReportUnhandledAction(Exception error)
    {
        if (!closing) LogStatus.Text = UiText.Get("Ops.ActionFailed");
    }
}
