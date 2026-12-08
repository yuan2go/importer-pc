using Ipc.Platform;

namespace Ipc.Application.Contracts;

// Presentation may coalesce intermediate views; business observations and commands may not.
public interface IParcelPresentationSource
{
    IParcelPresentationSubscription SubscribePresentation();
}
public interface IParcelPresentationSubscription : IDisposable
{
    ValueTask<ParcelPresentationUpdate> ReadAsync(CancellationToken token);

    // Overview consumers need only the publication, including failure and its
    // original monotonic timestamp. Existing sources can supply a detached copy.
    async ValueTask<ParcelSnapshotPublication> ReadSnapshotAsync(CancellationToken token)
    {
        var update = await ReadAsync(token).ConfigureAwait(false);
        return new(update.RuntimeId, update.Snapshot?.PublishedTicks ?? 0, null, update.Snapshot, update.Failure);
    }
}
public readonly record struct ParcelSnapshotPublication(Guid RuntimeId, long PublishedTicks, string? EncodedJson,
    ParcelSnapshot? Snapshot, string? Failure);
public sealed record ParcelPresentationUpdate(Guid RuntimeId, long Version, ParcelSnapshot? Snapshot,
    ParcelReadFeedback[] Reads, DeviceState[] Readers, string? Failure)
{
    public ParcelCameraReadFeedback[] CameraReads { get; init; } = [];
}
// Snapshot is sent only when publication changes; consumers merging pending updates
// retain its latest value. Reads/readers are the complete latest ephemeral projections.
