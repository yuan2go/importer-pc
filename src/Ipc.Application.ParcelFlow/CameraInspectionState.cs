using Ipc.Application.Contracts;
using Ipc.Platform;

namespace Ipc.Application.ParcelFlow;

internal sealed class CameraInspectionState
{
    internal sealed record CollectingInspection(string Id, CameraInspectionMode Mode, DateTimeOffset Expires, CancellationToken Authority, long StartedTicks, TimeSpan Lifetime,
        IObservationInspectionSource[] Sources);

    // Inspection transitions and exports keep their existing independent admission controls.
    internal readonly SemaphoreSlim Control = new(1, 1);
    internal readonly SemaphoreSlim ExportControl = new(1, 1);
    internal CollectingInspection? Collecting;
    internal string? LastSession, StoreFailure;
    internal CameraInspectionStore? Store;
    internal DateTimeOffset NextRetention;
    internal Task? Retention;
    internal bool SingleRead;
    int expiryQueued;

    internal bool TryQueueExpiry() => Interlocked.CompareExchange(ref expiryQueued, 1, 0) == 0;
    internal void CompleteExpiry() => Interlocked.Exchange(ref expiryQueued, 0);

    // Call after the runtime drains inspection workers and before it releases its leases.
    internal ValueTask DisposeStoreAsync() => Store is { } store ? store.DisposeAsync() : ValueTask.CompletedTask;
}
