using Ipc.Application.Contracts;
using Ipc.Platform;

namespace Ipc.Application.ParcelFlow;

public sealed partial class ParcelRepository
{
    // Load() includes archived owners of late receipts. Drive the unique operation
    // lookup from that working set, never from the entire ended-round history.
    internal const string ReleasedRoundsSql = """
        SELECT r.operation FROM json_each($owners) o
        CROSS JOIN sm_parcel_rounds r ON r.operation=o.value
        WHERE r.active=0
        """;

    internal HashSet<string> ReadReleasedPlacements(IReadOnlyCollection<string> owners)
    {
        HashSet<string> ids = new(StringComparer.Ordinal);
        if (owners.Count == 0) return ids;
        using var command = db.CreateCommand();
        command.Parameters.AddWithValue("$owners", Wire.Encode(owners));
        command.CommandText = ReleasedRoundsSql;
        using (var rows = command.ExecuteReader())
            while (rows.Read()) ids.Add(rows.GetString(0));
        if (ids.Count == owners.Count) return ids;

        // Preserve pre-round release evidence for resident operations. Read the
        // audit once for the set, not once for each unmatched owner.
        command.CommandText = """
            SELECT o.id FROM parcel_audit a CROSS JOIN json_each(a.detail,'$.OperationIds') i
            CROSS JOIN parcel_operations o ON o.id=i.value
            WHERE a.event='StationPlacementReleased' AND o.id IN (SELECT value FROM json_each($owners))
            """;
        using (var rows = command.ExecuteReader())
            while (rows.Read()) ids.Add(rows.GetString(0));
        return ids;
    }

    internal bool PlacementWasReleased(string operation)
    {
        using var command = db.CreateCommand();
        command.CommandText = """
            SELECT CASE WHEN EXISTS(SELECT 1 FROM sm_parcel_rounds WHERE operation=$operation AND active=0)
                THEN 1 ELSE EXISTS(SELECT 1 FROM parcel_audit a, json_each(a.detail,'$.OperationIds') i
                                   WHERE a.event='StationPlacementReleased' AND i.value=$operation) END
            """;
        command.Parameters.AddWithValue("$operation", operation);
        return (long)command.ExecuteScalar()! != 0;
    }
}

// Physical confirmation ends current-round ownership; original execution is separate.
public sealed partial class ParcelRuntime
{
    readonly Dictionary<string, DateTimeOffset> confirmedEmptyTrays = [];
    readonly HashSet<string> releasedPlacements = new(StringComparer.Ordinal);
    string? PlacementRemovalOperation(string position, ParcelOperation? latest, ParcelOperation? displayed)
    {
        var round = CurrentRound(position);
        return definition.UsesArrivalRounds && SessionValid && round is not null && !ManagementWorkspaceOpen && !configurationSaving && !stopping.IsCancellationRequested &&
            (round.RequireRemoval || !SmVisualReliable(position)) ? round.Id + ":" + round.Version : null;
    }
    bool ConfirmPlacementRemoval(BusinessCommand command)
    {
        if (!definition.UsesArrivalRounds || string.IsNullOrEmpty(command.Value) || CurrentRound(command.Owner ?? "") is not { } round ||
            PlacementRemovalOperation(round.PositionId, null, null) != command.Value) return false;
        EndSmRound(round, "OperatorConfirmedRemoval", physicallyRemoved: true, command: command); return true;
    }
}
