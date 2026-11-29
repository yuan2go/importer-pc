using Ipc.Presentation.Wpf;
using System.Globalization;
using System.Text.RegularExpressions;
using Ipc.Application.Contracts;

namespace Ipc.Application.ParcelFlow.Desktop;

public partial class ParcelViewModel
{
    string historyBarcode = "", historyPosition = "", historyState = "", historyRequest = "";
    void EditHistory(ref string field, string value, string name)
    { if (field == value) return; field = value; historyQueryCancellation?.Cancel(); Changed(name); NotifyHistory(); }
    public string HistoryBarcode { get => historyBarcode; set => EditHistory(ref historyBarcode, value, nameof(HistoryBarcode)); }
    public string HistoryPosition { get => historyPosition; set => EditHistory(ref historyPosition, value ?? "", nameof(HistoryPosition)); }
    public string HistoryState { get => historyState; set => EditHistory(ref historyState, value, nameof(HistoryState)); }
    string historyFrom = "";
    public string HistoryFrom { get => historyFrom; set => EditHistory(ref historyFrom, value, nameof(HistoryFrom)); }
    string historyTo = "";
    public string HistoryToExclusive { get => historyTo; set => EditHistory(ref historyTo, value, nameof(HistoryToExclusive)); }
    public string HistoryRequest { get => historyRequest; set => EditHistory(ref historyRequest, value, nameof(HistoryRequest)); }
    public bool HistoryFiltersChanged => appliedHistorySignature is not null && appliedHistorySignature != HistoryFilterSignature();
    public bool CanExportHistory => !historyLoading && !HistoryExportRunning && historySelection is not null && !HistoryFiltersChanged;
    public string AppliedHistoryRange => historySelection is not { } s ? "尚无固定查询范围" :
        $"已应用：条码 {s.Filter.Barcode ?? "全部"} · 投递位 {PositionName(s.Filter.Position)} · 状态 {(s.Filter.State is { } state ? ChineseInterfaceText.Status(state.ToString()) : "全部")} · 原请求 {s.Filter.RequestId ?? "全部"} · 开始（含）{s.Filter.From?.ToString("yyyy-MM-dd HH:mm:ss zzz") ?? "不限"} · 结束（不含）{s.Filter.ToExclusive?.ToString("yyyy-MM-dd HH:mm:ss zzz") ?? "不限"} · 固定序号 ≤ {s.UpperSequence} · 第 {historyPageIndex + 1} 页。上界排除新作业；状态按每次读取时为准，导出会重新读取同边界。";
    public string HistoryRangeSummary
    {
        get
        {
            if (historySelection is not { } s) return "尚未查询，请选择条件后点击查询。";
            var parts = new List<string>(); var f = s.Filter;
            parts.Add(f.From is null && f.ToExclusive is null ? "不限时间" : QueryTime.Display(f.From?.ToString("O") ?? "", "起点不限") + " 至 " + QueryTime.Display(f.ToExclusive?.ToString("O") ?? "", "终点不限") + "（本机时间）");
            if (f.Barcode is not null) parts.Add("条码 " + f.Barcode);
            if (f.Position is not null) parts.Add(PositionName(f.Position));
            if (f.State is { } state) parts.Add(ChineseInterfaceText.Status(state.ToString()));
            if (f.RequestId is not null) parts.Add("请求 " + f.RequestId);
            return "本次查询：" + string.Join(" · ", parts) + " · 第 " + (historyPageIndex + 1) + " 页";
        }
    }
    public static string PositionName(string? id) => id switch { null or "" => UiText.Get("Common.All"), "left" => UiText.Get("Work.LeftLane"), "right" => UiText.Get("Work.RightLane"), "main" => UiText.Get("Work.MainLane"), _ => id };
    public sealed record HistoryPositionChoice(string Id, string Label);
    readonly HashSet<string> historicalPositions = [];
    public HistoryPositionChoice[] HistoryPositionChoices => [new("", "全部投递位"), .. (Snapshot is { } s ? ParcelBindings.Positions(s.Configuration.Effective) : []).Select(p => new HistoryPositionChoice(p.Id,
        PositionName(p.Id))),
        .. historicalPositions.Where(id => Snapshot is null || !ParcelBindings.Positions(Snapshot.Configuration.Effective).Any(p => p.Id == id)).Order().Select(id => new HistoryPositionChoice(id, "历史投递位 · " + PositionName(id)))];
    public void ClearHistoryFilters()
    {
        HistoryBarcode = HistoryPosition = HistoryState = HistoryRequest = "";
        HistoryFrom = HistoryToExclusive = "";
        foreach (var name in new[] { nameof(HistoryBarcode), nameof(HistoryPosition), nameof(HistoryState), nameof(HistoryRequest) }) Changed(name);
        Message = "筛选已清除，点击“查询”刷新列表。";
    }
    public string[] HistoryStates => ["", .. Enum.GetNames<ParcelState>()];
    public string HistoryMetricsSummary { get; private set; } = "";
    public string HistoryMetricsDetail { get; private set; } = "查询后显示本次范围的统计。";
    // Accepted chutes and unknown outcomes are independent counts.
    internal static string HistoryMetricsText(ParcelHistoryMetrics m) =>
        $"共 {m.Operations} 条（格口已取得 {m.WcsAccepted} · 待核对 {m.Unknown}）";

