using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Ipc.Application.Contracts;
using Ipc.Platform;

namespace Ipc.Application.Sportmaster.Desktop;

// Passive, latest-frame projection of the existing Application acquisition owner.
internal sealed class StationCameraPreviewControl : UserControl
{
    readonly SupplyStationViewModel vm;
    readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(1d / 15) };
    readonly Image image = new() { Stretch = Stretch.Uniform, IsHitTestVisible = false };
    readonly TextBlock hint = new()
    {
        Text = "等待相机实时画面",
        TextWrapping = TextWrapping.Wrap,
        HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center,
        Margin = new(24)
    };
    readonly TextBlock status = Label(), counters = Label();
    CancellationTokenSource? lifetime;
    internal bool HasLiveFrame => IsVisible && capturedAt is { } at &&
        DateTimeOffset.UtcNow - at >= TimeSpan.Zero && DateTimeOffset.UtcNow - at <= TimeSpan.FromSeconds(2);
    string device = "", shown = "";
    DateTimeOffset? capturedAt;
    long generation;
    bool polling;
    WriteableBitmap? bitmap;
    public StationCameraPreviewControl(SupplyStationViewModel vm, double previewHeight = 286, bool showDiagnostics = true)
    {
        this.vm = vm;
        var body = new StackPanel();
        var screen = new Grid { Height = previewHeight }.Themed(Panel.BackgroundProperty, "Ink");
        hint.SetResourceReference(TextBlock.ForegroundProperty, "Surface");
        screen.Children.Add(image); screen.Children.Add(hint); body.Children.Add(screen); body.Children.Add(status);
        if (showDiagnostics) body.Children.Add(CreateDiagnostics());
        screen.ToolTip = "实时预览持续显示；不改变现有作业状态或本轮锁定结果。";
        Content = body; AutomationProperties.SetName(screen, "所选相机实时视频，与本轮锁定照片独立");
        timer.Tick += async (_, _) => await PollAsync();
        Loaded += async (_, _) => { lifetime = new(); timer.Start(); await PollAsync(); };
        Unloaded += (_, _) => Revoke();
        IsVisibleChanged += async (_, _) => { generation++; Clear("等待当前相机的新画面"); if (IsVisible) await PollAsync(); };
    }
    internal event Action<ObservationDiagnostics?>? TelemetryChanged;
    internal Expander CreateDiagnostics() => new Expander { Content = counters, Margin = new(0, 4, 0, 0) }
        .Themed(HeaderedContentControl.HeaderProperty, "Debug.CaptureDiagnostics");
    public void SelectDevice(string id) { if (device == id) return; device = id; generation++; Clear("等待所选相机的新画面"); counters.Text = ""; TelemetryChanged?.Invoke(null); }
    public async Task PollAsync()
    {
        if (!vm.IsManagementMode) { Clear("管理模式已结束"); counters.Text = ""; TelemetryChanged?.Invoke(null); return; }
        if (capturedAt is { } at && DateTimeOffset.UtcNow - at > TimeSpan.FromSeconds(3)) Clear("画面已过期，等待新帧");
        if (polling || lifetime is null || !IsVisible || string.IsNullOrEmpty(device)) return;
        if (vm.Application is not ICameraDiagnostics api) { Clear("当前来源不提供实时视频"); return; }
        var version = generation; var selected = device; var token = lifetime.Token; polling = true;
        try
        {
            using var borrowed = api is ICameraPreviewLeaseDiagnostics pooled
                ? await vm.ServiceAsync(() => pooled.ReadCameraPreviewLeaseAsync(selected, token)) : null;
            var value = borrowed is null ? await vm.ServiceAsync(() => api.ReadCameraPreviewAsync(selected, token)) :
                new CameraPreviewResult(borrowed.Status, borrowed.Frame) { Diagnostics = borrowed.Diagnostics };
            if (token.IsCancellationRequested || version != generation || !IsVisible || !vm.IsManagementMode) return;
            counters.Text = Describe(value.Diagnostics);
            TelemetryChanged?.Invoke(value.Diagnostics?.DeviceId == selected ? value.Diagnostics : null);
            if (value.Frame is not { } frame)
            {
                var deferred = vm.Snapshot is { } snapshot && ParcelConnectionSetup.IsDeferred(snapshot.Configuration.Effective, selected);
                Clear(deferred ? "相机待配置。请填写 IP，保存时自动读取序列号。" : value.Status);
                return;
            }
            if (frame.DeviceId != selected || frame.Width <= 0 || frame.Height <= 0 || frame.Width > 640 || frame.Height > 480 ||
                frame.Gray8.LongLength < (long)frame.Width * frame.Height || frame.CapturedAt > DateTimeOffset.UtcNow ||
                DateTimeOffset.UtcNow - frame.CapturedAt > TimeSpan.FromSeconds(3)) { Clear("画面身份或时间无效，等待当前连接的新帧"); return; }
            var key = frame.Epoch + ":" + frame.FrameNumber;
            if (shown != key)
            {
                if (bitmap is null || bitmap.PixelWidth != frame.Width || bitmap.PixelHeight != frame.Height)
                    bitmap = new WriteableBitmap(frame.Width, frame.Height, 96, 96, PixelFormats.Gray8, null);
                bitmap.WritePixels(new Int32Rect(0, 0, frame.Width, frame.Height), frame.Gray8, frame.Width, 0, 0);
                image.Source = bitmap; shown = key; capturedAt = frame.CapturedAt;
            }
            hint.Visibility = Visibility.Collapsed;
            status.Visibility = Visibility.Visible;
            status.Text = UiText.Format("Debug.LiveFrameAt", frame.FrameNumber, frame.CapturedAt.ToLocalTime().ToString("HH:mm:ss.fff"));
        }
        catch (OperationCanceledException) { if (version == generation) { Clear("预览已停止"); TelemetryChanged?.Invoke(null); } }
        catch (Exception) { if (version == generation) { Clear("实时预览暂不可用，请检查相机连接；状态会自动更新。"); counters.Text = ""; TelemetryChanged?.Invoke(null); } }
        finally { polling = false; }
    }
    static string Describe(ObservationDiagnostics? d)
    {
        if (d is null) return "当前来源未提供取帧与解码计数。";
        var state = d.State switch
        {
            "WaitingForFrame" => "尚未取得完整图像",
            "FrameStale" => "取帧已停滞",
            "Decoding" => "正在解码",
            "DecodePaused" => "本轮解码已暂停，实时预览继续",
            "NoBarcode" => "已解码，尚未发现条码",
            "WaitingForOriginalCapacity" => "正在等待前序原帧处理，采集预览继续",
            "Reading" => "解码链路运行中",
            "Faulted" => "采集异常",
            "Stopped" => "采集已停止",
            "DecoderUnavailable" => "解码器不可用",
            _ => "正在取帧"
        };
        return state + "\n取帧 " + d.Frames + " · 无数据 " + d.NoData + " · 解码完成 " + d.DecodeCompleted + "/" + d.DecodeStarted +
            " · 空结果 " + d.EmptyFrames + "\n识别到条码 " + d.Candidates + " · 上报 " + d.Delivered + " · 拒收 " + d.Rejected + " · 丢弃异常帧 " + d.RejectedFrames +
            (d.LastFrameRejection is null ? "" : "\n本次连接记录过异常图像；累计次数属于历史，不代表当前没有画面。") +
            (d.Failure is null ? "" : "\n采集故障，请导出诊断记录并联系维护人员。");
    }
    void Clear(string message)
    {
        image.Source = null; bitmap = null; shown = ""; capturedAt = null;
        hint.Text = message; hint.Visibility = Visibility.Visible;
        status.Visibility = Visibility.Collapsed;
    }
    public void Revoke() { generation++; timer.Stop(); lifetime?.Cancel(); lifetime?.Dispose(); lifetime = null; Clear("预览已停止"); counters.Text = ""; TelemetryChanged?.Invoke(null); }
    static TextBlock Label() => new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = UiTypography.Label, Margin = new(0, 5, 0, 0) }
        .Themed(TextBlock.ForegroundProperty, "Muted");
}
