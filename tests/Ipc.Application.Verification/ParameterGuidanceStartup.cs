using Ipc.Application.Contracts;
using Ipc.Application.ParcelFlow;
using Ipc.Application.ParcelFlow.Desktop;
using Ipc.Application.Sportmaster;
using Ipc.Assembly;
using Ipc.Platform;

static class ParameterGuidanceStartup
{
    static void Check(bool value, string reason)
    { if (!value) throw new Exception("FAIL PGS01: " + reason); Console.WriteLine("PASS PGS01: " + reason); }
    public static async Task Run(string workspace, string root)
    {
        var flow = new SportmasterFlow(); var initial = flow.InitialConfiguration();
        Check(initial.Retention is { DiagnosticLogDays: 7, HistoryDays: 14 } && initial.DeferredConnections?.Length == 3,
            "new stations keep fourteen days of completed records, seven days of logs and explicitly deferred left/right/RCS connections");
        var offlineLaunch = new BusinessLaunch(Path.Combine(root, "offline-config"), Path.Combine(root, "offline-data"), null, null);
        var offline = new ParcelStartupMaintenance(offlineLaunch, flow, () => new ParcelCapabilityFactory(offlineLaunch), () => { });
        var document = await offline.ReadAsync();
        var report = await offline.CheckAsync(document.Candidate!);
        Check(report.Checks.All(c => c.Status != "FAIL"), "the actual offline first-run checker accepts deferred Production connections without starting them");
        var saved = await offline.RepairInitialAsync(document.ConfigurationHash, document.Candidate!, "synthetic first configuration");
        Check(saved.Candidate!.DeferredConnections?.Length == 3 && File.Exists(Path.Combine(offlineLaunch.ConfigurationDirectory, "business.json")) &&
            (!Directory.Exists(offlineLaunch.DataRoot) || !Directory.EnumerateFiles(offlineLaunch.DataRoot, "*.db", SearchOption.AllDirectories).Any()),
            "first-run persistence saves the explicit Production candidate without creating device sessions or a substitute business database");
        var launch = new BusinessLaunch(Path.Combine(root, "config"), Path.Combine(root, "data"), null, null);
        await using var factory = new ParcelCapabilityFactory(launch);
        factory.ValidateStructure(initial);
        var catalog = factory.Catalog();
        var draft = new StartupConfigurationDraft(initial, catalog with { Providers = catalog.Providers.Where(p => p.Kind is not ("login" or "weight")).ToArray() });
        var editor = draft.CreateParameterEditor((p, codes) => Task.FromResult(BarcodeFiltering.Select(p, codes)));
        Check(editor.ValidateFields() && Wire.Encode(draft.Build()) == Wire.Encode(initial),
            "SM startup requires no unused login or weight provider; incomplete connections round-trip without defaults added");
        var rcs = draft.Capabilities.Single(ParameterOwnership.IsRcs);
        Check(!rcs.Parameters.Any(p => p.Field.Key == "quantity") && !draft.Build().Wcs!.Parameters.ContainsKey("quantity") &&
            ParcelBindings.Readers(draft.Build()).All(r => r.Driver == "hikrobot-mvs-reader" && r.Parameters!["entity.mode"] == "read-result"),
            "current built-in reader selects the confirmed per-result RCS policy without PLC; quantity is absent");
        var mode = draft.Readers[0].Parameters.Single(p => p.Field.Key == "entity.mode");
        Check(!mode.Field.ReadOnly && mode.Field.Choices!.SequenceEqual(["read-result", "observe-only"]) &&
            draft.Readers[0].Parameters.Single(p => p.Field.Key == "acquisition.trigger").Value == "off" &&
            draft.Build().DeferredConnections!.Contains(initial.Reader.DeviceId) &&
            draft.Build().Reader.Parameters!["entity.mode"] == "read-result" && initial.Reader.Parameters!["entity.mode"] == "read-result",
            "current SDK declares per-result reporting; continuous capture remains deferred and editing never starts acquisition");
        var frozen = Wire.Encode(initial);
        draft.Policy.StationCode = "SYNTHETIC-STATION";
        Check(draft.Build().StationCode == "SYNTHETIC-STATION" && Wire.Encode(initial) == frozen,
            "one station draft persists the common request and heartbeat identity without changing the original configuration");
        Check(rcs.Parameters.All(p => !p.Field.Key.EndsWith("-station-code", StringComparison.Ordinal)),
            "RCS catalog contains no per-position station parameters or paired migration input");
        draft.Readers[0].Parameters.Single(p => p.Field.Key == "device.serial").Value = "SYNTH-PARTIAL";
        Check(!editor.ValidateFields() && editor.Issues.Any(i => i.Path.EndsWith("/device.ip")), "activating an incomplete camera restores required field validation");
        draft.Readers[0].Parameters.Single(p => p.Field.Key == "device.serial").Value = "";
        var state = draft.Capture(); draft.Readers[0].ConfigureLater = false; draft.Restore(state);
        Check(draft.Readers[0].ConfigureLater && draft.WithRestored(state).Build().DeferredConnections?.Length == 3, "raw startup drafts preserve deferred connections and incomplete input");
        var legacy = initial with { Retention = null, DeferredConnections = null };
        var legacyDraft = new StartupConfigurationDraft(legacy, factory.Catalog());
        Check(legacyDraft.Policy.DiagnosticLogDays == "" && legacyDraft.Policy.HistoryDays == "" && legacyDraft.Readers.All(r => r.ConfigureLater),
            "old omitted retention stays unchanged while empty cameras use the current implicit omission rule");
        var unfinished = new StartupConfigurationDraft(legacy, factory.Catalog(), initializeDefaults: true);
        Check(unfinished.Policy.DiagnosticLogDays == "7" && unfinished.Policy.HistoryDays == "14" && unfinished.Readers.All(r => r.ConfigureLater) && legacy.Retention is null,
            "an older unfinished installer seed receives first-run defaults in the editable candidate without modifying the seed or existing deployment policy");
        var invalid = initial with { DeferredConnections = ["unknown"] };
        Check(flow.Validate(invalid).Length > 0, "unknown deferred identities are rejected by Application rules");
        try { factory.ValidateStructure(initial with { DeferredConnections = null }); throw new Exception("unexpected valid active configuration"); }
        catch (InvalidDataException) { Check(true, "removing deferred state restores real adapter configuration validation"); }
        var c = draft.Build() with { Mode = RunMode.Simulation, StationId = "deferred-" + Wire.Id() };
        var oldReaders = c.Topology!.Readers.Select((r, i) => i != 0 ? r : r with { Parameters = new(r.Parameters!) { ["entity.mode"] = "observe-only" } }).ToArray();
        c = c with { Reader = oldReaders[0], Topology = c.Topology with { Readers = oldReaders } };
        try { factory.ValidateStructure(c with { Wcs = c.Wcs! with { Parameters = new(c.Wcs.Parameters) { ["quantity"] = "7" } } }); throw new Exception("旧数量参数被待配置状态绕过"); }
        catch (InvalidDataException) { Check(true, "deferred RCS refuses obsolete quantity before opening resources"); }
        Directory.CreateDirectory(launch.ConfigurationDirectory); Wire.AtomicWrite(Path.Combine(launch.ConfigurationDirectory, "business.json"), c);
        await using (var app = new ParcelRuntime(launch, flow, new ParcelCapabilityFactory(launch)) { RuntimeIdentityPreflight = () => { } })
        {
            await app.StartAsync(default);
            var snapshot = await app.SnapshotAsync();
            Check(snapshot.Configuration.Effective.DeferredConnections?.Length == 3 && !snapshot.Availability!.Resume && !snapshot.Availability.Admit && snapshot.Operations.Length == 0,
                "actual runtime opens with incomplete connections but refuses resume and admission");
            Check(snapshot.BlockingReasons.Any(r => r.Contains("连接待配置")) && snapshot.Health.All(h => !h.Ready) && snapshot.Devices!.All(d => d.Health != DeviceHealth.Ready),
                "pending dependencies report unavailable health with an actionable configuration reason");
            Check(!app.EmitReferenceAt("left", "synthetic", "CODE", "event"), "deferred sources expose no simulated input fallback");
            var vm = new ParcelViewModel(app, "synthetic", "synthetic", "sportmaster");
            await vm.RefreshAsync();
            await app.CommandAsync(new(Wire.Id(), snapshot.Revision, "Pause"));
            await ManagementModeFixture.Authorize(app); await vm.LoadCapabilitiesAsync();
            var requestDeadline = vm.CapabilityDrafts.Single(ParameterOwnership.IsRcs).Parameters.Single(p => p.Field.Key == "request-timeout-ms");
            requestDeadline.Value = "1500";
            Check(vm.GetConfigurationChangeItems().Any(i => i.Path.EndsWith("/request-timeout-ms", StringComparison.Ordinal) && i.Before == "1000 毫秒" && i.After == "1500 毫秒"),
                "RCS review uses the effective omitted default and milliseconds, matching the actual schema/editor");
            requestDeadline.Value = "1000";
            var scanCandidate = vm.BuildStructuredConfiguration();
            var policySnapshot = await app.SnapshotAsync();
            Check(vm.HasUnsavedConfiguration && scanCandidate.Reader.Parameters?.GetValueOrDefault("entity.mode") == "read-result" &&
                scanCandidate.Wcs?.Parameters.ContainsKey("quantity") == false && policySnapshot.Configuration.Effective.Reader.Parameters?.GetValueOrDefault("entity.mode") == "observe-only" && policySnapshot.Configuration.Effective.Wcs?.Parameters.ContainsKey("quantity") == false,
                "current fixed reporting policy is an unsaved reviewable change; effective historical observation policy remains unchanged");
            foreach (var p in vm.ReaderDrafts[0].Capability.Parameters) p.Value = p.Field.Key switch { "device.ip" => "192.0.2.10", "device.serial" => "SYNTH-SERIAL-0", _ => p.Value };
            vm.ReaderDrafts[0].Capability.ConfigureLater = false;
            Check(vm.HasUnsavedConfiguration && vm.GetConfigurationChangeItems().Any(i => i.Label == "稍后配置的连接"), "daily deferred-state edits participate in dirty tracking and save review");
            foreach (var p in vm.ReaderDrafts[0].Capability.Parameters.Where(p => p.Field.Key is "device.ip" or "device.serial")) p.Value = "";
            Check(vm.BuildStructuredConfiguration().DeferredConnections?.Length == 3, "the daily editor preserves the same complete deferred candidate");
            vm.StructuredPolicy!.ResidentHistory = "65"; vm.ConfigurationReason = "synthetic deferred revision";
            await CameraRoundHarness.Until(async () => { await vm.RefreshAsync(); return vm.Fresh; });
            await vm.SaveStructuredConfigurationAsync();
            var pending = await app.SnapshotAsync();
            Check(pending.Configuration.Pending?.DeferredConnections?.Length == 3 && pending.Configuration.Effective.QueueCapacity == c.QueueCapacity &&
                pending.Configuration.Pending.Retention!.ResidentHistory == 65 && pending.Operations.Length == 0,
                "daily deferred configuration saves through the existing Pending revision without applying it or creating requests");
            await app.StopAsync(default);
        }
        var data = Path.Combine(launch.DataRoot, c.Mode.ToString(), c.StationId, c.ApplicationId);
        var configuration = Path.Combine(data, "configuration.json");
        var businessDatabase = Path.Combine(data, c.ApplicationId + ".db");
        var original = ConfigurationRevisions<ParcelConfiguration>.ReadCurrentEnvelope(File.ReadAllText(configuration));
        var configurationHash = Wire.FileHash(configuration);
        var databaseHash = Wire.FileHash(businessDatabase);
        var authorized = false;
        await using var repair = new ParcelStartupMaintenance(launch, flow, () => new ParcelCapabilityFactory(launch),
            () => { if (!authorized) throw new UnauthorizedAccessException(); })
        {
            MaintenanceWorkspace = () => Directory.CreateDirectory(Path.Combine(root, "maintenance-" + Wire.Id())).FullName
        };
        try { await repair.ResetToStartupBaselineAsync(configurationHash); throw new Exception("Baseline reset accepted without authority."); }
        catch (UnauthorizedAccessException) { }
        authorized = true;
        try { await repair.ResetToStartupBaselineAsync("stale"); throw new Exception("Baseline reset accepted a stale configuration hash."); }
        catch (InvalidOperationException error) when (error.Message.Contains("配置已变化", StringComparison.Ordinal)) { }
        Check(Wire.FileHash(configuration) == configurationHash && Wire.FileHash(businessDatabase) == databaseHash,
            "baseline reset rejects absent authority and stale configuration without writing either store");
        await repair.ResetToStartupBaselineAsync(configurationHash);
        var restored = ConfigurationRevisions<ParcelConfiguration>.ReadCurrentEnvelope(File.ReadAllText(configuration));
        Check(restored.Revision == original.Revision + 1 &&
            Wire.Encode(restored.Pending) == Wire.Encode(original.Effective) &&
            Wire.Encode(restored.Effective) == Wire.Encode(original.Effective) && Wire.FileHash(businessDatabase) == databaseHash,
            "offline reset stages the station's effective configuration and preserves its database and identity");
        Console.WriteLine("PASS PGS01 COMPLETE");
    }
}
