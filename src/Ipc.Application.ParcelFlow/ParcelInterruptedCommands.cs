using System.Text.Json;
using Ipc.Application.Contracts;
using Ipc.Platform;

namespace Ipc.Application.ParcelFlow;

internal sealed record InterruptedAdmission(string Id, string Kind, string Owner, string Hash, long Sequence,
    string? Operation = null, string? RequestHash = null);

public sealed partial class ParcelRepository
{
    // This explicit management query is independent of the adaptive 32-row snapshot.
    // A completed command keeps its rowid, so it remains a valid page anchor.
    internal string InterruptedPage(string? before)
    {
        using var c = db.CreateCommand();
        c.CommandText = $"""
            SELECT id,hash FROM parcel_commands INDEXED BY parcel_commands_pending
            WHERE {PendingStatus} AND ($before IS NULL OR rowid < (SELECT rowid FROM parcel_commands WHERE id=$before))
            ORDER BY rowid DESC LIMIT {PendingLimit}
            """;
        c.Parameters.AddWithValue("$before", (object?)before ?? DBNull.Value);
        using var r = c.ExecuteReader();
        List<object> results = [];
        while (r.Read()) results.Add(new { Id = r.GetString(0), Hash = r.GetString(1) });
        return Wire.Encode(results);
    }

    internal InterruptedAdmission? Interrupted(string id, string hash)
    {
        using var c = db.CreateCommand();
        c.CommandText = $"SELECT 1 FROM parcel_commands WHERE id=$id AND hash=$hash AND {PendingStatus}";
        c.Parameters.AddWithValue("$id", id);
        c.Parameters.AddWithValue("$hash", hash);
        if (c.ExecuteScalar() is null) return null;
        // New admissions are owned by the command ID. Only pre-upgrade rows
        // require an explicit lookup in the unindexed legacy JSON.
        c.CommandText = "SELECT seq,event,detail FROM parcel_audit WHERE owner='command:'||$id AND event='CommandAdmitted' LIMIT 2";
        using var rows = c.ExecuteReader();
        if (rows.Read())
        {
            var sequence = rows.GetInt64(0);
            using var doc = JsonDocument.Parse(rows.GetString(2));
            var body = doc.RootElement;
            if (rows.Read() || body.GetProperty("Id").GetString() != id || body.GetProperty("Hash").GetString() != hash) return null;
            var kind = body.GetProperty("Kind").GetString();
            var owner = body.GetProperty("Owner").GetString();
            if (kind is null || owner is null) return null;
            if (!body.TryGetProperty("BusinessSequence", out var source)) return new(id, kind, owner, hash, sequence);
            rows.Close();
            c.CommandText = "SELECT seq,event,detail FROM parcel_audit WHERE seq=$source";
            c.Parameters.AddWithValue("$source", source.GetInt64());
            var linked = ReadBusiness();
            return linked?.Kind == kind && linked.Owner == owner ? linked : null;
        }
        rows.Close();
        c.CommandText = """
            SELECT seq,event,detail FROM parcel_audit
            WHERE event IN ('OperatorBarcodeSubmitted','CameraReadRoundPreparing','CameraDebugSendAdmitted','CommandAdmitted')
            AND CASE WHEN json_valid(detail) THEN coalesce(json_extract(detail,'$.Command.CommandId'),json_extract(detail,'$.Id')) END=$id
            LIMIT 2
            """;
        return ReadBusiness();

        InterruptedAdmission? ReadBusiness()
        {
            using var r = c.ExecuteReader();
            if (!r.Read()) return null;
            var seq = r.GetInt64(0);
            var name = r.GetString(1);
            using var doc = JsonDocument.Parse(r.GetString(2));
            var body = doc.RootElement;
            if (r.Read()) return null;
            if (name == "CommandAdmitted")
            {
                if (body.GetProperty("Id").GetString() != id || body.GetProperty("Owner").GetString() is not { } originalOwner ||
                    body.TryGetProperty("Hash", out var digest) && digest.GetString() != hash) return null;
                return new(id, body.GetProperty("Kind").GetString()!, originalOwner, hash, seq);
            }
            var command = body.GetProperty("Command");
            BusinessCommand original;
            string? operation = null, requestHash = null;
            switch (name)
            {
                case "OperatorBarcodeSubmitted":
                    var input = command.Deserialize<SubmitParcelBarcode>(Wire.Json)!;
                    if (body.GetProperty("Evidence").GetProperty("CommandId").GetString() != id ||
                        body.GetProperty("Observation").GetProperty("AdmissionId").GetString() != "manual." + id) return null;
                    original = new(input.CommandId, input.ConfigurationRevision, "OperatorBarcode", input.PositionId, Wire.Encode(input));
                    break;
                case "CameraReadRoundPreparing":
                    var arm = command.Deserialize<ArmCameraRead>(Wire.Json)!;
                    original = new(arm.CommandId, arm.ConfigurationRevision, "ArmCameraRead", arm.SessionId, Wire.Encode(arm));
                    break;
                case "CameraDebugSendAdmitted":
                    var send = command.Deserialize<SendCameraRound>(Wire.Json)!;
                    original = new(send.CommandId, 0, "SendCameraRound", send.RoundId, Wire.Encode(send));
                    operation = body.GetProperty("Operation").GetString();
                    requestHash = send.RequestHash;
                    break;
                default: return null;
            }
            return original.Id == id && Wire.Hash(Wire.Encode(original)) == hash
                ? new(id, original.Kind, original.Owner!, hash, seq, operation, requestHash) : null;
        }
    }
}

