using Ipc.Application.Contracts;
using Ipc.Application.ParcelFlow;
using Ipc.Application.ParcelFlow.Desktop;
using Ipc.Application.Sportmaster;
using Ipc.Adapters;
using Ipc.Assembly;
using Ipc.Components;
using Ipc.Integrations;
using Ipc.Platform;
using Microsoft.Data.Sqlite;

static class CommercialProductization
{
    static void Check(bool condition, string message) { if (!condition) throw new Exception("FAIL " + message); Console.WriteLine("PASS " + message); }
    static async Task Reject<T>(Func<Task> action, string message) where T : Exception
    { try { await action(); throw new Exception("Expected rejection: " + message); } catch (T) { Check(true, message); } }
    internal sealed class SyntheticFactory(BusinessLaunch launch, bool failOriginal = false) : IParcelCapabilityFactory
    {
        readonly ParcelCapabilityFactory validation = new(launch);
        public int Sends;
        public bool HoldHealth;
        public readonly TaskCompletionSource HealthEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource ReleaseHealth = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ParcelConfiguration Normalize(ParcelConfiguration c) => validation.Normalize(c);
        public void Validate(ParcelConfiguration c) => validation.Validate(c);
        public void ValidateStructure(ParcelConfiguration c) => validation.ValidateStructure(c);
        public CapabilityCatalog Catalog() => validation.Catalog();
        public ParcelPorts Create(ParcelConfiguration c)
        {
            if (failOriginal && c.TimeoutMs == 1500) throw new InvalidOperationException("Synthetic original configuration cannot start");
            var readers = ParcelBindings.Readers(c).ToDictionary(r => r.DeviceId, r => (IControlledObservationSource)new ManualObservationSource(r.DeviceId));
            var wcs = new ReferenceWcs(c.Wcs!, Path.Combine(launch.DataRoot, "synthetic-peer"));
            return new(readers.Values.First(), null, new CountedWcs(wcs, this), null, new Dictionary<string, string> { [wcs.InstanceId] = "synthetic-implementation" },
                Login: c.Login is null ? null : new ReferenceOperatorAuthenticator(c.Login), Readers: readers);
        }
        public ValueTask DisposeAsync() => validation.DisposeAsync();
    }
    sealed class CountedWcs(IWcsPort inner, SyntheticFactory owner) : IWcsPort
    {
        public string InstanceId => inner.InstanceId;
        public Task StartAsync(CancellationToken t) => inner.StartAsync(t);
        public async Task<CapabilityHealth> HealthAsync(CancellationToken t)
        {
            if (owner.HoldHealth) { owner.HealthEntered.TrySetResult(); await owner.ReleaseHealth.Task.WaitAsync(t); }
            return await inner.HealthAsync(t);
        }
        public Task ReconnectAsync(CancellationToken t) => inner.ReconnectAsync(t);
        public Task<StageReply> ResolveSlotAsync(FrozenRequest r, CancellationToken t) { owner.Sends++; return inner.ResolveSlotAsync(r, t); }
        public Task<StageReply?> QueryAsync(FrozenRequest r, CancellationToken t) => inner.QueryAsync(r, t);
        public Task StopAsync(CancellationToken t) => inner.StopAsync(t);
        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }
    public static async Task Run(string workspace, string root)
    {
        var config = Path.Combine(root, "config"); Directory.CreateDirectory(config);
        var seed = Wire.Decode<ParcelConfiguration>(File.ReadAllText(Path.Combine(workspace, "tests/Ipc.Application.Verification/sportmaster.synthetic.json")));
        File.WriteAllText(Path.Combine(config, "business.json"), Wire.Encode(seed));
        var launch = new BusinessLaunch(config, Path.Combine(root, "data"), null, null);
        var directory = Path.Combine(launch.DataRoot, seed.Mode.ToString(), seed.StationId, seed.ApplicationId);
        await InitialConfiguration(seed, root);
        // A genuine station claim, DB14 and an unconfirmed ledger precede resource startup.
        Directory.CreateDirectory(directory);
        ParcelMachineOrigin.EnsureNew(directory, seed);
        File.WriteAllText(Path.Combine(directory, "configuration.json"), Wire.Encode(CurrentConfigurationFixture.Create<ParcelConfiguration>(0, seed, null, "ConfirmationRequired", null, Confirmed: false)));
        using (var prior = new ParcelRepository(directory, seed.ApplicationId)) { }
        ParcelRuntime Runtime(bool fail = true) => new(launch, new SportmasterFlow(), new SyntheticFactory(launch, fail)) { RuntimeIdentityPreflight = () => { } };
        Console.WriteLine("Isolated synthetic identity dependency; actual Windows UAC/runtime policy NOT_RUN by this fixture.");
        await using (var broken = Runtime()) await Reject<InvalidOperationException>(() => broken.StartAsync(default), "original unconfirmed configuration fails resource construction");
        var file = Path.Combine(directory, "configuration.json");
        Check(ParcelRepository.ReadStorageVersion(Path.Combine(directory, seed.ApplicationId + ".db"), seed.ApplicationId) == 14 && ParcelRepository.CurrentStorageVersion == 14, "DB14 remains current after failed initial resources and retains the repair route");
        var original = File.ReadAllBytes(file);
        var authority = Wire.Decode<ConfigurationRevision<ParcelConfiguration>>(File.ReadAllText(file));
        Check(authority.Confirmation is { Required: true } && authority.Confirmation.Attempts.Last().Outcome == "Failed", "failed startup is durable and does not confirm Effective");
        var service = new ParcelStartupMaintenance(launch, new SportmasterFlow(), () => new SyntheticFactory(launch), () => { })
        { MaintenanceWorkspace = () => Directory.CreateDirectory(Path.Combine(root, "scratch-" + Wire.Id())).FullName };
        var document = await service.ReadAsync();
        var editor = new StartupConfigurationDraft(document.Candidate ?? throw new InvalidDataException(string.Join(" | ", document.Diagnostics)), document.Catalog); editor.TimeoutMs = "unfinished-value";
        var captured = editor.Capture(); captured.Values["synthetic.secret"] = "SYNTHETIC-SECRET-COMM-01";
        var saved = await service.SaveDraftAsync(document.ConfigurationHash, null, captured);
        var reopened = (await service.ReadDraftAsync())!;
        var restoredEditor = new StartupConfigurationDraft(document.Candidate!, document.Catalog); restoredEditor.Restore(reopened.Editor);
        Check(restoredEditor.TimeoutMs == "unfinished-value" && Wire.FileHash(file) == document.ConfigurationHash, "incomplete draft resumes without becoming Pending or changing Effective");
        if (OperatingSystem.IsWindows()) Check(!System.Text.Encoding.UTF8.GetString(File.ReadAllBytes(Path.Combine(directory, "startup-maintenance/editor-draft.bin"))).Contains("SYNTHETIC-SECRET"), "actual Windows DPAPI output excludes plaintext secret marker");
        await Reject<InvalidOperationException>(() => service.SaveDraftAsync(document.ConfigurationHash, null, captured), "concurrent stale draft cannot overwrite newer input");
        var candidate = document.Candidate! with { TimeoutMs = 2000 };
        await service.StageAsync(document.ConfigurationHash, candidate, "ordinary pending cannot bypass original confirmation");
        await using (var stillBroken = Runtime()) await Reject<InvalidOperationException>(() => stillBroken.StartAsync(default), "ordinary Pending still cannot bypass unconfirmed original");
        document = await service.ReadAsync();
        await service.RepairInitialAsync(document.ConfigurationHash, document.Candidate! with { TimeoutMs = 1500 }, "explicit candidate failure retains original");
        await using (var failedRepair = Runtime()) await Reject<InvalidOperationException>(() => failedRepair.StartAsync(default), "failed repair candidate retains the original Effective");
        authority = Wire.Decode<ConfigurationRevision<ParcelConfiguration>>(File.ReadAllText(file));
        Check(authority is { Effective.TimeoutMs: 1500, Confirmation.Required: true, Activation.Outcome: "Failed", Pending: not null }, "candidate failure does not confirm or erase pending repair evidence");
        document = await service.ReadAsync();
        await service.RepairInitialAsync(document.ConfigurationHash, candidate, "synthetic interruption before resource construction");
        var interrupted = new ConfigurationRevisions<ParcelConfiguration>(file, seed, new SportmasterFlow().Validate);
        _ = interrupted.BeginActivation(_ => true, _ => { });
        var restartLedger = new ConfigurationRevisions<ParcelConfiguration>(file, seed, new SportmasterFlow().Validate); restartLedger.PrepareEffectiveConfirmation(); restartLedger.RecoverInterruptedActivation();
        Check(restartLedger.Current is { Effective.TimeoutMs: 1500, Status: "ActivationFailed", Activation.Outcome: "Interrupted", Confirmation.Required: true }, "interrupted repair remains explicit-restage-only with original Effective");
        document = await service.ReadAsync();
        await service.RepairInitialAsync(document.ConfigurationHash, candidate, "explicit synthetic original repair");
        await Reject<InvalidOperationException>(() => service.RepairInitialAsync(document.ConfigurationHash, candidate, "stale CAS"), "stale initial repair cannot overwrite a newer intent");
        authority = Wire.Decode<ConfigurationRevision<ParcelConfiguration>>(File.ReadAllText(file));
        Check(authority.Confirmation!.Required && authority.Effective.TimeoutMs == 1500 && authority.InitialRepair is not null &&
            authority.InitialRepair.CandidateHash == Wire.Hash(Wire.Encode(authority.Pending)), "repair intent keeps old Effective and confirmation until candidate resources succeed");
        var repairedEnvelope = authority.InitialRepair!.OriginalEnvelopeBase64;
        // Use the existing monitor scheduling seam to own this maintenance
        // window, and explicitly exercise the real in-flight write guard.
        using var monitorPermit = new SemaphoreSlim(0);
        var repairedFactory = new SyntheticFactory(launch, failOriginal: true);
        await using (var repaired = new ParcelRuntime(launch, new SportmasterFlow(), repairedFactory)
        {
            RuntimeIdentityPreflight = () => { },
            BeforeMonitorProbe = (instance, t) => instance == candidate.Wcs!.InstanceId ? monitorPermit.WaitAsync(t) : Task.Delay(Timeout.Infinite, t)
        })
        {
            await repaired.StartAsync(default); await ManagementModeFixture.Authorize(repaired); var snapshot = await repaired.SnapshotAsync();
            Check(snapshot.Configuration is { Pending: null, Effective.TimeoutMs: 2000, Confirmation.Required: false, Activation.Outcome: "Activated" }, "correct candidate starts despite permanently broken original and confirms only after resource startup");
            Check(snapshot.Configuration.InitialRepair?.OriginalEnvelopeBase64 == repairedEnvelope && snapshot.Configuration.Confirmation!.Attempts.Any(a => a.Outcome == "Failed"), "original repair bytes and failed attempts remain in authoritative envelope");
            var starts = snapshot.RuntimeId;
            var vm = new ParcelViewModel(repaired, "synthetic", "sportmaster"); await vm.RefreshAsync(); await vm.LoadHistoryAsync(); await vm.LoadCapabilitiesAsync();
            Check((await repaired.SnapshotAsync()).RuntimeId == starts, "history/settings use the same runtime and cannot reconstruct readers");
            var s = await repaired.SnapshotAsync(); await repaired.CommandAsync(new(Wire.Id(), s.Revision, "Pause"));
            vm.StructuredPolicy!.Precision = "unfinished-precision";
            var originalInstances = vm.CapabilityDrafts.Select(d => d.InstanceId).ToArray();
            vm.NewCapabilityKind = "login";
            await Reject<InvalidOperationException>(() => vm.AddCapabilityInstanceAsync(), "SM has no login or externally added capability instance");
            Check(vm.CapabilityDrafts.Select(d => d.InstanceId).SequenceEqual(originalInstances), "rejected retired login leaves the complete capability draft intact");
            repairedFactory.HoldHealth = true; monitorPermit.Release();
            await repairedFactory.HealthEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            try
            {
                Check((await repaired.SnapshotAsync()).Availability!.Configure, "current SM contract permits draft editing while a health reservation is in flight");
            }
            finally { repairedFactory.HoldHealth = false; repairedFactory.ReleaseHealth.TrySetResult(); }
        }
        var database = Path.Combine(directory, "sportmaster.db");
        var wal = database + "-wal";
        byte[] databaseBytes;
        byte[] walBytes;
        using (var writer = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = database, Pooling = false }.ToString()))
        {
            writer.Open();
            using var command = writer.CreateCommand();
            command.CommandText = """
                PRAGMA journal_mode=WAL;
                PRAGMA wal_autocheckpoint=0;
                INSERT INTO parcel_audit(at,event,owner,detail)
                VALUES('2026-10-19T00:00:00Z','SyntheticWal','frozen-verification','Original DB14 WAL record');
                """;
            command.ExecuteNonQuery();
            databaseBytes = CopyOpenFile(database);
            walBytes = CopyOpenFile(wal);
        }
        // Closed crash snapshot of the writer's actual pair, with no live database handle.
        File.WriteAllBytes(database, databaseBytes);
        File.WriteAllBytes(wal, walBytes);
        Check(walBytes.Length > 32, "preflight fixture has a real committed DB14 WAL frame");
        // SQLite may create or update the transient shared-memory index on a read.
        // The durable facts are the database, its WAL and the configuration ledger.
        var originalFacts = new[] { database, wal, file }.ToDictionary(path => path, Wire.FileHash);
        var plan = await service.PlanChangeAsync("Upgrade", Path.Combine(root, "pre-upgrade.db"));
        Check(plan.Allowed && originalFacts.All(pair => File.Exists(pair.Key) && Wire.FileHash(pair.Key) == pair.Value),
            "current-format overwrite-install preflight preserves the configuration ledger and original DB/WAL bytes: " + plan.OperatorSummary);
        var template = StartupSiteTemplates.Export(seed.ApplicationId, editor.Capture());
        Check(template.Defaults.Values.Keys.All(k => !k.EndsWith(".target") && !k.Contains(".parameter.") && !k.StartsWith("policy.Backup")), "new-site template excludes stable devices, endpoints, secrets, numeric ranges and original backup path");
        // A foreign recovery marker must close the explicit repair route before any write.
        authority = Wire.Decode<ConfigurationRevision<ParcelConfiguration>>(File.ReadAllText(file));
        File.WriteAllText(Path.Combine(directory, "RESTORED-ISOLATED.json"), "synthetic recovery marker");
        var blockedHash = Wire.FileHash(file);
        await Reject<InvalidOperationException>(() => service.RepairInitialAsync(blockedHash, candidate, "cannot bypass recovery"), "isolated recovery cannot be cleared through initial repair");
        Check(Wire.FileHash(file) == blockedHash, "refused repair preserves original envelope bytes"); File.Delete(Path.Combine(directory, "RESTORED-ISOLATED.json"));
        await History(seed, root);
        var legacyLaunch = launch with { DataRoot = Path.Combine(root, "legacy-handoff-data") };
        var legacyDirectory = Path.Combine(legacyLaunch.DataRoot, seed.Mode.ToString(), seed.StationId, seed.ApplicationId);
        Directory.CreateDirectory(legacyDirectory);
        ParcelMachineOrigin.EnsureNew(legacyDirectory, seed);
        var legacyDatabase = NonCurrentStorageFixture.Create(legacyDirectory, seed.ApplicationId, 7);
        File.WriteAllText(Path.Combine(legacyDirectory, "configuration.json"), Wire.Encode(CurrentConfigurationFixture.Create<ParcelConfiguration>(0, seed, null, "Effective", null)));
        var legacyHash = Wire.FileHash(legacyDatabase);
        await Reject<InvalidDataException>(() => new ParcelStartupMaintenance(legacyLaunch, new SportmasterFlow(), () => new SyntheticFactory(legacyLaunch), () => { }).PlanChangeAsync("Upgrade", null), "non-current format refuses offline maintenance");
        Check(Wire.FileHash(legacyDatabase) == legacyHash, "non-current refusal keeps the exact database bytes");
        Check(Convert.FromBase64String(repairedEnvelope).Length > original.Length, "repair preserves the full later envelope including ordinary stage and failed retry history");
        Console.WriteLine("PASS COMM CORE COMPLETE");
    }
    static byte[] CopyOpenFile(string path)
    {
        using var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var copy = new MemoryStream();
        source.CopyTo(copy);
        return copy.ToArray();
    }

    static async Task InitialConfiguration(ParcelConfiguration seed, string root)
    {
        var config = Path.Combine(root, "first-configuration"); Directory.CreateDirectory(config);
        File.WriteAllText(Path.Combine(config, "business.json"), Wire.Encode(seed));
        var launch = new BusinessLaunch(config, Path.Combine(root, "first-data"), null, null);
        var directory = Path.Combine(launch.DataRoot, seed.Mode.ToString(), seed.StationId, seed.ApplicationId);
        var service = new ParcelStartupMaintenance(launch, new SportmasterFlow(), () => new SyntheticFactory(launch), () => { });
        var read = await service.ReadAsync();
        Check(read is { Candidate: not null, ExistingConfiguration: false, ConfigurationStatus: "Seed" } && !File.Exists(Path.Combine(directory, seed.ApplicationId + ".db")), "new-site authoritative discovery offers first configuration without starting a runtime or creating a database");
        var editor = new StartupConfigurationDraft(read.Candidate!, read.Catalog) { TimeoutMs = "my-unsaved-input" };
        var before = Wire.Encode(editor.Capture()); var foreign = editor.Capture(); foreign.Values["policy.TimeoutMs"] = "other-draft"; foreign.Values["cap.0.provider"] = "unavailable-precise-provider";
        await Reject<InvalidOperationException>(() => { _ = editor.WithRestored(foreign); return Task.CompletedTask; }, "unavailable saved provider rejects the entire replacement draft");
        Check(Wire.Encode(editor.Capture()) == before, "failed offline resume preserves every current unsaved field");
        var candidate = read.Candidate! with { TimeoutMs = 2000 };
        await service.RepairInitialAsync(read.ConfigurationHash, candidate, "explicit first site configuration");
        Check(!File.Exists(Path.Combine(directory, seed.ApplicationId + ".db")) && File.Exists(Path.Combine(directory, "machine-origin.bin")), "first configuration uses the existing revision/repair authority and records machine custody before the first business database");
        ParcelMachineOrigin.Require(directory, candidate);
        var copied = Path.Combine(root, "copied-origin"); Directory.CreateDirectory(copied);
        File.Copy(Path.Combine(directory, "machine-origin.bin"), Path.Combine(copied, "machine-origin.bin"));
        await Reject<InvalidDataException>(() => { ParcelMachineOrigin.Require(copied, candidate); return Task.CompletedTask; }, "a copied origin file cannot certify another source directory");
        await using (var runtime = new ParcelRuntime(launch, new SportmasterFlow(), new SyntheticFactory(launch, failOriginal: true)) { RuntimeIdentityPreflight = () => { } })
        { await runtime.StartAsync(default); Check((await runtime.SnapshotAsync()).Configuration is { Effective.TimeoutMs: 2000, Confirmation.Required: false }, "explicit new-site configuration starts the approved candidate without first starting the reference seed"); }
        var firstDatabase = Path.Combine(directory, seed.ApplicationId + ".db"); var preserved = firstDatabase + ".preserved-synthetic";
        File.Move(firstDatabase, preserved); var preservedHash = Wire.FileHash(preserved); var ledgerHash = Wire.FileHash(Path.Combine(directory, "configuration.json"));
        await using (var runtime = new ParcelRuntime(launch, new SportmasterFlow(), new SyntheticFactory(launch)) { RuntimeIdentityPreflight = () => { } })
            await Reject<InvalidDataException>(() => runtime.StartAsync(default), "previous startup facts refuse a replacement empty database even without receipt or image custody");
        Check(!File.Exists(firstDatabase) && Wire.FileHash(preserved) == preservedHash && Wire.FileHash(Path.Combine(directory, "configuration.json")) == ledgerHash,
            "missing previously-started database preserves original ledger and retained database bytes without creating a new ledger");
        var missing = launch with { DataRoot = Path.Combine(root, "missing-ledger-data") };
        var original = Path.Combine(missing.DataRoot, seed.Mode.ToString(), seed.StationId, seed.ApplicationId);
        using (var prior = new ParcelRepository(original, seed.ApplicationId)) { }
        var database = Path.Combine(original, seed.ApplicationId + ".db"); var hash = Wire.FileHash(database);
        await using (var runtime = new ParcelRuntime(missing, new SportmasterFlow(), new SyntheticFactory(missing)) { RuntimeIdentityPreflight = () => { } })
            await Reject<InvalidDataException>(() => runtime.StartAsync(default), "database without its original configuration ledger cannot start from a replacement seed");
        Check(Wire.FileHash(database) == hash && !File.Exists(Path.Combine(original, "configuration.json")) && !File.Exists(Path.Combine(original, "machine-origin.bin")), "missing-ledger startup preserves database bytes/format and creates no false configuration or machine claim");
        var orphan = launch with { DataRoot = Path.Combine(root, "orphan-custody-data") };
        var orphanDirectory = Path.Combine(orphan.DataRoot, seed.Mode.ToString(), seed.StationId, seed.ApplicationId);
        Directory.CreateDirectory(Path.Combine(orphanDirectory, "receipts"));
        var receipt = Path.Combine(orphanDirectory, "receipts", "original.txt"); File.WriteAllText(receipt, "synthetic original custody"); var receiptHash = Wire.FileHash(receipt);
        await using (var runtime = new ParcelRuntime(orphan, new SportmasterFlow(), new SyntheticFactory(orphan)) { RuntimeIdentityPreflight = () => { } })
            await Reject<InvalidDataException>(() => runtime.StartAsync(default), "original custody without a database cannot be replaced by a new empty business ledger");
        Check(Wire.FileHash(receipt) == receiptHash && !File.Exists(Path.Combine(orphanDirectory, seed.ApplicationId + ".db")) && !File.Exists(Path.Combine(orphanDirectory, "configuration.json")), "missing-database rejection preserves raw custody and creates no replacement authority");
    }
    static async Task History(ParcelConfiguration c, string root)
    {
        var directory = Path.Combine(root, "history"); Directory.CreateDirectory(directory);
        using var repository = new ParcelRepository(directory, c.ApplicationId);
        var at = DateTimeOffset.Parse("2026-10-19T08:00:00+08:00");
        ParcelOperation Op(string code, int n) => new(Wire.Id(), "entity-" + n, code, "observation-" + n, at.AddSeconds(n), Wire.Hash(Wire.Encode(c)), c, [], c.Weight, null, ParcelState.SlotResolved, "0007", null, null, null, PositionId: n % 2 == 0 ? "left" : "right");
        var first = Op("00000000000000000012345678901234567890", 1); repository.Commit(first, "synthetic", "bounded history");
        repository.Commit(Op(first.ParcelCode, 2), "synthetic", "same code different entity");
        var formula = Op("=HYPERLINK(\"https://invalid.example\")", 3); repository.Commit(formula, "synthetic", "formula input");
        var filter = new ParcelHistoryFilter(From: at, ToExclusive: at.AddSeconds(4)); var selection = repository.SelectHistory(filter);
        repository.Commit(Op("AFTER-SNAPSHOT", 2) with { AdmissionId = "entity-after-snapshot", ObservationId = "observation-after-snapshot" }, "synthetic", "inside date range but after the fixed commit boundary");
        using var reader = new ParcelHistoryReader(Path.Combine(directory, c.ApplicationId + ".db"));
        var page = reader.Page(selection, long.MaxValue, 2); var next = reader.Page(selection, page.NextBeforeSequence!.Value, 2);
        Check(page.Items.Length == 2 && next.Items.Length == 1 && page.Items.Concat(next.Items).Select(x => x.Operation.Id).Distinct().Count() == 3, "stable filtered cursor preserves separate same-code entities and excludes later admissions");
        Check(reader.Metrics(selection).Operations == 3 && reader.Metrics(selection).PhysicalCompleted == 0, "history metrics cannot count slot resolution as physical completion");
        var destination = Path.Combine(root, "history.csv"); var receipt = await reader.Export(selection, destination, default);
        var csv = await File.ReadAllTextAsync(destination);
        Check(receipt.Rows == 3 && csv.Contains("\"'=HYPERLINK") && csv.Contains(Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(first.ParcelCode))) && !csv.Contains("AFTER-SNAPSHOT"), "CSV uses safe explicit text plus exact UTF-8 base64 and the same frozen filter");
        using var cancelled = new CancellationTokenSource(); cancelled.Cancel(); var cancelledFile = Path.Combine(root, "cancelled.csv");
        await Reject<OperationCanceledException>(() => reader.Export(selection, cancelledFile, cancelled.Token), "export observes cancellation");
        Check(!File.Exists(cancelledFile) && File.ReadAllText(cancelledFile + ".result.json").Contains("Cancelled"), "cancelled export publishes no partial CSV and keeps an accurate receipt");
        await Reject<IOException>(() => reader.Export(selection, destination, default), "export cannot overwrite an existing final result");
    }
}

