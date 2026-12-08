using System.Diagnostics;
using Ipc.Application.Contracts;
using Ipc.Platform;

namespace Ipc.Operations;

// One owner publishes, while authenticated pipe workers can read concurrently.
internal sealed class OperationsPublicationCache(Func<ParcelSnapshot, DateTimeOffset, OperationsOverview> project)
{
    sealed class Publication(ParcelSnapshotPublication source, DateTimeOffset capturedAt,
        Func<ParcelSnapshot, DateTimeOffset, OperationsOverview> project)
    {
        public long Ticks => source.PublishedTicks;
        public Lazy<OperationsOverview> Overview { get; } = new(() =>
        {
            var snapshot = source.Snapshot ?? Wire.Decode<ParcelSnapshot>(source.EncodedJson!) with { PublishedTicks = source.PublishedTicks };
            return project(snapshot, capturedAt);
        });
    }

    Publication? latest;
    long invalidation;

    public void Publish(ParcelSnapshotPublication source)
    {
        if (source.EncodedJson is null && source.Snapshot is null) return;
        var ticks = source.PublishedTicks;
        if (ticks <= 0 || ticks > Stopwatch.GetTimestamp()) { Clear(); return; }
        if (Volatile.Read(ref latest)?.Ticks == ticks) return;
        Volatile.Write(ref latest, new Publication(source, DateTimeOffset.UtcNow - Stopwatch.GetElapsedTime(ticks), project));
    }

    public OperationsOverview? Read()
    {
        var generation = Volatile.Read(ref invalidation);
        var publication = Volatile.Read(ref latest);
        if (publication is null || Stopwatch.GetElapsedTime(publication.Ticks) > OperationsProtocol.Freshness) return null;
        var overview = publication.Overview.Value;
        // Projection time does not extend the source's lifetime, and a source
        // invalidated while the reader projected it must not be served.
        return generation == Volatile.Read(ref invalidation) &&
            Stopwatch.GetElapsedTime(publication.Ticks) <= OperationsProtocol.Freshness ? overview : null;
    }

    public void Clear()
    {
        Volatile.Write(ref latest, null);
        Interlocked.Increment(ref invalidation);
    }
}
