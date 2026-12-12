using Ipc.Presentation.Wpf;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;
using Ipc.Application.Contracts;

namespace Ipc.Application.ParcelFlow.Desktop;

public sealed partial class SoftwareLogControl
{
    readonly CheckBox debugMode = new()
    {
        Content = UiText.Get("LogQuery.DebugMode"),
        MinHeight = 44,
        Margin = new(4, 0, 8, 4),
        IsEnabled = false,
        ToolTip = UiText.Get("LogQuery.DebugHint")
    };
    readonly CheckBox liveFollow = new()
    {
        Content = UiText.Get("LogQuery.Follow"),
        MinHeight = 44,
        Margin = new(0, 0, 8, 4),
        Visibility = Visibility.Collapsed,
        ToolTip = UiText.Get("LogQuery.FollowHint")
    };
    readonly Button pauseDisplay = new()
    {
        Content = UiText.Get("LogQuery.Pause"),
        MinHeight = 44,
        Margin = new(0, 0, 8, 4),
        Visibility = Visibility.Collapsed,
        ToolTip = UiText.Get("LogQuery.PauseHelp")
    };
    readonly DispatcherTimer diagnosticTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    CancellationTokenSource? liveCancellation;
    bool liveActive, displayPaused, liveReading, settingApplying, settingReading, updatingDebugControl, updatingFollowControl, diagnosticsClosed;
    long liveVersion, diagnosticVersion, settingsRevision = -1;
    int diagnosticTicks;
    Guid? liveStream;
    long? liveCursor;
    SoftwareLogQuery? liveFilter;
    string historyTerminalText = "", liveNotice = "";
    IRuntimeDiagnosticsControl? RuntimeDiagnostics => service as IRuntimeDiagnosticsControl;

