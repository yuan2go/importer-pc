using System.Diagnostics;
using Ipc.Application.Contracts;
using Ipc.Application.ParcelFlow;
using Ipc.Application.Sportmaster;
using Ipc.Platform;
using Microsoft.Data.Sqlite;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Ipc.Core.Tests;

[TestClass]
public sealed class SqliteHistoryTests
{
    const string OldCommands = "SELECT id FROM parcel_commands WHERE json_extract(receipt,'$.Status')='Pending' ORDER BY rowid DESC LIMIT 32";
    const string OldLoad = "SELECT body,NULL FROM parcel_operations UNION ALL SELECT body,body_hash FROM parcel_archives a WHERE EXISTS(SELECT 1 FROM parcel_receipts r WHERE r.operation=a.id AND r.state IN ('Awaiting','RawDurable'))";
    const string OldReleased = "SELECT DISTINCT o.id FROM parcel_audit a, json_each(a.detail,'$.OperationIds') i JOIN parcel_operations o ON o.id=i.value WHERE a.event='StationPlacementReleased' UNION SELECT operation FROM sm_parcel_rounds WHERE active=0 AND operation IS NOT NULL";
    const string OldEviction = "SELECT id,session,image,size FROM frames WHERE image IS NOT NULL ORDER BY seq LIMIT 1";
    readonly string root = Directory.CreateTempSubdirectory("ipc-history-").FullName;
    readonly SportmasterFlow flow = new();
    // Keep the same plan and equivalence checks in routine CI. Set
    // IPC_SQLITE_HISTORY_BENCHMARK=1 for the 100k-row timed comparison.
    static readonly bool Benchmark = Environment.GetEnvironmentVariable("IPC_SQLITE_HISTORY_BENCHMARK") == "1";
    static int HistoryRows => Benchmark ? 100000 : 10000;
    public TestContext TestContext { get; set; } = null!;

    [TestCleanup]
    public void Cleanup() => Directory.Delete(root, recursive: true);

