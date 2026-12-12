using Ipc.Application.Contracts;
using Ipc.Platform;
using Microsoft.Data.Sqlite;

namespace Ipc.Application.ParcelFlow;

public sealed partial class ParcelRuntime : IParcelProductionFacts
{
    public ProductionCursor ProductionHead => repository?.ProductionHead ?? new(0, 0);

    public Task<ProductionPage> ReadProductionAsync(long openedAfter, long after, ProductionCursor through, CancellationToken token) =>
        OwnedRead(t => repository!.ReadProductionAsync(openedAfter, after, through, t), token);
}

public sealed partial class ParcelRepository : IParcelProductionFacts
{
    ProductionCursor productionHead = new(0, 0);
    public ProductionCursor ProductionHead => Volatile.Read(ref productionHead);

    string productionFile = "";
    void InitializeProductionHead()
    {
        productionFile = db.DataSource;
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT coalesce((SELECT seq FROM sqlite_sequence WHERE name='parcel_history_index'),0),
                   coalesce((SELECT seq FROM sqlite_sequence WHERE name='parcel_audit'),0)
            """;
        using var r = cmd.ExecuteReader();
        r.Read();
        productionHead = new(r.GetInt64(0), r.GetInt64(1));
    }

    public Task<ProductionPage> ReadProductionAsync(long openedAfter, long after, ProductionCursor through, CancellationToken token)
    {
        return Task.Run(() =>
        {
            token.ThrowIfCancellationRequested();
            using var read = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = productionFile, Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 5 }.ToString());
            read.Open();
            using var tx = read.BeginTransaction(deferred: true);
            using var c = read.CreateCommand();
            c.Transaction = tx;
            // Bound the *audit slice* before looking up owners. Even pages containing
            // only unrelated events advance. Archives and live rows share the same id.
            c.CommandText = """
                SELECT a.seq,h.id FROM parcel_audit a
                LEFT JOIN parcel_history_index h ON h.id=a.owner AND h.seq>$opened AND h.seq<=$last
                WHERE a.seq>$after AND a.seq<=$through ORDER BY a.seq LIMIT 128
                """;
            c.Parameters.AddWithValue("$opened", openedAfter);
            c.Parameters.AddWithValue("$last", through.Admission);
            c.Parameters.AddWithValue("$after", after);
            c.Parameters.AddWithValue("$through", through.Change);
            var cursor = after;
            HashSet<string> owners = new(StringComparer.Ordinal);
            var scanned = 0;
            using (var rows = c.ExecuteReader())
                while (rows.Read())
                {
                    cursor = rows.GetInt64(0);
                    scanned++;
                    if (!rows.IsDBNull(1)) owners.Add(rows.GetString(1));
                }
            List<ProductionResult> results = [];
            foreach (var owner in owners)
            {
                token.ThrowIfCancellationRequested();
                var op = ReadOperation(read, owner, tx);
                if (op is null || op.PositionId is null || storageFlow?.ProjectStationOperationFacts(op) is not { } fact ||
                    op.State is not (ParcelState.SlotResolved or ParcelState.WcsRejected or ParcelState.WcsUnknown or ParcelState.UnpackRequired) ||
                    op.State == ParcelState.SlotResolved && fact.Stage.State != StageState.Accepted) continue;
                results.Add(new(op.Id, op.PositionId, op.ParcelCode, op.Slot, op.ObservedAt, op.State));
            }
            return new ProductionPage(scanned < 128 ? through.Change : cursor, results.ToArray());
        }, token);
    }
}