    public string HistorySummary
    {
        get
        {
            if (historyLoading) return historyLoaded ? "正在查询，仍显示上次结果" : "正在查询作业记录…";
            if (historyFailure is not null) return "查询未完成，请重试";
            if (HistoryFiltersChanged) return "筛选已修改，点击“查询”更新结果";
            if (!historyLoaded || historySelection is not { } selection) return "请选择条件后查询";
            var (from, to) = (selection.Filter.From, selection.Filter.ToExclusive);
            var recent = historyReadAt - to is { TotalMinutes: >= 0 and < 2 };
            var range = from is null && to is null ? "不限时间" :
                from == new DateTimeOffset(DateTime.Today) && to == new DateTimeOffset(DateTime.Today.AddDays(1)) ? "今天" :
                recent && to - from == TimeSpan.FromDays(1) ? "最近24小时" :
                recent && to - from == TimeSpan.FromDays(7) ? "最近7天" :
                $"{from?.ToLocalTime():MM-dd HH:mm} 至 {to?.ToLocalTime():MM-dd HH:mm}".Trim();
            if (from is null && to is { } end) range = $"截至 {end.ToLocalTime():MM-dd HH:mm}";
            if (to is null && from is { } start) range = $"自 {start.ToLocalTime():MM-dd HH:mm} 起";
            var limit = AppendHistory && HistoryItems.Length >= 1000 ? " · 已加载 1000 条，请缩小范围" : "";
            return $"{HistoryMetricsSummary} ｜ 范围：{range} · 第 {historyPageIndex + 1} 页{limit}";
        }
    }
    ParcelHistorySelection? historySelection;
    string? appliedHistorySignature;
    string HistoryFilterSignature() => Ipc.Platform.Wire.Encode(new[] { HistoryBarcode, HistoryPosition, HistoryState, HistoryFrom, HistoryToExclusive, HistoryRequest });
    ParcelHistoryFilter HistoryFilter()
    {
        static string? Optional(string s) => s.Length == 0 ? null : s;
        static DateTimeOffset? Time(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) return null;
            if (s.Length > 64 || !Regex.IsMatch(s, @"(Z|[+-]\d{2}:\d{2})$") || !DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out var value))
                throw new InvalidOperationException("时间无效，请重新选择日期和时间。");
            return value;
        }
        return new(Optional(HistoryBarcode), Optional(HistoryPosition), HistoryState.Length == 0 ? null : Enum.Parse<ParcelState>(HistoryState), Time(HistoryFrom), Time(HistoryToExclusive), Optional(HistoryRequest));
    }
    CancellationTokenSource? historyExportCancellation;
    CancellationTokenSource? historyQueryCancellation;
    public void CancelHistoryRead() => historyQueryCancellation?.Cancel();
    public bool HistoryExportRunning => historyExportCancellation is not null;
    public void CancelHistoryExport() => historyExportCancellation?.Cancel();
    public async Task ExportHistoryAsync(string destination)
    {
        if (application is not IParcelHistoryApplication query || historySelection is not { } selection || appliedHistorySignature != HistoryFilterSignature())
            throw new InvalidOperationException("请先查询，再导出");
        if (historyExportCancellation is not null) throw new InvalidOperationException("已有导出正在执行");
        using var cancellation = new CancellationTokenSource(); historyExportCancellation = cancellation; Changed(nameof(HistoryExportRunning));
        try
        {
            var receipt = await ServiceAsync(() => query.ExportHistoryAsync(selection, destination, cancellation.Token));
            Message = $"导出{receipt.Status} · {receipt.Rows}条 · {receipt.Bytes}字节 · SHA256 {receipt.Sha256}。条码文本带显式文本标记，精确UTF-8另存base64列。";
        }
        catch (OperationCanceledException) { Message = "导出已取消，未生成文件。"; }
        finally { historyExportCancellation = null; Changed(nameof(HistoryExportRunning)); }
    }
}
