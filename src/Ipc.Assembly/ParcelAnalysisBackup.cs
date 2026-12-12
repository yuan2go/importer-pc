using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using Ipc.Application.Contracts;
using Ipc.Application.ParcelFlow;
using Ipc.Platform;
using Microsoft.Data.Sqlite;

namespace Ipc.Assembly;

// Offline reader for previously completed sets. Never open a writable
// ParcelRepository, acquire a station lease, checkpoint or repair evidence.
internal static class ParcelAnalysisBackup
{
    sealed record Manifest(string Application, string Database, string DatabaseHash,
        Dictionary<string, string> Files, DateTimeOffset At, string Recovery);

    internal static object Verify(string file, FlowDefinition flow, CancellationToken token)
    {
        var database = Path.GetFullPath(file);
        RecoveryFiles.RequireOrdinaryAncestors(database);
        RequireOffline(database);
        using var hold = File.OpenRead(database);
        var root = database + ".recovery";
        var marker = RecoveryFiles.Resolve(root, "COMPLETED.json");
        using var completion = File.OpenRead(marker);
        if (completion.Length > RecoveryFiles.MaximumManifestBytes) throw new InvalidDataException("Manifest quota exceeded");
        var json = File.ReadAllText(marker);
        using var document = JsonDocument.Parse(json);
        var header = document.RootElement;
        if (header.ValueKind != JsonValueKind.Object ||
            header.EnumerateObject().Select(p => p.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != header.EnumerateObject().Count() ||
            !header.TryGetProperty("Files", out var files) || files.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("Malformed completion manifest");
        // Check names before the dictionary decoder can collapse duplicate keys.
        RecoveryFiles.ValidateNames(root, files.EnumerateObject().Select(p => p.Name), token);
        var manifest = Wire.Decode<Manifest>(json);
        if (manifest.Application != flow.Id || manifest.Database != Path.GetFileName(database) ||
            manifest.At == default || string.IsNullOrWhiteSpace(manifest.Recovery) ||
            manifest.DatabaseHash != Wire.FileHash(database, token) || !manifest.Files.ContainsKey("configuration.json"))
            throw new InvalidDataException("Incomplete or changed database identity or hash");
        var actual = RecoveryFiles.Inventory(root, token);
        if (actual.Count != manifest.Files.Count || actual.Any(p => manifest.Files.GetValueOrDefault(p.Key) != p.Value))
            throw new InvalidDataException("Original file inventory or SHA-256 differs");

        var config = ConfigurationRevisions<ParcelConfiguration>.ReadCurrentEnvelope(
            File.ReadAllText(RecoveryFiles.Resolve(root, "configuration.json")));
        var effective = config.Effective;
        if (effective.ApplicationId != flow.Id || flow.Validate(effective).Length != 0 ||
            config.Pending is { } pending && (pending.ApplicationId != flow.Id || pending.Mode != effective.Mode ||
                pending.StationId != effective.StationId || flow.Validate(pending).Length != 0))
            throw new InvalidDataException("Configuration identity or format differs");
        var version = ParcelRepository.ReadStorageVersion(database, flow, immutable: true);
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = new Uri(database).AbsoluteUri + "?immutable=1", Mode = SqliteOpenMode.ReadOnly, Pooling = false
        }.ToString());
        db.Open();
        SQLitePCL.raw.sqlite3_progress_handler(db.Handle, 1000, _ => token.IsCancellationRequested ? 1 : 0, null);
        using var command = db.CreateCommand();
        command.CommandText = "PRAGMA integrity_check";
        using (var rows = command.ExecuteReader())
            if (!rows.Read() || rows.GetString(0) != "ok" || rows.Read()) throw new InvalidDataException("SQLite integrity_check failed");
        VerifyOriginals(command, root, actual, token);
        RequireOffline(database);
        var source = Source(typeof(ParcelCli).Assembly);
        if (Source(typeof(ParcelRepository).Assembly) != source || Source(flow.GetType().Assembly) != source ||
            Source(typeof(Wire).Assembly) != source || Source(typeof(ParcelConfiguration).Assembly) != source)
            throw new InvalidDataException("Verifier assemblies have different source revisions");
        return new
        {
            Status = "BackupVerified", Application = flow.Id, Station = effective.StationId, effective.Mode,
            DatabaseVersion = version, DatabaseSha256 = manifest.DatabaseHash, ManifestSha256 = Wire.FileHash(marker, token),
            MinimumFreeBytes = effective.Retention?.MinimumFreeBytes ?? 67108864, SourceCommit = source,
            VerifierSha256 = Wire.FileHash(typeof(ParcelCli).Assembly.Location, token)
        };
    }

