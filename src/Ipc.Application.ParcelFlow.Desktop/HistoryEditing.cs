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
    public string AppliedHistoryRange => historySelection is not { } selection ? UiText.Get("History.NoAppliedRange") :
        UiText.Format("History.AppliedRange", selection.Filter.Barcode ?? UiText.Get("Common.All"), PositionName(selection.Filter.Position),
            selection.Filter.State is { } state ? HistoryStateLabel(state) : UiText.Get("Common.All"),
            selection.Filter.RequestId ?? UiText.Get("Common.All"),
            selection.Filter.From?.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss zzz") ?? UiText.Get("History.AnyTime"),
            selection.Filter.ToExclusive?.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss zzz") ?? UiText.Get("History.AnyTime"),
            selection.UpperSequence, historyPageIndex + 1);
    public string HistoryRangeSummary
    {
        get
        {
            if (historySelection is not { } selection) return UiText.Get("History.RangePending");
            var filter = selection.Filter;
            var parts = new List<string> { HistoryDateRange(filter.From, filter.ToExclusive) };
            if (filter.Barcode is not null) parts.Add(UiText.Format("History.BarcodeFilterValue", filter.Barcode));
            if (filter.Position is not null) parts.Add(PositionName(filter.Position));
            if (filter.State is { } state) parts.Add(HistoryStateLabel(state));
            if (filter.RequestId is not null) parts.Add(UiText.Format("History.RequestFilterValue", filter.RequestId));
            return UiText.Format("History.CurrentRange", string.Join(" · ", parts), historyPageIndex + 1);
        }
    }
    string HistoryDateRange(DateTimeOffset? from, DateTimeOffset? to)
    {
        if (from is null) return to is null ? UiText.Get("History.AnyTime") : UiText.Format("History.DateUntil", to.Value.ToLocalTime());
        if (to is null) return UiText.Format("History.DateFrom", from.Value.ToLocalTime());
        if (from == new DateTimeOffset(DateTime.Today) && to == new DateTimeOffset(DateTime.Today.AddDays(1)))
            return UiText.Get("Common.DateToday");
        if (historyReadAt - to is { TotalMinutes: >= 0 and < 2 })
        {
            if (to - from == TimeSpan.FromDays(1)) return UiText.Get("Common.LastDay");
            if (to - from == TimeSpan.FromDays(7)) return UiText.Get("History.LastWeek");
        }
        return UiText.Format("History.DateSpan", from.Value.ToLocalTime(), to.Value.ToLocalTime());
    }
    public static string PositionName(string? id) => id switch { null or "" => UiText.Get("Common.All"), "left" => UiText.Get("Work.LeftLane"), "right" => UiText.Get("Work.RightLane"), "main" => UiText.Get("Work.MainLane"), _ => id };
    public sealed record HistoryPositionChoice(string Id, string Label);
    readonly HashSet<string> historicalPositions = [];
    public HistoryPositionChoice[] HistoryPositionChoices => [new("", UiText.Get("History.AllPositions")), .. (Snapshot is { } s ? ParcelBindings.Positions(s.Configuration.Effective) : []).Select(p => new HistoryPositionChoice(p.Id,
        PositionName(p.Id))),
        .. historicalPositions.Where(id => Snapshot is null || !ParcelBindings.Positions(Snapshot.Configuration.Effective).Any(p => p.Id == id)).Order().Select(id => new HistoryPositionChoice(id, UiText.Format("History.PastPosition", PositionName(id))))];
    public void ClearHistoryFilters()
    {
        HistoryBarcode = HistoryPosition = HistoryState = HistoryRequest = "";
        HistoryFrom = HistoryToExclusive = "";
        foreach (var name in new[] { nameof(HistoryBarcode), nameof(HistoryPosition), nameof(HistoryState), nameof(HistoryRequest) }) Changed(name);
        Message = UiText.Get("History.FiltersCleared");
    }
    internal static string HistoryStateLabel(ParcelState state) => UiText.Get("HistoryState." + state);
    public string[] HistoryStates => ["", .. Enum.GetNames<ParcelState>()];
    ParcelHistoryMetrics? historyMetrics;
    public string HistoryMetricsSummary => historyMetrics is { } metrics ? HistoryMetricsText(metrics) : "";
    public string HistoryMetricsDetail => historyMetrics is { } metrics && historySelection is { } selection
        ? UiText.Format("History.MetricsDetail", selection.UpperSequence, metrics.Operations, metrics.WcsRequests,
            metrics.WcsAccepted, metrics.Unknown, metrics.PhysicalCompleted, metrics.SendAttempts)
        : UiText.Get("History.MetricsPending");
    // Accepted chutes and unknown outcomes are independent counts.
    internal static string HistoryMetricsText(ParcelHistoryMetrics metrics) =>
        UiText.Format("History.Metrics", metrics.Operations, metrics.WcsAccepted, metrics.Unknown);

    public string HistorySummary
    {
        get
        {
            if (historyLoading) return UiText.Get(historyLoaded ? "History.QueryingPrevious" : "History.Querying");
            if (historyFailure is not null) return UiText.Get("History.QueryIncomplete");
            if (HistoryFiltersChanged) return UiText.Get("History.FiltersChanged");
            if (!historyLoaded || historySelection is not { } selection) return UiText.Get("History.ChooseFilters");
            var range = HistoryDateRange(selection.Filter.From, selection.Filter.ToExclusive);
            var limit = AppendHistory && HistoryItems.Length >= 1000 ? UiText.Get("History.PageLimit") : "";
            return UiText.Format("History.PageSummary", HistoryMetricsSummary, range, historyPageIndex + 1) + limit;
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
                throw new InvalidOperationException(UiText.Get("History.BadTime"));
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
            throw new InvalidOperationException(UiText.Get("History.ExportRequiresQuery"));
        if (historyExportCancellation is not null) throw new InvalidOperationException(UiText.Get("History.ExportInFlight"));
        using var cancellation = new CancellationTokenSource(); historyExportCancellation = cancellation; Changed(nameof(HistoryExportRunning));
        try
        {
            var receipt = await ServiceAsync(() => query.ExportHistoryAsync(selection, destination, cancellation.Token));
            Message = UiText.Format("History.ExportResult", ChineseInterfaceText.Status(receipt.Status), receipt.Rows, receipt.Bytes, receipt.Sha256);
        }
        catch (OperationCanceledException) { Message = UiText.Get("History.ExportCancelled"); }
        finally { historyExportCancellation = null; Changed(nameof(HistoryExportRunning)); }
    }
}
