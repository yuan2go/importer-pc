using Ipc.Application.Contracts;
using Ipc.Application.ParcelFlow;
using Ipc.Application.Sportmaster;
using Ipc.Assembly;
using Ipc.Platform;
using Microsoft.Data.Sqlite;
using System.Diagnostics;

static partial class StabilityRemediation
{
    internal static async Task BoundedRetention(string workspace, string root)
    {
        var config = Config(workspace) with
        {
            Retention = new(200, 67108864, HistoryDays: 14),
            OperationsPolicy = StationShiftSchedule.Default with { TimeZoneId = "Pacific Standard Time", AutomaticHistoryCleanup = true, CleanupHour = 0 }
        };
        var launch = Launch(root, config);
        var directory = DirectoryFor(launch, config);
        var database = Path.Combine(directory, "sportmaster.db");
        var flow = new SportmasterFlow();
        var baseline = DateTimeOffset.UtcNow;
        var clock = new ManualTimeProvider { Utc = baseline };
        ParcelRuntime Open() => new(launch, flow, new CommercialProductization.SyntheticFactory(launch))
        { CleanupClock = clock, RuntimeIdentityPreflight = () => { if (config.Mode != RunMode.Simulation) throw new InvalidOperationException(); } };
        ParcelOperation[] originals;
        await using (var app = Open())
        {
            await app.StartAsync(default);
            await ManagementModeFixture.Authorize(app);
            await CameraRoundHarness.Until(async () => (await app.ReadCleanupStatusAsync()).LastCompleted == baseline);
            for (var index = 0; index < 2; index++)
            {
                await SmRoundFixture.NextVehicleAsync(app, "left");
                var admission = $"cleanup-{index}";
                Check(app.EmitReferenceAt("left", admission, "000" + index, Wire.Id()), "retention source accepted");
                await CameraRoundHarness.Until(async () => (await app.SnapshotAsync()).Operations.Any(o => o.AdmissionId == admission && o.State == ParcelState.SlotResolved));
            }
            await SmRoundFixture.NextVehicleAsync(app, "left");
            originals = (await app.SnapshotAsync()).Operations;
        }
        using (var repo = new ParcelRepository(directory, config.ApplicationId))
            repo.Archive(originals.Select(o => o.Id).ToArray(), "Synthetic expired details");
        var images = Directory.CreateDirectory(Path.Combine(directory, "images", "original-frames"));
        var picture = Path.Combine(images.FullName, originals[0].Id + ".png");
        File.WriteAllBytes(picture, [1, 2, 3]);
        async Task RetentionAcrossRebootWithClockJump(int shift)
        {
            clock.Utc = baseline.AddDays(shift);
            await using var live = Open();
            await live.StartAsync(default);
            await ManagementModeFixture.Authorize(live);
            await CameraRoundHarness.Until(async () => (await live.ReadCleanupStatusAsync()).State == "等待系统时钟稳定");
            await SmRoundFixture.NextVehicleAsync(live, "left");
            var admission = $"jump-{shift}";
            Check(live.EmitReferenceAt("left", admission, "4444", Wire.Id()), "delivery during clock quarantine");
            await CameraRoundHarness.Until(async () => (await live.SnapshotAsync()).Operations.Any(o => o.AdmissionId == admission && o.State == ParcelState.SlotResolved));
            Check(File.ReadAllBytes(picture).SequenceEqual(new byte[] { 1, 2, 3 }) &&
                Scalar(database, "SELECT count(*) FROM parcel_archives") == 2 &&
                Scalar(database, "SELECT count(*) FROM parcel_retired_operations") == 0,
                $"RetentionAcrossRebootWithClockJump UTC {shift:+0;-0} days preserves details and images without stopping delivery");
            await SmRoundFixture.NextVehicleAsync(live, "left");
        }
        await RetentionAcrossRebootWithClockJump(30);
        await RetentionAcrossRebootWithClockJump(-1);

        // The local spring transition skips an hour. Exactly two minutes pass in UTC.
        var spring = new DateTimeOffset(2026, 3, 8, 9, 59, 0, TimeSpan.Zero);
        using (var repo = new ParcelRepository(directory, config.ApplicationId))
        {
            Check(repo.ReadRetentionCheckpoint() is { Suspended: true } prior && prior.TrustedUtc == baseline,
                "a second reboot cannot bless a suspect clock");
            repo.SaveRetentionCheckpoint(new(spring, null, spring, false), 14);
        }
        clock.Utc = spring.AddMinutes(2);
        await using (var live = Open())
        {
            await live.StartAsync(default);
            await ManagementModeFixture.Authorize(live);
            await CameraRoundHarness.Until(async () => (await live.ReadCleanupStatusAsync()).LastCompleted == spring);
            Check((await live.ReadCleanupStatusAsync()).NextCheck == spring.AddDays(1),
                "RetentionAcrossRebootWithClockJump Pacific DST transition uses UTC elapsed time");
        }
        await ArchiveCountAfterRetentionWithoutRestart();
        RetentionWithMillionRowsAndProtectedPrefix(directory, database, flow, originals[0].RoundId!);

        async Task ArchiveCountAfterRetentionWithoutRestart()
        {
            clock.Utc = baseline.AddDays(15);
            using (var repo = new ParcelRepository(directory, config.ApplicationId))
                repo.SaveRetentionCheckpoint(new(clock.Utc, null, null, false), 14);
            await using var live = Open();
            var rolledBack = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            live.Boundary = point =>
            {
                if (point != "BeforeRetentionCommit") return;
                rolledBack.TrySetResult();
                throw new IOException("Synthetic expiry rollback");
            };
            await live.StartAsync(default);
            await ManagementModeFixture.Authorize(live);
            await rolledBack.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var before = await live.SnapshotAsync();
            var total = Scalar(database, "SELECT count(*) FROM parcel_archives");
            Check(total >= 2 && before.Capacity!.Archived == total && File.Exists(picture),
                "ArchiveCountAfterRetentionWithoutRestart rollback keeps count, originals and files");

            var committed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            live.Boundary = point =>
            {
                if (point == "ArchiveCountReading") reading.TrySetResult();
                if (point == "AfterRetentionCommit" && committed.TrySetResult())
                    resume.Task.WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
            };
            var retry = TimeSpan.FromMinutes(16);
            clock.Elapse(retry);
            clock.Utc += retry;
            await committed.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var snapshot = live.SnapshotAsync();
            try { await reading.Task.WaitAsync(TimeSpan.FromSeconds(10)); }
            finally { resume.TrySetResult(); }
            var after = await snapshot;
            live.Boundary = null;
            var actual = Scalar(database, "SELECT count(*) FROM parcel_archives");
            Check(after.Capacity!.Archived == actual && actual < total,
                $"ArchiveCountAfterRetentionWithoutRestart interleaved cache={after.Capacity!.Archived} actual={actual}");
            await CameraRoundHarness.Until(async () => (await live.ReadCleanupStatusAsync()).LastCompleted is not null);
            Check(!File.Exists(picture), "retired image follows committed archive removal");
        }
    }

