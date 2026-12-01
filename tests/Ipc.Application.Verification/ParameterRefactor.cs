using System.Reflection;
using Ipc.Application.Contracts;
using Ipc.Application.ParcelFlow;
using Ipc.Application.ParcelFlow.Desktop;
using Ipc.Application.Sportmaster;
using Ipc.Assembly;
using Ipc.Platform;

static class ParameterRefactor
{
    static void Check(bool ok, string reason) { if (!ok) throw new Exception("FAIL PARAM01: " + reason); Console.WriteLine("PASS PARAM01: " + reason); }
    static async Task<ParcelSnapshot> Wait(ParcelRuntime app, Func<ParcelSnapshot, bool> condition)
    {
        for (var i = 0; i < 250; i++) { var s = await app.SnapshotAsync(); if (condition(s)) return s; await Task.Delay(20); }
        throw new Exception("PARAM01 timed out: " + Wire.Encode(await app.SnapshotAsync()));
    }
    public static async Task Run(string workspace, string root)
    {
        ConfigurationOwnership(root);
        SportmasterRcs.ParameterStaticChecks(workspace);
        var c = Wire.Decode<ParcelConfiguration>(File.ReadAllText(Path.Combine(workspace, "tests/Ipc.Application.Verification/sportmaster.synthetic.json")));
        var oldReaders = ParcelBindings.Readers(c); var fixtureReaders = oldReaders.Select((r, i) => r with { DeviceId = "parameter." + Wire.Id() + "." + i }).ToArray();
        c = c with { Reader = fixtureReaders[0], Topology = c.Topology! with { Readers = fixtureReaders, Positions = c.Topology.Positions.Select(p => p with { ReaderDeviceId = fixtureReaders[Array.FindIndex(oldReaders, r => r.DeviceId == p.ReaderDeviceId)].DeviceId }).ToArray() } };
        Check(!Wire.Encode(c).Contains("BarcodeFilter") && Wire.Encode(Wire.Decode<ParcelConfiguration>(Wire.Encode(c))) == Wire.Encode(c), "optional policy is omitted and round-trips without manufacturing a production rule");
        Check(BarcodeFiltering.Select(null, ["X", "Y"]).Outcome == "MultipleCodes", "current configuration without an optional filter still requires a single code");
        Check(BarcodeFiltering.Select(null, ["000123 "]).SelectedCode == "000123 ", "business selection preserves leading zeroes and trailing space without normalization");
        foreach (var controlCode in new[] { "00\0" + "123", "00\u001d123" })
        {
            var strict = BarcodeFiltering.Select(null, [controlCode]);
            var filtered = BarcodeFiltering.Select(new(".*"), [controlCode]);
            Check(strict.Outcome == "InvalidCode" && strict.SelectedCode is null && filtered.SelectedCode is null &&
                filtered.Candidates?.Single().Outcome == "InvalidCode", "embedded NUL/GS1 separator remains rejected even under a matching filter; no byte stripping or guard relaxation");
        }
        Check(BarcodeFiltering.Select(new("OK[0-9]+"), ["bad", "noise", "OK003"]).SelectedCode == "OK003", "third candidate is evaluated and original order is retained");
        Check(BarcodeFiltering.Select(new("OK[0-9]+"), ["preOK003", "OK003tail"]).Outcome == "NoMatchingCode", "matching is whole-string rather than substring");
        Check(BarcodeFiltering.Select(new("OK[0-9]+"), ["OK003", "OK004"]).Outcome == "AmbiguousCodes", "multiple valid candidates are ambiguous");
        Check(BarcodeFiltering.Select(new("a|ab"), ["ab"]).SelectedCode == "ab", "whole-string alternation is evaluated correctly");
        Check(BarcodeFiltering.Validate(new("")) is null && BarcodeFiltering.Select(new(""), ["OK001"]).SelectedCode == "OK001", "empty rule is optional and keeps the single valid code without generating a regex");
        Check(BarcodeFiltering.Select(new(""), ["OK001", "OK002"]).Outcome == "AmbiguousCodes" && BarcodeFiltering.Select(new(""), ["OK001", "OK001"]).Outcome == "AmbiguousCodes", "unfiltered and repeated candidates still require uniqueness");
        Check(BarcodeFiltering.Select(new("", "BAD.*"), ["BAD001", "OK001"]).SelectedCode == "OK001", "optional allow rule supports an exclusion-only policy");
        Check(BarcodeFiltering.Select(new("["), ["X"]).Outcome == "InvalidPattern", "invalid syntax produces a bounded rejection");
        Check(BarcodeFiltering.Select(new("(a+)+$"), [new string('a', 500) + "!"]).Outcome == "FilterTimeout", "catastrophic backtracking times out and does not select a code");
        Check(BarcodeFiltering.Select(new("OK.*"), ["OK003"], "truncated").Outcome == "IncompleteCandidates" && BarcodeFiltering.Select(new("OK.*"), Enumerable.Repeat("noise", 300).Append("OK003").ToArray()).Outcome == "IncompleteCandidates", "incomplete and oversized candidate sets can never imply uniqueness");
        Check(new SportmasterFlow().Validate(c with { BarcodeFilter = new("[") }).Any(x => x.Contains("BarcodeFilter.Pattern")), "business configuration validation rejects malformed rules before save");
        var missingPath = Path.Combine(root, "missing-config");
        var missingLaunch = new BusinessLaunch(missingPath, Path.Combine(root, "missing-data"), null, null);
        var maintenance = new ParcelStartupMaintenance(missingLaunch, new SportmasterFlow(), () => new ParcelCapabilityFactory(missingLaunch), () => { });
        var missing = await maintenance.ReadAsync();
        Check(missing.Candidate is { Mode: RunMode.Production, QueueCapacity: 64, TimeoutMs: 1500, MaximumOperations: 10000, StationCode: "station-01" } && missing.ConfigurationStatus == "MissingConfiguration" && !File.Exists(Path.Combine(missingPath, "business.json")), "missing configuration opens an editable fixed-dual-position draft with system defaults, without implicit persistence or simulation runtime");
        var bootstrapReaders = missing.Candidate!.Topology!.Readers.Select((r, i) => r with { Parameters = new() { ["device.ip"] = "192.0.2." + (11 + i), ["device.port"] = "9000" } }).ToArray();
        var bootstrap = missing.Candidate with
        {
            Reader = bootstrapReaders[0],
            Topology = missing.Candidate.Topology with { Readers = bootstrapReaders },
            BarcodeFilter = new("OK[0-9]+"),
            Wcs = missing.Candidate.Wcs! with { Target = "http://127.0.0.1:1/rcs/sorter/api", Parameters = new() { ["zone-id"] = "1", ["project-id"] = "1", ["left-bcr-code"] = "L", ["right-bcr-code"] = "R" } }
        };
        var created = await maintenance.RepairInitialAsync(missing.ConfigurationHash, bootstrap, "Synthetic initial defaults and explicit synthetic connection settings");
        Check(created.Candidate is not null && File.Exists(Path.Combine(missingPath, "business.json")) && (!Directory.Exists(missingLaunch.DataRoot) || !Directory.EnumerateFiles(missingLaunch.DataRoot, "*.db", SearchOption.AllDirectories).Any()) && (!Directory.Exists(missingLaunch.DataRoot) || Directory.EnumerateFiles(missingLaunch.DataRoot, "*lease*", SearchOption.AllDirectories).All(p => Path.GetFullPath(p) == Path.GetFullPath(Path.Combine(missingLaunch.DataRoot, "security/diagnostics/rotation.lease")))), "explicit first save persists parameters without starting SDK, creating a business database/device lease, or inventing qualification; administrator custody and diagnostic rotation are separate");
        var invalidPath = Path.Combine(root, "invalid-config"); Directory.CreateDirectory(invalidPath); ExtensionStore.AtomicWrite(Path.Combine(invalidPath, "business.json"), c with { BarcodeFilter = new("[") });
        var invalidLaunch = new BusinessLaunch(invalidPath, Path.Combine(root, "invalid-data"), null, null);
        var invalidMaintenance = new ParcelStartupMaintenance(invalidLaunch, new SportmasterFlow(), () => new ParcelCapabilityFactory(invalidLaunch), () => { });
        Check((await invalidMaintenance.ReadAsync()).Candidate?.BarcodeFilter?.Pattern == "[", "invalid business parameters remain editable while business startup is blocked");
        var defaults = new StartupConfigurationDraft(c with { StationCode = null }, (await maintenance.ReadAsync()).Catalog);
        Check(defaults.Policy.StationCode == c.StationId && defaults.Build().StationCode == c.StationId && defaults.Policy.BackupIntervalMinutes == "60" && defaults.Policy.BackupMaximumSets == "10" && !defaults.Policy.BackupEnabled, "mandatory system values have explicit defaults; optional scheduled backup remains off");
        var path = Path.Combine(root, "parameters"); Directory.CreateDirectory(path); ExtensionStore.AtomicWrite(Path.Combine(path, "business.json"), c with { BarcodeFilter = new("OK[0-9]+") });
        var launch = new BusinessLaunch(path, Path.Combine(path, "data"), null, null);
        var factory = new ReferenceInputFixture.InputFactory(new P0SimulationFactory(launch));
        await using var app = new ParcelRuntime(launch, new SportmasterFlow(), factory) { RuntimeIdentityPreflight = () => { } };
        await app.StartAsync(default); await ManagementModeFixture.Authorize(app);
        var reader = c.Topology!.Readers[0].DeviceId;
        factory.Emit(reader, "Read", "third-entity", ["noise", "other", "OK003"], "third-source");
        var first = await Wait(app, s => s.Operations.Any(o => o.AdmissionId == "third-entity" && o.State == ParcelState.SlotResolved));
        var original = first.Operations.Single(); var frozen = Wire.Encode(original.Wcs);
        Check(original.ParcelCode == "OK003" && original.BarcodeSelection?.Outcome == "Selected" && first.Inputs!.Single().Observation.Codes.SequenceEqual(["noise", "other", "OK003"]), "actual admission freezes the selected code and preserves all raw input candidates");
        await SmRoundFixture.NextVehicleAsync(app, "left");
        foreach (var (codes, outcome) in new[] { (new[] { "noise" }, "NoMatchingCode"), (new[] { "OK004", "OK005" }, "AmbiguousCodes") })
        {
            var noFormalBefore = app.WorkerProgress().Single(w => w.Position == "left").Dispositions.GetValueOrDefault("NoFormalCandidates");
            var source = Wire.Id(); factory.Emit(reader, "Read", "rejected-" + source, codes, source);
            // A queued physical-boundary observation can also advance Processed.
            // Wait for this input's actual decision, not unrelated worker progress.
            var rejected = await Wait(app, s => outcome == "NoMatchingCode"
                ? app.WorkerProgress().Single(w => w.Position == "left").Dispositions.GetValueOrDefault("NoFormalCandidates") == noFormalBefore + 1
                : s.Inputs!.Any(i => i.Observation.SourceEventId == source));
            Check((outcome == "NoMatchingCode" ? rejected.Inputs!.All(i => i.Observation.SourceEventId != source) : rejected.Inputs!.Single(i => i.Observation.SourceEventId == source).BarcodeSelection?.Outcome == outcome) && rejected.Operations.Length == 1 && rejected.Positions!.Single(p => p.Id == "left").CurrentOperation is null, outcome + " creates no request and cannot reuse a previous slot; no-formal-candidate evidence does not manufacture a UI input");
            await SmRoundFixture.NextVehicleAsync(app, "left");
        }
        factory.Emit(c.Topology.Readers[1].DeviceId, "Read", "right-entity", ["OK003"], "right-source");
        await Wait(app, s => s.Operations.Length == 2 && s.Operations.All(o => o.State == ParcelState.SlotResolved));
        Check((await app.SnapshotAsync()).Operations.Select(o => o.AdmissionId).Distinct().Count() == 2, "same code at independent positions remains two distinct entities");
        await SmRoundFixture.NextVehicleAsync(app, "left"); await SmRoundFixture.NextVehicleAsync(app, "right");
        var before = await app.SnapshotAsync(); await app.CommandAsync(new(Wire.Id(), before.Revision, "Pause")); await ManagementModeFixture.Authorize(app);
        // Isolate configuration semantics from periodic health probes taking the
        // shared external-call guard between availability and Stage. The real
        // guard remains enforced; all in-flight probes must drain first.
        app.BeforeMonitorProbe = (_, token) => Task.Delay(Timeout.Infinite, token);
        await Wait(app, s => s.Availability!.Configure);
        var unchangedBefore = (await app.SnapshotAsync()).Configuration;
        var noChange = await app.StageConfigurationAsync(unchangedBefore.Revision, unchangedBefore.Effective, "Synthetic no-change guard");
        var unchangedAfter = (await app.SnapshotAsync()).Configuration;
        Check(noChange.Status == "Unchanged" && unchangedAfter.Pending is null && unchangedAfter.Revision == unchangedBefore.Revision,
            "unchanged Effective never creates a pending restart revision");
        Check((await app.InspectConfigurationSubmissionAsync((await app.SnapshotAsync()).RuntimeId, unchangedBefore.Revision, unchangedBefore.Effective)).Status == "Unchanged",
            "authority inspection identifies the same unchanged candidate without claiming pending or resubmitting");
        var vm = new ParcelViewModel(app, "参数", "合成验证"); await vm.RefreshAsync(); await vm.LoadCapabilitiesAsync();
        var startup = new StartupConfigurationDraft((await app.SnapshotAsync()).Configuration.Effective, await app.CapabilitiesAsync());
        Check(Wire.Encode(vm.BuildStructuredConfiguration()) == Wire.Encode(startup.Build()), "first configuration and daily editor preserve an identical complete candidate");
        vm.StructuredPolicy!.StationCode = "SYSTEM-EDIT"; vm.StructuredPolicy.BarcodePattern = "NEW[0-9]+"; vm.ConfigurationReason = "Synthetic parameter refactor verification";
        var revision = (await app.SnapshotAsync()).Configuration.Revision;
        app.Boundary = stage => { if (stage == "AfterConfigurationStaged") throw new InvalidOperationException("Synthetic post-stage audit refusal"); };
        await vm.SaveStructuredConfigurationAsync();
        var saved = (await app.SnapshotAsync()).Configuration;
        Check(vm.ConfigurationSubmissionOutcome == "PendingRestart" && saved.Revision == revision + 1 && saved.Pending!.StationCode == "SYSTEM-EDIT" && saved.Effective.BarcodeFilter!.Pattern == "OK[0-9]+", "post-write Rejected is reconciled from authority; saving does not apply the new rule");
        Check(!vm.HasUnsavedConfiguration && Wire.Encode((await app.SnapshotAsync()).Operations.Single(o => o.Id == original.Id).Wcs) == frozen, "confirmed save accepts only its draft baseline and preserves the original request bytes");
        app.Boundary = null;
        var pendingRepeat = await app.StageConfigurationAsync(saved.Revision, saved.Pending!, "Synthetic existing Pending");
        Check(pendingRepeat.Status == "PendingRestart" && (await app.SnapshotAsync()).Configuration.Revision == saved.Revision,
            "identical Pending remains idempotent after the no-change guard: " + pendingRepeat.Status + " / " + pendingRepeat.Reason);
        var staleNoChange = await app.StageConfigurationAsync(saved.Revision - 1, saved.Effective, "Synthetic stale no-change");
        Check(staleNoChange.Status == "Rejected" && (await app.SnapshotAsync()).Configuration.Pending!.StationCode == "SYSTEM-EDIT",
            "stale CAS cannot disguise itself as unchanged or discard Pending");
        var proxy = DispatchProxy.Create<IManagementParcelFixture, SaveProbe>(); var probe = (SaveProbe)(object)proxy; probe.Inner = app;
        probe.FailedInspectionsRemaining = probe.UnknownInspectionsRemaining = 1;
        var pendingVm = new ParcelViewModel(proxy, "待核对", "合成验证"); await pendingVm.RefreshAsync(); await pendingVm.LoadCapabilitiesAsync(); pendingVm.ConfigurationReason = "Synthetic uncertain result"; pendingVm.StructuredPolicy!.ResidentHistory = "1700";
        await pendingVm.SaveStructuredConfigurationAsync();
        Check(!pendingVm.HasUnconfirmedConfigurationSubmission && !pendingVm.HasUnsavedConfiguration &&
            pendingVm.ConfigurationSubmissionOutcome == "PendingRestart" && probe.StageCalls == 1 && probe.InspectionCalls == 3,
            "readback recovers from both transport failure and Unknown without a second submission");
        var stale = new ParcelViewModel(app, "旧CAS", "合成验证"); await stale.RefreshAsync(); await stale.LoadCapabilitiesAsync();
        pendingVm.StructuredPolicy.ResidentHistory = "1800"; pendingVm.ConfigurationReason = "Synthetic newer revision for CAS conflict"; await pendingVm.SaveStructuredConfigurationAsync();
        var beforeStale = (await app.SnapshotAsync()).Configuration; var beforeStaleBytes = Wire.Encode(beforeStale);
        stale.StructuredPolicy!.ResidentHistory = "1900"; stale.ConfigurationReason = "Synthetic stale CAS"; await stale.SaveStructuredConfigurationAsync();
        Check(stale.ConfigurationSubmissionOutcome == "Conflict" && stale.HasUnsavedConfiguration && stale.StructuredPolicy.ResidentHistory == "1900" && Wire.Encode((await app.SnapshotAsync()).Configuration) == beforeStaleBytes, "CAS conflict preserves input and cannot replace the saved candidate");
        // Headless editor has no window timer. Refresh after the stale-CAS
        // assertion before checking validation of the next, distinct draft.
        await stale.RefreshAsync();
        var invalidRevision = stale.Snapshot!.Configuration.Revision; stale.StructuredPolicy.ReadTimeoutMs = "bad";
        _ = stale.ConfigurationEditorState;
        await stale.SaveStructuredConfigurationAsync();
        Check(stale.HasUnsavedConfiguration && stale.StructuredPolicy.ReadTimeoutMs == "bad" && stale.ParameterEditor!.Issues.Any(i => i.Path == "ReadTimeoutMs") && (await app.SnapshotAsync()).Configuration.Revision == invalidRevision,
            "reading editor status preserves invalid dirty text; explicit save locates the field error without saving or contacting a device");
        stale.StructuredPolicy.ReadTimeoutMs = "1000"; stale.StructuredPolicy.BackupEnabled = true;
        stale.StructuredPolicy.BackupDirectory = Path.Combine(root, "scheduled-backups");
        stale.StructuredPolicy.BackupIntervalMinutes = "bad"; stale.StructuredPolicy.BackupMaximumSets = "0";
        stale.ParameterEditor!.ValidateFields();
        Check(stale.ParameterEditor.Issues.Any(i => i.Path == "BackupIntervalMinutes") && stale.ParameterEditor.Issues.Any(i => i.Path == "BackupMaximumSets") && !stale.ParameterEditor.Issues.Any(i => i.Path == "BackupDirectory") && stale.StructuredPolicy.BackupIntervalMinutes == "bad" && (await app.SnapshotAsync()).Configuration.Revision == invalidRevision,
            "backup numeric errors locate their actual fields, retain invalid text and never blame a valid directory or save");
        stale.StructuredPolicy.BackupEnabled = false;
        var heldProxy = DispatchProxy.Create<IManagementParcelFixture, SaveProbe>(); var heldProbe = (SaveProbe)(object)heldProxy; heldProbe.Inner = app; heldProbe.FailInspection = true;
        var heldVm = new ParcelViewModel(heldProxy, "校验期间编辑", "合成验证"); await heldVm.RefreshAsync(); await heldVm.LoadCapabilitiesAsync(); heldVm.ConfigurationReason = "Synthetic validation race";
        heldVm.StructuredPolicy!.ResidentHistory = "2000"; heldProbe.HoldValidation = true; var heldSave = heldVm.SaveStructuredConfigurationAsync();
        try
        {
            await heldProbe.ValidationEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            heldVm.StructuredPolicy.ResidentHistory = "2100"; heldProbe.ValidationRelease.TrySetResult(); await heldSave;
        }
        finally { heldProbe.ValidationRelease.TrySetResult(); await heldSave.WaitAsync(TimeSpan.FromSeconds(5)); }
        Check(heldVm.NeedsConfigurationReload && heldVm.HasUnconfirmedConfigurationSubmission &&
            heldProbe.StageCalls == 1 && heldProbe.InspectionCalls == 3,
            "three failed reads expose configuration reload and retain the original submission identity");
        heldProbe.FailInspection = false; await heldVm.InspectLastSaveAsync();
        Check(heldVm.HasUnsavedConfiguration && heldVm.StructuredPolicy.ResidentHistory == "2100" && (await app.SnapshotAsync()).Configuration.Pending!.Retention!.ResidentHistory == 2000, "late authority inspection accepts only the pre-validation submission while newer input remains unsaved");
        heldVm.StructuredPolicy.ResidentHistory = "2000"; Check(!heldVm.HasUnsavedConfiguration && heldProbe.StageCalls == 1, "returning to the inspected original candidate restores its exact clean baseline without resubmission");
        var previewRevision = (await app.SnapshotAsync()).Configuration.Revision;
        var policy = new BarcodeFilterPolicy("OK[0-9]+"); var preview = await app.TestBarcodeFilterAsync(policy, ["bad", "OK003"]);
        Check(preview.SelectedCode == "OK003" && (await app.SnapshotAsync()).Configuration.Revision == previewRevision, "sample test shares the bounded matcher and has no configuration side effect");
        var beforeDuplicate = app.WorkerProgress().Single(w => w.Position == "left").Processed + app.WorkerProgress().Single(w => w.Position == "left").ObservedOnly;
        factory.Emit(reader, "Read", "third-entity", ["OK003"], "duplicate-original");
        await CameraRoundHarness.Until(() => Task.FromResult(app.WorkerProgress().Single(w => w.Position == "left").Processed + app.WorkerProgress().Single(w => w.Position == "left").ObservedOnly > beforeDuplicate));
        var duplicate = await app.SnapshotAsync();
        Check(duplicate.Operations.Count(o => o.AdmissionId == "third-entity") == 1 && Wire.Encode(duplicate.Operations.Single(o => o.Id == original.Id).Wcs) == frozen, "old identity while paused cannot replay its original request or pollute current input projection");
    }
    public class SaveProbe : DispatchProxy
    {
        public IParcelApplication Inner = null!; public bool FailInspection, HoldValidation;
        public int StageCalls, InspectionCalls, FailedInspectionsRemaining, UnknownInspectionsRemaining;
        public TaskCompletionSource ValidationEntered = new(TaskCreationOptions.RunContinuationsAsynchronously), ValidationRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<BusinessReceipt> Validate(ParcelConfiguration candidate)
        { if (HoldValidation) { HoldValidation = false; ValidationEntered.TrySetResult(); await ValidationRelease.Task; } return await Inner.ValidateConfigurationAsync(candidate); }
        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method!.Name == nameof(IParcelApplication.InspectConfigurationSubmissionAsync))
            {
                InspectionCalls++;
                if (FailInspection || FailedInspectionsRemaining-- > 0) throw new IOException("Synthetic authority read failure");
                if (UnknownInspectionsRemaining-- > 0)
                    return Task.FromResult(new ConfigurationSubmissionResult("Unknown", "Synthetic ledger unavailable", (long)args![1]!, ""));
            }
            if (method.Name == nameof(IParcelApplication.ValidateConfigurationAsync)) return Validate((ParcelConfiguration)args![0]!);
            if (method.Name == nameof(IParcelApplication.StageConfigurationAsync)) StageCalls++;
            try { return method.Invoke(Inner, args); } catch (TargetInvocationException ex) { System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex.InnerException!).Throw(); throw; }
        }
    }

    sealed record MutableConfiguration(Dictionary<string, string> Values);
    internal static void ConfigurationOwnership(string root)
    {
        var seed = new MutableConfiguration(new() { ["original"] = "seed" });
        var revisions = new ConfigurationRevisions<MutableConfiguration>(Path.Combine(root, "configuration.json"), seed, _ => []);
        seed.Values["original"] = "changed";
        Check(revisions.Current.Effective.Values["original"] == "seed", "configuration seed is a defensive snapshot");
        var candidate = new MutableConfiguration(new() { ["candidate"] = "saved" });
        var staged = revisions.Stage(revisions.Current.Revision, candidate);
        candidate.Values["candidate"] = "caller"; staged.Pending!.Values["candidate"] = "returned";
        var exposed = revisions.Current; exposed.Pending!.Values["candidate"] = "snapshot";
        Check(revisions.Current.Pending!.Values["candidate"] == "saved", "caller, returned receipt and public snapshots cannot mutate the configuration ledger");
        _ = revisions.BeginActivation(_ => true, value => value.Values["candidate"] = "preflight");
        var attempt = revisions.Current.Activation!.Id;
        try { revisions.Stage(revisions.Current.Revision, candidate); throw new Exception("staging during activation was accepted"); }
        catch (InvalidOperationException) { }
        try { revisions.FailActivation(Wire.Id(), seed, candidate, new IOException("wrong attempt")); throw new Exception("wrong activation failure was accepted"); }
        catch (InvalidOperationException) { }
        Check(revisions.Current.Activation!.Id == attempt && revisions.Current.Pending!.Values["candidate"] == "saved", "activation callback, staging and foreign failure cannot replace the active candidate");
        revisions.ConfirmActivation(attempt);
        Check(revisions.Current.Effective.Values["candidate"] == "saved", "activation confirms the exact frozen candidate");
        revisions.Stage(revisions.Current.Revision, seed); var revision = revisions.Current.Revision;
        if (OperatingSystem.IsWindows())
        {
            using var blocked = new FileStream(Path.Combine(root, "configuration.json"), FileMode.Open, FileAccess.Read, FileShare.Read);
            var failed = false;
            try { revisions.BeginActivation(_ => true, _ => { }); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { failed = true; }
            Check(failed && revisions.Current.Revision == revision && revisions.Current.Status == "PendingRestart",
                "failed activation publication does not rewrite an uncommitted transition as activation failure");
        }
    }
}

