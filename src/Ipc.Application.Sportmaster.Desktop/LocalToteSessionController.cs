using System.IO;
using System.ComponentModel;
using Ipc.Application.Contracts;

namespace Ipc.Application.Sportmaster.Desktop;

// The current open tote is window-local. Only production-lane facts already
// accepted by the Application contribute, and ending a tote sends no command.
public sealed class LocalToteSessionController(IParcelProductionFacts facts, Action<ToteSessionSummary>? record = null) : IToteSessionController
{
    readonly HashSet<string> dispatched = new(StringComparer.Ordinal);
    readonly SemaphoreSlim reading = new(1, 1);
    string containerCode = "";
    int? plannedCount;
    ProductionCursor opened = facts.ProductionHead;
    long? readThrough;
    long Cursor => readThrough ?? opened.Change;
    long generation;

    bool HasOpenTote => !string.IsNullOrWhiteSpace(containerCode);

    public event PropertyChangedEventHandler? PropertyChanged;

    public string ContainerCode
    {
        get => containerCode;
        set
        {
            if (value.Length > 128 || value.Any(char.IsControl))
                throw new ArgumentException(UiText.Get("Tote.InvalidCode"), nameof(value));
            if (value == containerCode) return;
            if (HasOpenTote && (LeftHistory.Count > 0 || RightHistory.Count > 0))
                throw new InvalidOperationException(UiText.Get("Tote.FinishBeforeChanging"));
            if (HasOpenTote && facts.ProductionHead.Admission > opened.Admission && Cursor < facts.ProductionHead.Change)
                throw new InvalidOperationException(UiText.Get("Tote.FinishBeforeChanging"));
            containerCode = value;
            ResetHistory();
            Changed(nameof(ContainerCode), nameof(LeftHistory), nameof(RightHistory), nameof(HasShortage), nameof(MissingCount));
        }
    }

    public int DispatchedCount => dispatched.Count;
    public int? PlannedCount
    {
        get => plannedCount;
        set
        {
            if (value is < 1 or > 9999) throw new ArgumentOutOfRangeException(nameof(value), UiText.Get("Tote.InvalidPlan"));
            if (plannedCount == value) return;
            plannedCount = value;
            Changed(nameof(PlannedCount), nameof(HasShortage), nameof(MissingCount));
        }
    }

    public bool HasShortage => HasOpenTote && PlannedCount is > 0 && DispatchedCount < PlannedCount.Value;
    public int MissingCount => HasShortage ? PlannedCount!.Value - DispatchedCount : 0;
    public IReadOnlyList<ToteScanRecord> LeftHistory { get; private set; } = [];
    public IReadOnlyList<ToteScanRecord> RightHistory { get; private set; } = [];

    // UI refreshes may coalesce. Settlement waits for the current reader and
    // catches up to a fixed committed boundary rather than chasing a moving head.
    public async Task RefreshAsync()
    {
        if (Cursor >= facts.ProductionHead.Change || !reading.Wait(0)) return;
        try { await CatchUpAsync(1); }
        finally { reading.Release(); }
    }

    async Task CatchUpAsync(int pages)
    {
        var version = generation;
        var through = facts.ProductionHead;
        for (var i = 0; i < pages && Cursor < through.Change; i++)
        {
            var page = await facts.ReadProductionAsync(opened.Admission, Cursor, through, CancellationToken.None);
            if (version != generation) return;
            if (page.Through <= Cursor || page.Through > through.Change) throw new InvalidDataException();
            Observe(page.Results);
            readThrough = page.Through;
        }
    }

    void Observe(ProductionResult[] operations)
    {
        var hasOpenTote = HasOpenTote;
        var count = DispatchedCount;
        var left = LeftHistory;
        var right = RightHistory;
        foreach (var operation in operations)
        {
            if (operation.PositionId is not ("left" or "right")) continue;
            if (hasOpenTote && operation.State == ParcelState.SlotResolved) dispatched.Add(operation.OperationId);
            var row = new ToteScanRecord(operation.OperationId, operation.ObservedAt, operation.Barcode, operation.Slot, operation.State);
            if (operation.PositionId == "left") left = Upsert(left, row);
            else right = Upsert(right, row);
        }
        if (!LeftHistory.SequenceEqual(left)) { LeftHistory = left; Changed(nameof(LeftHistory)); }
        if (!RightHistory.SequenceEqual(right)) { RightHistory = right; Changed(nameof(RightHistory)); }
        if (DispatchedCount != count) Changed(nameof(DispatchedCount), nameof(HasShortage), nameof(MissingCount));
    }

    static IReadOnlyList<ToteScanRecord> Upsert(IReadOnlyList<ToteScanRecord> rows, ToteScanRecord row)
        => rows.Where(previous => previous.OperationId != row.OperationId).Append(row)
            .OrderByDescending(item => item.At).ThenBy(item => item.OperationId, StringComparer.Ordinal).Take(8).ToArray();

    public Task ReconcileAsync() => SettleAsync(finish: false);
    public Task FinishAsync() => SettleAsync(finish: true);

    async Task SettleAsync(bool finish)
    {
        var session = generation;
        await reading.WaitAsync();
        try
        {
            await CatchUpAsync(32);
            var end = facts.ProductionHead;
            if (generation != session || Cursor != end.Change) throw new InvalidOperationException(UiText.Get("Tote.EndFailed"));
            if (finish) ResetSession(end);
        }
        finally { reading.Release(); }
    }

    void ResetSession(ProductionCursor end)
    {
        record?.Invoke(new(DispatchedCount, PlannedCount));
        containerCode = "";
        plannedCount = null;
        dispatched.Clear();
        ResetHistory(end);
        Changed(nameof(ContainerCode), nameof(DispatchedCount), nameof(PlannedCount), nameof(HasShortage),
            nameof(MissingCount), nameof(LeftHistory), nameof(RightHistory));
    }

    void ResetHistory(ProductionCursor? boundary = null)
    {
        generation++;
        opened = boundary ?? facts.ProductionHead;
        readThrough = null;
        LeftHistory = [];
        RightHistory = [];
    }

    void Changed(params string[] properties)
    {
        foreach (var property in properties) PropertyChanged?.Invoke(this, new(property));
    }
}