    static void RetentionWithMillionRowsAndProtectedPrefix(string directory, string database, SportmasterFlow flow, string original)
    {
        var prefix = Environment.GetEnvironmentVariable("IPC_RETENTION_MILLION") == "1" ? 1_000_000 : 4096;
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = database, Pooling = false }.ToString());
        db.Open();
        var now = DateTimeOffset.UtcNow;
        using (var seed = db.CreateCommand())
        {
            seed.CommandText = """
                WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM n WHERE i<$count+300)
                INSERT INTO parcel_ingress(id,position,received_at,state,body,body_hash,session,completed_at)
                SELECT 'input-'||i,'left','2000-01-01',CASE WHEN i<=$count THEN 'Interrupted' ELSE 'Processed' END,
                    '{}',$hash,'test','2000-01-01' FROM n;
                """;
            seed.Parameters.AddWithValue("$count", prefix);
            seed.Parameters.AddWithValue("$hash", Wire.Hash("{}"));
            seed.ExecuteNonQuery();
        }
        var images = Path.Combine(directory, "images", "original-frames");
        for (var i = 0; i < 150; i++) File.WriteAllBytes(Path.Combine(images, Wire.Id() + ".png"), [1]);
        RetentionCursor cursor;
        using (var first = new ParcelRepository(directory, flow.Id))
        {
            var template = first.Round(original)!;
            for (var i = 0; i < 260; i++)
            {
                var round = template with
                {
                    Id = Wire.Id(), OperationId = null, Version = 1, EndedAt = now.AddDays(-16),
                    Observation = new(Wire.Id(), "synthetic", "fixture", Wire.Id(), i, Wire.Id(), "Read", [], null, now.AddDays(-16))
                };
                first.Commit(null, "SyntheticEndedRound", round.Id, round: round);
            }
            var timer = Stopwatch.StartNew();
            var page = first.RetentionPage(flow, 14, now, new(), new(TimeProvider.System, ParcelRuntime.CleanupSlice, default), default);
            cursor = page.Cursor;
            Check(page.Examined <= RetentionBudget.Candidates && page.Inputs == 0 && cursor.More && cursor.Inputs is > 0 and <= RetentionBudget.Candidates,
                $"RetentionWithMillionRowsAndProtectedPrefix prefix={prefix} firstExamined={page.Examined} firstMs={timer.Elapsed.TotalMilliseconds:F2}");
            first.SaveRetentionCheckpoint(new(now, cursor, null, false), 14);
            var enumerated = 0;
            Check(first.CleanupRetiredOriginalFrames(() => enumerated++) && enumerated == RetentionBudget.Files, "bounded file enumeration");
        }
        using var repo = new ParcelRepository(directory, flow.Id);
        Check(repo.ReadRetentionCheckpoint()?.Cursor == cursor, "committed keyset position survives reopening DB14");
        var clock = new ManualTimeProvider();
        var batches = 1;
        var compacted = 0;
        var removed = 0;
        var timed = false;
        var roundBacklog = false;
        repo.Boundary = point =>
        {
            if (point == "AfterRetentionInputDelete" && !timed)
            {
                timed = true;
                clock.Elapse(ParcelRuntime.CleanupSlice);
            }
        };
        while (cursor.More)
        {
            if (++batches > prefix / 128 + 40) throw new InvalidOperationException("Retention did not drain");
            using var arriving = db.CreateCommand();
            arriving.CommandText = """
                INSERT INTO parcel_ingress(id,position,received_at,state,body,body_hash,session,completed_at)
                VALUES ($id,'left',$at,'Processed','{}',$hash,'test',$at)
                """;
            arriving.Parameters.AddWithValue("$id", $"live-{batches}");
            arriving.Parameters.AddWithValue("$at", now.ToString("O"));
            arriving.Parameters.AddWithValue("$hash", Wire.Hash("{}"));
            arriving.ExecuteNonQuery();
            var wasTimed = timed;
            var page = repo.RetentionPage(flow, 14, now, cursor, new(clock, ParcelRuntime.CleanupSlice, default), default);
            if (!wasTimed && timed) Check(page.Inputs == 1, "gate deadline stops the next input even within a batch");
            if (page.Examined > RetentionBudget.Candidates || page.Operations > RetentionBudget.Operations ||
                page.Inputs > RetentionBudget.Inputs || page.Rounds > RetentionBudget.Rounds) throw new InvalidOperationException("Maintenance exceeded its budget");
            cursor = page.Cursor;
            roundBacklog |= cursor.Inputs < 0 && cursor.Rounds >= 0 && page.Rounds == RetentionBudget.Rounds;
            removed += page.Inputs;
            compacted += page.Rounds;
        }
        var protectedLost = prefix - Scalar(database, "SELECT count(*) FROM parcel_ingress WHERE state='Interrupted'");
        var live = Scalar(database, "SELECT count(*) FROM parcel_ingress WHERE id LIKE 'live-%'");
        Check(roundBacklog && removed == 300 && compacted == 260 && protectedLost == 0 && live == batches - 1,
            $"RetentionWithMillionRowsAndProtectedPrefix pages={batches} inputs={removed} rounds={compacted} protectedRetired={protectedLost} live={live} roundBacklog={roundBacklog}");
    }
}
