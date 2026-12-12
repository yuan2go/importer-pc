using Ipc.Application.Contracts;
using Ipc.Platform;
using Ipc.Platform.Storage;
using Microsoft.Data.Sqlite;
namespace Ipc.Application.ParcelFlow;

internal enum RepositoryOpenPhase { OriginalRow, BeforeWritableOpen }
public sealed record ParcelCallEvidence(Guid RuntimeId, string RequestId, DateTimeOffset StartedAt, DateTimeOffset CompletedAt, double ElapsedMs, int DeadlineMs);

// Application owns SQL, aggregate semantics and the T1/T2/T3 transaction boundaries.
public sealed partial class ParcelRepository : IDisposable
{
    internal Action<string>? Boundary { get; set; }
    internal Action? ProjectionChanged { get; set; }
    readonly SqliteConnection db;
    readonly string retentionDatabase;
    readonly string rawRoot;
    readonly CancellationToken maintenanceCancellation;
    readonly FlowDefinition? storageFlow;
    readonly Action<RepositoryOpenPhase, SqliteConnection?, bool>? openObserver;
    public int StorageVersion { get; private set; }
    public const int CurrentStorageVersion = 14;
    const string Baseline = """
        CREATE TABLE parcel_archive_versions(operation TEXT NOT NULL,body_hash TEXT NOT NULL,body TEXT NOT NULL,recorded_at TEXT NOT NULL,PRIMARY KEY(operation,body_hash));
        CREATE TABLE parcel_archived_receipts(id TEXT PRIMARY KEY,body BLOB NOT NULL,raw_hash TEXT NOT NULL);
        CREATE TABLE parcel_archives(id TEXT PRIMARY KEY,admission TEXT NOT NULL UNIQUE,observation TEXT NOT NULL UNIQUE,body TEXT NOT NULL,body_hash TEXT NOT NULL,archived_at TEXT NOT NULL);
        CREATE TABLE parcel_audit(seq INTEGER PRIMARY KEY AUTOINCREMENT,at TEXT NOT NULL,event TEXT NOT NULL,owner TEXT NOT NULL,detail TEXT NOT NULL);
        CREATE TABLE parcel_commands(id TEXT PRIMARY KEY,hash TEXT NOT NULL,receipt TEXT NOT NULL);
        CREATE TABLE parcel_configuration_audit(id TEXT PRIMARY KEY,body TEXT NOT NULL);
        CREATE TABLE parcel_history_index(seq INTEGER PRIMARY KEY AUTOINCREMENT,id TEXT NOT NULL UNIQUE,admission TEXT NOT NULL UNIQUE,observation TEXT NOT NULL UNIQUE,position TEXT NOT NULL);
        CREATE TABLE parcel_history_projection(id TEXT PRIMARY KEY,barcode TEXT,state TEXT,observed REAL,wcs TEXT,plc TEXT,upload TEXT,capture TEXT,accepted INTEGER,unknown INTEGER,physical INTEGER,attempts INTEGER);
        CREATE TABLE parcel_identity_conflicts(id TEXT PRIMARY KEY,body TEXT NOT NULL,acknowledged INTEGER NOT NULL DEFAULT 0);
        CREATE TABLE parcel_ingress(id TEXT PRIMARY KEY,position TEXT NOT NULL,received_at TEXT NOT NULL,state TEXT NOT NULL,body TEXT NOT NULL,body_hash TEXT NOT NULL,detail TEXT,session TEXT NOT NULL,started_at TEXT,completed_at TEXT,queue_ms REAL,processing_ms REAL);
        CREATE TABLE parcel_ingress_audits(input TEXT NOT NULL,seq INTEGER NOT NULL,PRIMARY KEY(input,seq));
        CREATE TABLE parcel_integration_id_owners(id INTEGER PRIMARY KEY CHECK(id>0),operation TEXT NOT NULL UNIQUE,request TEXT NOT NULL UNIQUE,request_hash TEXT NOT NULL);
        CREATE TABLE parcel_integration_id_ranges(binding_hash TEXT PRIMARY KEY,first_id INTEGER NOT NULL CHECK(first_id>0),last_id INTEGER NOT NULL CHECK(last_id>=first_id));
        CREATE TABLE parcel_integration_id_restores(identity TEXT PRIMARY KEY,ceiling INTEGER NOT NULL CHECK(ceiling>=0));
        CREATE TABLE parcel_measurements(id TEXT PRIMARY KEY,admission TEXT NOT NULL,body TEXT NOT NULL);
        CREATE TABLE parcel_meta(id INTEGER PRIMARY KEY CHECK(id=1),revision INTEGER NOT NULL,paused INTEGER NOT NULL);
        CREATE TABLE sm_parcel_rounds(id TEXT PRIMARY KEY,position TEXT NOT NULL,active INTEGER NOT NULL CHECK(active IN(0,1)),operation TEXT UNIQUE,started TEXT NOT NULL,body TEXT NOT NULL,hash TEXT NOT NULL);
        CREATE UNIQUE INDEX sm_current_round ON sm_parcel_rounds(position) WHERE active=1;
        CREATE INDEX sm_round_history ON sm_parcel_rounds(position,started,id);
        CREATE INDEX sm_round_started ON sm_parcel_rounds(started,id);
        CREATE INDEX sm_round_barcode ON sm_parcel_rounds(json_extract(body,'$.SelectedCode'));
        CREATE INDEX sm_round_request ON sm_parcel_rounds(json_extract(body,'$.RequestId'));
        CREATE INDEX sm_round_protocol_request ON sm_parcel_rounds(json_extract(body,'$.ProtocolRequestId'));
        CREATE INDEX sm_round_outcome ON sm_parcel_rounds(json_extract(body,'$.RcsOutcome'));
        CREATE TABLE sm_position_cycles(position TEXT PRIMARY KEY,body TEXT NOT NULL,hash TEXT NOT NULL);
        CREATE TABLE parcel_operations(id TEXT PRIMARY KEY,admission TEXT NOT NULL UNIQUE,observation TEXT NOT NULL UNIQUE,body TEXT NOT NULL);
        CREATE TABLE parcel_overload_ack(identity TEXT PRIMARY KEY,command TEXT NOT NULL);
        CREATE TABLE parcel_receipt_custody(occurrence TEXT PRIMARY KEY,query_occurrence TEXT,observed_at TEXT NOT NULL,evidence TEXT NOT NULL);
        CREATE TABLE parcel_receipts(id TEXT PRIMARY KEY,operation TEXT NOT NULL,stage TEXT NOT NULL,request TEXT NOT NULL,source TEXT NOT NULL,state TEXT NOT NULL,raw_hash TEXT);
        CREATE TABLE parcel_reply_identities(request TEXT NOT NULL,id TEXT NOT NULL,hash TEXT NOT NULL,PRIMARY KEY(request,id));
        CREATE TABLE station_metric_buckets(shift TEXT NOT NULL,minute TEXT NOT NULL,position TEXT NOT NULL,recognitions INTEGER NOT NULL CHECK(recognitions>=0),requests INTEGER NOT NULL CHECK(requests>=0),assigned INTEGER NOT NULL CHECK(assigned>=0),rejected INTEGER NOT NULL CHECK(rejected>=0),unknown_count INTEGER NOT NULL CHECK(unknown_count>=0),manual_requests INTEGER NOT NULL CHECK(manual_requests>=0),PRIMARY KEY(shift,minute,position));
        CREATE TABLE parcel_retention_runs(id TEXT PRIMARY KEY,at TEXT NOT NULL,days INTEGER NOT NULL,cutoff TEXT NOT NULL,backup_hash TEXT NOT NULL,summary TEXT NOT NULL);
        CREATE TABLE parcel_retired_inputs(id TEXT PRIMARY KEY,body_hash TEXT NOT NULL,state TEXT NOT NULL,at TEXT NOT NULL);
        CREATE TABLE parcel_retired_measurements(id TEXT PRIMARY KEY,admission TEXT NOT NULL,body_hash TEXT NOT NULL);
        CREATE TABLE parcel_retired_operations(id TEXT PRIMARY KEY,body_hash TEXT NOT NULL,at TEXT NOT NULL,run TEXT NOT NULL);
        CREATE INDEX parcel_archives_recovery ON parcel_archives(id) WHERE json_extract(body,'$.RecoveryRequired')=1;
        CREATE INDEX parcel_audit_input_operation ON parcel_audit(json_extract(detail,'$.OperationId')) WHERE event='InputObserved' AND json_valid(detail);
        CREATE INDEX parcel_audit_owner_at ON parcel_audit(owner,at);
        CREATE INDEX parcel_commands_pending ON parcel_commands(id) WHERE json_extract(receipt,'$.Status')='Pending';
        CREATE INDEX parcel_history_barcode ON parcel_history_projection(barcode,id);
        CREATE INDEX parcel_history_capture ON parcel_history_projection(capture,id);
        CREATE INDEX parcel_history_observed ON parcel_history_projection(observed,id);
        CREATE INDEX parcel_history_plc ON parcel_history_projection(plc,id);
        CREATE INDEX parcel_history_position ON parcel_history_index(position,seq);
        CREATE INDEX parcel_history_state ON parcel_history_projection(state,id);
        CREATE INDEX parcel_history_upload ON parcel_history_projection(upload,id);
        CREATE INDEX parcel_history_wcs ON parcel_history_projection(wcs,id);
        CREATE INDEX parcel_ingress_pending ON parcel_ingress(state,position,received_at);
        CREATE INDEX parcel_ingress_session ON parcel_ingress(session,received_at,position);
        CREATE INDEX parcel_operations_recovery ON parcel_operations(id) WHERE json_extract(body,'$.RecoveryRequired')=1;
        CREATE INDEX parcel_receipts_operation ON parcel_receipts(operation);
        CREATE INDEX parcel_receipts_pending ON parcel_receipts(state,operation,stage);
        CREATE TRIGGER parcel_archives_projection_insert AFTER INSERT ON parcel_archives BEGIN INSERT INTO parcel_history_projection(id,barcode,state,observed,wcs,plc,upload,capture,accepted,unknown,physical,attempts) VALUES(NEW.id,json_extract(NEW.body,'$.ParcelCode'),json_extract(NEW.body,'$.State'),julianday(json_extract(NEW.body,'$.ObservedAt')),json_extract(NEW.body,'$.Wcs.Request.Id'),json_extract(NEW.body,'$.Plc.Request.Id'),json_extract(NEW.body,'$.Upload.Request.Id'),json_extract(NEW.body,'$.Capture.Request.Id'),coalesce(json_extract(NEW.body,'$.Wcs.State')='Accepted',0),coalesce(json_extract(NEW.body,'$.Wcs.State')='Unknown',0) OR coalesce(json_extract(NEW.body,'$.Plc.State')='Unknown',0) OR coalesce(json_extract(NEW.body,'$.Upload.State')='Unknown',0) OR coalesce(json_extract(NEW.body,'$.Capture.State')='Unknown',0),json_extract(NEW.body,'$.State')='PhysicalCompleted',coalesce(json_extract(NEW.body,'$.Wcs.Attempts'),0)+coalesce(json_extract(NEW.body,'$.Plc.Attempts'),0)+coalesce(json_extract(NEW.body,'$.Upload.Attempts'),0)+coalesce(json_extract(NEW.body,'$.Capture.Attempts'),0)) ON CONFLICT(id) DO UPDATE SET barcode=excluded.barcode,state=excluded.state,observed=excluded.observed,wcs=excluded.wcs,plc=excluded.plc,upload=excluded.upload,capture=excluded.capture,accepted=excluded.accepted,unknown=excluded.unknown,physical=excluded.physical,attempts=excluded.attempts; END;
        CREATE TRIGGER parcel_archives_projection_update AFTER UPDATE ON parcel_archives BEGIN INSERT INTO parcel_history_projection(id,barcode,state,observed,wcs,plc,upload,capture,accepted,unknown,physical,attempts) VALUES(NEW.id,json_extract(NEW.body,'$.ParcelCode'),json_extract(NEW.body,'$.State'),julianday(json_extract(NEW.body,'$.ObservedAt')),json_extract(NEW.body,'$.Wcs.Request.Id'),json_extract(NEW.body,'$.Plc.Request.Id'),json_extract(NEW.body,'$.Upload.Request.Id'),json_extract(NEW.body,'$.Capture.Request.Id'),coalesce(json_extract(NEW.body,'$.Wcs.State')='Accepted',0),coalesce(json_extract(NEW.body,'$.Wcs.State')='Unknown',0) OR coalesce(json_extract(NEW.body,'$.Plc.State')='Unknown',0) OR coalesce(json_extract(NEW.body,'$.Upload.State')='Unknown',0) OR coalesce(json_extract(NEW.body,'$.Capture.State')='Unknown',0),json_extract(NEW.body,'$.State')='PhysicalCompleted',coalesce(json_extract(NEW.body,'$.Wcs.Attempts'),0)+coalesce(json_extract(NEW.body,'$.Plc.Attempts'),0)+coalesce(json_extract(NEW.body,'$.Upload.Attempts'),0)+coalesce(json_extract(NEW.body,'$.Capture.Attempts'),0)) ON CONFLICT(id) DO UPDATE SET barcode=excluded.barcode,state=excluded.state,observed=excluded.observed,wcs=excluded.wcs,plc=excluded.plc,upload=excluded.upload,capture=excluded.capture,accepted=excluded.accepted,unknown=excluded.unknown,physical=excluded.physical,attempts=excluded.attempts; END;
        CREATE TRIGGER parcel_operations_projection_insert AFTER INSERT ON parcel_operations BEGIN INSERT INTO parcel_history_projection(id,barcode,state,observed,wcs,plc,upload,capture,accepted,unknown,physical,attempts) VALUES(NEW.id,json_extract(NEW.body,'$.ParcelCode'),json_extract(NEW.body,'$.State'),julianday(json_extract(NEW.body,'$.ObservedAt')),json_extract(NEW.body,'$.Wcs.Request.Id'),json_extract(NEW.body,'$.Plc.Request.Id'),json_extract(NEW.body,'$.Upload.Request.Id'),json_extract(NEW.body,'$.Capture.Request.Id'),coalesce(json_extract(NEW.body,'$.Wcs.State')='Accepted',0),coalesce(json_extract(NEW.body,'$.Wcs.State')='Unknown',0) OR coalesce(json_extract(NEW.body,'$.Plc.State')='Unknown',0) OR coalesce(json_extract(NEW.body,'$.Upload.State')='Unknown',0) OR coalesce(json_extract(NEW.body,'$.Capture.State')='Unknown',0),json_extract(NEW.body,'$.State')='PhysicalCompleted',coalesce(json_extract(NEW.body,'$.Wcs.Attempts'),0)+coalesce(json_extract(NEW.body,'$.Plc.Attempts'),0)+coalesce(json_extract(NEW.body,'$.Upload.Attempts'),0)+coalesce(json_extract(NEW.body,'$.Capture.Attempts'),0)) ON CONFLICT(id) DO UPDATE SET barcode=excluded.barcode,state=excluded.state,observed=excluded.observed,wcs=excluded.wcs,plc=excluded.plc,upload=excluded.upload,capture=excluded.capture,accepted=excluded.accepted,unknown=excluded.unknown,physical=excluded.physical,attempts=excluded.attempts; END;
        CREATE TRIGGER parcel_operations_projection_update AFTER UPDATE ON parcel_operations BEGIN INSERT INTO parcel_history_projection(id,barcode,state,observed,wcs,plc,upload,capture,accepted,unknown,physical,attempts) VALUES(NEW.id,json_extract(NEW.body,'$.ParcelCode'),json_extract(NEW.body,'$.State'),julianday(json_extract(NEW.body,'$.ObservedAt')),json_extract(NEW.body,'$.Wcs.Request.Id'),json_extract(NEW.body,'$.Plc.Request.Id'),json_extract(NEW.body,'$.Upload.Request.Id'),json_extract(NEW.body,'$.Capture.Request.Id'),coalesce(json_extract(NEW.body,'$.Wcs.State')='Accepted',0),coalesce(json_extract(NEW.body,'$.Wcs.State')='Unknown',0) OR coalesce(json_extract(NEW.body,'$.Plc.State')='Unknown',0) OR coalesce(json_extract(NEW.body,'$.Upload.State')='Unknown',0) OR coalesce(json_extract(NEW.body,'$.Capture.State')='Unknown',0),json_extract(NEW.body,'$.State')='PhysicalCompleted',coalesce(json_extract(NEW.body,'$.Wcs.Attempts'),0)+coalesce(json_extract(NEW.body,'$.Plc.Attempts'),0)+coalesce(json_extract(NEW.body,'$.Upload.Attempts'),0)+coalesce(json_extract(NEW.body,'$.Capture.Attempts'),0)) ON CONFLICT(id) DO UPDATE SET barcode=excluded.barcode,state=excluded.state,observed=excluded.observed,wcs=excluded.wcs,plc=excluded.plc,upload=excluded.upload,capture=excluded.capture,accepted=excluded.accepted,unknown=excluded.unknown,physical=excluded.physical,attempts=excluded.attempts; END;
        CREATE INDEX station_operation_time ON parcel_operations(julianday(json_extract(body,'$.Wcs.Request.PreparedAt')));
        CREATE INDEX station_archive_time ON parcel_archives(julianday(json_extract(body,'$.Wcs.Request.PreparedAt')));
        CREATE INDEX station_recognition_time ON parcel_audit(julianday(json_extract(detail,'$.Observation.ObservedAt'))) WHERE event='InputObserved' AND json_valid(detail);
        INSERT INTO parcel_meta VALUES(1,0,0);
        """ + "\n" + StationSessionSchema;
    public long Revision
    {
        get;
        private set
        {
            field = value;
            PublishCommittedRetirement();
        }
    }
    bool paused;
    public bool Paused { get => Volatile.Read(ref paused); private set => Volatile.Write(ref paused, value); }
    public ParcelRepository(string directory, string application)
        : this(directory, application, CancellationToken.None) { }
    public ParcelRepository(string directory, string application, string[] positions)
        : this(directory, application, CancellationToken.None, positions) { }
    internal ParcelRepository(string directory, string application, CancellationToken maintenanceCancellation, string[]? positions = null)
        : this(directory, application, maintenanceCancellation, positions, null) { }
    internal ParcelRepository(string directory, FlowDefinition flow, CancellationToken maintenanceCancellation, string[]? positions = null)
        : this(directory, flow.Id, maintenanceCancellation, positions, null, flow) { }