// Synthetic test passwords use the real credential hash/service; never shipped as a product default.
static class ManagementModeFixture
{
    static readonly string Password = Environment.GetEnvironmentVariable("IPC_SYNTHETIC_MANAGEMENT_PASSWORD") ?? "Fixture-" + Guid.NewGuid().ToString("N");
    public static string NativeInputPassword => Password;
    public static void ShareWith(System.Diagnostics.ProcessStartInfo child) => child.Environment["IPC_SYNTHETIC_MANAGEMENT_PASSWORD"] = Password;
    public static void AuthorizeRoot(string root)
    {
        var authority = LocalManagementMode.ForRoot(root);
        if (!authority.Status().Configured) authority.ConfigurePassword(Password);
        if (!authority.Enter(Password)) throw new Exception("Fixture administrator rejected");
    }
    public static async Task<BusinessReceipt> Authorize(IParcelApplication app)
    {
        var service = app as IWorkstationAdministration ?? throw new InvalidOperationException("Fixture must forward the administrator contract");
        if (!(await service.ManagementModeStatusAsync()).Configured) await service.ConfigureManagementPasswordAsync(Password);
        if (!await service.EnterManagementModeAsync(Password)) throw new Exception("Fixture administrator rejected");
        return new("Authorized", "Real management-mode fixture", 0);
    }
}

