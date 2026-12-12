using Ipc.Application.Contracts;
using Ipc.Platform;
using Microsoft.Data.Sqlite;
using System.Security.Cryptography;
namespace Ipc.Application.ParcelFlow;

public sealed partial class ParcelRepository
{
    long lastIntegrationRequestId;
    // Rebuild a scalar from canonical resident/archived T1 facts. It is not a
    // second allocation journal and does not grow memory with historical volume.
    void InitializeIntegrationRequestHistory()
    {
        // Current storage retains permanent unique owners; never backfill a missing owner.
        ValidateIntegrationRequestHistory();
        ValidateIntegrationRequestOwners();
    }
    void ValidateIntegrationRequestHistory()
    {
        var history = "SELECT id,json_extract(body,'$.Wcs.Request.IntegrationRequest.RequestId') AS wire FROM parcel_operations" +
            (" UNION ALL SELECT id,json_extract(body,'$.Wcs.Request.IntegrationRequest.RequestId') AS wire FROM parcel_archives");
        using var invalid = db.CreateCommand();
        invalid.CommandText = "SELECT wire FROM (" + history + ") WHERE wire IS NOT NULL GROUP BY wire HAVING typeof(wire)!='integer' OR wire<=0 OR count(DISTINCT id)>1 LIMIT 1";
        if (invalid.ExecuteScalar() is not null) throw new InvalidDataException("Ambiguous original numeric request ID; preserve original owners and investigate before admission");
        // The owner traversal below validates every original and computes the same
        // maximum. Keep the independent ambiguity checks, without a third scan.
        using var requests = db.CreateCommand();
        requests.CommandText = "SELECT request FROM (SELECT id,json_extract(body,'$.Wcs.Request.Id') request FROM parcel_operations WHERE json_extract(body,'$.Wcs.Request.IntegrationRequest') IS NOT NULL" +
            (" UNION ALL SELECT id,json_extract(body,'$.Wcs.Request.Id') request FROM parcel_archives WHERE json_extract(body,'$.Wcs.Request.IntegrationRequest') IS NOT NULL") + ") GROUP BY request HAVING request IS NULL OR count(DISTINCT id)>1 LIMIT 1";
        if (requests.ExecuteScalar() is not null) throw new InvalidDataException("Ambiguous original request owner; preserve original database without inventing numeric ownership");
    }
    internal void RequireNewIntegrationRequestId(long id)
    {
        var floor = IntegrationRequestIdFloor();
        if (id <= floor) throw new InvalidDataException($"External numeric request ID {id} must exceed durable original allocation/retired range {floor}");
    }
    void ValidateIntegrationIntentCommit(ParcelOperation operation, Microsoft.Data.Sqlite.SqliteTransaction transaction)
    {
        using var prior = db.CreateCommand(); prior.Transaction = transaction;
        prior.CommandText = "SELECT json_extract(body,'$.Wcs.Request') FROM parcel_operations WHERE id=$id" +
            (" UNION ALL SELECT json_extract(body,'$.Wcs.Request') FROM parcel_archives WHERE id=$id");
        prior.Parameters.AddWithValue("$id", operation.Id);
        var original = prior.ExecuteScalar();
        if (original is string json)
        {
            var frozen = Wire.Decode<FrozenRequest>(json);
            if ((frozen.IntegrationRequest is not null || operation.Wcs?.Request.IntegrationRequest is not null) && Wire.Encode(frozen) != Wire.Encode(operation.Wcs?.Request))
                throw new InvalidDataException("Original external intent cannot be replaced by a new allocation");
        }
        if (operation.Wcs?.Request.IntegrationRequest is not { } wire) return;
        if (original is not string) RequireNewIntegrationRequestId(wire.RequestId);
        RegisterIntegrationRequestOwner(operation, transaction);
    }
    public long OperationSequence(string id)
    {
        using var c = db.CreateCommand(); c.CommandText = "SELECT seq FROM parcel_history_index WHERE id=$id";
        c.Parameters.AddWithValue("$id", id);
        return c.ExecuteScalar() is long sequence ? sequence : throw new InvalidDataException("Persist admission before preparing an external request");
    }
    public string? OriginalReplyHash(string request, string reply)
    {
        using var c = db.CreateCommand(); c.CommandText = "SELECT hash FROM parcel_reply_identities WHERE request=$request AND id=$id";
        c.Parameters.AddWithValue("$request", request); c.Parameters.AddWithValue("$id", reply); return c.ExecuteScalar() as string;
    }
    internal StageReply? ReadOriginalReply(FrozenRequest request, string replyId)
    {
        maintenanceCancellation.ThrowIfCancellationRequested();
        var hash = OriginalReplyHash(request.Id, replyId);
        if (hash is null) return null;
        // Use the operation index and first authoritative hash. The bounded reply
        // projection is not custody, and no historical bytes/indexes are rewritten.
        using var c = db.CreateCommand();
        c.CommandText = "SELECT id FROM parcel_receipts WHERE operation=$operation AND request=$request AND raw_hash=$hash ORDER BY rowid LIMIT 1";
        c.Parameters.AddWithValue("$operation", request.OperationId); c.Parameters.AddWithValue("$request", request.Id); c.Parameters.AddWithValue("$hash", hash);
        var id = c.ExecuteScalar() as string ?? throw new InvalidDataException("Original reply custody is missing");
        byte[]? bytes = null;
        {
            using var archived = db.CreateCommand(); archived.CommandText = "SELECT body,raw_hash FROM parcel_archived_receipts WHERE id=$id";
            archived.Parameters.AddWithValue("$id", id); using var row = archived.ExecuteReader();
            if (row.Read())
            {
                if (row.GetString(1) != hash || row.GetValue(0) is not byte[] body) throw new InvalidDataException("Original archived reply identity changed");
                bytes = body;
            }
        }
        if (bytes is null)
        {
            if (ArchivedReceiptExpectedHash(id) is not null) throw new InvalidDataException("Original archived reply is missing");
            maintenanceCancellation.ThrowIfCancellationRequested(); bytes = File.ReadAllBytes(Path.Combine(rawRoot, id + ".json"));
        }
        if (Convert.ToHexString(SHA256.HashData(bytes)) != hash) throw new InvalidDataException("Original reply bytes changed");
        var original = Wire.Decode<StageReply>(System.Text.Encoding.UTF8.GetString(bytes));
        if (original.Id != replyId || original.RequestId != request.Id || Wire.Hash(Wire.Encode(original)) != hash)
            throw new InvalidDataException("Original reply identity changed");
        return original;
    }
    public long ArchivedCount
    { get { using var c = db.CreateCommand(); c.CommandText = "SELECT count(*) FROM parcel_archives"; return (long)c.ExecuteScalar()!; } }
    long archiveRevision;
    internal long ArchiveRevision => Interlocked.Read(ref archiveRevision);
    void ArchiveMembershipCommitted() => Interlocked.Increment(ref archiveRevision);

