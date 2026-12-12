using Ipc.Application.Contracts;
using Ipc.Application.ParcelFlow;
using Ipc.Application.Sportmaster;
using Ipc.Assembly;
using Ipc.Platform;
using Ipc.Platform.Storage;
using Microsoft.Data.Sqlite;

static class CurrentStorageChecks
{
    internal static async Task Run(string workspace, string root)
    {
        await OrphanWalNeverCreatesEmptyStation(workspace, Path.Combine(root, "orphan-wal"));
        foreach (var version in new[] { 10, 11, 9, 13 })
        {
            var folder = Path.Combine(root, "unsupported-storage-" + version);
            var config = new SportmasterFlow().InitialConfiguration() with { Mode = RunMode.Simulation };
            var configDir = Path.Combine(folder, "config"); Directory.CreateDirectory(configDir);
            Wire.AtomicWrite(Path.Combine(configDir, "business.json"), config);
            var launch = new BusinessLaunch(configDir, Path.Combine(folder, "data"), null, null);
            var directory = Path.Combine(launch.DataRoot, config.Mode.ToString(), config.StationId, "sportmaster");
            Directory.CreateDirectory(directory);
            // Reach the version check, not a refusal for a missing machine claim.
            ParcelMachineOrigin.EnsureNew(directory, config);
            Wire.AtomicWrite(Path.Combine(directory, "configuration.json"), CurrentConfigurationFixture.Create<ParcelConfiguration>(3, config, null, "Effective", null));
            var database = Path.Combine(directory, "sportmaster.db");
            // Capture the writer's actual DB/WAL pair; tests open the copied closed snapshot, as after an interrupted writer.
            using var db = new SqliteConnection("Data Source=" + database + ";Pooling=False"); db.Open();
            // Frozen input schemas from 67a03763, not an upgrade implementation reproduced by the test.
            var schema = File.ReadAllText(Path.Combine(workspace, "tests/Ipc.Application.Verification/fixtures", "parcel" + (version == 10 ? 10 : 11) + "-schema.sql")).TrimEnd('\r', '\n');
            var expectedHash = version == 10 ? "ECC9F99AFD48F914765248A6B39064A49F0DCBF3DDD2F208C87C75F8E07FEB23" : "15CBE8303697965F325E4A284903ACEF39C11D66FB852BA4520CCD4231CBD90A";
            if (Database.BaselineHash(schema) != expectedHash) throw new InvalidDataException("Unsupported-format fixture differs from its original schema");
            Database.CreateBaseline(db, "sportmaster", version, schema);
            using (var command = db.CreateCommand())
            {
                command.CommandText = "PRAGMA journal_mode=WAL; PRAGMA wal_autocheckpoint=0; UPDATE platform_migrations SET version=$version; INSERT INTO parcel_audit(at,event,owner,detail) VALUES('2026-11-09','SyntheticOriginal','station','retain original bytes');";
                command.Parameters.AddWithValue("$version", version); command.ExecuteNonQuery();
            }
            byte[] CopyOpen(string path)
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var bytes = new MemoryStream(); stream.CopyTo(bytes); return bytes.ToArray();
            }
            var databaseBytes = CopyOpen(database); var walBytes = CopyOpen(database + "-wal");
            db.Dispose();
            File.WriteAllBytes(database, databaseBytes); File.WriteAllBytes(database + "-wal", walBytes);
            string[] originals = [database, database + "-wal", Path.Combine(directory, "configuration.json"), Path.Combine(directory, ParcelMachineOrigin.FileName), Path.Combine(configDir, "business.json")];
            var hashes = originals.ToDictionary(p => p, p => Wire.FileHash(p));
            var service = new ParcelStartupMaintenance(launch, new SportmasterFlow(), () => new ParcelCapabilityFactory(launch), () => { })
            { MaintenanceWorkspace = () => Directory.CreateDirectory(Path.Combine(folder, "scratch-" + Wire.Id())).FullName };
            var backup = Path.Combine(folder, "must-not-create.db"); var changed = false;
            async Task Refused(Func<Task> action)
            {
                try { await action(); throw new Exception("Unsupported storage accepted"); }
                catch (InvalidDataException) { }
                if (hashes.Any(p => Wire.FileHash(p.Key) != p.Value) || File.Exists(backup) || changed)
                    throw new InvalidOperationException("Refusal changed original DB/WAL/configuration or invoked deployment");
                Console.WriteLine("PASS STORAGE unsupported version " + version + " refused with DB/WAL/configuration unchanged and no deployment");
            }
            await Refused(() => { using var denied = new ParcelRepository(directory, "sportmaster"); return Task.CompletedTask; });
            await Refused(() => service.PlanChangeAsync("Upgrade", backup));
            await Refused(() => service.ExecuteChangeAsync("synthetic-unapproved-plan", "Upgrade", backup, () => { changed = true; return Task.CompletedTask; }));
        }
    }

    static async Task OrphanWalNeverCreatesEmptyStation(string workspace, string root)
    {
        await using var h = new ManualSupplyHarness(workspace, root, deferred: false, mode: RunMode.Simulation);
        var seed = h.Config;
        var flow = new SportmasterFlow();
        var name = seed.ApplicationId + ".db";
        var source = Path.Combine(root, "source");
        var db = Path.Combine(source, name);
        using (var original = new ParcelRepository(source, flow, default)) { }
        byte[] ReadOpen(string suffix)
        {
            using var file = new FileStream(db + suffix, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var bytes = new MemoryStream();
            file.CopyTo(bytes);
            if (bytes.Length == 0) throw new InvalidDataException("Empty SQLite fixture " + suffix);
            return bytes.ToArray();
        }
        byte[] main, wal, shm, journal;
        using (var writer = Database.Open(db, create: false))
        {
            Database.Execute(writer, null, """
                PRAGMA wal_autocheckpoint=0;
                INSERT INTO parcel_audit(at,event,owner,detail) VALUES('2026-12-12','B05WalWitness','station','retain');
                """);
            main = ReadOpen("");
            wal = ReadOpen("-wal");
            shm = ReadOpen("-shm");
            Database.Execute(writer, null, "PRAGMA journal_mode=DELETE");
            using var tx = writer.BeginTransaction();
            Database.Execute(writer, tx, "UPDATE parcel_meta SET revision=revision+1");
            journal = ReadOpen("-journal");
        }

        var failures = new List<string>();
        static string[] Inventory(string path) => Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories)
            .Select(file => Path.GetRelativePath(path, file) + "=" + Wire.FileHash(file)).Order(StringComparer.Ordinal).ToArray();
        string Station(BusinessLaunch launch) => Path.Combine(launch.DataRoot, seed.Mode.ToString(), seed.StationId, seed.ApplicationId);
        async Task Refuse(string scenario, Action<string> prepare, params string[] paths)
        {
            foreach (var path in paths)
            {
                var launch = h.Launch with { DataRoot = Path.Combine(root, scenario, path) };
                var station = Station(launch);
                Directory.CreateDirectory(Path.Combine(station, "receipts"));
                Directory.CreateDirectory(Path.Combine(station, "images"));
                prepare(station);
                var before = Inventory(launch.DataRoot);
                var factory = new ManualSupplyHarness.ManualFactory(launch);
                var refused = false;
                try
                {
                    switch (path)
                    {
                        case "startup":
                            await using (var app = new ParcelRuntime(launch, flow, factory) { RuntimeIdentityPreflight = () => { } })
                                await app.StartAsync(default);
                            break;
                        case "preview":
                            await using (var service = new ParcelStartupMaintenance(launch, flow, () => factory, () => { }))
                            {
                                if ((await service.ClassifyAsync()).Readable)
                                    throw new Exception("Damaged station routed to first setup " + scenario);
                                await service.PlanChangeAsync("Upgrade", null);
                            }
                            break;
                        case "repository":
                            using (var repo = new ParcelRepository(station, flow, default)) { }
                            break;
                        case "open":
                            using (Database.Open(Path.Combine(station, name))) { }
                            break;
                        default: throw new ArgumentOutOfRangeException(nameof(paths));
                    }
                }
                catch (InvalidDataException) { refused = true; }
                finally { if (path != "startup") await factory.DisposeAsync(); }
                var after = Inventory(launch.DataRoot);
                var unchanged = before.SequenceEqual(after);
                var result = $"{scenario}/{path} refused={refused} files={before.Length}->{after.Length} SHA256Equal={unchanged} CreateCalls={factory.CreateCalls}";
                if (!refused || !unchanged || factory.CreateCalls != 0) failures.Add(result);
                else Console.WriteLine("PASS B05 " + result);
            }
        }
        string[] all = ["startup", "preview", "repository", "open"];
        await Refuse("wal", d => File.WriteAllBytes(Path.Combine(d, name + "-wal"), wal), all);
        await Refuse("shm", d => File.WriteAllBytes(Path.Combine(d, name + "-shm"), shm), all);
        await Refuse("both", d =>
        {
            File.WriteAllBytes(Path.Combine(d, name + "-wal"), wal);
            File.WriteAllBytes(Path.Combine(d, name + "-shm"), shm);
        }, all);
        await Refuse("journal", d => File.WriteAllBytes(Path.Combine(d, name + "-journal"), journal), all);

        string[] entryPoints = ["startup", "preview"];
        await Refuse("orphan-raw-new", d => File.WriteAllText(Path.Combine(d, "receipts", Wire.Id() + ".json." + Wire.Id() + ".new"), "{"),
            "startup", "preview", "repository");
        foreach (var marker in new[] { "MIGRATION-SOURCE-FENCED.json", "RESTORE-INCOMPLETE.json", "RESTORED-ISOLATED.json",
            "overload.json", "config.last-good.json", "runtime-progress.json" })
            await Refuse(marker, d => File.WriteAllText(Path.Combine(d, marker), "{}"), entryPoints);
        foreach (var area in new[] { "receipts", "images", "parcel-pictures", "camera-inspection" })
            await Refuse(area, d => File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(d, area)).FullName, "original"), "retain"), entryPoints);

        var initial = CurrentConfigurationFixture.Create(0, seed, null, "ConfirmationRequired", null, Confirmed: false);
        void Ledger(string d, ConfigurationRevision<ParcelConfiguration> record)
        {
            ParcelMachineOrigin.EnsureNew(d, seed);
            Wire.AtomicWrite(Path.Combine(d, "configuration.json"), record);
        }
        await Refuse("confirmed", d => Ledger(d, CurrentConfigurationFixture.Create(1, seed, null, "Effective", null)), entryPoints);
        await Refuse("attempt", d => Ledger(d, initial with
        {
            Confirmation = initial.Confirmation! with { Attempts = [new(Wire.Id(), DateTimeOffset.UtcNow)] }
        }), entryPoints);
        await Refuse("activation", d => Ledger(d, initial with { Activation = new(Wire.Id(), DateTimeOffset.UtcNow) }), entryPoints);
        await Refuse("origin-only", d => ParcelMachineOrigin.EnsureNew(d, seed), entryPoints);
        await Refuse("missing-ledger", d => File.Copy(db, Path.Combine(d, name)), entryPoints);
        await Refuse("empty-main", d =>
        {
            Ledger(d, initial);
            File.WriteAllBytes(Path.Combine(d, name), []);
            File.WriteAllBytes(Path.Combine(d, name + "-wal"), wal);
            File.WriteAllBytes(Path.Combine(d, name + "-shm"), shm);
        }, entryPoints);
        await Refuse("missing-origin", d =>
        {
            Wire.AtomicWrite(Path.Combine(d, "configuration.json"), initial);
            File.Copy(db, Path.Combine(d, name));
        }, entryPoints);
        await Refuse("copied-origin", d =>
        {
            var other = Directory.CreateDirectory(d + "-other").FullName;
            ParcelMachineOrigin.EnsureNew(other, seed);
            File.Copy(Path.Combine(other, ParcelMachineOrigin.FileName), Path.Combine(d, ParcelMachineOrigin.FileName));
            Wire.AtomicWrite(Path.Combine(d, "configuration.json"), initial);
        }, entryPoints);
        await Refuse("partial-with-wal", d =>
        {
            Ledger(d, initial);
            File.WriteAllBytes(Path.Combine(d, name + "-wal"), wal);
            File.WriteAllText(Path.Combine(d, Wire.Hash("application-owner") + ".lease"), "prior owner");
        }, entryPoints);

        foreach (var stage in new[] { "first", "unconfirmed", "staged", "existing-wal" })
        {
            var launch = h.Launch with { DataRoot = Path.Combine(root, stage) };
            var station = Station(launch);
            await using var service = new ParcelStartupMaintenance(launch, flow, () => new ManualSupplyHarness.ManualFactory(launch), () => { });
            if (stage == "unconfirmed")
            {
                Directory.CreateDirectory(Path.Combine(station, "startup-maintenance"));
                Ledger(station, initial);
            }
            if (stage == "staged")
            {
                var document = await service.ReadAsync();
                await service.RepairInitialAsync(document.ConfigurationHash, seed with { TimeoutMs = 2000 }, "synthetic first setup");
            }
            var database = Path.Combine(station, name);
            if (stage == "existing-wal")
            {
                Directory.CreateDirectory(station);
                Ledger(station, initial);
                File.WriteAllBytes(database, main);
                File.WriteAllBytes(database + "-wal", wal);
                File.WriteAllBytes(database + "-shm", shm);
            }
            if (!(await service.PlanChangeAsync("Upgrade", null)).Allowed || File.Exists(database) != (stage == "existing-wal"))
                throw new Exception("Unexpected database state after maintenance preview");
            var factory = new ManualSupplyHarness.ManualFactory(launch);
            await using var app = new ParcelRuntime(launch, flow, factory) { RuntimeIdentityPreflight = () => { } };
            await app.StartAsync(default);
            if (factory.CreateCalls != 1 || !File.Exists(database) ||
                stage == "staged" && (await app.SnapshotAsync()).Configuration.Effective.TimeoutMs != 2000)
                throw new Exception("Legitimate first setup did not start");
            if (stage == "existing-wal")
            {
                using var reader = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = database, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
                reader.Open();
                using var command = reader.CreateCommand();
                command.CommandText = "SELECT count(*) FROM parcel_audit WHERE event='B05WalWitness'";
                if ((long)command.ExecuteScalar()! != 1) throw new Exception("Committed WAL record lost on restart");
            }
            Console.WriteLine($"PASS B05 allowed {stage} CreateCalls={factory.CreateCalls}");
        }
        if (failures.Count != 0) throw new Exception("OrphanWalNeverCreatesEmptyStation\n" + string.Join("\n", failures));
    }
}
