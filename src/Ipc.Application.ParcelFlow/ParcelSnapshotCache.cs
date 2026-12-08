using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Ipc.Application.Contracts;
using Ipc.Platform;

namespace Ipc.Application.ParcelFlow;

public sealed partial class ParcelRuntime
{
    sealed record ArchiveCount(long Revision, long Count, long HistoricalUnknown);
    ArchiveCount? archiveCount;
    readonly object archiveCountOwnership = new();
    Task<(long Total, long HistoricalUnknown)>? archiveCountRead;
    long archiveCountReadRevision = -1;
    async Task RefreshArchiveCountAsync(CancellationToken token = default)
    {
        var original = repository ?? throw new InvalidOperationException("Application has not started");
        while (true)
        {
            var revision = original.ArchiveRevision;
            if (Volatile.Read(ref archiveCount)?.Revision == revision) return;
            Task<(long Total, long HistoricalUnknown)> read;
            lock (archiveCountOwnership)
            {
                if (archiveCountRead is null || archiveCountReadRevision != revision || archiveCountRead.IsFaulted || archiveCountRead.IsCanceled)
                {
                    archiveCountRead = OwnedRead(token => Task.FromResult(original.ReadArchivedCount(definition.RetainsReleasedUnknownsInHistory, token)));
                    archiveCountReadRevision = revision;
                }
                read = archiveCountRead;
            }
            var count = await read.WaitAsync(token).ConfigureAwait(false);
            // The independent reader can see the SQLite commit before the writer
            // publishes its in-memory revision. Validate under the writer's gate.
            await gate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                if (original.ArchiveRevision != revision) continue;
                if (archiveCount?.Revision != revision)
                    Volatile.Write(ref archiveCount, new(revision, count.Total, count.HistoricalUnknown));
                return;
            }
            finally { gate.Release(); }
        }
    }
    long operationProjectionRevision = -1;
    bool operationProjectionAuthorized;
    string? operationProjectionJson, snapshotHeaderJson, snapshotEncodedJson;
    static readonly JsonSerializerOptions snapshotHeaderOptions = new(Wire.Json)
    {
        TypeInfoResolver = new DefaultJsonTypeInfoResolver
        {
            Modifiers = { type =>
            {
                if (type.Type != typeof(ParcelSnapshot)) return;
                type.Properties.Single(p => p.Name == nameof(ParcelSnapshot.Operations)).ShouldSerialize = static (_, _) => false;
            } }
        }
    };

    string EncodeSnapshot(ParcelSnapshot projection, out ParcelInputSnapshot[] inputs)
    {
        var authorized = Management.Status().Authorized;
        if (operationProjectionJson is null || operationProjectionRevision != projection.Revision || operationProjectionAuthorized != authorized)
        {
            Boundary?.Invoke("SnapshotEncoding");
            operationProjectionJson = Wire.Encode(authorized ? projection.Operations : projection.Operations.Select(OperatorOperation).ToArray());
            operationProjectionRevision = projection.Revision; operationProjectionAuthorized = authorized;
            snapshotHeaderJson = null;
        }
        // Health expiry, operator authority, workers and diagnostics are rebuilt on
        // every read; only the expensive immutable business originals share revision.
        var visible = OperatorSnapshot(projection with { Operations = [] }, authorized);
        inputs = visible.Inputs ?? [];
        var header = JsonSerializer.Serialize(visible, snapshotHeaderOptions);
        if (header == snapshotHeaderJson && snapshotEncodedJson is not null) return snapshotEncodedJson;
        // Both inputs come directly from the serializer. Keep the cached array as
        // JSON and splice it before the header's closing object delimiter.
        var fields = header.AsSpan(0, header.Length - 1).TrimEnd();
        snapshotEncodedJson = string.Concat(fields, ",\n  \"Operations\": ", operationProjectionJson, "\n}");
        snapshotHeaderJson = header;
        return snapshotEncodedJson;
    }
}