    internal ParcelRepository(string directory, string application, CancellationToken maintenanceCancellation, string[]? positions,
        Action<RepositoryOpenPhase, SqliteConnection?, bool>? openObserver, FlowDefinition? storageFlow = null)
    {
        this.maintenanceCancellation = maintenanceCancellation;
        this.storageFlow = storageFlow;
        this.openObserver = openObserver;
        maintenanceCancellation.ThrowIfCancellationRequested();
        if (storageFlow is not null && !ExtensionSchema.IsId(storageFlow.Id))
            throw new InvalidDataException("Invalid composed flow storage identity");
        rawRoot = Path.Combine(directory, "receipts");
        var database = Path.Combine(directory, application + ".db");
        retentionDatabase = database;
        var existing = Database.HasMainFile(database);
        if (existing)
        {
            // Opening a writer can checkpoint the original WAL. Check the format first.
            db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = database, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
            try
            {
                db.Open();
                if (maintenanceCancellation.CanBeCanceled)
                    SQLitePCL.raw.sqlite3_progress_handler(db.Handle, 1000, _ => maintenanceCancellation.IsCancellationRequested ? 1 : 0, null);
                StorageVersion = ReadStorageVersion(database, application, immutable: false, flow: storageFlow);
                ValidateDurableReplyIdentities();
                // Validate original facts while the connection is still read-only.
                // Refusal must precede journal-mode changes and derived-state repairs.
                ValidateConflictHistory(positions);
                InitializeIntegrationRequestHistory();
            }
            finally { db.Dispose(); }
        }
        openObserver?.Invoke(RepositoryOpenPhase.BeforeWritableOpen, null, false);
        maintenanceCancellation.ThrowIfCancellationRequested();
        if (!existing && ParcelStationDirectory.Inspect(directory, application).DatabasePath is not null)
            throw new InvalidDataException("核对期间业务库已变化，请重新检查原目录。");
        Directory.CreateDirectory(directory); Directory.CreateDirectory(rawRoot);
        db = Database.Open(database, !existing, maintenanceCancellation);
        try
        {
            if (!existing) Database.CreateBaseline(db, application, CurrentStorageVersion, Baseline);
            StorageVersion = CurrentStorageVersion;
            using var cmd = db.CreateCommand(); cmd.CommandText = "SELECT revision,paused FROM parcel_meta WHERE id=1";
            using (var r = cmd.ExecuteReader())
            { if (!r.Read()) throw new InvalidDataException("Missing parcel metadata"); Revision = r.GetInt64(0); Paused = r.GetBoolean(1); }
            InitializeProductionHead();
            RepairTerminalRecoveryFlags(application);
            InitializeIntegrationRequestHistory();
            maintenanceCancellation.ThrowIfCancellationRequested();
        }
        catch { db.Dispose(); throw; }
    }
    // Validation reads history as well as the resident working set. Stream the originals:
    // an archived owner or an old falsely-cleared receipt cannot hide responsibility.
    IEnumerable<ParcelOperation> OriginalOperations()
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT body,NULL,id,admission,observation FROM parcel_operations UNION ALL SELECT body,body_hash,id,admission,observation FROM parcel_archives";
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            openObserver?.Invoke(RepositoryOpenPhase.OriginalRow, db, !r.IsDBNull(1));
            maintenanceCancellation.ThrowIfCancellationRequested();
            var body = r.GetString(0);
            if (!r.IsDBNull(1) && Wire.Hash(body) != r.GetString(1)) throw new InvalidDataException("Archived original checksum differs");
            var operation = Wire.Decode<ParcelOperation>(body);
            if (operation.Id != r.GetString(2) || operation.AdmissionId != r.GetString(3) || operation.ObservationId != r.GetString(4))
                throw new InvalidDataException("Original operation identity differs from its stored owner; preserve original database");
            yield return operation;
        }
    }
    // A late receipt can bring an archived owner back into recovery. IN keeps one
    // row per original even when several occurrences are still pending.
    internal const string LoadSql = """
        SELECT body,NULL FROM parcel_operations
        UNION ALL
        SELECT body,body_hash FROM parcel_archives a
        WHERE a.id IN (SELECT operation FROM parcel_receipts WHERE state IN ('Awaiting','RawDurable'))
        """;

    public ParcelOperation[] Load()
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = LoadSql;
        using var r = cmd.ExecuteReader(); List<ParcelOperation> result = [];
        while (r.Read())
        {
            var body = r.GetString(0); if (!r.IsDBNull(1) && Wire.Hash(body) != r.GetString(1)) throw new InvalidDataException("Archived original checksum differs");
            result.Add(Wire.Decode<ParcelOperation>(body));
        }
        return result.ToArray();
    }
    public void Commit(ParcelOperation? operation, string eventName, string detail, bool? paused = null, string? occurrence = null, BusinessCommand? command = null, WeightMeasurement? measurement = null, string? acknowledgedOverload = null, IdentityConflict? identityConflict = null, string? clearConflict = null, ConfigurationChangeAudit? configurationAudit = null, string? reconciledOccurrence = null, string? outcomeQuery = null, string? priorConflictBody = null, ParcelInputSnapshot? input = null, BusinessReceipt? commandResult = null, (string Id, string Hash, long Sequence)? interruptedCommand = null, string? inspectedIngress = null, string? ingressIdentity = null, StationPositionState? positionControl = null, SmParcelRound? round = null, SmPositionCycle? cycle = null, SmPositionCycle[]? cycles = null, (string Id, StageFact Stage)? attempt = null)
    {
        if (positionControl is not null)
        {
            if (eventName != "PositionSupplyChanged" || positionControl.Revision != Revision + 1 ||
                round is not null && (round.PositionId != positionControl.PositionId || round.EndedAt is null) ||
                operation is not null && (round is null || round.OperationId != operation.Id))
                throw new InvalidDataException("Position control and its ended round require one atomic state/audit transaction");
            ValidatePositionControl(positionControl);
            detail = Wire.Encode(positionControl);
        }
        if (identityConflict is not null)
        {
            if (eventName != "IdentityConflict") throw new InvalidDataException("Conflict facts require their canonical audit event");
            detail = Wire.Encode(identityConflict);
        }
        if ((operation is not null && RetiredIdentity(operation.AdmissionId, operation.ObservationId) is not null || measurement is not null && RetiredMeasurement(measurement) is not null))
            throw new InvalidDataException("Expired identity cannot be recreated; permanent retention evidence remains authoritative");
        using var tx = db.BeginTransaction();
        if (eventName == "RetentionClockConfirmed") CommitClockConfirmation(tx, command, detail);
        if ((eventName == "Dispatching") != attempt.HasValue)
            throw new InvalidDataException("Dispatch and Submit occurrence require one transaction");
        if (attempt is { } first)
        {
            if (operation is null || first.Stage is not { State: StageState.Dispatching, Attempts: 1 } ||
                first.Stage.Request.OperationId != operation.Id || occurrence is not null ||
                first.Stage != operation.Wcs && first.Stage != operation.Plc && first.Stage != operation.Capture && first.Stage != operation.Upload)
                throw new InvalidDataException("Receipt must belong to the first dispatch of this operation");
            InsertAwaiting(first.Id, operation, first.Stage, "Submit", tx);
        }
        WriteRound(tx, round, cycle);
        foreach (var additional in cycles ?? []) WriteRound(tx, null, additional);
        if (inspectedIngress is not null)
        {
            using var inspected = db.CreateCommand(); inspected.Transaction = tx;
            inspected.CommandText = "UPDATE parcel_ingress SET state='Inspected',detail=$detail,completed_at=$at WHERE id=$id AND state='Interrupted'";
            inspected.Parameters.AddWithValue("$at", DateTimeOffset.UtcNow.ToString("O"));
            inspected.Parameters.AddWithValue("$id", inspectedIngress); inspected.Parameters.AddWithValue("$detail", detail);
            if (inspected.ExecuteNonQuery() != 1) throw new InvalidOperationException("Interrupted ingress changed; inspect again");
        }
        if (interruptedCommand is not null)
        {
            using var close = db.CreateCommand(); close.Transaction = tx;
            close.CommandText = $"""
                UPDATE parcel_commands SET receipt=$receipt WHERE id=$id AND hash=$hash AND {PendingStatus}
                AND EXISTS(SELECT 1 FROM parcel_audit WHERE seq=$seq AND json_valid(detail)
                    AND coalesce(json_extract(detail,'$.Command.CommandId'),json_extract(detail,'$.Id'))=$id)
                """;
            close.Parameters.AddWithValue("$seq", interruptedCommand.Value.Sequence);
            close.Parameters.AddWithValue("$id", interruptedCommand.Value.Id);
            close.Parameters.AddWithValue("$hash", interruptedCommand.Value.Hash);
            close.Parameters.AddWithValue("$receipt", Wire.Encode(new BusinessReceipt("Interrupted", "Inspected under command " + command!.Id + "; original business/configuration/receipt facts retained; no automatic execution", Revision + 1)));
            if (close.ExecuteNonQuery() != 1) throw new InvalidOperationException("Original pending command changed or admission evidence is missing");
        }
        if (measurement is not null)
        {
            using var sample = db.CreateCommand(); sample.Transaction = tx;
            sample.CommandText = "INSERT INTO parcel_measurements VALUES($id,$admission,$body)";
            sample.Parameters.AddWithValue("$id", measurement.Id); sample.Parameters.AddWithValue("$admission", measurement.AdmissionId);
            sample.Parameters.AddWithValue("$body", Wire.Encode(measurement)); sample.ExecuteNonQuery();
            Boundary?.Invoke("AfterMeasurementInsert");
        }
        if (configurationAudit is not null)
        {
            using var change = db.CreateCommand(); change.Transaction = tx;
            change.CommandText = "INSERT INTO parcel_configuration_audit VALUES($id,$body) ON CONFLICT(id) DO UPDATE SET body=excluded.body";
            change.Parameters.AddWithValue("$id", configurationAudit.Id); change.Parameters.AddWithValue("$body", Wire.Encode(configurationAudit)); change.ExecuteNonQuery();
        }
        if (identityConflict is not null)
        {
            using var conflict = db.CreateCommand(); conflict.Transaction = tx; conflict.CommandText = priorConflictBody is null ? "INSERT INTO parcel_identity_conflicts(id,body) VALUES($id,$body)" :
                "UPDATE parcel_identity_conflicts SET body=$body WHERE id=$id AND body=$prior AND acknowledged=0";
            if (priorConflictBody is not null) conflict.Parameters.AddWithValue("$prior", priorConflictBody);
            conflict.Parameters.AddWithValue("$id", identityConflict.Id); conflict.Parameters.AddWithValue("$body", Wire.Encode(identityConflict));
            if (conflict.ExecuteNonQuery() != 1) throw new InvalidDataException("Conflict scope changed during recovery");
        }
        if (clearConflict is not null)
        {
            using var clear = db.CreateCommand(); clear.Transaction = tx; clear.CommandText = "UPDATE parcel_identity_conflicts SET acknowledged=1 WHERE id=$id AND acknowledged=0";
            clear.Parameters.AddWithValue("$id", clearConflict); if (clear.ExecuteNonQuery() != 1) throw new InvalidOperationException("Conflict acknowledgement identity changed");
        }
        if (acknowledgedOverload is not null)
        {
            using var ack = db.CreateCommand(); ack.Transaction = tx;
            ack.CommandText = "INSERT INTO parcel_overload_ack VALUES($identity,$command)";
            ack.Parameters.AddWithValue("$identity", acknowledgedOverload); ack.Parameters.AddWithValue("$command", command!.Id); ack.ExecuteNonQuery();
        }
        var reactivated = false;
        var admissionSequence = productionHead.Admission;
        long changeSequence = 0;
        if (operation is not null)
        {
            using (var identity = db.CreateCommand())
            {
                identity.Transaction = tx;
                identity.CommandText = "SELECT admission,observation,position FROM parcel_history_index WHERE id=$id";
                identity.Parameters.AddWithValue("$id", operation.Id);
                using var original = identity.ExecuteReader();
                if (original.Read() && (original.GetString(0) != operation.AdmissionId || original.GetString(1) != operation.ObservationId || original.GetString(2) != (operation.PositionId ?? "main")))
                    throw new InvalidDataException("Original operation identity cannot be replaced");
            }
            ValidateIntegrationIntentCommit(operation, tx);
            {
                using var prior = db.CreateCommand(); prior.Transaction = tx;
                prior.CommandText = "INSERT OR IGNORE INTO parcel_archive_versions SELECT id,body_hash,body,archived_at FROM parcel_archives WHERE id=$id; DELETE FROM parcel_archives WHERE id=$id";
                prior.Parameters.AddWithValue("$id", operation.Id);
                reactivated = prior.ExecuteNonQuery() > 0;
            }
            using var save = db.CreateCommand(); save.Transaction = tx;
            using var indexed = db.CreateCommand(); indexed.Transaction = tx;
            indexed.CommandText = "INSERT INTO parcel_history_index(id,admission,observation,position) VALUES($id,$admission,$observation,$position) ON CONFLICT(id) DO NOTHING RETURNING seq";
            {
                indexed.Parameters.AddWithValue("$id", operation.Id); indexed.Parameters.AddWithValue("$admission", operation.AdmissionId);
                indexed.Parameters.AddWithValue("$observation", operation.ObservationId); indexed.Parameters.AddWithValue("$position", operation.PositionId ?? "main");
                if (indexed.ExecuteScalar() is long inserted) admissionSequence = inserted;
            }
            save.CommandText = "INSERT INTO parcel_operations VALUES($id,$admission,$observation,$body) ON CONFLICT(id) DO UPDATE SET body=excluded.body";
            save.Parameters.AddWithValue("$id", operation.Id); save.Parameters.AddWithValue("$admission", operation.AdmissionId);
            save.Parameters.AddWithValue("$observation", operation.ObservationId); save.Parameters.AddWithValue("$body", Wire.Encode(operation)); save.ExecuteNonQuery();
            ProjectStationRequest(operation, tx);
        }
        using (var meta = db.CreateCommand())
        {
            meta.Transaction = tx; meta.CommandText = "UPDATE parcel_meta SET revision=revision+1,paused=$paused WHERE id=1";
            meta.Parameters.AddWithValue("$paused", paused ?? Paused); meta.ExecuteNonQuery();
        }
        using (var audit = db.CreateCommand())
        {
            audit.Transaction = tx; audit.CommandText = "INSERT INTO parcel_audit(at,event,owner,detail) VALUES($at,$event,$owner,$detail) RETURNING seq";
            audit.Parameters.AddWithValue("$at", DateTimeOffset.UtcNow.ToString("O")); audit.Parameters.AddWithValue("$event", eventName);
            audit.Parameters.AddWithValue("$owner", eventName == "CommandAdmitted" ? "command:" + command!.Id : positionControl is null ? operation?.Id ?? (paused is null ? "runtime" : "software-pause") : PositionControlOwner(positionControl.PositionId)); audit.Parameters.AddWithValue("$detail", detail);
            changeSequence = (long)audit.ExecuteScalar()!;
        }
        if (input is not null)
        {
            using var audit = db.CreateCommand(); audit.Transaction = tx;
            audit.CommandText = "INSERT INTO parcel_audit(at,event,owner,detail) VALUES($at,'InputObserved',$owner,$detail)";
            audit.Parameters.AddWithValue("$at", input.RecordedAt.ToString("O"));
            audit.Parameters.AddWithValue("$owner", input.OperationId ?? input.PositionId);
            audit.Parameters.AddWithValue("$detail", Wire.Encode(input)); audit.ExecuteNonQuery();
            var inputSequence = StationScalar(tx, "SELECT last_insert_rowid()");
            if (ingressIdentity is not null)
            {
                using var association = db.CreateCommand(); association.Transaction = tx;
                association.CommandText = "INSERT INTO parcel_ingress_audits VALUES($input,$seq)";
                association.Parameters.AddWithValue("$input", ingressIdentity); association.Parameters.AddWithValue("$seq", inputSequence); association.ExecuteNonQuery();
            }
            ProjectStationObservation(input, inputSequence, tx);
            Boundary?.Invoke("AfterInputObservedInsert");
        }
        if (occurrence is not null)
        {
            using var receipt = db.CreateCommand(); receipt.Transaction = tx; receipt.CommandText = "UPDATE parcel_receipts SET state='Committed' WHERE id=$id AND state='RawDurable'";
            receipt.Parameters.AddWithValue("$id", occurrence); if (receipt.ExecuteNonQuery() != 1) throw new InvalidDataException("Receipt occurrence is not raw-durable");
        }
        if (reconciledOccurrence is not null)
        {
            // A different Query proves only the business outcome. The old occurrence
            // remains Awaiting and all custody/image/package/archive guards keep it.
            using var resolve = db.CreateCommand(); resolve.Transaction = tx;
            resolve.CommandText = "SELECT count(*) FROM parcel_receipts r JOIN parcel_receipts q ON q.id=$query WHERE r.id=$old AND r.state='Awaiting' AND r.raw_hash IS NULL AND q.state='Committed' AND q.source='Query' AND q.operation=r.operation AND q.request=r.request AND q.stage=r.stage";
            resolve.Parameters.AddWithValue("$old", reconciledOccurrence);
            resolve.Parameters.AddWithValue("$query", occurrence ?? outcomeQuery ?? throw new InvalidOperationException("Resolution requires its own committed Query"));
            if ((long)resolve.ExecuteScalar()! != 1) throw new InvalidDataException("Original missing-raw occurrence or authoritative Query changed");
            {
                using var basis = db.CreateCommand(); basis.Transaction = tx;
                basis.CommandText = "INSERT INTO parcel_receipt_custody VALUES($old,$query,$at,$evidence) ON CONFLICT(occurrence) DO UPDATE SET query_occurrence=excluded.query_occurrence,observed_at=excluded.observed_at,evidence=excluded.evidence";
                basis.Parameters.AddWithValue("$old", reconciledOccurrence); basis.Parameters.AddWithValue("$query", occurrence ?? outcomeQuery!);
                basis.Parameters.AddWithValue("$at", DateTimeOffset.UtcNow.ToString("O")); basis.Parameters.AddWithValue("$evidence", detail); basis.ExecuteNonQuery();
            }
        }
        if (command is not null)
        {
            if (commandResult?.Status == "Pending" && eventName != "CommandAdmitted")
            {
                using var admitted = db.CreateCommand();
                admitted.Transaction = tx;
                admitted.CommandText = "INSERT INTO parcel_audit(at,event,owner,detail) VALUES($at,'CommandAdmitted',$id,$detail)";
                admitted.Parameters.AddWithValue("$at", DateTimeOffset.UtcNow.ToString("O"));
                admitted.Parameters.AddWithValue("$id", "command:" + command.Id);
                admitted.Parameters.AddWithValue("$detail", Wire.Encode(new
                { command.Id, command.Kind, command.Owner, Hash = Wire.Hash(Wire.Encode(command)), BusinessSequence = changeSequence }));
                admitted.ExecuteNonQuery();
            }
            WriteCommand(tx, command, commandResult ?? new("Persisted", "Application command committed", Revision + 1));
        }
        TouchStationShift(tx);
        Boundary?.Invoke("BeforeBusinessCommit:" + eventName);
        tx.Commit();
        if (operation is not null) Volatile.Write(ref productionHead, new(admissionSequence, changeSequence));
        if (reactivated) ArchiveMembershipCommitted();
        if (operation?.Wcs?.Request.IntegrationRequest is { } allocated) lastIntegrationRequestId = Math.Max(lastIntegrationRequestId, allocated.RequestId);
        Revision++; if (paused is not null) Paused = paused.Value;
        Boundary?.Invoke("AfterBusinessCommit:" + eventName);
        if (paused is not null) LastPauseEvent = eventName;
        ProjectionChanged?.Invoke();
    }
    public string BeginReceipt(ParcelOperation op, StageFact stage, string source)
    {
        if (source != "Query") throw new InvalidOperationException("Submit custody belongs to the first dispatch transaction");
        var id = Wire.Id();
        InsertAwaiting(id, op, stage, source, null);
        return id;
    }
    void InsertAwaiting(string id, ParcelOperation op, StageFact stage, string source, SqliteTransaction? tx)
    {
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT INTO parcel_receipts VALUES($id,$op,$stage,$request,$source,'Awaiting',NULL)";
        cmd.Parameters.AddWithValue("$id", id); cmd.Parameters.AddWithValue("$op", op.Id); cmd.Parameters.AddWithValue("$stage", stage.Request.Stage);
        cmd.Parameters.AddWithValue("$request", stage.Request.Id); cmd.Parameters.AddWithValue("$source", source); cmd.ExecuteNonQuery();
    }
    public void StoreRaw(string occurrence, StageReply reply, ParcelCallEvidence? call = null)
    {
        using var tx = db.BeginTransaction();
        using (var original = db.CreateCommand())
        {
            original.Transaction = tx; original.CommandText = "SELECT state FROM parcel_receipts WHERE id=$id";
            original.Parameters.AddWithValue("$id", occurrence);
            if (original.ExecuteScalar() as string != "Awaiting") throw new InvalidDataException("Receipt occurrence cannot be reused");
        }
        Boundary?.Invoke("BeforeRawFileWrite");
        Wire.AtomicWriteBytes(Path.Combine(rawRoot, occurrence + ".json"), System.Text.Encoding.UTF8.GetBytes(Wire.Encode(reply)),
            createDirectory: true, overwrite: false, beforePublish: () => Boundary?.Invoke("BeforeRawFilePublish"));
        Boundary?.Invoke("AfterRawFilePublish");
        if (Boundary is not null)
        {
            using var hook = db.CreateCommand(); hook.CommandText = "SELECT stage FROM parcel_receipts WHERE id=$id"; hook.Parameters.AddWithValue("$id", occurrence);
            Boundary("AfterRawFileDurable:" + (string)hook.ExecuteScalar()!);
        }
        using var cmd = db.CreateCommand(); cmd.Transaction = tx; cmd.CommandText = "UPDATE parcel_receipts SET state='RawDurable',raw_hash=$hash WHERE id=$id AND state='Awaiting'";
        cmd.Parameters.AddWithValue("$id", occurrence); cmd.Parameters.AddWithValue("$hash", Wire.Hash(Wire.Encode(reply)));
        if (cmd.ExecuteNonQuery() != 1) throw new InvalidDataException("Receipt occurrence cannot be reused");
        RegisterReplyIdentity(OccurrenceRequest(occurrence, tx), reply, tx);
        RecordReceiptCall(tx, occurrence, call, "ReceiptRawDurable", Wire.Hash(Wire.Encode(reply)));
        tx.Commit();
    }
    void RecordReceiptCall(SqliteTransaction tx, string occurrence, ParcelCallEvidence? call, string name, string? rawHash = null)
    {
        if (call is null) return;
        using var audit = db.CreateCommand(); audit.Transaction = tx;
        audit.CommandText = "INSERT INTO parcel_audit(at,event,owner,detail) SELECT $at,$event,operation,$detail FROM parcel_receipts WHERE id=$id";
        audit.Parameters.AddWithValue("$at", DateTimeOffset.UtcNow.ToString("O")); audit.Parameters.AddWithValue("$id", occurrence); audit.Parameters.AddWithValue("$event", name);
        audit.Parameters.AddWithValue("$detail", Wire.Encode(new
        {
            call.RuntimeId,
            call.RequestId,
            call.StartedAt,
            call.CompletedAt,
            call.ElapsedMs,
            call.DeadlineMs,
            OccurrenceId = occurrence,
            RawSha256 = rawHash,
            Meaning = "Observed local port call and receipt custody; not peer receipt or physical completion"
        }));
        audit.ExecuteNonQuery();
    }
    public void NoReply(string occurrence, ParcelCallEvidence? call = null)
    {
        using var tx = db.BeginTransaction();
        using var cmd = db.CreateCommand(); cmd.Transaction = tx; cmd.CommandText = "UPDATE parcel_receipts SET state='NoReply' WHERE id=$id AND state='Awaiting'";
        cmd.Parameters.AddWithValue("$id", occurrence);
        if (cmd.ExecuteNonQuery() == 1) RecordReceiptCall(tx, occurrence, call, "CallCompletedNoReply");
        tx.Commit();
    }
    public void ValidateRawInventory() => ValidateRawInventory(null);
    internal void ValidateRawInventory(IParcelCapabilityFactory? recovery)
    {
        // Terminal repair can run a validation-only pass before startup recovery.
        quarantinedRaw.Clear();
        Dictionary<string, List<string>> interrupted = new(StringComparer.Ordinal);
        // Streaming inventory: history growth cannot allocate a dictionary of every receipt.
        foreach (var entry in new DirectoryInfo(rawRoot).EnumerateFileSystemInfos())
        {
            maintenanceCancellation.ThrowIfCancellationRequested();
            if ((entry.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                throw new InvalidDataException("Unknown original raw custody entry");
            var file = entry.FullName;
            if (entry.Extension == ".new" && entry.Name.Split('.') is [var owner, "json", var nonce, "new"] &&
                IsWireId(owner) && IsWireId(nonce))
            {
                if (!interrupted.TryGetValue(owner, out var files)) interrupted.Add(owner, files = []);
                files.Add(file);
                continue;
            }
            var id = Path.GetFileNameWithoutExtension(file);
            if (entry.Extension != ".json" || !Guid.TryParseExact(id, "N", out _)) throw new InvalidDataException("Unknown/interrupted original raw custody file");
            using var c = db.CreateCommand(); c.CommandText = "SELECT raw_hash FROM parcel_receipts WHERE id=$id"; c.Parameters.AddWithValue("$id", id);
            using var r = c.ExecuteReader(); if (!r.Read()) throw new InvalidDataException("Unknown original receipt file");
            if (ArchivedReceiptExpectedHash(id) is { } archivedHash)
                RequireArchivedReceipt(id, archivedHash);
            else if (!r.IsDBNull(0) && Wire.FileHash(file, maintenanceCancellation) != r.GetString(0)) throw new InvalidDataException("Original raw receipt hash differs");
        }
        using var cmd = db.CreateCommand(); cmd.CommandText = "SELECT id,raw_hash FROM parcel_receipts WHERE state IN ('Committed','RawDurable')";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            maintenanceCancellation.ThrowIfCancellationRequested();
            var id = reader.GetString(0); if (File.Exists(Path.Combine(rawRoot, id + ".json"))) continue;
            if (!HasArchivedRaw(id, reader.GetString(1))) throw new InvalidDataException("Durable original raw receipt is missing");
        }
        ValidateDurableReplyIdentities();
        var owners = interrupted.Keys.Select(id => ReceiptById(id) ??
            throw new InvalidDataException("Unknown original receipt occurrence: " + id)).ToArray();
        foreach (var row in owners) InspectInterruptedRaw(row, interrupted[row.Id], recovery);
        CleanupArchivedRawFiles();
    }
    (string Id, string Operation, string Stage, string Request, StageReply? Reply)[]? projectedReceipts;
    internal void BeginReceiptProjection() => projectedReceipts = PendingReceipts();
    internal void EndReceiptProjection() => projectedReceipts = null;
    public (string Id, string Operation, string Stage, string Request, StageReply? Reply)[] PendingReceipts()
    {
        if (projectedReceipts is not null) return projectedReceipts;
        using var cmd = db.CreateCommand(); cmd.CommandText = "SELECT id,operation,stage,request,raw_hash FROM parcel_receipts WHERE state IN ('Awaiting','RawDurable')";
        using var r = cmd.ExecuteReader(); List<(string, string, string, string, StageReply?)> result = [];
        while (r.Read())
        {
            var id = r.GetString(0); var file = Path.Combine(rawRoot, id + ".json"); StageReply? reply = null;
            if (File.Exists(file) && !(r.IsDBNull(4) && quarantinedRaw.Contains(id)))
            {
                reply = Wire.Decode<StageReply>(File.ReadAllText(file));
                if (!r.IsDBNull(4) && Wire.Hash(Wire.Encode(reply)) != r.GetString(4)) throw new InvalidDataException("Original receipt bytes changed");
            }
            result.Add((id, r.GetString(1), r.GetString(2), r.GetString(3), reply));
        }
        return result.ToArray();
    }
    public void RecoverRaw(string id, StageReply reply)
    {
        using var tx = db.BeginTransaction();
        using var cmd = db.CreateCommand(); cmd.Transaction = tx; cmd.CommandText = "UPDATE parcel_receipts SET state='RawDurable',raw_hash=$hash WHERE id=$id AND ((state='Awaiting' AND raw_hash IS NULL) OR (state IN ('Awaiting','RawDurable') AND raw_hash=$hash))";
        cmd.Parameters.AddWithValue("$id", id); cmd.Parameters.AddWithValue("$hash", Wire.Hash(Wire.Encode(reply)));
        if (cmd.ExecuteNonQuery() != 1) throw new InvalidDataException("Original recovery occurrence changed");
        RegisterReplyIdentity(OccurrenceRequest(id, tx), reply, tx); Boundary?.Invoke("BeforeRecoveredReplyIdentityCommit"); tx.Commit();
    }
    public WeightMeasurement? ReadMeasurement(string id)
    {
        using var cmd = db.CreateCommand(); cmd.CommandText = "SELECT body FROM parcel_measurements WHERE id=$id"; cmd.Parameters.AddWithValue("$id", id);
        return cmd.ExecuteScalar() is string body ? Wire.Decode<WeightMeasurement>(body) : null;
    }
    public bool HasMeasurement(WeightMeasurement measurement)
    {
        var prior = ReadMeasurement(measurement.Id);
        if (prior is not null && Wire.Encode(prior) != Wire.Encode(measurement)) throw new InvalidDataException("Measurement identity reused with different content");
        return prior is not null;
    }
    internal ParcelOperation FindMeasurementOwner(string admission)
    {
        using var cmd = db.CreateCommand(); cmd.CommandText = "SELECT id FROM parcel_history_index WHERE admission=$admission"; cmd.Parameters.AddWithValue("$admission", admission);
        return cmd.ExecuteScalar() is string id && ReadOperation(id) is { } owner ? owner : throw new InvalidDataException("Original measurement owner is missing; preserve database custody");
    }
    public BusinessReceipt? PriorCommand(BusinessCommand c)
    {
        using var cmd = db.CreateCommand(); cmd.CommandText = "SELECT hash,receipt FROM parcel_commands WHERE id=$id"; cmd.Parameters.AddWithValue("$id", c.Id);
        using var r = cmd.ExecuteReader();
        return !r.Read() ? null : r.GetString(0) != Wire.Hash(Wire.Encode(c)) ? new("Rejected", "Command ID reused with changed content", Revision) : Wire.Decode<BusinessReceipt>(r.GetString(1));
    }
    void WriteCommand(Microsoft.Data.Sqlite.SqliteTransaction tx, BusinessCommand c, BusinessReceipt result)
    {
        using var cmd = db.CreateCommand(); cmd.Transaction = tx;
        // Only an admitted, unfinished command can acquire its final receipt. Existing
        // completed receipts (including historical ones) are immutable.
        cmd.CommandText = "INSERT INTO parcel_commands VALUES($id,$hash,$receipt) ON CONFLICT(id) DO UPDATE SET receipt=excluded.receipt WHERE hash=excluded.hash AND json_extract(receipt,'$.Status')='Pending'";
        cmd.Parameters.AddWithValue("$id", c.Id); cmd.Parameters.AddWithValue("$hash", Wire.Hash(Wire.Encode(c))); cmd.Parameters.AddWithValue("$receipt", Wire.Encode(result));
        if (cmd.ExecuteNonQuery() != 1) throw new InvalidDataException("Command identity already completed or content changed");
        TrackPendingOwner(tx, c, result);
    }
    internal void AdmitCommand(BusinessCommand c)
    {
        Commit(null, "CommandAdmitted", Wire.Encode(new { c.Id, c.Kind, c.Owner, Hash = Wire.Hash(Wire.Encode(c)), Policy = "Interrupted commands are inspected, never automatically replayed" }), command: c,
            commandResult: new("Pending", "Command identity persisted; inspect business/configuration/receipt facts before a new command; this ID never re-executes", Revision + 1));
        Boundary?.Invoke("AfterCommandAdmitted");
    }
    internal BusinessReceipt CompleteCommand(BusinessCommand c, BusinessReceipt result, object? evidence = null)
    {
        result = result with { Revision = Revision + 1 };
        Commit(null, "CommandCompleted", Wire.Encode(new { c.Id, Result = result.Status, Evidence = evidence }), command: c, commandResult: result);
        return result;
    }
    const string PendingStatus = "json_extract(receipt,'$.Status')='Pending'";
    const int PendingLimit = 32;
    internal static readonly string SparsePendingSql = $"""
        SELECT id FROM parcel_commands INDEXED BY parcel_commands_pending
        WHERE {PendingStatus} ORDER BY rowid DESC LIMIT {PendingLimit}
        """;
    // Probe at most 129 index entries. A NULL lower bound skips the rowid
    // search for sparse sets. Dense sets need just one statement in the hot path.
    internal static readonly string RecentPendingSql = $"""
        SELECT id FROM parcel_commands
        WHERE rowid > CASE WHEN EXISTS (
            SELECT 1 FROM parcel_commands INDEXED BY parcel_commands_pending
            WHERE {PendingStatus} LIMIT 1 OFFSET 128
        ) THEN (SELECT max(rowid) - 512 FROM parcel_commands) END
        AND {PendingStatus}
        ORDER BY rowid DESC LIMIT {PendingLimit}
        """;
    // Snapshot reads are serialized by the runtime gate. Reuse statements on
    // this connection only, never their results or an open reader.
    SqliteCommand? sparsePending, recentPending;

    internal string[] PendingCommands()
    {
        // The partial index is ordered by command id, not admission order. For a
        // large backlog try the bounded tail first. Old-only backlogs must fall
        // back to the complete pending set, never a scan of completed history.
        var recent = ReadIds(recentPending ??= new(RecentPendingSql, db));
        return recent.Length == PendingLimit ? recent : ReadIds(sparsePending ??= new(SparsePendingSql, db));

        static string[] ReadIds(SqliteCommand query)
        {
            using var reader = query.ExecuteReader();
            List<string> ids = [];
            while (reader.Read()) ids.Add(reader.GetString(0));
            return ids.ToArray();
        }
    }
    public long StorageBytes
    {
        get
        {
            using var c = db.CreateCommand(); c.CommandText = "PRAGMA page_count"; var pages = (long)c.ExecuteScalar()!;
            c.CommandText = "PRAGMA page_size"; return checked(pages * (long)c.ExecuteScalar()!);
        }
    }
    public void Dispose()
    {
        frameFiles?.Dispose();
        sparsePending?.Dispose();
        recentPending?.Dispose();
        db.Dispose();
    }
}
