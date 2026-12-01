using Ipc.Presentation.Wpf;
using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using Ipc.Application.Contracts;
using Ipc.Application.ParcelFlow.Desktop;
namespace Ipc.Application.Sportmaster.Desktop;

internal static class StationExceptionText
{
    internal static string Position(string value) => value == "left" ? "左位" : value == "right" ? "右位" : value;
    internal static string Label(string code) => code switch
    {
        "NoBarcodeObservation" => "未识别到条码的观察",
        "MultipleCodes" => "多码拒绝",
        "BarcodeRule" => "条码规则不匹配",
        "BarcodeFilterFailure" => "条码筛选未完成",
        "OtherRejectedObservation" => "其他识别拒绝",
        "AdmissionBlocked" => "未准入观察",
        "RcsTimeout" => "RCS响应超时",
        "RcsNotDelivered" => "连接失败且确认未送达",
        "RcsConflict" => "RCS结果冲突",
        "RcsUnknown" => UiText.Get("Work.ChuteResultUnconfirmed"),
        "RcsRejected" => "RCS拒绝",
        _ => code
    };
    internal static string Guidance(StationExceptionItem row) => row.ReasonCode switch
    {
        "RcsNotDelivered" => "已确认原请求未送达。连接恢复后取下本件重新放上即可再次请求；原请求不会重发。",
        "RcsTimeout" or "RcsUnknown" or "RcsConflict" => UiText.Get("Work.UnknownChuteReview"),
        "RcsRejected" => "按RCS原始原因和现场流程处理；拒绝不等于实物已处理。",
        "BarcodeRule" or "MultipleCodes" => UiText.Get("Work.CheckEffectiveBarcodeRules"),
        _ => UiText.Get("Work.ReviewExceptionDetails")
    };
}

// Native geometry with a complete data-grid alternative; at most the last 24 hours are drawn.
internal sealed class StationHourlyChart : FrameworkElement
{
    sealed record Hour(DateTimeOffset At, long Left, long Right);
    Hour[] hours = [];
    TimeZoneInfo zone = TimeZoneInfo.Utc;
    int? target;
    public int? Target { get => target; set { target = value; InvalidateVisual(); } }
    static readonly DependencyProperty InkBrushProperty = ChartBrush("InkBrush");
    static readonly DependencyProperty LineBrushProperty = ChartBrush("LineBrush");
    static readonly DependencyProperty LeftBrushProperty = ChartBrush("LeftBrush");
    static readonly DependencyProperty RightBrushProperty = ChartBrush("RightBrush");

    static DependencyProperty ChartBrush(string name) => DependencyProperty.Register(name, typeof(Brush), typeof(StationHourlyChart),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    internal StationHourlyChart()
    {
        SetResourceReference(InkBrushProperty, "Ink");
        SetResourceReference(LineBrushProperty, "ChartLine");
        SetResourceReference(LeftBrushProperty, "ChartLeft");
        SetResourceReference(RightBrushProperty, "ChartRight");
        Height = 220; MinWidth = 180; AutomationProperties.SetName(this, "每小时取得格口图；左位蓝色，右位绿色，合计深色；目标线对应合计，完整数值见下方小时明细"); }
    internal void Set(StationMetricBucket[] buckets, TimeZoneInfo timeZone, int? perHour)
    {
        zone = timeZone; target = perHour;
        hours = buckets.GroupBy(b => { var local = TimeZoneInfo.ConvertTime(b.Minute, timeZone); return new DateTimeOffset(local.Year, local.Month, local.Day, local.Hour, 0, 0, local.Offset); }).OrderBy(g => g.Key).TakeLast(24).Select(g => new Hour(g.Key, g.Where(b => b.Position == "left").Sum(b => b.Assigned), g.Where(b => b.Position == "right").Sum(b => b.Assigned))).ToArray(); InvalidateVisual();
    }
    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc); var width = ActualWidth; if (width < 100) return;
        var ink = (Brush)GetValue(InkBrushProperty); var line = (Brush)GetValue(LineBrushProperty);
        void Text(string text, double x, double y) => dc.DrawText(new FormattedText(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, new Typeface(UiTypography.Interface, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal), 14, ink, VisualTreeHelper.GetDpi(this).PixelsPerDip), new(x, y));
        if (hours.Length == 0) { Text("当前范围暂无小时记录", 0, 40); return; }
        var max = Math.Max(1d, Math.Max(hours.Max(h => h.Left + h.Right), target ?? 0));
        const double top = 24, baseline = 172, left = 56;
        dc.DrawLine(new Pen(line, 1), new(left, baseline), new(width, baseline)); Text(max.ToString("N0"), 0, top); Text("0", 28, baseline - 14);
        var unit = (width - left) / hours.Length;
        for (var i = 0; i < hours.Length; i++)
        {
            var h = hours[i]; var bar = Math.Clamp(unit * .24, 1, 26); var x = left + unit * i + (unit - bar * 3) / 2;
            dc.DrawRectangle((Brush)GetValue(LeftBrushProperty), null, new(x, baseline - h.Left / max * (baseline - top), bar, h.Left / max * (baseline - top)));
            dc.DrawRectangle((Brush)GetValue(RightBrushProperty), null, new(x + bar, baseline - h.Right / max * (baseline - top), bar, h.Right / max * (baseline - top)));
            dc.DrawRectangle(ink, null, new(x + bar * 2, baseline - (h.Left + h.Right) / max * (baseline - top), bar, (h.Left + h.Right) / max * (baseline - top)));
            if (i % Math.Max(1, (int)Math.Ceiling(65 / unit)) == 0) Text(TimeZoneInfo.ConvertTime(h.At, zone).ToString("HH:mm"), x, baseline + 5);
        }
        if (target is { } goal) { var y = baseline - goal / max * (baseline - top); dc.DrawLine(new Pen(ink, 1) { DashStyle = DashStyles.Dash }, new(left, y), new(width, y)); Text("目标 " + goal.ToString("N0"), left, 0); }
        Text("左位 · 右位 · 合计", left, 198);
    }
}