    // Both normal expiry and incompatible-original retirement retain statistics
    // inside their transaction, then publish Revision only after commit. A failed
    // transaction may leave a probe, never a published archive change.
    string? retiringArchive;
    void TrackArchiveRetirement(string id, SqliteTransaction tx)
    {
        using var query = db.CreateCommand();
        query.Transaction = tx;
        query.CommandText = "SELECT 1 FROM parcel_archives WHERE id=$id";
        query.Parameters.AddWithValue("$id", id);
        if (query.ExecuteScalar() is not null) retiringArchive = id;
    }
    void PublishCommittedRetirement()
    {
        if (retiringArchive is not { } id) return;
        retiringArchive = null;
        using var query = db.CreateCommand();
        query.CommandText = "SELECT 1 FROM parcel_retired_operations WHERE id=$id AND NOT EXISTS(SELECT 1 FROM parcel_archives WHERE id=$id)";
        query.Parameters.AddWithValue("$id", id);
        if (query.ExecuteScalar() is not null) ArchiveMembershipCommitted();
    }
    internal (long Total, long HistoricalUnknown) ReadArchivedCount(bool sportmaster, CancellationToken token)
    {
        Boundary?.Invoke("ArchiveCountReading");
        using var reader = new Microsoft.Data.Sqlite.SqliteConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
        { DataSource = db.DataSource, Mode = Microsoft.Data.Sqlite.SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 5 }.ToString());
        token.ThrowIfCancellationRequested(); reader.Open();
        SQLitePCL.raw.sqlite3_progress_handler(reader.Handle, 1000, _ => token.IsCancellationRequested ? 1 : 0, null);
        using var command = reader.CreateCommand(); command.CommandText = "SELECT count(*) FROM parcel_archives";
        var count = (long)command.ExecuteScalar()!;
        command.CommandText = "SELECT count(*) FROM parcel_history_projection p JOIN parcel_archives a ON a.id=p.id WHERE p.state='WcsUnknown'";
        var historicalUnknown = sportmaster ? (long)command.ExecuteScalar()! : 0;
        token.ThrowIfCancellationRequested();
        return (count, historicalUnknown);
    }
    public bool HasOverloadAcknowledgement(string identity)
    { using var c = db.CreateCommand(); c.CommandText = "SELECT count(*) FROM parcel_overload_ack WHERE identity=$id"; c.Parameters.AddWithValue("$id", identity); return (long)c.ExecuteScalar()! == 1; }
    public ParcelOperation[] FindIdentities(string admission, string observation)
    {
        using var c = db.CreateCommand(); c.CommandText = "SELECT id FROM parcel_history_index WHERE (admission=$admission OR observation=$observation)" +
            (" AND NOT EXISTS(SELECT 1 FROM parcel_retired_operations t WHERE t.id=parcel_history_index.id)") + " ORDER BY seq LIMIT 2";
        c.Parameters.AddWithValue("$admission", admission); c.Parameters.AddWithValue("$observation", observation);
        List<string> ids = []; using (var r = c.ExecuteReader()) while (r.Read()) ids.Add(r.GetString(0));
        return ids.Select(id => ReadOperation(id) ?? throw new InvalidDataException("Identity original missing")).ToArray();
    }
    public ParcelOperation? ReadOperation(string id) => ReadOperation(db, id, null);
    static ParcelOperation? ReadOperation(Microsoft.Data.Sqlite.SqliteConnection connection, string id, Microsoft.Data.Sqlite.SqliteTransaction? tx)
    {
        using var c = connection.CreateCommand(); c.Transaction = tx; c.CommandText = "SELECT body,NULL FROM parcel_operations WHERE id=$id UNION ALL SELECT body,body_hash FROM parcel_archives WHERE id=$id";
        c.Parameters.AddWithValue("$id", id); using var r = c.ExecuteReader();
        if (!r.Read()) return null;
        var body = r.GetString(0); if (!r.IsDBNull(1) && Wire.Hash(body) != r.GetString(1)) throw new InvalidDataException("Archived original checksum differs");
        return Wire.Decode<ParcelOperation>(body);
    }
    public ParcelOperation? Latest(string position, bool hideHistoricalUnknown = false)
    {
        using var c = db.CreateCommand(); c.CommandText = "SELECT h.id FROM parcel_history_index h JOIN parcel_history_projection p ON p.id=h.id WHERE h.position=$position ORDER BY h.seq DESC LIMIT 1";
        if (hideHistoricalUnknown)
            c.CommandText = "SELECT CASE WHEN p.state='WcsUnknown' AND EXISTS(SELECT 1 FROM parcel_archives a WHERE a.id=h.id) THEN NULL ELSE h.id END FROM parcel_history_index h JOIN parcel_history_projection p ON p.id=h.id WHERE h.position=$position ORDER BY h.seq DESC LIMIT 1";
        c.Parameters.AddWithValue("$position", position); var id = c.ExecuteScalar() as string; return id is null ? null : ReadOperation(id);
    }
    public ParcelHistoryPage History(long before, int limit)
    {
        if (before < 1 || limit is < 1 or > 200) throw new ArgumentOutOfRangeException(nameof(limit), "History page limit is 1..200; cursor must be positive");
        List<(long Sequence, string Id, bool Archived)> index = [];
        using (var c = db.CreateCommand())
        {
            c.CommandText = "SELECT h.seq,h.id,a.id IS NOT NULL FROM parcel_history_index h LEFT JOIN parcel_archives a ON a.id=h.id WHERE h.seq<$before" +
                (" AND NOT EXISTS(SELECT 1 FROM parcel_retired_operations t WHERE t.id=h.id)") + " ORDER BY h.seq DESC LIMIT $limit";
            c.Parameters.AddWithValue("$before", before); c.Parameters.AddWithValue("$limit", limit + 1);
            using var r = c.ExecuteReader(); while (r.Read()) index.Add((r.GetInt64(0), r.GetString(1), r.GetBoolean(2)));
        }
        var rows = index.Take(limit).Select(x => new ParcelHistoryItem(x.Sequence, x.Archived, ReadOperation(x.Id) ?? throw new InvalidDataException("History original missing"))).ToArray();
        return new(rows, index.Count > limit ? rows[^1].Sequence : null);
    }
    public void Archive(string[] ids, string reason, BusinessCommand? command = null) =>
        MoveToHistory(ids, "HistoryArchived", reason, command);

    void MoveToHistory(string[] ids, string auditEvent, string reason, BusinessCommand? command = null)
    {
        if (ids.Length == 0)
        { if (command is not null) Commit(null, "HistoryArchiveChecked", reason, command: command); return; }
        List<string> spools = [];
        using var tx = db.BeginTransaction();
        foreach (var id in ids)
        {
            maintenanceCancellation.ThrowIfCancellationRequested();
            using var read = db.CreateCommand(); read.Transaction = tx; read.CommandText = "SELECT body FROM parcel_operations WHERE id=$id AND NOT EXISTS(SELECT 1 FROM parcel_receipts WHERE operation=$id AND state NOT IN ('Committed','NoReply'))";
            read.Parameters.AddWithValue("$id", id); var body = read.ExecuteScalar() as string ?? throw new InvalidOperationException("Archive candidate changed or has original receipt responsibility");
            ArchiveRaw(id, tx, spools);
            using var archive = db.CreateCommand(); archive.Transaction = tx;
            archive.CommandText = "INSERT INTO parcel_archives SELECT id,admission,observation,body,$hash,$at FROM parcel_operations WHERE id=$id; DELETE FROM parcel_operations WHERE id=$id";
            archive.Parameters.AddWithValue("$id", id); archive.Parameters.AddWithValue("$hash", Wire.Hash(body)); archive.Parameters.AddWithValue("$at", DateTimeOffset.UtcNow.ToString("O")); archive.ExecuteNonQuery();
        }
        using var audit = db.CreateCommand(); audit.Transaction = tx;
        audit.CommandText = "INSERT INTO parcel_audit(at,event,owner,detail) VALUES($at,$event,'runtime',$detail); UPDATE parcel_meta SET revision=revision+1 WHERE id=1";
        audit.Parameters.AddWithValue("$event", auditEvent);
        audit.Parameters.AddWithValue("$at", DateTimeOffset.UtcNow.ToString("O")); audit.Parameters.AddWithValue("$detail", Wire.Encode(new { Ids = ids, Reason = reason })); audit.ExecuteNonQuery();
        if (command is not null) WriteCommand(tx, command, new("Persisted", "Application command committed", Revision + 1));
        Boundary?.Invoke("BeforeArchiveCommit"); tx.Commit(); Revision++; ArchiveMembershipCommitted(); Boundary?.Invoke("AfterArchiveCommit");
        CleanupArchivedRawFiles(spools);
    }
    void ArchiveRaw(string operation, Microsoft.Data.Sqlite.SqliteTransaction tx, List<string> spools)
    {
        List<(string Id, string Hash)> raw = [];
        using (var c = db.CreateCommand())
        {
            c.Transaction = tx; c.CommandText = "SELECT id,raw_hash FROM parcel_receipts WHERE operation=$op AND state='Committed'"; c.Parameters.AddWithValue("$op", operation);
            using var r = c.ExecuteReader(); while (r.Read()) raw.Add((r.GetString(0), r.GetString(1)));
        }
        foreach (var item in raw)
        {
            maintenanceCancellation.ThrowIfCancellationRequested();
            // Reactivated custody owners can already have immutable raw in the archive.
            // Verify and reuse it; cleanup may legitimately have removed its spool file.
            spools.Add(Path.Combine(rawRoot, item.Id + ".json"));
            if (HasArchivedRaw(item.Id, item.Hash)) continue;
            var path = Path.Combine(rawRoot, item.Id + ".json"); var bytes = File.ReadAllBytes(path);
            if (Convert.ToHexString(SHA256.HashData(bytes)) != item.Hash) throw new InvalidDataException("Original raw changed before archive");
            using var c = db.CreateCommand(); c.Transaction = tx; c.CommandText = "INSERT INTO parcel_archived_receipts VALUES($id,$body,$hash)";
            c.Parameters.AddWithValue("$id", item.Id); c.Parameters.AddWithValue("$body", bytes); c.Parameters.AddWithValue("$hash", item.Hash); c.ExecuteNonQuery();
        }
    }
    bool HasArchivedRaw(string id, string hash)
    {
        using var c = db.CreateCommand(); c.CommandText = "SELECT body,raw_hash FROM parcel_archived_receipts WHERE id=$id"; c.Parameters.AddWithValue("$id", id);
        using var r = c.ExecuteReader(); return r.Read() && r.GetString(1) == hash && Convert.ToHexString(SHA256.HashData((byte[])r.GetValue(0))) == hash;
    }
    public string? ArchiveCleanupFailure { get; private set; }
    internal TimeProvider ArchiveCleanupClock { get; set; } = TimeProvider.System;
    internal int ArchiveCleanupAttempts { get; private set; }
    long cleanupAttempted;
    bool cleanupPending;
    internal TimeSpan ArchiveCleanupDelay => TimeSpan.FromMilliseconds(Math.Min(30000, 500 * Math.Pow(2, Math.Min(ArchiveCleanupAttempts - 1, 6))));
    internal void RetryArchiveCleanup()
    {
        if (cleanupPending) CleanupArchivedRawFiles();
    }
    string? ArchivedReceiptExpectedHash(string id, Microsoft.Data.Sqlite.SqliteTransaction? transaction = null)
    {
        using var c = db.CreateCommand(); c.Transaction = transaction;
        c.CommandText = "SELECT raw_hash FROM parcel_receipts r WHERE id=$id AND state='Committed' AND EXISTS(SELECT 1 FROM parcel_archives a WHERE a.id=r.operation)";
        c.Parameters.AddWithValue("$id", id);
        var value = c.ExecuteScalar();
        if (value is DBNull) throw new InvalidDataException("Archived original raw hash is missing: " + id);
        return value is string hash ? hash : null;
    }
    void RequireArchivedReceipt(string id, string hash)
    {
        if (!HasArchivedRaw(id, hash)) throw new InvalidDataException("Archived original raw receipt is missing or corrupt: " + id);
    }
    void CleanupArchivedRawFiles(List<string>? spools = null)
    {
        // A targeted archive must not restart an interrupted whole-spool retry.
        if (cleanupPending && (spools is not null || ArchiveCleanupClock.GetElapsedTime(cleanupAttempted) < ArchiveCleanupDelay)) return;
        var pending = 0; List<string> examples = [];
        // DB custody commits before removing the redundant spool file; interrupted cleanup is idempotent.
        foreach (var path in spools is null ? Directory.EnumerateFiles(rawRoot, "*.json") : spools.Where(File.Exists))
        {
            maintenanceCancellation.ThrowIfCancellationRequested();
            var id = Path.GetFileNameWithoutExtension(path);
            var expected = ArchivedReceiptExpectedHash(id);
            if (expected is null) continue; // Active original custody is not redundant cleanup.
            // Verify the authoritative DB copy before treating any filesystem error
            // as optional. Missing/corrupt originals must still fence business.
            RequireArchivedReceipt(id, expected);
            try
            {
                if (Wire.FileHash(path, maintenanceCancellation) != expected)
                    throw new InvalidDataException("Redundant original raw receipt hash differs: " + id);
                File.Delete(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                pending++;
                if (examples.Count < 4) examples.Add(id + ":" + ex.GetType().Name);
            }
        }
        cleanupPending = pending != 0;
        if (!cleanupPending) { ArchiveCleanupAttempts = 0; ArchiveCleanupFailure = null; return; }
        ArchiveCleanupAttempts = Math.Min(32, ArchiveCleanupAttempts + 1);
        cleanupAttempted = ArchiveCleanupClock.GetTimestamp();
        ArchiveCleanupFailure = (ArchiveCleanupAttempts >= 5 ? "ArchiveCleanupWarning" : "ArchiveCleanupPending") +
            ": verified DB originals retained; redundant spool cleanup pending=" + pending + "; attempts=" + ArchiveCleanupAttempts +
            "; retryMs=" + ArchiveCleanupDelay.TotalMilliseconds + "; " + string.Join(",", examples);
    }

}

