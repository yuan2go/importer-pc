using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Ipc.Application.Contracts;
using Ipc.Platform;

namespace Ipc.Application.ParcelFlow;

internal sealed class SnapshotProjectionCoordinator
{
    internal sealed record ArchiveCount(long Revision, long Count, long HistoricalUnknown);

    ArchiveCount? archiveCount;
    readonly object archiveCountOwnership = new();
    Task<(long Total, long HistoricalUnknown)>? archiveCountRead;
    long archiveCountReadRevision = -1;

    internal ArchiveCount? Archived => Volatile.Read(ref archiveCount);

    internal Task<(long Total, long HistoricalUnknown)> GetArchiveRead(long revision, Func<Task<(long Total, long HistoricalUnknown)>> startRead)
    {
        lock (archiveCountOwnership)
        {
            if (archiveCountRead is null || archiveCountReadRevision != revision || archiveCountRead.IsFaulted || archiveCountRead.IsCanceled)
            {
                archiveCountRead = startRead();
                archiveCountReadRevision = revision;
            }
            return archiveCountRead;
        }
    }

    // The runtime validates or advances the revision under its business gate.
    internal void PublishArchiveCount(long revision, long count, long historicalUnknown)
    {
        if (archiveCount?.Revision != revision)
            Volatile.Write(ref archiveCount, new(revision, count, historicalUnknown));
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

    // The runtime serializes projection work under its business gate.
    internal string EncodeOperations(ParcelSnapshot projection, bool authorized, Func<ParcelOperation, ParcelOperation> redact,
        Action<string>? boundary)
    {
        if (operationProjectionJson is null || operationProjectionRevision != projection.Revision || operationProjectionAuthorized != authorized)
        {
            boundary?.Invoke("SnapshotEncoding");
            operationProjectionJson = Wire.Encode(authorized ? projection.Operations : projection.Operations.Select(redact).ToArray());
            operationProjectionRevision = projection.Revision;
            operationProjectionAuthorized = authorized;
            snapshotHeaderJson = null;
        }
        return operationProjectionJson;
    }

    internal string EncodeHeader(ParcelSnapshot visible, string operationsJson)
    {
        var header = JsonSerializer.Serialize(visible, snapshotHeaderOptions);
        if (header == snapshotHeaderJson && snapshotEncodedJson is not null) return snapshotEncodedJson;
        // Both inputs come directly from the serializer. Keep the cached array as
        // JSON and splice it before the header's closing object delimiter.
        var fields = header.AsSpan(0, header.Length - 1).TrimEnd();
        snapshotEncodedJson = string.Concat(fields, ",\n  \"Operations\": ", operationsJson, "\n}");
        snapshotHeaderJson = header;
        return snapshotEncodedJson;
    }
}
