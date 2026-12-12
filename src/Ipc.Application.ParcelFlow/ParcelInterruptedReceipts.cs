using System.Text;
using System.Text.Json;
using Ipc.Application.Contracts;
using Ipc.Platform;

namespace Ipc.Application.ParcelFlow;

public sealed partial class ParcelRepository
{
    // Quarantine in place. Never pick a winner among different originals, and
    // never let PendingReceipts consume a disputed, not-yet-hashed final file.
    readonly HashSet<string> quarantinedRaw = new(StringComparer.Ordinal);
    internal IEnumerable<string> QuarantinedRaw => quarantinedRaw;
    static bool IsWireId(string value) => Guid.TryParseExact(value, "N", out var id) && value == id.ToString("N");

    internal static bool OriginalSubmit(ParcelReceiptResponsibility row, ParcelOperation op)
    {
        if (row is not { Stage: "wcs-slot", Source: "Submit", State: "Awaiting", RawHash: null } ||
            op.Wcs is not { Attempts: 1, State: StageState.Dispatching or StageState.Unknown, Request: var request, Replies.Length: 0 } ||
            op.PositionId is null || row.Operation != op.Id || row.Request != request.Id || row.Stage != request.Stage ||
            request.OperationId != op.Id || request.AdmissionId != op.AdmissionId ||
            request.ApplicationId != op.FrozenConfiguration.ApplicationId || request.ConfigurationHash != op.ConfigurationHash ||
            op.ConfigurationHash != Wire.Hash(Wire.Encode(op.FrozenConfiguration)) ||
            Wire.Encode(request.Binding) != Wire.Encode(op.FrozenConfiguration.Wcs) ||
            op.ImplementationHashes.GetValueOrDefault(request.Binding.InstanceId) != request.ImplementationHash ||
            Wire.Hash(request.Payload) != request.PayloadHash ||
            request.IntegrationRequest is not { RequestId: > 0, ContentType: "application/json" } wire ||
            Wire.Hash(wire.Body) != wire.BodyHash) return false;
        var payload = Wire.Decode<ParcelPayload>(request.Payload);
        return payload.PositionId == op.PositionId && payload.AdmissionId == op.AdmissionId && payload.ParcelCode == op.ParcelCode;
    }

    void InspectInterruptedRaw(ParcelReceiptResponsibility row, List<string> files, IParcelCapabilityFactory? recovery)
    {
        var final = Path.Combine(rawRoot, row.Id + ".json");
        if (recovery is null || ReadOperation(row.Operation) is not { } op || !OriginalSubmit(row, op))
        {
            quarantinedRaw.Add(row.Id);
            return;
        }

        RecoveryFiles.RequireOrdinaryAncestors(final);
        var request = op.Wcs!.Request;
        using var input = new FileStream(files[0], FileMode.Open, FileAccess.ReadWrite, FileShare.Delete);
        // Bound an unpublished envelope before allocation. The built-in port
        // limits HTTP to 256 KiB, with base64 and decoded result fields in JSON.
        if (input.Length is <= 0 or > 4 * 1024 * 1024) { quarantinedRaw.Add(row.Id); return; }
        var bytes = new byte[input.Length];
        input.ReadExactly(bytes);
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
        if (files.Skip(1).Any(f => Wire.FileHash(f, maintenanceCancellation) != hash) ||
            File.Exists(final) && Wire.FileHash(final, maintenanceCancellation) != hash ||
            !MatchesInterruptedRaw(Encoding.UTF8.GetString(bytes), hash, request, recovery))
        {
            quarantinedRaw.Add(row.Id);
            return;
        }

        if (File.Exists(final)) return;
        // A crash before the original Flush(true) may still leave complete bytes.
        // A second interruption after Move uses the ordinary pre-T3 recovery path.
        input.Flush(true);
        File.Move(files[0], final, overwrite: false);
    }

    bool MatchesInterruptedRaw(string text, string hash, FrozenRequest request, IParcelCapabilityFactory recovery)
    {
        try
        {
            var reply = Wire.Decode<StageReply>(text);
            return Wire.Hash(Wire.Encode(reply)) == hash && IsWireId(reply.Id) && !string.IsNullOrWhiteSpace(reply.Evidence) &&
                reply.RequestId == request.Id && reply.PayloadHash == request.PayloadHash &&
                ParcelReceiptChronology.Valid(request, reply, DateTimeOffset.UtcNow) &&
                (OriginalReplyHash(request.Id, reply.Id) is not { } prior || prior == hash) &&
                recovery.MatchesOriginalResponse(request, reply);
        }
        catch (Exception error) when (error is JsonException or InvalidDataException or FormatException or
            InvalidOperationException or KeyNotFoundException or OverflowException or ArgumentException)
        {
            return false; // only untrusted envelope/protocol data, never storage failures
        }
    }
}
