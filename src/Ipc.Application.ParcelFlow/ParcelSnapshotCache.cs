using Ipc.Application.Contracts;

namespace Ipc.Application.ParcelFlow;

public sealed partial class ParcelRuntime
{
    readonly SnapshotProjectionCoordinator snapshotCache = new();

    async Task RefreshArchiveCountAsync(CancellationToken token = default)
    {
        var original = repository ?? throw new InvalidOperationException("Application has not started");
        while (true)
        {
            var revision = original.ArchiveRevision;
            if (snapshotCache.Archived?.Revision == revision) return;
            var read = snapshotCache.GetArchiveRead(revision, () =>
                OwnedRead(token => Task.FromResult(original.ReadArchivedCount(definition.RetainsReleasedUnknownsInHistory, token))));
            var count = await read.WaitAsync(token).ConfigureAwait(false);
            // The independent reader can see the SQLite commit before the writer
            // publishes its in-memory revision. Validate under the writer's gate.
            await gate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                if (original.ArchiveRevision != revision) continue;
                snapshotCache.PublishArchiveCount(revision, count.Total, count.HistoricalUnknown);
                return;
            }
            finally { gate.Release(); }
        }
    }

    string EncodeSnapshot(ParcelSnapshot projection, out ParcelInputSnapshot[] inputs)
    {
        var authorized = Management.Status().Authorized;
        var operationsJson = snapshotCache.EncodeOperations(projection, authorized, OperatorOperation, Boundary);
        // Health expiry, operator authority, workers and diagnostics are rebuilt on
        // every read; only the expensive immutable business originals share revision.
        var visible = OperatorSnapshot(projection with { Operations = [] }, authorized);
        inputs = visible.Inputs ?? [];
        return snapshotCache.EncodeHeader(visible, operationsJson);
    }
}