public sealed partial class ParcelRuntime
{
    bool ArchiveEligible(ParcelOperation op) => ArchiveEligible(op, repository!.PendingReceipts().Select(r => r.Operation).ToHashSet(StringComparer.Ordinal));
    bool ArchiveEligible(ParcelOperation op, HashSet<string> pending) => op.OriginalFrame?.State != "Pending" && IsSettled(op) && !activeStages.Any(x => x.StartsWith(op.Id + ":", StringComparison.Ordinal)) &&
        !pending.Contains(op.Id) && op.Upload?.State is not (StageState.Prepared or StageState.Dispatching or StageState.Unknown or StageState.Conflict);
    int? projectedCapacity;
    long HistoricalUnknownCount => (snapshotCache.Archived?.HistoricalUnknown ?? 0);
    int UnresolvedCapacity => definition.CountsCurrentRoundCapacity ? sm.CurrentRounds.Count : projectedCapacity ?? operations.Values.Count(x => !ArchiveEligible(x));
    bool CapacityAvailable => storageCapacityFailure is null && !fatalStorage.Task.IsCompleted &&
        (definition.CountsCurrentRoundCapacity || UnresolvedCapacity < Effective.MaximumOperations);
    ParcelCapacity Capacity() => new(UnresolvedCapacity, operations.Count, snapshotCache.Archived?.Count ?? 0,
        definition.CountsCurrentRoundCapacity ? int.MaxValue : Effective.MaximumOperations, CapacityAvailable,
        definition.CapacityPolicyDescription, freeStorageBytes, Retention.MinimumFreeBytes)
    {
        HistoricalUnknown = HistoricalUnknownCount,
        CurrentRounds = sm.CurrentRounds.Count,
        ManagedExecutions = sm.Executions.Count,
        ExecutingRequests = operations.Values.Count(op => op.Wcs?.State == StageState.Dispatching ||
            repository!.PendingReceipts().Any(r => r.Operation == op.Id && !OriginalMissing(r.Operation, r.Id))),
        AdmissionBlock = CapacityAvailable ? null : CapacityBlock
    };
    void ArchiveSettled(bool requested = false, string? reason = null, BusinessCommand? command = null)
    {
        var threshold = definition.CountsCurrentRoundCapacity ? Retention.ResidentHistory : Math.Min(Retention.ResidentHistory, Effective.MaximumOperations);
        if (!requested && operations.Count < threshold) return;
        var pending = repository!.PendingReceipts().Select(r => r.Operation).ToHashSet(StringComparer.Ordinal);
        var candidates = operations.Values.Where(op => ArchiveEligible(op, pending)).OrderBy(x => x.ObservedAt).Take(256).Select(x => x.Id).ToArray();
        if (candidates.Length == 0 && command is null) return;
        var revision = repository!.ArchiveRevision;
        try { repository.Archive(candidates, reason ?? "Resident working-set high-water policy", command); }
        finally { if (repository.ArchiveRevision != revision) RemoveArchivedFromRuntime(candidates); }
    }

    void RemoveArchivedFromRuntime(string[] candidates, int unknowns = 0)
    {
        if (snapshotCache.Archived is { } count && count.Revision + 1 == repository!.ArchiveRevision)
            snapshotCache.PublishArchiveCount(repository.ArchiveRevision, count.Count + candidates.Length, count.HistoricalUnknown + unknowns);
        foreach (var id in candidates) RemoveHistoryOwner(id);
    }

    void RemoveHistoryOwner(string id)
    {
        if (operations.Remove(id, out var op)) admissionPositions.TryRemove(op.AdmissionId, out _);
        releasedPlacements.Remove(id);
    }
    public async Task<ParcelHistoryPage> HistoryAsync(long beforeSequence = long.MaxValue, int limit = 50)
    { await gate.WaitAsync().ConfigureAwait(false); try { return OperatorHistory(repository!.History(beforeSequence, limit)); } finally { gate.Release(); } }
    public async Task<ParcelOperation?> OperationAsync(string id)
    { await gate.WaitAsync().ConfigureAwait(false); try { var op = repository!.ReadOperation(id); return op is null || Management.Status().Authorized ? op : OperatorOperation(op); } finally { gate.Release(); } }
}