public interface IManagementParcelFixture : IParcelApplication, IWorkstationAdministration, IParcelHistorySessionApplication, IManagementWorkspace { }
public interface IManagementModeFixtureForwarder : IWorkstationAdministration
{
    IParcelApplication InnerAdministration { get; }
    IWorkstationAdministration Service => (IWorkstationAdministration)InnerAdministration;
    Task<ManagementModeStatus> IWorkstationAdministration.ManagementModeStatusAsync() => Service.ManagementModeStatusAsync();
    Task IWorkstationAdministration.ConfigureManagementPasswordAsync(string p) => Service.ConfigureManagementPasswordAsync(p);
    Task<bool> IWorkstationAdministration.EnterManagementModeAsync(string p) => Service.EnterManagementModeAsync(p);
    Task IWorkstationAdministration.ExitManagementModeAsync() => Service.ExitManagementModeAsync();
    Task IWorkstationAdministration.ChangeManagementPasswordAsync(string p) => Service.ChangeManagementPasswordAsync(p);
    Task<SoftwareLogPage> IWorkstationAdministration.QueryLogsAsync(SoftwareLogQuery q, string? s, int o, CancellationToken t) => Service.QueryLogsAsync(q, s, o, t);
    Task<SoftwareLogContext> IWorkstationAdministration.LogContextAsync(string s, SoftwareLogLocation l, int b, int a, CancellationToken t) => Service.LogContextAsync(s, l, b, a, t);
    Task<long> IWorkstationAdministration.ExportLogsAsync(string s, string d, bool a, int c, CancellationToken t) => Service.ExportLogsAsync(s, d, a, c, t);
}
