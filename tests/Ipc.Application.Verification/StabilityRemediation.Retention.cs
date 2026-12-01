using Ipc.Application.Contracts;
using Ipc.Application.ParcelFlow;
using Ipc.Application.ParcelFlow.Desktop;
using Ipc.Application.Sportmaster;
using Ipc.Assembly;
using Ipc.Platform;
using Microsoft.Data.Sqlite;

static partial class StabilityRemediation
{
    internal static async Task Retention(string workspace, string path)
    {
        var c = Config(workspace) with { Retention = new(200, 67108864, HistoryDays: 14) }; var launch = Launch(path, c);
        var draft = ConfigurationPolicyDraft.From(c);
        Check(draft.HistoryDays == "14" && draft.ApplyParameters(c).Retention!.HistoryDays == 14, "14-day retention round trips through shared parameter/first-configuration model");
        draft.HistoryDays = "30"; Check(draft.ApplyParameters(c).Retention!.HistoryDays == 30, "30-day site choice retained");
        draft.HistoryDays = "6";
        try { draft.ApplyParameters(c); throw new Exception("Accepted invalid retention"); } catch (InvalidOperationException) { Check(true, "retention below seven days rejected"); }
        ParcelOperation[] originals;
        await using (var app = new ParcelRuntime(launch, new SportmasterFlow(), new CommercialProductization.SyntheticFactory(launch)) { RuntimeIdentityPreflight = () => { if (c.Mode != RunMode.Simulation) throw new InvalidOperationException("Simulation fixture only"); } })
        {
            await app.StartAsync(default); await ManagementModeFixture.Authorize(app);
            for (var i = 0; i < 5; i++)
            {
                await SmRoundFixture.NextVehicleAsync(app, "left");
                Check(app.EmitReferenceAt("left", "retention-" + i, "000" + i, "retention-event-" + i), "retention fixture uses actual accepted ingress " + i);
                var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
                while (!(await app.SnapshotAsync()).Operations.Any(o => o.AdmissionId == "retention-" + i && o.State == ParcelState.SlotResolved))
                { if (DateTimeOffset.UtcNow > deadline) throw new TimeoutException(); await Task.Delay(10); }
            }
            await SmRoundFixture.NextVehicleAsync(app, "left");
            await Command(app, "Pause"); originals = (await app.SnapshotAsync()).Operations.OrderBy(o => o.AdmissionId).ToArray();
        }
        var directory = DirectoryFor(launch, c); var database = Path.Combine(directory, "sportmaster.db");
        var images = Path.Combine(directory, "images", "original-frames");
        Directory.CreateDirectory(images);
        var expiredPicture = Path.Combine(images, originals[0].Id + ".png");
        var retainedPicture = Path.Combine(images, originals[3].Id + ".png");
        File.WriteAllBytes(expiredPicture, [1]);
        File.WriteAllBytes(retainedPicture, [2]);
        using (var repo = new ParcelRepository(directory, c.ApplicationId))
        {
            var unknown = originals[4] with { State = ParcelState.WcsUnknown, Wcs = originals[4].Wcs! with { State = StageState.Unknown }, RecoveryRequired = true };
            repo.Commit(unknown, "SyntheticUnknown", "Explicit synthetic historical unknown; deletion must retain original");
            repo.Archive(originals.Take(4).Select(o => o.Id).ToArray(), "Synthetic retention fixture");
            repo.Commit(null, "IdentityConflict", "Synthetic unresolved identity", identityConflict: new(Wire.Id(), originals[1].Id, ["left"], "Inspect before expiry", DateTimeOffset.UtcNow));
            var pendingCommand = new BusinessCommand(Wire.Id(), repo.Revision, "Reconcile", originals[2].Id, "Synthetic interrupted command");
            repo.AdmitCommand(pendingCommand);
            using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = database, Pooling = false }.ToString()))
            {
                db.Open(); using var q = db.CreateCommand(); q.CommandText = "UPDATE parcel_ingress SET state='Interrupted' WHERE json_extract(body,'$.Observation.AdmissionId')=$admission"; q.Parameters.AddWithValue("$admission", originals[3].AdmissionId); q.ExecuteNonQuery();
            }
            repo.Boundary = point => { if (point == "BeforeRetentionCommit") throw new IOException("Synthetic precommit interruption"); };
            try { repo.ExpireHistoryCore(new SportmasterFlow(), 14, DateTimeOffset.UtcNow.AddDays(15)); throw new Exception("Missing injected fault"); }
            catch (IOException) { Check(Scalar(database, "SELECT count(*) FROM parcel_retired_operations") == 0 && repo.ReadOperation(originals[0].Id) is not null, "retention precommit interruption retains original details and permanent identities"); }
            repo.Boundary = point => { if (point == "AfterRetentionCommit") throw new IOException("Synthetic postcommit interruption"); };
            try { repo.ExpireHistoryCore(new SportmasterFlow(), 14, DateTimeOffset.UtcNow.AddDays(15)); throw new Exception("Missing injected fault"); }
            catch (IOException) { Check(repo.ReadOperation(originals[0].Id) is null && repo.RetiredIdentity(originals[0].AdmissionId, originals[0].ObservationId) is not null, "postcommit interruption preserves durable retirement; no resurrection"); }
            Check(File.Exists(expiredPicture) && File.Exists(retainedPicture), "file cleanup follows a durable SQLite commit");
            repo.Boundary = null;
            _ = repo.ExpireHistoryCore(new SportmasterFlow(), 14, DateTimeOffset.UtcNow);
            Check(!File.Exists(expiredPicture) && File.Exists(retainedPicture) && repo.ReadOperation(originals[3].Id) is not null,
                "expired image deletion resumes after interruption while a retained record and its image stay intact");
            var result = repo.ExpireHistoryCore(new SportmasterFlow(), 14, DateTimeOffset.UtcNow.AddDays(15));
            Check(result.Operations == 0 && originals.Skip(1).All(o => repo.ReadOperation(o.Id) is not null), "unknown, unacknowledged conflict, pending command and interrupted input all prevent expiry");
            Check(Scalar(database, "SELECT count(*) FROM parcel_history_index") == 5 && repo.History(long.MaxValue, 50).Items.Length == 4,
                "expired details disappear from history while all five permanent admission identities remain");
            Check(repo.OriginalReplyHash(originals[0].Wcs!.Request.Id, originals[0].Wcs!.Replies[0].Id) is not null, "permanent original reply fingerprint survives detail expiry");
            try { repo.Commit(originals[0], "InvalidResurrection", "Must refuse"); throw new Exception("Resurrected retired entity"); }
            catch (InvalidDataException) { Check(true, "repository independently rejects retired identity recreation"); }
            repo.CompleteCommand(pendingCommand, new("Inspected", "Original interrupted command checked; no replay", repo.Revision));
            var afterCommand = repo.ExpireHistoryCore(new SportmasterFlow(), 14, DateTimeOffset.UtcNow.AddDays(15));
            Check(afterCommand.Operations == 1 && repo.ReadOperation(originals[2].Id) is null &&
                new[] { originals[1], originals[3], originals[4] }.All(o => repo.ReadOperation(o.Id) is not null),
                "each maintenance rebuilds pending-command owners from current facts; settling one command never clears another responsibility");
            repo.ValidateRawInventory();
        }
        await using var reopened = new ParcelRuntime(launch, new SportmasterFlow(), new CommercialProductization.SyntheticFactory(launch)) { RuntimeIdentityPreflight = () => { if (c.Mode != RunMode.Simulation) throw new InvalidOperationException("Simulation fixture only"); } };
        await reopened.StartAsync(default);
        Check(reopened.EmitReferenceAt("left", originals[0].AdmissionId, originals[0].ParcelCode, "retired-duplicate"), "old admission delivery remains durably accounted");
        var end = DateTimeOffset.UtcNow.AddSeconds(5);
        const string retiredInput = "SELECT count(*) FROM parcel_audit WHERE event='InputObserved' AND json_extract(detail,'$.Reason') LIKE 'ExpiredIdentity:%'";
        while (Scalar(database, retiredInput) == 0 && DateTimeOffset.UtcNow < end) await Task.Delay(10);
        Check(Scalar(database, retiredInput) == 1 && Scalar(database, "SELECT count(*) FROM parcel_history_index") == 5,
            "actual restarted runtime blocks expired entity before new intent or numeric ID");
    }
}