public sealed partial class ParcelRuntime
{
    sealed record Inspection(string Hash, string Reason);

    BusinessReceipt InspectInterruptedCommand(BusinessCommand command, ManagementModeEvidence grant, CancellationToken authority)
    {
        BusinessReceipt Reject() => new("Rejected", "Check the original pending command, admission and execution state", repository!.Revision);
        if (!Guid.TryParseExact(command.Owner, "N", out _) || command.Owner == command.Id ||
            command.Value is not { Length: > 0 and <= 8192 }) return Reject();
        Inspection? inspection;
        try { inspection = JsonSerializer.Deserialize<Inspection>(command.Value, Wire.Json); }
        catch (JsonException) { return Reject(); }
        if (inspection?.Hash?.Length != 64 || string.IsNullOrWhiteSpace(inspection.Reason) || inspection.Reason.Length > 1024) return Reject();
        InterruptedAdmission? original;
        try { original = repository!.Interrupted(command.Owner, inspection.Hash); }
        catch (Exception error) when (error is JsonException or KeyNotFoundException or InvalidOperationException)
        { return Reject(); }
        if (original is null) return Reject();

        var operation = original.Operation;
        switch (original.Kind)
        {
            case "OperatorBarcode":
                if (activeOperatorCommands.Contains(original.Id)) return Reject();
                var manual = repository.FindIdentities("manual." + original.Id, "").SingleOrDefault();
                if (manual is not null && (manual.OperatorInput?.CommandId != original.Id || manual.PositionId != original.Owner)) return Reject();
                operation = manual?.Id;
                break;
            case "ArmCameraRead":
                if (readRound is { State: "Preparing" } current && current.Id == original.Id) return Reject();
                break;
            case "SendCameraRound":
                if (operation is null || repository.ReadOperation(operation) is not { Wcs: { } stage } debug ||
                    (debug.DebugRequest?.RoundId ?? debug.OperatorDebugRequest?.RoundId) != original.Owner ||
                    RoundRequestHash(stage.Request) != original.RequestHash || explicitDebugSends.Contains(operation)) return Reject();
                break;
            case "ReconcileReceipt":
                operation = repository.ReceiptById(original.Owner)?.Operation;
                if (operation is null) return Reject();
                break;
            case "PrepareManualRcsRequest":
            case "CloseUnsentDebugRound":
                if (readRound is { State: "Preparing" or "Sending" }) return Reject();
                break;
            default: return Reject();
        }
        if (operation is not null && (sm.Executions.Contains(operation) ||
            operations.TryGetValue(operation, out var owner) && StageRunning(owner))) return Reject();
        Management.PublishAuthorized(grant, authority, () => repository.Commit(null, "InterruptedCommandInspected", Wire.Encode(new
        {
            OriginalCommand = original.Id, original.Hash, original.Kind, original.Owner, original.Sequence,
            Operation = operation, InspectionCommand = command.Id, Actor = grant, inspection.Reason,
            Policy = "Inspection only; no business fact, request or recovery guard is cleared"
        }), command: command, interruptedCommand: (original.Id, original.Hash, original.Sequence)));
        return repository.PriorCommand(command)!;
    }
}