    SqliteConnection Open(string name = "sportmaster.db")
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(root, name), Mode = SqliteOpenMode.ReadWrite, Pooling = false
        }.ToString());
        db.Open();
        TestContext.WriteLine($"Microsoft.Data.Sqlite {typeof(SqliteConnection).Assembly.GetName().Version}, SQLite {db.ServerVersion}");
        return db;
    }

    static SqliteCommand Command(SqliteConnection db, string sql, params (string Key, object Value)[] args)
    {
        var command = db.CreateCommand();
        command.CommandText = sql;
        foreach (var (key, value) in args) command.Parameters.AddWithValue(key, value);
        return command;
    }

    static void Execute(SqliteConnection db, string sql, params (string Key, object Value)[] args)
    {
        using var command = Command(db, sql, args);
        command.ExecuteNonQuery();
    }

    static string[] Read(SqliteConnection db, string sql, params (string Key, object Value)[] args)
        => ReadColumn(db, sql, 0, args);

    static string[] ReadColumn(SqliteConnection db, string sql, int ordinal, params (string Key, object Value)[] args)
    {
        using var command = Command(db, sql, args);
        using var reader = command.ExecuteReader();
        var values = new List<string>();
        while (reader.Read()) values.Add(reader.GetString(ordinal));
        return values.ToArray();
    }

    string Plan(SqliteConnection db, string sql, params (string Key, object Value)[] args)
    {
        using var command = Command(db, "EXPLAIN QUERY PLAN " + sql, args);
        using var reader = command.ExecuteReader();
        var steps = new List<string>();
        while (reader.Read()) steps.Add(reader.GetString(3));
        var plan = string.Join(" | ", steps);
        TestContext.WriteLine(plan);
        return plan;
    }

    // Warm the page cache. Timing is evidence for a fixed host, never a correctness threshold.
    void Measure<T>(string name, Func<T> run, int iterations = 1)
    {
        if (!Benchmark) return;
        run();
        double[] samples = new double[7];
        for (var i = 0; i < samples.Length; i++)
        {
            var start = Stopwatch.GetTimestamp();
            for (var j = 0; j < iterations; j++) GC.KeepAlive(run());
            samples[i] = Stopwatch.GetElapsedTime(start).TotalMicroseconds / iterations;
        }
        Array.Sort(samples);
        TestContext.WriteLine($"{name}: median {samples[3]:F1} us, range {samples[0]:F1}..{samples[^1]:F1} us");
    }

    [TestMethod]
    [DataRow("none", "0")]
    [DataRow("sparse", "i % 1001 = 1")]
    [DataRow("10%", "i % 10 = 0")]
    [DataRow("100%", "1")]
    [DataRow("oldest", "i <= 1000")]
    public void LatestPendingCommandsPreserveOrder(string distribution, string predicate)
    {
        using var repository = new ParcelRepository(root, flow, CancellationToken.None);
        using var db = Open();
        // Deliberately make the primary-key order differ from admission order.
        Execute(db, $"""
            WITH RECURSIVE n(i) AS (VALUES(1) UNION ALL SELECT i+1 FROM n WHERE i<$rows)
            INSERT INTO parcel_commands
            SELECT printf('%032x',i*7919%100003),'x',
                   json_object('Status',CASE WHEN {predicate} THEN 'Pending' ELSE 'BarcodeResult' END,'Revision',i)
            FROM n
            """, ("$rows", HistoryRows));
        var expected = Read(db, OldCommands);
        CollectionAssert.AreEqual(expected, repository.PendingCommands());
        Plan(db, OldCommands);
        var recent = Plan(db, ParcelRepository.RecentPendingSql);
        StringAssert.Contains(recent, "USING INDEX parcel_commands_pending");
        StringAssert.Contains(recent, "SEARCH parcel_commands USING INTEGER PRIMARY KEY");
        StringAssert.Contains(Plan(db, ParcelRepository.SparsePendingSql), "USING INDEX parcel_commands_pending");
        int iterations = distribution is "10%" or "100%" ? 100 : 1;
        Measure(distribution + " original", () => Read(db, OldCommands), iterations);
        Measure(distribution + " repository", repository.PendingCommands, iterations);
    }

    [TestMethod]
    public void PendingQueriesSeeNewCommitsAcrossProbeThreshold()
    {
        using var repository = new ParcelRepository(root, flow, CancellationToken.None);
        using var db = Open();
        Assert.IsEmpty(repository.PendingCommands());
        Execute(db, """
            WITH RECURSIVE n(i) AS (VALUES(1) UNION ALL SELECT i+1 FROM n WHERE i<129)
            INSERT INTO parcel_commands SELECT i,'x','{"Status":"Pending"}' FROM n
            """);
        CollectionAssert.AreEqual(Read(db, OldCommands), repository.PendingCommands());
        Execute(db, """UPDATE parcel_commands SET receipt='{"Status":"Done"}' WHERE rowid=129""");
        CollectionAssert.AreEqual(Read(db, OldCommands), repository.PendingCommands());
        Execute(db, """UPDATE parcel_commands SET receipt='{"Status":"Done"}'""");
        Assert.IsEmpty(repository.PendingCommands());
    }

    void AddOperation(SqliteConnection db, string id, bool archived)
    {
        var config = flow.InitialConfiguration();
        var op = new ParcelOperation(id, "a" + id, "code", "o" + id, DateTimeOffset.UnixEpoch,
            Wire.Hash(Wire.Encode(config)), config, [], config.Weight, null, ParcelState.WcsUnknown, null, null, null, null);
        var body = Wire.Encode(op);
        if (archived)
            Execute(db, "INSERT INTO parcel_archives VALUES($id,'a'||$id,'o'||$id,$body,$hash,'t')",
                ("$id", id), ("$body", body), ("$hash", Wire.Hash(body)));
        else
            Execute(db, "INSERT INTO parcel_operations VALUES($id,'a'||$id,'o'||$id,$body)", ("$id", id), ("$body", body));
    }

    [TestMethod]
    public void ArchiveRevisionOnlyChangesAfterMembershipCommit()
    {
        using var repo = new ParcelRepository(root, flow, CancellationToken.None);
        using var db = Open();
        AddOperation(db, "recover", false);
        var original = repo.ReadOperation("recover")!;
        var start = repo.ArchiveRevision;
        repo.Archive([original.Id], "Synthetic archive");
        Assert.AreEqual(start + 1, repo.ArchiveRevision);
        repo.Boundary = point =>
        {
            if (point == "BeforeBusinessCommit:Reactivated") throw new IOException("Rollback archive removal");
        };
        Assert.ThrowsExactly<IOException>(() => repo.Commit(original, "Reactivated", "late receipt"));
        Assert.AreEqual(start + 1, repo.ArchiveRevision);
        Assert.AreEqual(1L, repo.ArchivedCount);
        repo.Boundary = null;
        repo.Commit(original, "Reactivated", "late receipt");
        Assert.AreEqual(start + 2, repo.ArchiveRevision);
        Assert.AreEqual(0L, repo.ArchivedCount);
        repo.Archive([original.Id], "Synthetic rearchive");
        // Duplicate retirement fails after the first DELETE, before COMMIT.
        Assert.ThrowsExactly<SqliteException>(() => repo.RetireIncompatibleSmOriginals([original, original]));
        repo.Commit(null, "Unrelated", "must not publish rolled back changes");
        Assert.AreEqual(start + 3, repo.ArchiveRevision);
        Assert.AreEqual(1L, repo.ArchivedCount);
        repo.RetireIncompatibleSmOriginals([original]);
        Assert.AreEqual(start + 4, repo.ArchiveRevision);
        Assert.AreEqual(0L, repo.ArchivedCount);
    }

    [TestMethod]
    public void ProtectedArchivePrefixYieldsToGateBudgetAndKeepsEveryOwner()
    {
        using var repo = new ParcelRepository(root, flow, CancellationToken.None);
        using var db = Open();
        using (var tx = db.BeginTransaction())
        {
            using var insert = db.CreateCommand();
            insert.Transaction = tx;
            insert.CommandText = "INSERT INTO parcel_archives VALUES($id,'a'||$id,'o'||$id,$body,$hash,'t')";
            var config = flow.InitialConfiguration();
            var hash = Wire.Hash(Wire.Encode(config));
            for (var i = 0; i < 1024; i++)
            {
                var id = i.ToString();
                var body = Wire.Encode(new ParcelOperation(id, "a" + id, "code", "o" + id, DateTimeOffset.UnixEpoch,
                    hash, config, [], config.Weight, null, ParcelState.WcsUnknown, null, null, null, null));
                insert.Parameters.Clear();
                insert.Parameters.AddWithValue("$id", id);
                insert.Parameters.AddWithValue("$body", body);
                insert.Parameters.AddWithValue("$hash", Wire.Hash(body));
                insert.ExecuteNonQuery();
            }
            tx.Commit();
        }
        var page = repo.RetentionPage(flow, 14, DateTimeOffset.UtcNow, new(), new(TimeProvider.System, TimeSpan.MaxValue, default), default);
        Assert.AreEqual(RetentionBudget.Candidates, page.Examined);
        Assert.AreEqual((long)RetentionBudget.Candidates, page.Cursor.Archives);
        Assert.IsTrue(page.Cursor.More);
        Assert.AreEqual(0, page.Operations);
        Assert.AreEqual(1024L, repo.ArchivedCount);
    }

    [TestMethod]
    public void ArchiveLoadRetainsLateReceiptsOnceAndChecksOriginalHash()
    {
        using var repository = new ParcelRepository(root, flow, CancellationToken.None);
        using var db = Open();
        AddOperation(db, "live", false);
        AddOperation(db, "old", true);
        AddOperation(db, "late", true);
        AddOperation(db, "raw", true);
        void Check(params string[] ids)
        {
            var actual = repository.Load().Select(o => o.Id).ToArray();
            CollectionAssert.AreEquivalent(ids, actual);
            CollectionAssert.AreEquivalent(Read(db, OldLoad).Select(b => Wire.Decode<ParcelOperation>(b).Id).ToArray(), actual);
        }
        Check("live");
        Execute(db, """
            INSERT INTO parcel_receipts VALUES
            ('r1','old','wcs-slot','q1','Submit','Committed','h'),
            ('r2','late','wcs-slot','q2','Submit','Awaiting',NULL),
            ('r3','late','wcs-slot','q2','Query','RawDurable','h'),
            ('r4','raw','wcs-slot','q3','Submit','RawDurable','h')
            """);
        Check("live", "late", "raw");
        Execute(db, "UPDATE parcel_receipts SET state='NoReply' WHERE operation='late'");
        Check("live", "raw");
        Execute(db, "UPDATE parcel_archives SET body_hash='invalid' WHERE id='raw'");
        Assert.ThrowsExactly<InvalidDataException>(() => repository.Load());
    }

    [TestMethod]
    public void EmptyRecoverySetWithLargeArchive()
    {
        using var repository = new ParcelRepository(root, flow, CancellationToken.None);
        using var db = Open();
        Execute(db, """
            WITH RECURSIVE n(i) AS (VALUES(1) UNION ALL SELECT i+1 FROM n WHERE i<$rows)
            INSERT INTO parcel_archives SELECT printf('%032x',i),i,i,'{}','x','t' FROM n
            """, ("$rows", HistoryRows));
        Assert.IsEmpty(repository.Load());
        Plan(db, OldLoad);
        var plan = Plan(db, ParcelRepository.LoadSql);
        StringAssert.Contains(plan, "parcel_receipts_pending");
        StringAssert.Contains(plan, "SEARCH a USING INDEX");
        Assert.IsFalse(plan.Contains("SCAN a ", StringComparison.Ordinal));
        Measure("archive original", () => Read(db, OldLoad));
        Measure("archive repository", repository.Load);
    }

    [TestMethod]
    public void ReleasedPlacementsOnlyTrackResidentAndPendingOwners()
    {
        using var repository = new ParcelRepository(root, flow, CancellationToken.None);
        using var db = Open();
        AddOperation(db, "resident", false);
        AddOperation(db, "legacy", false);
        AddOperation(db, "active", false);
        AddOperation(db, "late", true);
        AddOperation(db, "historical", true);
        Execute(db, """
            INSERT INTO parcel_receipts VALUES ('receipt','late','wcs-slot','q','Submit','Awaiting',NULL);
            INSERT INTO parcel_audit(at,event,owner,detail)
                VALUES('t','StationPlacementReleased','runtime','{"OperationIds":["legacy","legacy"]}');
            INSERT INTO sm_parcel_rounds VALUES
                ('1','left',0,'resident','t','{}','x'), ('2','left',1,'active','t','{}','x'),
                ('3','left',0,'late','t','{}','x'), ('4','left',0,'historical','t','{}','x');
            WITH RECURSIVE n(i) AS (VALUES(1) UNION ALL SELECT i+1 FROM n WHERE i<$rows)
            INSERT INTO sm_parcel_rounds SELECT printf('%032x',i),'left',0,'retired'||i,'t','{}','x' FROM n
            """, ("$rows", HistoryRows));
        Plan(db, OldReleased);
        var owners = repository.Load().Select(op => op.Id).ToArray();
        var plan = Plan(db, ParcelRepository.ReleasedRoundsSql, ("$owners", Wire.Encode(owners)));
        StringAssert.Contains(plan, "SEARCH r USING INDEX");
        StringAssert.Contains(plan, "(operation=?)");
        Assert.IsEmpty(repository.ReadReleasedPlacements([]));
        Measure("released original", () => Read(db, OldReleased));
        Measure("released repository", () => repository.ReadReleasedPlacements(owners));
        var released = repository.ReadReleasedPlacements(owners);
        Assert.HasCount(3, released);
        CollectionAssert.AreEquivalent(new[] { "resident", "late", "legacy" }, released.ToArray());
        Assert.IsTrue(repository.PlacementWasReleased("historical"));
        Assert.IsFalse(repository.PlacementWasReleased("active"));
        Assert.IsTrue(repository.PlacementWasReleased("legacy"));
        Execute(db, "UPDATE parcel_receipts SET state='Committed' WHERE operation='late'");
        var remaining = repository.Load().Select(op => op.Id).ToArray();
        CollectionAssert.AreEquivalent(new[] { "resident", "legacy" }, repository.ReadReleasedPlacements(remaining).ToArray());
    }

    [TestMethod]
    public void InterruptedRoundImagesCanBeUpdatedBetweenPages()
    {
        using var repository = new ParcelRepository(root, flow, CancellationToken.None);
        using var db = Open();
        var at = DateTimeOffset.UnixEpoch;
        var expected = new List<string>();
        Execute(db, """
            WITH RECURSIVE n(i) AS (VALUES(1) UNION ALL SELECT i+1 FROM n WHERE i<$rows)
            INSERT INTO sm_parcel_rounds SELECT printf('%032x',i),'left',0,NULL,'t','{"OriginalFrame":{"State":"Saved"}}','x' FROM n
            """, ("$rows", HistoryRows));
        using (var transaction = db.BeginTransaction())
        {
            using var insert = Command(db, "INSERT INTO sm_parcel_rounds VALUES($id,'left',0,NULL,'t',$body,$hash)");
            insert.Transaction = transaction;
            for (var i = 0; i < 260; i++)
            {
                var id = Wire.Id();
                var state = i % 2 == 0 ? "Pending" : "Saved";
                if (state == "Pending") expected.Add(id);
                var round = new SmParcelRound(id, "left", 1, Guid.NewGuid(), at, 0, 1000, 1, null, SmRoundState.Ended, [])
                {
                    EndedAt = at, OriginalFrame = new(state, new("left", "epoch", id, id, at), 1, 1, id + ".png", at)
                };
                var body = Wire.Encode(round);
                insert.Parameters.Clear();
                insert.Parameters.AddWithValue("$id", id);
                insert.Parameters.AddWithValue("$body", body);
                insert.Parameters.AddWithValue("$hash", Wire.Hash(body));
                insert.ExecuteNonQuery();
            }
            transaction.Commit();
        }
        const string oldPending = "SELECT body FROM sm_parcel_rounds WHERE json_extract(body,'$.OriginalFrame.State')='Pending' LIMIT 64";
        Plan(db, oldPending);
        StringAssert.Contains(Plan(db, ParcelRepository.PendingImagesSql, ("$first", 1L)), "SEARCH sm_parcel_rounds USING INTEGER PRIMARY KEY");
        var recovered = new List<string>();
        foreach (var round in repository.PendingRoundImages())
        {
            recovered.Add(round.Id);
            repository.Commit(null, "RoundImageInterrupted", round.Id, round: round with
            {
                Version = round.Version + 1, OriginalFrame = round.OriginalFrame! with { State = "Interrupted" }
            });
            if (recovered.Count == 64)
            {
                Measure("image recovery second page original", () => Read(db, oldPending));
                Measure("image recovery second page cursor", () => ReadColumn(db, ParcelRepository.PendingImagesSql, 1, ("$first", HistoryRows + 128L)));
            }
        }
        CollectionAssert.AreEqual(expected, recovered);
        Assert.IsFalse(repository.PendingRoundImages().Any());
    }

    [TestMethod]
    public async Task EvidenceCountsAreScopedToSessionAndReader()
    {
        using var repository = new ParcelRepository(root, flow, CancellationToken.None);
        await using var store = new CameraInspectionStore(root, () => 0);
        using var db = Open("camera-inspection/index.db");
        void Frame(string session, string device, long seq)
        {
            var body = Wire.Encode(new CameraFrameMetadata(Wire.Id(), session, device, "epoch", seq,
                DateTimeOffset.UnixEpoch, 1, 1, [], 0, null, null, null, "sha", false, "test"));
            Execute(db, "INSERT INTO frames(seq,id,session,device,body,body_hash) VALUES($n,$n,$s,$d,$b,$hash)",
                ("$n", seq), ("$s", session), ("$d", device), ("$b", body), ("$hash", Wire.Hash(body)));
        }
        store.Begin("current", new(Wire.Id(), Guid.NewGuid(), 1, CameraInspectionMode.ObserveProduction, "test", new()),
            new(Wire.Id(), DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddHours(1)), DateTimeOffset.UtcNow.AddHours(1), "config");
        Frame("current", "right", 7);
        Frame("prior", "right", 19);
        var template = Wire.Encode(new CameraFrameMetadata("L#", "current", "left", "epoch", 1, DateTimeOffset.UnixEpoch,
            1, 1, [], 0, null, null, null, "sha", false, "test"));
        db.CreateFunction("frame_hash", (string body) => Wire.Hash(body));
        Execute(db, """
            WITH RECURSIVE n(i) AS (VALUES(1) UNION ALL SELECT i+1 FROM n WHERE i<100000)
            INSERT INTO frames(id,session,device,body,body_hash)
            SELECT 'L'||i,'current','left',replace($template,'#',i),frame_hash(replace($template,'#',i)) FROM n
            """, ("$template", template));
        var left = store.Page("current", "left", 0, long.MaxValue, 200);
        Assert.AreEqual(100000L, left.MatchingCount);
        Assert.HasCount(200, left.Rows);
        Assert.IsTrue(left.HasMore);
        var older = store.Page("current", "left", 0, left.Cursor, 200);
        Assert.AreEqual(left.Cursor - 1, older.Rows[0].Sequence);
        Assert.AreEqual(100000L, older.MatchingCount);
        var right = store.Page("current", "right", 0, null, 1);
        Assert.AreEqual(100019L, right.HighWater);
        Assert.AreEqual(7L, right.Rows.Single().Sequence);
        Assert.IsFalse(right.HasMore, "No further right frame in current session");
        Assert.AreEqual(1L, right.MatchingCount);
        Assert.IsFalse(store.Page("current", "right", 0, 7, 1).HasMore);
        var export = await store.ExportAsync("current", Path.Combine(root, "right.zip"), "test",
            (_, _) => Task.FromResult<object?>(null), TestContext.CancellationToken, "right", right.HighWater);
        Assert.AreEqual(right.MatchingCount, export.Frames);
        using var zip = System.IO.Compression.ZipFile.OpenRead(export.Path);
        using var lines = new StreamReader(zip.GetEntry("frames.jsonl")!.Open());
        var record = await lines.ReadLineAsync(TestContext.CancellationToken);
        var exported = Wire.Decode<CameraFrameMetadata>(record!);
        Assert.AreEqual("right", exported.DeviceId);
        Assert.AreEqual("current", exported.SessionId);
        Assert.AreEqual(right.Rows.Single().Id, exported.Id);
        Assert.IsNull(await lines.ReadLineAsync(TestContext.CancellationToken));

        using var business = Open();
        void Scan(long sequence, string reader)
        {
            var observation = new Observation(Wire.Id(), reader, "epoch", Wire.Id(), sequence, Wire.Id(), "Read", ["SAME"], null, DateTimeOffset.UnixEpoch);
            var input = new ParcelInputSnapshot(reader, observation, ParcelInputOutcome.Blocked, "", null, DateTimeOffset.UnixEpoch);
            Execute(business, "INSERT INTO parcel_audit VALUES($n,'t','InputObserved',$reader,$body)",
                ("$n", sequence), ("$reader", reader), ("$body", Wire.Encode(input)));
        }
        Scan(100, "left");
        Scan(112, "right");
        Scan(130, "right");
        repository.Commit(null, "Other", "unrelated");
        var first = repository.CameraBusiness(business.DataSource, "right", 0, long.MaxValue, 1, TestContext.CancellationToken);
        Assert.AreEqual(2L, first.MatchingCount);
        Assert.IsTrue(first.HasMore);
        Assert.AreEqual(130L, first.Rows.Single().Sequence);
        var second = repository.CameraBusiness(business.DataSource, "right", 0, first.Cursor, 1, TestContext.CancellationToken);
        Assert.IsFalse(second.HasMore);
        Assert.AreEqual(112L, second.Rows.Single().Sequence);
        Scan(144, "left");
        var delta = repository.CameraBusiness(business.DataSource, "right", first.HighWater, null, 1, TestContext.CancellationToken);
        Assert.IsEmpty(delta.Rows);
        Assert.AreEqual(2L, delta.MatchingCount);
        Assert.IsFalse(delta.HasMore);
    }

    [TestMethod]
    public async Task EvictionResumesAfterEvictedPrefixAndInterruptedFileCleanup()
    {
        const string database = "camera-inspection/index.db";
        var now = DateTimeOffset.UtcNow;
        var data = new byte[400 * 1024];
        new Random(42).NextBytes(data);
        async Task Add(CameraInspectionStore store, string session, long frame)
        {
            Assert.IsTrue(store.Offer(session, new("left", "epoch", frame, now, 1024, 400, data, [], 0, null, null, null)));
            await store.FlushAsync(TestContext.CancellationToken);
            Assert.IsNull(store.Fault);
        }
        void Begin(CameraInspectionStore store, string session) =>
            store.Begin(session, new(Wire.Id(), Guid.NewGuid(), 1, CameraInspectionMode.Isolated, "test", new(ImageMiB: 1)),
                new(Wire.Id(), now, now.AddHours(1)), now.AddHours(1), "config");

        await using (var empty = new CameraInspectionStore(root, () => 0)) { }
        using var db = Open(database);
        Execute(db, """
            WITH RECURSIVE n(i) AS (VALUES(1) UNION ALL SELECT i+1 FROM n WHERE i<100000)
            INSERT INTO frames(id,session,device,body,body_hash) SELECT i,'old','left','{}','x' FROM n
            """);
        string orphan;
        byte[] original;
        await using (var store = new CameraInspectionStore(root, () => 0))
        {
            Assert.AreEqual(100000L, store.EvictedThrough);
            Begin(store, "s1");
            await Add(store, "s1", 1);
            await Add(store, "s1", 2);
            var first = Read(db, "SELECT image FROM frames WHERE image IS NOT NULL ORDER BY seq").First();
            orphan = Path.Combine(root, "camera-inspection", "images", first);
            original = File.ReadAllBytes(orphan);
            await Add(store, "s1", 3);
            Assert.AreEqual(100001L, store.EvictedThrough);
            Assert.IsFalse(File.Exists(orphan));
            CollectionAssert.AreEqual(new[] { "100002", "100003" }, Read(db, "SELECT CAST(seq AS TEXT) FROM frames WHERE image IS NOT NULL ORDER BY seq"));
            Plan(db, OldEviction);
            var cursor = ("$after", (object)store.EvictedThrough);
            StringAssert.Contains(Plan(db, CameraInspectionStore.OldestImageSql, cursor), "SEARCH frames USING INTEGER PRIMARY KEY");
            CollectionAssert.AreEqual(Read(db, OldEviction), Read(db, CameraInspectionStore.OldestImageSql, cursor));
            Measure("eviction original", () => Read(db, OldEviction));
            Measure("eviction cursor", () => Read(db, CameraInspectionStore.OldestImageSql, cursor));
        }
        // The durable state after a crash between clearing the DB reference and deleting the file.
        File.WriteAllBytes(orphan, original);
        await using var reopened = new CameraInspectionStore(root, () => 0);
        Assert.AreEqual(100001L, reopened.EvictedThrough);
        Assert.IsFalse(File.Exists(orphan));
        Begin(reopened, "s2");
        await Add(reopened, "s2", 4);
        Assert.AreEqual(100002L, reopened.EvictedThrough);
        CollectionAssert.AreEqual(new[] { "100003", "100004" }, Read(db, "SELECT CAST(seq AS TEXT) FROM frames WHERE image IS NOT NULL ORDER BY seq"));
        Assert.AreEqual("2", Read(db, "SELECT CAST(evicted AS TEXT) FROM sessions WHERE id='s1'").Single());

        // Fail the second statement of eviction. Both the image and the in-memory
        // lower bound must remain at their last committed positions.
        Execute(db, """
            CREATE TRIGGER fail_eviction BEFORE UPDATE OF evicted ON sessions
            BEGIN SELECT RAISE(ABORT,'eviction rollback'); END;
            """);
        Assert.IsTrue(reopened.Offer("s2", new("left", "epoch", 5, now, 1024, 400, data, [], 0, null, null, null)));
        await reopened.FlushAsync(TestContext.CancellationToken);
        Assert.IsNotNull(reopened.Fault);
        Assert.AreEqual(100002L, reopened.EvictedThrough);
        Assert.AreEqual("100003", Read(db, "SELECT CAST(min(seq) AS TEXT) FROM frames WHERE image IS NOT NULL").Single());
        Execute(db, "DROP TRIGGER fail_eviction");
        await reopened.RetryAfterFailureAsync(TestContext.CancellationToken);
        Begin(reopened, "s3");
        await Add(reopened, "s3", 6);
        Assert.AreEqual(100004L, reopened.EvictedThrough);
    }
}