    static string Source(System.Reflection.Assembly assembly)
    {
        var source = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+').Last();
        return source?.Length == 40 && source.All(char.IsAsciiHexDigit) ? source.ToLowerInvariant() :
            throw new InvalidDataException("Missing verifier SourceCommit");
    }

    static void RequireOffline(string database)
    {
        foreach (var path in new[] { database + "-wal", database + "-shm", database + "-journal",
            database + ".deleting.json", Path.Combine(Path.GetDirectoryName(database)!, "DELIVERY-INCOMPLETE.json") })
        {
            RecoveryFiles.RequireOrdinaryAncestors(path);
            if (Path.Exists(path)) throw new InvalidDataException("Active or incomplete evidence set: " + Path.GetFileName(path));
        }
    }

    static void VerifyOriginals(SqliteCommand command, string root, Dictionary<string, string> files, CancellationToken token)
    {
        // A manifest cannot establish completeness on its own. Also walk the DB
        // owners, including archived raw bytes and original images outside the sample.
        command.CommandText = """
            SELECT r.id,r.state,r.raw_hash,a.body,a.raw_hash FROM parcel_receipts r
            LEFT JOIN parcel_archived_receipts a ON a.id=r.id
            """;
        var remaining = files.Keys.Where(n => n.StartsWith("receipts/", StringComparison.Ordinal)).ToHashSet(StringComparer.Ordinal);
        using (var rows = command.ExecuteReader())
            while (rows.Read())
            {
                token.ThrowIfCancellationRequested();
                var id = rows.GetString(0);
                var name = "receipts/" + id + ".json";
                var present = remaining.Remove(name);
                if (rows.GetString(1) == "NoReply" && rows.IsDBNull(2) && !present && rows.IsDBNull(3)) continue;
                if (!Guid.TryParseExact(id, "N", out _) || rows.GetString(1) is not ("Committed" or "RawDurable") ||
                    rows.IsDBNull(2) || !present && rows.IsDBNull(3) || present && files[name] != rows.GetString(2))
                    throw new InvalidDataException("Missing or inconsistent original receipt: " + id);
                if (rows.IsDBNull(3)) continue;
                using var raw = rows.GetStream(3);
                if (rows.IsDBNull(4) || rows.GetString(4) != rows.GetString(2) ||
                    Convert.ToHexString(SHA256.HashData(raw)) != rows.GetString(2))
                    throw new InvalidDataException("Archived receipt hash differs: " + id);
            }
        if (remaining.Count != 0) throw new InvalidDataException("Unowned or interrupted receipt files");

        void Frame(string expected, OriginalFrameArchive frame)
        {
            if (frame.RelativeFile != expected || !files.TryGetValue(expected, out var hash) ||
                hash != frame.FileSha256 || new FileInfo(RecoveryFiles.Resolve(root, expected)).Length != frame.Length)
                throw new InvalidDataException("Original frame missing or changed");
        }
        command.CommandText = "SELECT body FROM sm_parcel_rounds WHERE json_extract(body,'$.OriginalFrame.State')='Saved'";
        using (var rows = command.ExecuteReader())
            while (rows.Read())
            {
                var round = Wire.Decode<SmParcelRound>(rows.GetString(0));
                Frame("images/original-frames/round." + round.Id + ".png", round.OriginalFrame!);
            }
        command.CommandText = "SELECT id,body,NULL FROM parcel_operations UNION ALL SELECT id,body,body_hash FROM parcel_archives";
        using var owners = command.ExecuteReader();
        while (owners.Read())
        {
            token.ThrowIfCancellationRequested();
            var body = owners.GetString(1);
            var op = Wire.Decode<ParcelOperation>(body);
            if (op.Id != owners.GetString(0) || !owners.IsDBNull(2) && Wire.Hash(body) != owners.GetString(2) ||
                op.ConfigurationHash != Wire.Hash(Wire.Encode(op.FrozenConfiguration)))
                throw new InvalidDataException("Original operation or configuration hash differs");
            if (op.Image is { } image && !op.ImageReleased) ParcelRuntime.ValidateBackupImage(root, op, image, token);
            if (op.OriginalFrame is { State: "Saved" } frame) Frame("images/original-frames/" + op.Id + ".png", frame);
        }
    }
}
