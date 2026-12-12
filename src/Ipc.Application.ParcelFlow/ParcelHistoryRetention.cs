using Ipc.Application.Contracts;
using Ipc.Platform;
using Microsoft.Data.Sqlite;

namespace Ipc.Application.ParcelFlow;

internal sealed record RetentionCursor(long Residents = 0, long Archives = 0, long Inputs = 0, long Rounds = 0, long? Through = null)
{
    internal bool More => Residents >= 0 || Archives >= 0 || Inputs >= 0 || Rounds >= 0;
}
internal sealed record ParcelRetentionResult(int Operations, int Inputs, int Rounds, int Examined, RetentionCursor Cursor);
internal sealed class RetentionBudget(TimeProvider clock, TimeSpan duration, CancellationToken token)
{
    internal const int Candidates = 512, Operations = 64, Inputs = 256, Rounds = 128, Files = 128;
    readonly long start = clock.GetTimestamp();
    internal int Examined { get; private set; }
    internal int Remaining => Candidates - Examined;
    internal bool TimeLeft
    {
        get
        {
            token.ThrowIfCancellationRequested();
            return clock.GetElapsedTime(start) < duration;
        }
    }
    internal void Charge(int count) => Examined += count;
}

public sealed partial class ParcelRepository
{
    internal (string Id, string Admission, string Observation, string Position)? RetiredIdentity(string admission, string observation)
    {
        using var c = db.CreateCommand(); c.CommandText = "SELECT h.id,h.admission,h.observation,h.position FROM parcel_history_index h JOIN parcel_retired_operations t ON t.id=h.id WHERE h.admission=$a OR h.observation=$o LIMIT 1";
        c.Parameters.AddWithValue("$a", admission); c.Parameters.AddWithValue("$o", observation); using var r = c.ExecuteReader();
        return r.Read() ? (r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3)) : null;
    }
    internal (string Id, string Position, bool Same)? RetiredMeasurement(WeightMeasurement measurement)
    {
        using var c = db.CreateCommand(); c.CommandText = "SELECT h.id,h.position,m.body_hash FROM parcel_retired_measurements m JOIN parcel_history_index h ON h.admission=m.admission WHERE m.id=$id";
        c.Parameters.AddWithValue("$id", measurement.Id); using var r = c.ExecuteReader();
        return r.Read() ? (r.GetString(0), r.GetString(1), r.GetString(2) == Wire.Hash(Wire.Encode(measurement))) : null;
    }
    internal bool RetentionDue(int days, DateTimeOffset now)
    {
        // Only a capacity hint. The actual bounded sweep also checks ingress and round evidence.
        using var c = db.CreateCommand();
        c.CommandText = "SELECT EXISTS(SELECT 1 FROM parcel_history_projection WHERE observed<julianday($cutoff))";
        c.Parameters.AddWithValue("$cutoff", now.AddDays(-days).ToString("O"));
        return (long)c.ExecuteScalar()! != 0;
    }
    bool RetentionSettled(ParcelOperation op, FlowDefinition flow) => !op.RecoveryRequired &&
        (flow.MainSettled(op) || op.State is ParcelState.Abandoned or ParcelState.ImageRejected) &&
        (op.RoundId is null || Round(op.RoundId)?.EndedAt is not null) && op.OriginalFrame?.State != "Pending" && HasTerminalRecoveryBasis(op, flow.Id) &&
        (op.FrozenConfiguration.Images is null || op.ImageReleased) &&
        new[] { op.Wcs, op.Plc, op.Capture, op.Upload }.OfType<StageFact>().All(s => s.State is StageState.Accepted or StageState.Rejected or StageState.Cancelled) &&
        (op.Upload is null || SettledStageHasCustody(op, op.Upload));
    // Existing DB14 has no index on the command ID in the audit JSON. Bootstrap
    // once in bounded pages if necessary. Subsequent admissions maintain the
    // connection-local owner index in their own transaction.
    long? commandAuditCursor;
    long commandAuditEnd;
    bool PrepareRetentionCommandOwners(RetentionBudget budget)
    {
        using var c = db.CreateCommand();
        if (commandAuditCursor is null)
        {
            c.CommandText = """
                CREATE TEMP TABLE IF NOT EXISTS parcel_retention_pending_owners(owner TEXT, command TEXT, PRIMARY KEY(owner,command)) WITHOUT ROWID;
                SELECT CASE WHEN EXISTS(SELECT 1 FROM parcel_commands INDEXED BY parcel_commands_pending WHERE json_extract(receipt,'$.Status')='Pending')
                    THEN coalesce((SELECT max(seq) FROM parcel_audit),0) ELSE 0 END
                """;
            commandAuditEnd = (long)c.ExecuteScalar()!;
            commandAuditCursor = 0;
        }
        if (commandAuditCursor >= commandAuditEnd) return true;
        c.CommandText = """
            SELECT seq, CASE WHEN event='CommandAdmitted' AND json_valid(detail) THEN detail END
            FROM parcel_audit WHERE seq>$cursor AND seq<=$end ORDER BY seq LIMIT $limit
            """;
        c.Parameters.AddWithValue("$cursor", commandAuditCursor.Value);
        c.Parameters.AddWithValue("$end", commandAuditEnd);
        c.Parameters.AddWithValue("$limit", budget.Remaining);
        using var add = db.CreateCommand();
        add.CommandText = """
            INSERT OR IGNORE INTO temp.parcel_retention_pending_owners
            SELECT json_extract($detail,'$.Owner'),id FROM parcel_commands
            WHERE id=json_extract($detail,'$.Id') AND json_type($detail,'$.Owner')='text' AND json_extract(receipt,'$.Status')='Pending'
            """;
        var detail = add.Parameters.Add("$detail", SqliteType.Text);
        using var reader = c.ExecuteReader();
        while (budget.Remaining > 0 && budget.TimeLeft)
        {
            if (!reader.Read()) { commandAuditCursor = commandAuditEnd; break; }
            if (!reader.IsDBNull(1)) { detail.Value = reader.GetString(1); add.ExecuteNonQuery(); }
            commandAuditCursor = reader.GetInt64(0);
            budget.Charge(1);
        }
        return commandAuditCursor >= commandAuditEnd;
    }
    void TrackPendingOwner(SqliteTransaction tx, BusinessCommand command, BusinessReceipt result)
    {
        if (commandAuditCursor is null || command.Owner is null) return;
        using var c = db.CreateCommand();
        c.Transaction = tx;
        c.CommandText = result.Status == "Pending"
            ? "INSERT OR IGNORE INTO temp.parcel_retention_pending_owners VALUES($owner,$id)"
            : "DELETE FROM temp.parcel_retention_pending_owners WHERE owner=$owner AND command=$id";
        c.Parameters.AddWithValue("$owner", command.Owner);
        c.Parameters.AddWithValue("$id", command.Id);
        c.ExecuteNonQuery();
    }
    bool RetentionClear(string id, DateTimeOffset cutoff, SqliteTransaction? tx = null)
    {
        using var c = db.CreateCommand(); c.Transaction = tx; c.CommandText = """
            SELECT NOT EXISTS(SELECT 1 FROM parcel_receipts WHERE operation=$id AND state NOT IN ('Committed','NoReply'))
            AND NOT EXISTS(SELECT 1 FROM parcel_identity_conflicts WHERE acknowledged=0 AND json_extract(body,'$.OriginalOperation')=$id)
            AND NOT EXISTS(SELECT 1 FROM parcel_ingress i JOIN parcel_history_index h ON h.id=$id
                WHERE i.state IN ('Pending','Interrupted') AND coalesce(json_extract(i.body,'$.Observation.AdmissionId'),json_extract(i.body,'$.Measurement.AdmissionId'))=h.admission)
            AND NOT EXISTS(SELECT 1 FROM parcel_audit WHERE owner=$id AND julianday(at)>=julianday($cutoff))
            AND NOT EXISTS(SELECT 1 FROM temp.parcel_retention_pending_owners o JOIN parcel_commands c ON c.id=o.command WHERE o.owner=$id AND json_extract(c.receipt,'$.Status')='Pending')
            """;
        c.Parameters.AddWithValue("$id", id); c.Parameters.AddWithValue("$cutoff", cutoff.ToString("O")); return (long)c.ExecuteScalar()! != 0;
    }
    // LIMIT must apply to physical rows, before any eligibility predicate.
    // -1 means this stream has reached its end for the current sweep.
    readonly record struct Candidate(long Row, string Id, bool Due);
    List<Candidate> Page(string table, string predicate, long after, long through, DateTimeOffset cutoff, int limit)
    {
        using var q = db.CreateCommand();
        q.CommandText = $"""
            SELECT rowid,id,({predicate}) FROM {table} AS item NOT INDEXED
            WHERE rowid>$after AND rowid<=$through ORDER BY rowid LIMIT $limit
            """;
        q.Parameters.AddWithValue("$after", after);
        q.Parameters.AddWithValue("$through", through);
        q.Parameters.AddWithValue("$limit", limit);
        q.Parameters.AddWithValue("$cutoff", cutoff.ToString("O"));
        List<Candidate> rows = [];
        using var reader = q.ExecuteReader();
        while (reader.Read()) rows.Add(new(reader.GetInt64(0), reader.GetString(1), !reader.IsDBNull(2) && reader.GetBoolean(2)));
        return rows;
    }

    internal ParcelRetentionResult ExpireHistoryCore(FlowDefinition flow, int days, DateTimeOffset now, CancellationToken token = default)
    {
        var result = RetentionPage(flow, days, now, new(Residents: -1), new(TimeProvider.System, TimeSpan.MaxValue, token), token);
        CleanupRetiredOriginalFrames(token.ThrowIfCancellationRequested);
        return result;
    }

    internal ParcelRetentionResult RetentionPage(FlowDefinition flow, int days, DateTimeOffset now, RetentionCursor cursor,
        RetentionBudget budget, CancellationToken token, Action<string[]>? archived = null, Action<string>? retired = null)
    {
        if (days is < 7 or > 30 || StorageVersion != CurrentStorageVersion) throw new InvalidOperationException("Invalid retention maintenance state");
        var cutoff = now.AddDays(-days);
        var run = Wire.Id();
        int removed = 0, inputs = 0, rounds = 0;
        var through = cursor.Through;
        ParcelRetentionResult Result() => new(removed, inputs, rounds, budget.Examined, cursor with { Through = through });
        if (!PrepareRetentionCommandOwners(budget)) return Result();

        long Scan(string table, string predicate, long after, int maximum, Func<Candidate, bool> process)
        {
            // Freeze just this stream's high-water mark. New admissions cannot
            // keep an older sweep from reaching its round and image phases.
            if (after < 0) return after;
            if (through is null)
            {
                using var end = db.CreateCommand();
                end.CommandText = $"SELECT coalesce(max(rowid),0) FROM {table}";
                through = (long)end.ExecuteScalar()!;
            }
            while (after >= 0 && budget.Remaining > 0 && maximum > 0 && budget.TimeLeft)
            {
                var limit = Math.Min(64, budget.Remaining);
                var page = Page(table, predicate, after, through.Value, cutoff, limit);
                budget.Charge(page.Count);
                foreach (var row in page)
                {
                    if (!budget.TimeLeft || maximum == 0) return after;
                    if (row.Due && process(row)) maximum--;
                    after = row.Row;
                }
                if (page.Count < limit || after == through.Value)
                {
                    through = null;
                    return -1;
                }
            }
            return after;
        }

        const string expired = "EXISTS(SELECT 1 FROM parcel_history_projection p WHERE p.id=item.id AND p.observed<julianday($cutoff))";
        // Finish moving resident originals before scanning archives. This prevents
        // skipping newly archived owners when the resident page spans several ticks.
        var moved = 0;
        cursor = cursor with
        {
            Residents = Scan("parcel_operations", expired, cursor.Residents, RetentionBudget.Operations, row =>
            {
                var id = row.Id;
                var op = ReadOperation(id)!;
                if (!RetentionSettled(op, flow) || !RetentionClear(id, cutoff)) return false;
                // Check time between originals rather than starting a 64-owner
                // spool read and FULL commit after the last candidate check.
                var revision = ArchiveRevision;
                string[] ids = [id];
                try { Archive(ids, "Archive expired settled records before cleanup"); }
                finally { if (ArchiveRevision != revision) archived?.Invoke(ids); }
                moved++;
                return true;
            })
        };
        if (cursor.Residents >= 0) return Result();
        cursor = cursor with
        {
            Archives = Scan("parcel_archives", expired, cursor.Archives, RetentionBudget.Operations - moved, row =>
            {
                var op = ReadOperation(row.Id)!;
                if (!RetentionSettled(op, flow) || !RetireOperation(op, cutoff, now, run, token)) return false;
                retired?.Invoke(op.Id);
                Boundary?.Invoke("AfterRetentionCommit");
                removed++;
                return true;
            })
        };
        if (cursor.Archives >= 0) return Result();

        const string handled = """
            state IN ('Processed','Inspected') AND julianday(completed_at)<julianday($cutoff)
            AND NOT EXISTS(SELECT 1 FROM parcel_history_index h WHERE h.admission=coalesce(json_extract(item.body,'$.Observation.AdmissionId'),json_extract(item.body,'$.Measurement.AdmissionId'))
                AND NOT EXISTS(SELECT 1 FROM parcel_retired_operations t WHERE t.id=h.id))
            """;
        List<Candidate> expiredInputs = [];
        var inputEnd = through;
        cursor = cursor with
        {
            Inputs = Scan("parcel_ingress", handled, cursor.Inputs, RetentionBudget.Inputs, id => { expiredInputs.Add(id); return true; })
        };
        if (expiredInputs.Count > 0)
        {
            inputs = RetireInputs(expiredInputs, now, budget, token);
            if (inputs < expiredInputs.Count)
            {
                through = inputEnd ?? through ?? expiredInputs[^1].Row;
                cursor = cursor with { Inputs = expiredInputs[inputs - 1].Row };
            }
        }
        if (cursor.Inputs >= 0) return Result();
        cursor = cursor with
        {
            Rounds = Scan("sm_parcel_rounds", ExpiredRoundEvidence, cursor.Rounds, RetentionBudget.Rounds, row =>
            {
                RetireSmRoundEvidence(row.Id);
                rounds++;
                return true;
            })
        };
        return Result();
    }

    bool RetireOperation(ParcelOperation op, DateTimeOffset cutoff, DateTimeOffset now, string run, CancellationToken token)
    {
        // Archive must have removed all redundant spool files before deleting
        // its DB copy; this makes process interruption atomic without orphan files.
        using (var files = db.CreateCommand())
        {
            files.CommandText = "SELECT id FROM parcel_receipts WHERE operation=$id"; files.Parameters.AddWithValue("$id", op.Id);
            using var r = files.ExecuteReader(); while (r.Read()) if (File.Exists(Path.Combine(rawRoot, r.GetString(0) + ".json")))
                throw new IOException("Archived raw spool cleanup still pending; original retained");
        }
        token.ThrowIfCancellationRequested();
        using var tx = db.BeginTransaction();
        // Ingress has independent SQLite writers. Hold the write reservation
        // across the last owner check and retirement, even under the runtime gate.
        if (!RetentionClear(op.Id, cutoff, tx)) return false;
        using var c = db.CreateCommand(); c.Transaction = tx;
        c.Parameters.AddWithValue("$id", op.Id); c.Parameters.AddWithValue("$run", run); c.Parameters.AddWithValue("$at", now.ToString("O")); c.Parameters.AddWithValue("$admission", op.AdmissionId);
        RetainOperationStatistics(op, tx);
        c.CommandText = "INSERT INTO parcel_retired_operations SELECT id,body_hash,$at,$run FROM parcel_archives WHERE id=$id"; c.ExecuteNonQuery();
        c.CommandText = "SELECT id,body FROM parcel_measurements WHERE admission=$admission";
        List<(string Id, string Hash)> measurements = []; using (var r = c.ExecuteReader()) while (r.Read()) measurements.Add((r.GetString(0), Wire.Hash(r.GetString(1))));
        foreach (var m in measurements)
        {
            using var save = db.CreateCommand(); save.Transaction = tx; save.CommandText = "INSERT INTO parcel_retired_measurements VALUES($id,$admission,$hash)";
            save.Parameters.AddWithValue("$id", m.Id); save.Parameters.AddWithValue("$admission", op.AdmissionId); save.Parameters.AddWithValue("$hash", m.Hash); save.ExecuteNonQuery();
        }
        c.CommandText = """
            DELETE FROM parcel_receipt_custody WHERE occurrence IN (SELECT id FROM parcel_receipts WHERE operation=$id);
            DELETE FROM parcel_archived_receipts WHERE id IN (SELECT id FROM parcel_receipts WHERE operation=$id);
            DELETE FROM parcel_receipts WHERE operation=$id;
            DELETE FROM parcel_measurements WHERE admission=$admission;
            DELETE FROM parcel_archive_versions WHERE operation=$id;
            DELETE FROM parcel_audit WHERE owner=$id;
            DELETE FROM parcel_audit WHERE event='InputObserved' AND json_valid(detail) AND json_extract(detail,'$.OperationId')=$id;
            DELETE FROM parcel_archives WHERE id=$id;
            DELETE FROM parcel_history_projection WHERE id=$id;
            UPDATE parcel_meta SET revision=revision+1 WHERE id=1;
            """;
        c.ExecuteNonQuery();
        Boundary?.Invoke("BeforeRetentionCommit");
        tx.Commit();
        Interlocked.Increment(ref removedInputs);
        Revision++;
        return true;
    }

    int RetireInputs(List<Candidate> expired, DateTimeOffset now, RetentionBudget budget, CancellationToken token)
    {
        using var tx = db.BeginTransaction();
        using var delete = db.CreateCommand(); delete.Transaction = tx;
        delete.CommandText = "INSERT INTO parcel_retired_inputs SELECT id,body_hash,state,$at FROM parcel_ingress WHERE id=$id; DELETE FROM parcel_audit WHERE seq IN (SELECT seq FROM parcel_ingress_audits WHERE input=$id); DELETE FROM parcel_ingress_audits WHERE input=$id; DELETE FROM parcel_ingress WHERE id=$id";
        delete.Parameters.AddWithValue("$at", now.ToString("O")); var idParameter = delete.Parameters.Add("$id", SqliteType.Text);
        delete.Prepare();
        var count = 0;
        foreach (var input in expired)
        {
            if (count > 0 && !budget.TimeLeft) break;
            token.ThrowIfCancellationRequested(); RetainInputStatistics(input.Id, tx); idParameter.Value = input.Id; delete.ExecuteNonQuery();
            count++;
            Boundary?.Invoke("AfterRetentionInputDelete");
        }
        Boundary?.Invoke("BeforeRetentionInputCommit"); token.ThrowIfCancellationRequested(); tx.Commit();
        Interlocked.Increment(ref removedInputs);
        Boundary?.Invoke("AfterRetentionInputCommit");
        return count;
    }

    // This enumerator belongs to the single maintenance worker. On restart, a
    // fresh directory walk is safe: only permanent retirement facts allow deletion.
    IEnumerator<string>? frameFiles;
    internal bool CleanupRetiredOriginalFrames(Action authority)
    {
        var directory = Path.GetDirectoryName(rawRoot)!;
        var frames = RecoveryFiles.Resolve(directory, "images/original-frames");
        RecoveryFiles.RequireOrdinaryAncestors(frames);
        if (frameFiles is null && !Directory.Exists(frames)) return false;
        frameFiles ??= Directory.EnumerateFileSystemEntries(frames).GetEnumerator();
        using var reader = new SqliteConnection(new SqliteConnectionStringBuilder
        { DataSource = retentionDatabase, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        reader.Open();
        using var check = reader.CreateCommand();
        check.CommandText = "SELECT 1 FROM parcel_retired_operations WHERE id=$id";
        var id = check.Parameters.Add("$id", SqliteType.Text);
        for (var i = 0; i < RetentionBudget.Files; i++)
        {
            authority();
            if (!frameFiles.MoveNext())
            {
                frameFiles.Dispose();
                frameFiles = null;
                return false;
            }
            var path = frameFiles.Current;
            var name = Path.GetFileName(path);
            var round = name.StartsWith("round.", StringComparison.Ordinal);
            var stem = round ? name[6..] : name;
            var dot = stem.IndexOf('.');
            if (dot < 0 || !Guid.TryParseExact(stem[..dot], "N", out _) || stem[dot..] is not (".png" or ".png.pending")) continue;
            id.Value = stem[..dot];
            if (round ? ReadRound(reader, stem[..dot]) is not { EndedAt: not null, OriginalFrame.State: "Retired" }
                      : check.ExecuteScalar() is null) continue;
            RecoveryFiles.RequireOrdinaryAncestors(path);
            File.Delete(RecoveryFiles.Resolve(directory, RecoveryFiles.FromNative(directory, path)));
        }
        return true;
    }
}
