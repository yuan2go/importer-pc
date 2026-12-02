using System.Reflection;
using Ipc.Application.ParcelFlow;
using Ipc.Platform;
using Microsoft.Data.Sqlite;

static class StorageBaseline
{
    static void Check(bool ok, string reason)
    { if (!ok) throw new InvalidDataException(reason); Console.WriteLine("PASS BASELINE " + reason); }
    public static async Task Run(string workspace, string root)
    {
        await CurrentStorageChecks.Run(workspace, root);
        var parcelRoot = Path.Combine(root, "baseline-parcel");
        var applicationId = new Ipc.Application.Sportmaster.SportmasterFlow().Id;
        var parcelName = applicationId + ".db";
        var parcelFile = Path.Combine(parcelRoot, parcelName);
        using (var parcel = new ParcelRepository(parcelRoot, applicationId))
        {
            var db = (SqliteConnection)typeof(ParcelRepository).GetField("db", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(parcel)!;
            using var c = db.CreateCommand();
            c.CommandText = "PRAGMA journal_mode";
            Check((string?)c.ExecuteScalar() == "wal", "ParcelRepository uses WAL");
            c.CommandText = "PRAGMA synchronous";
            Check(Convert.ToInt32(c.ExecuteScalar()) == 2, "ParcelRepository uses synchronous=FULL");
            c.CommandText = "SELECT count(*) FROM platform_migrations WHERE version=$current";
            c.Parameters.AddWithValue("$current", ParcelRepository.CurrentStorageVersion);
            Check(Convert.ToInt32(c.ExecuteScalar()) == 1, "Parcel has exactly one current baseline identity");
            c.CommandText = "SELECT count(*) FROM platform_migrations";
            Check(Convert.ToInt32(c.ExecuteScalar()) == 1, "Parcel contains no historical migration entries");
        }
        Check(ParcelRepository.ReadStorageVersion(parcelFile, applicationId) == ParcelRepository.CurrentStorageVersion, "current readers accept a fresh DB14");
        var analyzed = Path.Combine(root, "analyzed-current.db"); File.Copy(parcelFile, analyzed);
        using (var db = new SqliteConnection("Data Source=" + analyzed + ";Pooling=False"))
        { db.Open(); using var c = db.CreateCommand(); c.CommandText = "ANALYZE;"; c.ExecuteNonQuery(); }
        Check(ParcelRepository.ReadStorageVersion(analyzed, applicationId) == ParcelRepository.CurrentStorageVersion, "SQLite-owned optimizer tables remain valid in the current schema");
        foreach (var unexpected in new[] { "unexpected_payload", "sqliteX_payload" })
        {
            var file = Path.Combine(root, unexpected + ".db"); File.Copy(analyzed, file);
            using (var db = new SqliteConnection("Data Source=" + file + ";Pooling=False"))
            { db.Open(); using var c = db.CreateCommand(); c.CommandText = "CREATE TABLE " + unexpected + "(id TEXT);"; c.ExecuteNonQuery(); }
            var hash = Wire.FileHash(file);
            try { ParcelRepository.ReadStorageVersion(file, applicationId); throw new Exception("Unexpected schema accepted"); }
            catch (InvalidDataException) { Check(Wire.FileHash(file) == hash, "current schema refuses unknown and SQLite-lookalike objects without changing bytes: " + unexpected); }
        }
        // A malformed version ledger must also be rejected read-only.
        {
            var directory = Path.Combine(root, "malformed-parcel-identity"); Directory.CreateDirectory(directory);
            var file = Path.Combine(directory, parcelName);
            File.Copy(parcelFile, file);
            using (var db = new SqliteConnection("Data Source=" + file + ";Pooling=False"))
            {
                db.Open(); using var c = db.CreateCommand();
                c.CommandText = "DROP TABLE platform_migrations; CREATE TABLE platform_migrations(unrecognized TEXT);";
                c.ExecuteNonQuery();
            }
            var hash = Wire.FileHash(file);
            try
            {
                using var denied = new ParcelRepository(directory, applicationId);
                throw new Exception("Malformed format identity accepted");
            }
            catch (InvalidDataException error)
            {
                Check(error.Message.Contains("请使用匹配版本", StringComparison.Ordinal) && Wire.FileHash(file) == hash,
                    "malformed Parcel identity gives version guidance and leaves the database bytes unchanged");
            }
        }
        var brokenRoot = Path.Combine(root, "missing-index"); Directory.CreateDirectory(brokenRoot);
        var broken = Path.Combine(brokenRoot, parcelName); File.Copy(parcelFile, broken);
        using (var db = new SqliteConnection("Data Source=" + broken + ";Pooling=False"))
        { db.Open(); using var c = db.CreateCommand(); c.CommandText = "DROP TABLE parcel_reply_identities"; c.ExecuteNonQuery(); }
        var before = Wire.FileHash(broken);
        try { using var denied = new ParcelRepository(brokenRoot, applicationId); throw new Exception("Missing identity table accepted"); }
        // Current DB14 verifies the complete schema before the old, narrower
        // reply-identity check. Keep typed rejection and byte/no-directory guards;
        // a historical diagnostic phrase is not the storage safety contract.
        catch (InvalidDataException)
        { Check(Wire.FileHash(broken) == before && !Directory.Exists(Path.Combine(brokenRoot, "receipts")), "missing identity table refuses without database writes or receipt directories"); }
    }
}
