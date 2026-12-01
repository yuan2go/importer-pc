using Ipc.Application.Contracts;
using Ipc.Presentation.Wpf;
namespace Ipc.Application.ParcelFlow.Desktop;

public partial class ParcelViewModel
{
    DateTimeOffset? lastRead;
    string? readFailure, readFailureMessage;
    Exception? lastReadError;
    bool fresh;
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
        RefreshFreshness();
    }
    void SnapshotReadApplied(long id, long publishedTicks)
    {
        AdvanceReadId(ref appliedReadId, id);
        lastReadTick = publishedTicks > 0 ? publishedTicks : System.Diagnostics.Stopwatch.GetTimestamp();
        lastRead = DateTimeOffset.UtcNow - System.Diagnostics.Stopwatch.GetElapsedTime(lastReadTick);
        readFailure = null; lastReadError = null;
        if (Message == readFailureMessage) Message = "";
        readFailureMessage = null; RefreshFreshness();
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
    public void RefreshFreshness(DateTimeOffset? at = null)
    {
        var now = at ?? DateTimeOffset.UtcNow;
        fresh = MonotonicFresh && lastRead is { } read && now >= read && now - read < TimeSpan.FromSeconds(3) && readFailure is null;
        foreach (var name in new[] { nameof(Fresh), nameof(CanStartFreshOperation), nameof(UpdatedAt), nameof(ReadStatus), nameof(Status), nameof(Health), nameof(BlockingReasons), nameof(CanAdmit), nameof(CanResume), nameof(CanConfigure), nameof(CanContinue), nameof(CanContinueUpload), nameof(CanAbandon), nameof(ParameterConfigurationSummary) }) Changed(name);
        NotifyTargets(); SnapshotValidityChanged(now);
    }
    protected virtual void SnapshotValidityChanged(DateTimeOffset now) { }
}