    void InitializeRuntimeDiagnostics(WrapPanel actions)
    {
        debugMode.Visibility = RuntimeDiagnostics is null ? Visibility.Collapsed : Visibility.Visible;
        // SM owns this setting on the diagnostics page; other applications retain their existing control.
        if (service is not IStationOperations) actions.Children.Add(debugMode);
        actions.Children.Add(liveFollow); actions.Children.Add(pauseDisplay);
        AutomationProperties.SetName(debugMode, UiText.Get("LogQuery.DebugNow")); AutomationProperties.SetAutomationId(debugMode, "DebugLoggingMode");
        AutomationProperties.SetName(liveFollow, UiText.Get("LogQuery.Live")); AutomationProperties.SetAutomationId(pauseDisplay, "PauseLogDisplay");
        debugMode.Checked += (_, _) => UiAsyncGuard.Run(async () => { if (!updatingDebugControl) await SetDebugMode(true); }, "SoftwareLogControl.debugMode.Checked");
        debugMode.Unchecked += (_, _) => UiAsyncGuard.Run(async () => { if (!updatingDebugControl) await SetDebugMode(false); }, "SoftwareLogControl.debugMode.Unchecked");
        liveFollow.Checked += (_, _) => UiAsyncGuard.Run(async () => { if (!updatingFollowControl) await StartLive(); }, "SoftwareLogControl.liveFollow.Checked");
        liveFollow.Unchecked += (_, _) => { if (!updatingFollowControl) { StopLive(true); UpdateActions(); } };
        pauseDisplay.Click += (_, _) =>
        UiAsyncGuard.Run(async () =>
        {
            if (!liveActive) return;
            displayPaused = !displayPaused;
            if (displayPaused) { liveVersion++; liveCancellation?.Cancel(); status.Text = UiText.Get("LogQuery.Paused"); }
            UpdateActions();
            if (!displayPaused) await PollLive();
        }, "SoftwareLogControl.pauseDisplay.Click");
        Loaded += (_, _) => UiAsyncGuard.Run(async () => { diagnosticsClosed = false; diagnosticTimer.Start(); await RefreshDiagnosticSettings(); }, "SoftwareLogControl.Loaded");
        diagnosticTimer.Tick += (_, _) =>
        UiAsyncGuard.Run(async () =>
        {
            if (diagnosticsClosed || !IsVisible || settingApplying) return;
            if (liveActive && !displayPaused && !busy) await PollLive();
            else if (++diagnosticTicks % 5 == 0) await RefreshDiagnosticSettings();
        }, "SoftwareLogControl.diagnosticTimer.Tick");
    }
    void ApplyDiagnosticSettings(RuntimeDiagnosticSettings settings)
    {
        if (settingApplying || settings.Revision < settingsRevision) return;
        settingsRevision = settings.Revision; updatingDebugControl = true;
        try { debugMode.IsChecked = settings.DebugEnabled; }
        finally { updatingDebugControl = false; }
    }
    async Task RefreshDiagnosticSettings()
    {
        if (RuntimeDiagnostics is not { } control || diagnosticsClosed || settingApplying || settingReading) return;
        var version = diagnosticVersion; settingReading = true;
        try
        {
            var settings = await TrackService(control.DiagnosticSettingsAsync());
            if (version != diagnosticVersion || diagnosticsClosed) return;
            ApplyDiagnosticSettings(settings);
        }
        catch (UnauthorizedAccessException) { if (version == diagnosticVersion) Revoke(); }
        catch (Exception error)
        {
            if (version == diagnosticVersion && !diagnosticsClosed)
            { settingsRevision = -1; status.Text = UiText.Get("LogQuery.SettingsFailed"); diagnosticText.Text = Ipc.Platform.DiagnosticText.Protect(error.ToString()); diagnostics.Visibility = Visibility.Visible; }
        }
        finally { settingReading = false; UpdateRuntimeDiagnosticActions(); }
    }
    async Task SetDebugMode(bool enabled)
    {
        if (RuntimeDiagnostics is not { } control || diagnosticsClosed || settingApplying) return;
        var version = ++diagnosticVersion; settingApplying = true; debugMode.IsEnabled = false;
        try
        {
            var settings = await TrackService(control.SetDebugLoggingAsync(enabled));
            if (version != diagnosticVersion || diagnosticsClosed) return;
            settingApplying = false; ApplyDiagnosticSettings(settings);
            status.Text = settings.DebugEnabled ? UiText.Get("LogQuery.DebugOn") : UiText.Get("LogQuery.DebugOff");
        }
        catch (UnauthorizedAccessException) { if (version == diagnosticVersion) Revoke(); }
        catch (Exception error)
        {
            if (version == diagnosticVersion && !diagnosticsClosed)
            { status.Text = UiText.Get("Ops.RefreshLogMode"); diagnosticText.Text = Ipc.Platform.DiagnosticText.Protect(error.ToString()); diagnostics.Visibility = Visibility.Visible; }
        }
        finally
        {
            settingApplying = false; UpdateRuntimeDiagnosticActions();
            if (!diagnosticsClosed && version == diagnosticVersion) await RefreshDiagnosticSettings();
        }
    }
    void RuntimeViewChanged()
    {
        if (viewMode.SelectedIndex != 1) StopLive(true);
        UpdateActions();
    }
    void UpdateRuntimeDiagnosticActions()
    {
        debugMode.IsEnabled = RuntimeDiagnostics is not null && !diagnosticsClosed && !settingApplying && settingsRevision >= 0;
        var terminalMode = viewMode.SelectedIndex == 1 && RuntimeDiagnostics is not null;
        liveFollow.Visibility = pauseDisplay.Visibility = terminalMode ? Visibility.Visible : Visibility.Collapsed;
        liveFollow.IsEnabled = !busy && !diagnosticsClosed; pauseDisplay.IsEnabled = liveActive && !diagnosticsClosed;
        pauseDisplay.Content = displayPaused ? UiText.Get("LogQuery.Resume") : UiText.Get("LogQuery.Pause");
        if (!liveActive) return;
        previousButton.IsEnabled = nextButton.IsEnabled = contextButton.IsEnabled = exportMenu.IsEnabled = exportButton.IsEnabled = rangeButton.IsEnabled = false;
        effectiveRange.Text = UiText.Get("LogQuery.Stream") + (displayPaused ? UiText.Get("LogQuery.Background") : UiText.Get("LogQuery.Following")) +
            UiText.Get("LogQuery.LiveHint");
    }
    async Task StartLive()
    {
        if (RuntimeDiagnostics is null || diagnosticsClosed || busy) { StopLive(true); return; }
        try { liveFilter = ReadQuery(); }
        catch (Exception error) { status.Text = error.Message; StopLive(true); return; }
        liveVersion++; liveActive = true; displayPaused = false; liveStream = null; liveCursor = null; liveNotice = "";
        ClearDetail(); terminal.Text = UiText.Get("LogQuery.LoadingLive"); UpdateActions(); await PollLive();
    }
    void StopLive(bool restoreHistory)
    {
        var wasLive = liveActive;
        liveVersion++; liveCancellation?.Cancel(); liveActive = false; displayPaused = false;
        updatingFollowControl = true;
        try { liveFollow.IsChecked = false; }
        finally { updatingFollowControl = false; }
        if (restoreHistory && wasLive) terminal.Text = historyTerminalText;
    }
    void RevokeRuntimeDiagnostics()
    {
        diagnosticsClosed = true; diagnosticVersion++; diagnosticTimer.Stop(); StopLive(false);
        settingsRevision = -1; historyTerminalText = "";
        updatingDebugControl = true;
        try { debugMode.IsChecked = false; }
        finally { updatingDebugControl = false; }
    }
    static SoftwareLogEntry RuntimeEntry(RuntimeDiagnosticEntry entry)
    {
        string source = "运行", level = "信息";
        var at = entry.WrittenAt;
        try
        {
            using var json = JsonDocument.Parse(entry.Text);
            if (json.RootElement.ValueKind != JsonValueKind.Object) return SoftwareLogFacts.Enrich(new(new("live", entry.Sequence, "", UiText.Get("LogQuery.LiveLocation")), source, at, level, entry.Text));
            if (json.RootElement.TryGetProperty("Source", out var s) && s.ValueKind == JsonValueKind.String) source = s.GetString()!;
            if (json.RootElement.TryGetProperty("Level", out var l) && l.ValueKind == JsonValueKind.String) level = l.GetString()!;
            if (json.RootElement.TryGetProperty("At", out var time) && time.ValueKind == JsonValueKind.String && time.TryGetDateTimeOffset(out var original)) at = original;
        }
        catch (JsonException) { }
        return SoftwareLogFacts.Enrich(new(new("live", entry.Sequence, "", UiText.Get("LogQuery.LiveLocation")), source, at, level, entry.Text));
    }
    async Task PollLive()
    {
        if (RuntimeDiagnostics is not { } control || !liveActive || displayPaused || liveReading || diagnosticsClosed) return;
        liveReading = true; var version = liveVersion;
        using var owner = new CancellationTokenSource(TimeSpan.FromSeconds(10)); liveCancellation = owner; var token = owner.Token;
        try
        {
            var batch = await TrackService(control.ReadDiagnosticTailAsync(liveStream, liveCursor, token));
            var filter = liveFilter!;
            var text = await Task.Run(() =>
            {
                var regex = filter.Regex ? new Regex(filter.Keyword, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(25)) : null;
                var entries = batch.Entries.Select(RuntimeEntry).Where(e => SoftwareLogFacts.Matches(e, filter) &&
                    (regex?.IsMatch(e.Text) ?? e.Text.Contains(filter.Keyword, StringComparison.OrdinalIgnoreCase)));
                return SoftwareLogText.Format(entries, token);
            }, token);
            var authorized = (await TrackService(service.ManagementModeStatusAsync()).WaitAsync(token)).Authorized;
            token.ThrowIfCancellationRequested();
            if (version != liveVersion || !liveActive || displayPaused || diagnosticsClosed) return;
            if (!authorized) { Revoke(); return; }
            if (liveCursor is null || liveStream != batch.Stream) terminal.Clear();
            liveStream = batch.Stream; liveCursor = batch.Cursor; ApplyDiagnosticSettings(batch.Settings);
            if (text.Length > 0)
            {
                terminal.AppendText((terminal.Text.Length == 0 ? "" : "\n\n") + text);
                if (terminal.Text.Length > SoftwareLogText.MaximumCharacters)
                {
                    var start = terminal.Text.Length - 64500;
                    if (char.IsLowSurrogate(terminal.Text[start])) start++;
                    terminal.Text = UiText.Get("LogQuery.Truncated") + terminal.Text[start..];
                }
                terminal.ScrollToEnd();
            }
            if (batch.Missed > 0) liveNotice = UiText.Get("LogQuery.Overflow") + batch.Missed + UiText.Get("LogQuery.SearchMissed");
            status.Text = (displayPaused ? UiText.Get("LogQuery.Held") : UiText.Get("LogQuery.Tracking")) + liveNotice + (batch.HasMore ? UiText.Get("LogQuery.Backfill") : "") +
                (batch.DebugDropped > 0 ? UiText.Get("LogQuery.Dropped") + batch.DebugDropped + ". " : "") + UiText.Get("LogQuery.Limit");
        }
        catch (OperationCanceledException) when (version != liveVersion || diagnosticsClosed) { }
        catch (UnauthorizedAccessException) { if (version == liveVersion) Revoke(); }
        catch (Exception error)
        {
            if (version == liveVersion && !diagnosticsClosed)
            { displayPaused = true; status.Text = UiText.Get("LogQuery.StreamFailed"); diagnosticText.Text = Ipc.Platform.DiagnosticText.Protect(error.ToString()); diagnostics.Visibility = Visibility.Visible; }
        }
        finally { if (ReferenceEquals(liveCancellation, owner)) liveCancellation = null; liveReading = false; UpdateActions(); }
    }
}