static partial class SportmasterRcs
{
    public static void ParameterStaticChecks(string workspace)
    {
        var binding = Binding("http://127.0.0.1:1/rcs/sorter/api");
        var c = HeartbeatConfiguration(workspace, binding);
        var launch = new BusinessLaunch(workspace, Path.Combine(Path.GetTempPath(), "ipc-static-" + Wire.Id()), null, null);
        void Reject(ParcelConfiguration candidate, string expected)
        {
            var factory = new ParcelCapabilityFactory(launch);
            try { factory.ValidateStructure(candidate); throw new Exception("Expected static preflight rejection: " + expected); }
            catch (InvalidDataException ex) when (ex.Message.Contains(expected, StringComparison.Ordinal)) { Console.WriteLine("PASS PARAM01: save-time static preflight rejects " + expected + " without constructing a component"); }
        }
        Reject(c with { StationCode = null }, "StationCode");
        var duplicate = binding with { Parameters = new(binding.Parameters) { ["right-bcr-code"] = binding.Parameters["left-bcr-code"] } };
        Reject(c with { Wcs = duplicate }, "distinct");
        var missing = binding with { Parameters = new(binding.Parameters.Where(p => p.Key != "left-bcr-code")) };
        var optional = new Ipc.Integrations.SportmasterRcs.SportmasterRcsTaskService(missing);
        optional.ConfigureRuntime(c with { Wcs = missing });
        optional.DisposeAsync().AsTask().GetAwaiter().GetResult();
        Console.WriteLine("PASS PARAM01: empty left camera code is valid and leaves that lane disabled");
        Reject(c with { Wcs = binding with { Target = "http://127.0.0.1:1/wrong" } }, "/rcs/sorter/api");
    }
}
