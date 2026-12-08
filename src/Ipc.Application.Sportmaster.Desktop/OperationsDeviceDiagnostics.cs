using Ipc.Presentation.Wpf;
using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Threading;
using Ipc.Application.Contracts;
using Ipc.Platform;
namespace Ipc.Application.Sportmaster.Desktop;

internal sealed class OperationsDeviceDiagnostics : UserControl
{
    readonly SupplyStationViewModel ViewModel;
    readonly Func<string?, string, Task> settings;
    readonly Action<string> showDebug;
    StackPanel? diagnosticLogDetails;
    bool debugActive;
    Action? refreshActions;
    public bool DebugActive { get => debugActive; set { debugActive = value; refreshActions?.Invoke(); } }
    public OperationsDeviceDiagnostics(SupplyStationViewModel model, Func<string?, string, Task> settings, Action<string> debug)
    {
        ViewModel = model; this.settings = settings; showDebug = debug;
        var body = new StackPanel { Margin = new(14, 10, 14, 12) };
        body.Children.Add(CreateDiagnosticRows());
        if (diagnosticLogDetails is not null) body.Children.Add(new Expander { Header = UiText.Get("Ops.TechnicalDetails"), Content = diagnosticLogDetails });
        Content = new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    }
    static TextBlock ProductText(string text, bool heading = false) => new() { Text = text, TextWrapping = TextWrapping.Wrap, Margin = new(0,4,0,4), FontSize = heading ? UiTypography.Group : UiTypography.Body };
    Button ProductButton(string label, Func<Task> action)
    {
        var button = new Button { Content = label, MinHeight = 44, Margin = new(0,6,12,6) };
        button.Click += (_, _) => UiAsyncGuard.Run(async () => { try { await action(); } catch (Exception error) { ViewModel.Message = error.Message; } }, "OperationsDeviceDiagnostics.button.Click");
        return button;
    }
    FrameworkElement CreateDiagnosticRows()
    {
        var panel = new StackPanel(); var cards = new Grid();
        cards.ColumnDefinitions.Add(new()); cards.ColumnDefinitions.Add(new());
        cards.RowDefinitions.Add(new() { Height = GridLength.Auto }); cards.RowDefinitions.Add(new() { Height = GridLength.Auto }); panel.Children.Add(cards);
        var details = new Dictionary<string, TextBlock>(); var actions = new List<Action>();
        TextBlock Bound(string property, object source)
        {
            var text = ProductText(""); text.SetBinding(TextBlock.TextProperty, new Binding(property) { Source = source }); return text;
        }
        StackPanel Card(string title, string key, Border status)
        {
            var content = new StackPanel();
            var heading = new DockPanel { Margin = new(0, 0, 0, 4) };
            var name = ProductText(title, true);
            name.FontWeight = UiTypography.Emphasis;
            name.VerticalAlignment = VerticalAlignment.Center;
            DockPanel.SetDock(status, Dock.Right);
            heading.Children.Add(status);
            heading.Children.Add(name);
            content.Children.Add(heading);

            var column = cards.Children.Count % 2;
            var card = new Border { Child = content, Margin = column == 0 ? new(0, 0, 6, 12) : new(6, 0, 0, 12) };
            card.SetResourceReference(StyleProperty, "WorkstationCard");
            AutomationProperties.SetAutomationId(card, "DiagnosticCard." + key);
            Grid.SetRow(card, cards.Children.Count / 2);
            Grid.SetColumn(card, column);
            cards.Children.Add(card);
            return content;
        }
        Border Badge(TextBlock label)
        {
            var pill = new Border { Child = label, Margin = new(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            pill.SetResourceReference(StyleProperty, "OperatorStatusBadge");
            pill.SetBinding(Border.BorderBrushProperty, new Binding(nameof(label.Foreground)) { Source = label });
            return pill;
        }
        Border ConnectionBadge(object source, string prefix)
        {
            var label = new TextBlock { FontSize = UiTypography.Label, TextWrapping = TextWrapping.Wrap };
            var pill = Badge(label);
            label.SetBinding(TextBlock.TextProperty, new Binding(prefix + ".Text") { Source = source });
            label.SetBinding(TextBlock.ForegroundProperty, new Binding(prefix + ".Foreground") { Source = source });
            pill.SetBinding(Border.BackgroundProperty, new Binding(prefix + ".Background") { Source = source });
            return pill;
        }
        void Connection(string name, string id, string diagnosis, string time, SupplyStationPositionViewModel? position)
        {
            var row = Card(name, id, position is null ? ConnectionBadge(ViewModel, "RcsPresentation") : ConnectionBadge(position, "DevicePresentation"));
            row.Children.Add(Bound(diagnosis, ViewModel));
            var buttons = new WrapPanel(); var primary = new Button { MinHeight = 44, MinWidth = 112, Margin = new(0, 6, 12, 6) }; buttons.Children.Add(primary);
            bool deferred = true, ready = false;
            Task Configure() => settings(position?.ReaderId, position is null ? "heartbeat-interval-ms" : "device.ip");
            primary.Click += (_, _) =>
            UiAsyncGuard.Run(async () =>
            {
                if (deferred || ready) { await Configure(); return; }
                await ViewModel.RunAsync(async () =>
                {
                    await ViewModel.RequireManagementModeAsync();
                    if (!ViewModel.Fresh) throw new InvalidOperationException("状态读取已中断，请等待恢复后再连接。");
                    var target = position?.ReaderId ?? ViewModel.Snapshot?.Configuration.Effective.Wcs?.InstanceId ?? throw new InvalidOperationException("RCS 尚未配置。");
                    var receipt = await ViewModel.Application.ReconnectDeviceAsync(target);
                    ViewModel.Message = receipt.Status switch
                    {
                        "Reconnected" => name + "已完成重连操作，请查看当前连接状态。",
                        "MaintenanceIncomplete" => name + "重新连接未完成。" + (position is null
                            ? "请检查服务地址和网络，具体原因见日志。"
                            : "请检查供电、网线和相机设置，具体原因见日志。"),
                        "Rejected" => name + "暂不能重新连接。" + Ipc.Application.ParcelFlow.Desktop.ChineseInterfaceText.ParameterMessage(
                            receipt.Reason, "请等当前操作结束后重试。"),
                        _ => UiText.Format("Ops.CheckDeviceAfterReconnect", name)
                    };
                }, "处理" + name + "连接");
            }, "OperationsDeviceDiagnostics.primary.Click");
            buttons.Children.Add(ProductButton(UiText.Get("Work.Debug"), () => { if (position is null) showDebug("left"); else showDebug(position.PositionId); return Task.CompletedTask; })); row.Children.Add(buttons);
            var facts = new StackPanel(); facts.Children.Add(Bound(time, ViewModel));
            var technical = ProductText("等待读取设备详情"); technical.FontSize = UiTypography.Label; facts.Children.Add(technical); details[id] = technical;
            var edit = new Button { Content = UiText.Get("Ops.Parameters"), MinHeight = 44, HorizontalAlignment = HorizontalAlignment.Left };
            edit.SetBinding(IsEnabledProperty, new Binding(nameof(ViewModel.CanStartOperation)) { Source = ViewModel });
            edit.Click += (_, _) => UiAsyncGuard.Run(() => Configure(), "OperationsDeviceDiagnostics.edit.Click"); facts.Children.Add(edit);
            if (position is not null)
            {
                facts.Children.Add(ProductText("清空托盘后校准在位判断。校准后可连续自动供包；重连或重启后须重新校准。校准期间保持空盘，等待详情显示空托盘已确认。"));
                var teach = new Button { Content = UiText.Get("Debug.ConfirmTray"), MinHeight = 44, HorizontalAlignment = HorizontalAlignment.Left };
                AutomationProperties.SetAutomationId(teach, "CalibrateEmptyTray." + id);
                teach.Click += (_, _) => UiAsyncGuard.Run(() => ViewModel.RunAsync(async () =>
                {
                    await ViewModel.CalibrateEmptyTrayAsync(position, DebugActive);
                }, "校准空托盘"), "OperationsDeviceDiagnostics.teach.Click");
                actions.Add(() =>
                {
                    var calibration = CameraAcquisitionPresentation.Calibration(ViewModel, position, DebugActive);
                    teach.IsEnabled = calibration.CanStart && !ViewModel.Busy;
                    teach.Content = position.TrayPresence?.Calibrating == true ? "校准中…" : "确认空托盘并校准";
                    teach.ToolTip = calibration.Detail;
                    ToolTipService.SetShowOnDisabled(teach, true);
                });
                facts.Children.Add(teach);
            }
            row.Children.Add(new Expander { Header = "详情", Content = facts, Margin = new(0, 8, 0, 0) });
            actions.Add(() =>
            {
                var snapshot = ViewModel.Snapshot; var config = snapshot?.Configuration.Effective;
                deferred = config is null || (position is null ? config.Wcs is not { } w || ParcelConnectionSetup.IsDeferred(config, w.InstanceId) : ParcelConnectionSetup.IsDeferred(config, id));
                var device = snapshot?.Devices?.SingleOrDefault(d => d.DeviceId == id);
                var health = snapshot?.Health.SingleOrDefault(h => h.InstanceId == config?.Wcs?.InstanceId);
                ready = ViewModel.Fresh && (position is null ? health is { Ready: true, RemoteConfirmation: RemoteConnectionConfirmation.ResponseReceived } && health.ConfirmedAt <= DateTimeOffset.UtcNow && health.ValidUntil > DateTimeOffset.UtcNow : device?.IsValid(DateTimeOffset.UtcNow) == true);
                var connecting = !deferred && position is not null && device?.Health is DeviceHealth.Connecting or DeviceHealth.Reconnecting or DeviceHealth.Stopping;
                primary.Content = deferred || ready ? "专业参数" : connecting ? "正在连接…" : "重新连接";
                primary.IsEnabled = (deferred || ready || DebugActive) && ViewModel.IsManagementMode && ViewModel.Fresh && !ViewModel.Busy && !connecting;
                AutomationProperties.SetName(primary, name + "：" + primary.Content);
            });
        }
        Connection("左相机", ViewModel.Left.ReaderId, nameof(ViewModel.LeftConnectionDiagnosis), nameof(ViewModel.LeftConnectionTime), ViewModel.Left);
        Connection("右相机", ViewModel.Right.ReaderId, nameof(ViewModel.RightConnectionDiagnosis), nameof(ViewModel.RightConnectionTime), ViewModel.Right);
        Connection("RCS", "shared", nameof(ViewModel.RcsConnectionDiagnosis), nameof(ViewModel.RcsConnectionTime), null);
        var storageBadge = new TextBlock { Text = UiText.Get("Ops.WaitRead"), FontSize = UiTypography.Label, TextWrapping = TextWrapping.Wrap };
        var storagePill = Badge(storageBadge);
        var storage = Card("存储", "storage", storagePill); var storageText = ProductText(""); storage.Children.Add(storageText);
        var storageSettings = new Button { Content = UiText.Get("Ops.StorageSettings"), MinHeight = 44, HorizontalAlignment = HorizontalAlignment.Left, Margin = new(0, 0, 0, 10) };
        storageSettings.SetBinding(IsEnabledProperty, new Binding(nameof(ViewModel.CanStartOperation)) { Source = ViewModel });
        storageSettings.Click += (_, _) => UiAsyncGuard.Run(() => settings(null, "HistoryDays"), "OperationsDeviceDiagnostics.storageSettings.Click"); storage.Children.Add(storageSettings);
        var storageDetails = new StackPanel(); storageDetails.Children.Add(Bound(nameof(ViewModel.AutomaticCleanupStatusText), ViewModel));
        storage.Children.Add(new Expander { Header = "详情", Content = storageDetails });
        actions.Add(() =>
        {
            var capacity = ViewModel.Fresh ? ViewModel.Snapshot?.Capacity : null;
            var unavailable = capacity?.AdmissionBlock == ParcelInputBlockReason.StorageUnavailable;
            var free = capacity?.FreeStorageBytes;
            var (label, ink) = unavailable ? ("作业存储异常", "Danger") :
                free is null ? ("状态未确认", "Muted") : ("正常", "Success");
            storageBadge.Text = label;
            storageBadge.SetResourceReference(TextBlock.ForegroundProperty, ink);
            storagePill.SetResourceReference(Border.BackgroundProperty, ink == "Muted" ? "Soft" : ink + "Background");
            storageText.Text = capacity is null ? "等待存储状态更新。" : free is { } bytes
                ? $"剩余 {bytes / 1048576:N0} MiB。低于 {capacity.MinimumFreeBytes / 1048576:N0} MiB 时停止新供包。"
                : "剩余空间未确认。请检查 D 盘并等待状态更新。";
        });

        var logState = ProductText(UiText.Get("Ops.LogNotConfirmed")); var toggle = new Button { Content = UiText.Get("Ops.EnableVerbose"), MinHeight = 44, HorizontalAlignment = HorizontalAlignment.Left, IsEnabled = false };
        var logDetails = new StackPanel(); logDetails.Children.Add(logState); logDetails.Children.Add(toggle);
        diagnosticLogDetails = logDetails;
        CancellationTokenSource? lifetime = null; long generation = 0; bool reading = false, setting = false;
        RuntimeDiagnosticSettings? current = null;
        void UpdateActions() { foreach (var action in actions) action(); }
        refreshActions = UpdateActions;
        PropertyChangedEventHandler changed = (_, e) => { if (e.PropertyName is nameof(ViewModel.Snapshot) or nameof(ViewModel.Fresh) or nameof(ViewModel.Busy) or nameof(ViewModel.IsManagementMode)) UpdateActions(); };
        async Task Read()
        {
            if (reading || lifetime is null || !ViewModel.IsManagementMode) return;
            reading = true; var version = generation; var token = lifetime.Token;
            try
            {
                await ViewModel.RequireManagementModeAsync();
                foreach (var position in new[] { ViewModel.Left, ViewModel.Right })
                {
                    if (ViewModel.Application is not ICameraAcquisitionDiagnostics api) continue;
                    var sample = await api.ReadCameraAcquisitionAsync(position.ReaderId, token);
                    if (token.IsCancellationRequested || version != generation || !ViewModel.IsManagementMode) return;
                    details[position.ReaderId].Text = CameraAcquisitionPresentation.Describe(sample);
                }
                var latency = ViewModel.Application is IStationDiagnostics station ? await station.ReadRequestLatencyAsync(token) : null;
                var settings = ViewModel.Application is IRuntimeDiagnosticsControl logs ? await logs.DiagnosticSettingsAsync() : null;
                if (token.IsCancellationRequested || version != generation || !ViewModel.IsManagementMode) return;
                details["shared"].Text = latency is null || latency.Samples == 0 ? "当前运行尚无取格口耗时样本。" : $"最近 {latency.Coverage.TotalMinutes:F0} 分钟 · {latency.Samples} 次 · 中位 {latency.MedianMs:F0} ms · P95 {latency.P95Ms:F0} ms";
                current = settings; logState.Text = settings?.DebugEnabled == true ? "详细日志已开启 · " + settings.ExpiresAt?.ToLocalTime().ToString("HH:mm:ss") + " 自动关闭" : "详细日志已关闭，常规日志继续记录";
                toggle.Content = settings?.DebugEnabled == true ? "关闭详细日志" : "开启详细日志 30 分钟"; toggle.IsEnabled = settings is not null && !setting;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception) { if (version == generation) { foreach (var text in details.Values) text.Text = UiText.Get("Ops.RetryingDetails"); logState.Text = UiText.Get("Ops.LogNotConfirmed"); toggle.IsEnabled = false; } }
            finally { reading = false; UpdateActions(); }
        }
        toggle.Click += (_, _) =>
        UiAsyncGuard.Run(async () =>
        {
            if (setting || lifetime is null || current is null || ViewModel.Application is not IRuntimeDiagnosticsControl api) return;
            setting = true; toggle.IsEnabled = false;
            var enabled = !current.DebugEnabled; var originalGeneration = generation; var token = lifetime.Token;
            try { await ViewModel.RequireManagementModeAsync(); if (generation != originalGeneration || token.IsCancellationRequested) return; await api.SetDebugLoggingAsync(enabled); }
            catch (Exception error) { logState.Text = Ipc.Application.ParcelFlow.Desktop.ChineseInterfaceText.ParameterMessage(error.Message, UiText.Get("Ops.SyncLogSettings")); }
            finally { setting = false; await Read(); }
        }, "OperationsDeviceDiagnostics.toggle.Click");
        var poll = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) }; poll.Tick += (_, _) => UiAsyncGuard.Run(async () => { UpdateActions(); await Read(); }, "OperationsDeviceDiagnostics.poll.Tick");
        panel.Loaded += (_, _) => UiAsyncGuard.Run(async () => { generation++; lifetime = new(); ViewModel.PropertyChanged += changed; UpdateActions(); poll.Start(); await Read(); }, "OperationsDeviceDiagnostics.panel.Loaded");
        panel.Unloaded += (_, _) => { generation++; poll.Stop(); ViewModel.PropertyChanged -= changed; lifetime?.Cancel(); lifetime?.Dispose(); lifetime = null; current = null; toggle.IsEnabled = false; toggle.Content = UiText.Get("Ops.LogNotConfirmed"); };
        return panel;
    }
}
