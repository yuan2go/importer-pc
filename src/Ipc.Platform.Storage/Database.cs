using Microsoft.Data.Sqlite;
namespace Ipc.Platform.Storage;

public static class Database
{
    public static SqliteConnection Open(string path, bool create = true) => Open(path, create, CancellationToken.None);
    public static SqliteConnection Open(string path, bool create, CancellationToken cancellationToken)
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = create ? SqliteOpenMode.ReadWriteCreate : SqliteOpenMode.ReadWrite,
            Pooling = false,
            DefaultTimeout = 5,
            ForeignKeys = true
        }.ToString());
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            db.Open();
            if (cancellationToken.CanBeCanceled)
                SQLitePCL.raw.sqlite3_progress_handler(db.Handle, 1000, _ => cancellationToken.IsCancellationRequested ? 1 : 0, null);
            Execute(db, null, "PRAGMA journal_mode=WAL; PRAGMA synchronous=FULL; PRAGMA busy_timeout=5000; PRAGMA foreign_keys=ON;");
            cancellationToken.ThrowIfCancellationRequested();
            return db;
        }
        catch { db.Dispose(); throw; }
    }
    public static string BaselineHash(string sql) => Wire.Hash(sql.Replace("\r\n", "\n", StringComparison.Ordinal));
    // Called only for a new database after the owner has rejected existing non-current formats.
    public static void CreateBaseline(SqliteConnection db, string application, int version, string sql)
    {
        using var tx = db.BeginTransaction();
        Execute(db, tx, "CREATE TABLE platform_migrations(application TEXT NOT NULL,version INTEGER NOT NULL,sha TEXT NOT NULL,PRIMARY KEY(application,version));");
        Execute(db, tx, sql);
        using var command = db.CreateCommand(); command.Transaction = tx;
        command.CommandText = "INSERT INTO platform_migrations VALUES($app,$version,$sha)";
        command.Parameters.AddWithValue("$app", application); command.Parameters.AddWithValue("$version", version);
        command.Parameters.AddWithValue("$sha", BaselineHash(sql)); command.ExecuteNonQuery();
        tx.Commit();
    }
    public static void Execute(SqliteConnection db, SqliteTransaction? tx, string sql)
    { using var command = db.CreateCommand(); command.Transaction = tx; command.CommandText = sql; command.ExecuteNonQuery(); }
}
