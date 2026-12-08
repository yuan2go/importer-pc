using Ipc.Application.Contracts;
using Ipc.Presentation.Wpf;
namespace Ipc.Application.ParcelFlow.Desktop;

public partial class ParcelViewModel
{
    DateTimeOffset? lastRead;
    string? readFailure, readFailureMessage;
    Exception? lastReadError;
    bool fresh;
    DateTimeOffset validityStart = DateTimeOffset.MinValue, validityEnd = DateTimeOffset.MaxValue;
    long appliedReadId, failedReadId;
    long lastReadTick;
    readonly HashSet<Guid> retiredRuntimeIds = [];
    bool MonotonicFresh => lastReadTick != 0 && System.Diagnostics.Stopwatch.GetElapsedTime(lastReadTick) < TimeSpan.FromSeconds(3);
    public bool Fresh => fresh && MonotonicFresh && lastRead is { } at && DateTimeOffset.UtcNow >= at && DateTimeOffset.UtcNow - at < TimeSpan.FromSeconds(3);
    public string UpdatedAt => lastRead is { } at ? at.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss zzz") : UiText.Get("Work.StatusNotRead");
    public string ReadStatus => !Fresh ? UiText.Get("Work.StateExpired") + " · " + UiText.Format("Work.LastStatusRead", UpdatedAt)
        : UiText.Format("Work.StatusUpdated", UpdatedAt);
    public bool CanQueryCurrent => !Busy && Fresh && Current is not null;
    protected ParcelSnapshot RequireFreshSnapshot() => Fresh && Snapshot is { } value ? value : throw new InvalidOperationException(ReadStatus);
    public void MarkReadFailure(string reason)
    {
        readFailure = reason;
        readFailureMessage = reason == UiText.Get("Work.StatusReadTimeout")
            ? reason : UiText.Get("Work.StateExpired");
        Message = readFailureMessage;
        PublishFreshness();
    }
    void SnapshotReadApplied(long id, long publishedTicks)
    {
        AdvanceReadId(ref appliedReadId, id);
        lastReadTick = publishedTicks > 0 ? publishedTicks : System.Diagnostics.Stopwatch.GetTimestamp();
        lastRead = DateTimeOffset.UtcNow - System.Diagnostics.Stopwatch.GetElapsedTime(lastReadTick);
        readFailure = null; lastReadError = null;
        if (Message == readFailureMessage) Message = "";
        readFailureMessage = null; PublishFreshness();
    }
    bool CanApplySnapshot(long id) => id > Volatile.Read(ref failedReadId);
    void SnapshotReadFailed(long id, Exception error)
    {
        lastReadError = error;
        if (id > Volatile.Read(ref appliedReadId) && AdvanceReadId(ref failedReadId, id)) MarkReadFailure(error.Message);
    }
    static bool AdvanceReadId(ref long current, long next)
    {
        var previous = Volatile.Read(ref current);
        while (next > previous)
        {
            var actual = Interlocked.CompareExchange(ref current, next, previous);
            if (actual == previous) return true;
            previous = actual;
        }
        return false;
    }
    public void RefreshFreshness(DateTimeOffset? at = null) => UpdateFreshness(at ?? DateTimeOffset.UtcNow, force: false);
    void PublishFreshness() => UpdateFreshness(DateTimeOffset.UtcNow, force: true);

    void UpdateFreshness(DateTimeOffset now, bool force)
    {
        var prior = fresh;
        fresh = MonotonicFresh && lastRead is { } read && now >= read && now - read < TimeSpan.FromSeconds(3) && readFailure is null;
        if (!force && prior == fresh && now >= validityStart && now < validityEnd)
        {
            RefreshTimedPresentation();
            return;
        }

        validityStart = DateTimeOffset.MinValue;
        validityEnd = DateTimeOffset.MaxValue;
        if (fresh && Snapshot is { } snapshot)
        {
            foreach (var health in snapshot.Health)
                if (health.ValidUntil > health.ConfirmedAt)
                    AddValidityWindow(now, health.ConfirmedAt, health.ValidUntil);
            AddPresentationValidityWindows(now, snapshot);
        }
        if (!force && prior == fresh)
        {
            Changed(nameof(Health));
            SnapshotValidityChanged(now);
            return;
        }

        foreach (var name in new[] { nameof(Fresh), nameof(CanStartFreshOperation), nameof(UpdatedAt), nameof(ReadStatus), nameof(Status), nameof(Health), nameof(BlockingReasons), nameof(CanAdmit), nameof(CanResume), nameof(CanConfigure), nameof(CanContinue), nameof(CanContinueUpload), nameof(CanAbandon), nameof(ParameterConfigurationSummary) }) Changed(name);
        NotifyTargets(); SnapshotValidityChanged(now);
    }
    protected void AddValidityWindow(DateTimeOffset now, DateTimeOffset starts, DateTimeOffset ends)
    {
        Include(starts);
        Include(ends);

        void Include(DateTimeOffset at)
        {
            if (at > now)
            {
                if (at < validityEnd) validityEnd = at;
            }
            else if (at > validityStart) validityStart = at;
        }
    }

    protected virtual void AddPresentationValidityWindows(DateTimeOffset now, ParcelSnapshot snapshot) { }
    protected virtual void RefreshTimedPresentation() { }
    protected virtual void SnapshotValidityChanged(DateTimeOffset now) { }
}
