using Ipc.Platform;

static class IndustrialVersionPruning
{
    public static async Task Run(string workspace, string root)
    {
        var checks = 0;
        void Check(bool value, string detail) { if (!value) throw new Exception("FAIL IE01-PRUNE " + detail); checks++; Console.WriteLine("PASS IE01-PRUNE " + detail); }
        void Reject<T>(Action action, string detail) where T : Exception
        { try { action(); } catch (T) { Check(true, detail); return; } throw new Exception("Expected " + typeof(T).Name + ": " + detail); }
        DeploymentPruneRecord Record(string name, out string area)
        {
            area = Path.Combine(root, name); Directory.CreateDirectory(area);
            var owned = Path.Combine(area, "app", "Ipc.Synthetic.dll"); Directory.CreateDirectory(Path.GetDirectoryName(owned)!);
            File.WriteAllText(owned, "synthetic old version only");
            var plan = new DeploymentPrunePlan("synthetic-reviewed", Wire.Id(), "sportmaster", "registration", true, "synthetic plan",
                [new(area, new() { ["app/Ipc.Synthetic.dll"] = Wire.FileHash(owned) })], [new(Path.Combine(root, "current"), "current"), new(Path.Combine(root, "previous"), "fallback")], false, Automatic: true);
            return new(1, DateTimeOffset.UtcNow, plan, "Prepared", [], "synthetic-Windows-admin");
        }
        var normal = Record("complete", out var ordinary);
        var current = Path.Combine(root, "current"); var previous = Path.Combine(root, "previous");
        Directory.CreateDirectory(current); Directory.CreateDirectory(previous);
        File.WriteAllText(Path.Combine(current, "keep.txt"), "current"); File.WriteAllText(Path.Combine(previous, "keep.txt"), "previous");
        DeploymentPruneRecord? saved = null;
        var completed = WindowsDeploymentSetup.ApplyVersionPruning(normal, "synthetic-receipt", () => "registration", state => saved = state);
        Check(completed.Status == "Completed" && saved?.Status == "Completed" && !Directory.Exists(ordinary), "actual inventoried file and empty parents removed");
        Check(File.Exists(Path.Combine(current, "keep.txt")) && File.Exists(Path.Combine(previous, "keep.txt")), "current and previous program directories untouched");
        var again = WindowsDeploymentSetup.ApplyVersionPruning(normal, "synthetic-receipt", () => "registration", state => saved = state);
        Check(again.Status == "Completed", "same fixed deletion list is idempotent after missing-root completion");

        var changed = Record("changed", out var changedArea);
        File.WriteAllText(Path.Combine(changedArea, "app", "Ipc.Synthetic.dll"), "changed bytes");
        var writes = 0;
        Reject<InvalidDataException>(() => WindowsDeploymentSetup.ApplyVersionPruning(changed, "receipt", () => "registration", _ => writes++), "changed bytes reject entire list before receipt/deletion");
        Check(writes == 0 && File.ReadAllText(Path.Combine(changedArea, "app", "Ipc.Synthetic.dll")) == "changed bytes", "changed original retained");
        var swapped = Record("changed-at-commit", out var swappedArea); var swappedFile = Path.Combine(swappedArea, "app", "Ipc.Synthetic.dll");
        DeploymentPruneRecord? swappedSaved = null;
        Reject<InstallationOutcomeUnknownException>(() => WindowsDeploymentSetup.ApplyVersionPruning(swapped, "receipt", () => "registration", state =>
        {
            swappedSaved = state;
            if (state.Status == "Prepared") File.WriteAllText(swappedFile, "different bytes after initial validation");
        }), "replacement after irreversible boundary preserves original unknown operation rather than a false completed receipt");
        Check(swappedSaved?.Status == "Prepared" && File.ReadAllText(swappedFile) == "different bytes after initial validation",
            "real deletion checks reviewed bytes on the same Windows deletion handle and retains the replaced file");
        var stale = Record("stale", out var staleArea);
        Reject<InvalidOperationException>(() => WindowsDeploymentSetup.ApplyVersionPruning(stale, "receipt", () => "other-registration", _ => writes++), "registration CAS protects scope before first deletion");
        Check(writes == 0 && File.Exists(Path.Combine(staleArea, "app", "Ipc.Synthetic.dll")), "stale plan has no write side effects");
        Reject<InvalidDataException>(() => WindowsDeploymentSetup.ApplyVersionPruning(stale with { Plan = stale.Plan with { Retain = [new(staleArea, "must retain")] } }, "receipt", () => "registration", _ => writes++), "retained fallback cannot enter deletion scope even with matching registration");
        var cancelled = Record("cancel-before-first-delete", out var cancelledArea);
        using (var cancellation = new MaintenanceExecution())
        {
            Reject<OperationCanceledException>(() => WindowsDeploymentSetup.ApplyVersionPruning(cancelled, "receipt", () => "registration", state =>
            {
                saved = state; if (state.Status == "Prepared") cancellation.TryCancel();
            }, cancellation), "actual cancellation after prepared intent is accepted before first deletion");
            Check(saved?.Status == "NotStarted" && File.Exists(Path.Combine(cancelledArea, "app", "Ipc.Synthetic.dll")), "known pre-delete cancellation finalizes original without deleting files or pinning future maintenance");
        }

        var extra = Record("extra", out var extraArea);
        File.WriteAllText(Path.Combine(extraArea, "operator-note.txt"), "unlisted original retained");
        var extras = WindowsDeploymentSetup.ApplyVersionPruning(extra, "receipt", () => "registration", _ => { });
        Check(extras.Status == "CompletedWithRetainedFiles" && File.Exists(Path.Combine(extraArea, "operator-note.txt")), "unlisted extras remain with explicit terminal receipt");
        Check(!File.Exists(Path.Combine(extraArea, "app", "Ipc.Synthetic.dll")), "extras never cause recursive deletion");
        var locked = Record("locked", out var lockedArea);
        var lockedFile = Path.Combine(lockedArea, "app", "Ipc.Synthetic.dll");
        using (var holding = new FileStream(lockedFile, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var partial = WindowsDeploymentSetup.ApplyVersionPruning(locked, "receipt", () => "registration", state => saved = state);
            Check(partial.Status == "Partial" && File.Exists(lockedFile), "actual locked inventoried file stays Partial without reboot scheduling");
        }
        var resumed = WindowsDeploymentSetup.ApplyVersionPruning(locked, "receipt", () => "registration", state => saved = state);
        Check(resumed.Status == "Completed" && !Directory.Exists(lockedArea), "closing owner allows original fixed list continuation");
        var lost = Record("receipt-loss", out var lostArea);
        Reject<InstallationOutcomeUnknownException>(() => WindowsDeploymentSetup.ApplyVersionPruning(lost, "receipt", () => "registration", state =>
        {
            if (state.Status != "Prepared") throw new IOException("synthetic final receipt loss"); saved = state;
        }), "lost final receipt stays Unknown with prepared original");
        Check(saved?.Status == "Prepared" && !Directory.Exists(lostArea), "deletion facts are not inferred from a lost receipt");
        Check(WindowsDeploymentSetup.ApplyVersionPruning(lost, "receipt", () => "registration", _ => { }).Status == "Completed", "original intent resolves lost final receipt without new scope");
        var unsafeArea = Record("unsafe", out var unsafeRoot).Plan.Delete[0];
        Reject<InvalidDataException>(() => WindowsDeploymentSetup.ValidatePruneFiles([unsafeArea with { Files = new() { ["../outside"] = new string('a', 64) } }]), "path traversal denied before deleting any file");
        Reject<InvalidDataException>(() => WindowsDeploymentSetup.ValidatePruneFiles([unsafeArea, unsafeArea with { Root = Path.Combine(unsafeRoot, "app") }]), "overlapping roots denied");
        Reject<InvalidDataException>(() => WindowsDeploymentSetup.ValidatePruneFiles([unsafeArea with { Files = new() { ["app/Ipc.Synthetic.dll"] = "not-a-hash" } }]), "missing byte identity denied");
        var location = new DeploymentLocation("sportmaster", new string('a', 40), Path.Combine(root, "programs", "releases", "sportmaster-" + new string('a', 12) + "-" + Wire.Id()), "config", "data", "synthetic");
        WindowsDeploymentSetup.RequireVersionDirectory(Path.Combine(root, "programs"), location);
        Check(true, "actual installer version-directory grammar accepted");
        Reject<InvalidDataException>(() => WindowsDeploymentSetup.RequireVersionDirectory(Path.Combine(root, "programs"), location with { ReleaseRoot = Path.Combine(root, "programs") }), "program root cannot be used as a version deletion root");

        var graphRoot = Directory.CreateDirectory(Path.Combine(root, "generated-plan")).FullName;
        DeploymentLocation Build(char source) => new("sportmaster", new string(source, 40), Path.Combine(graphRoot, source.ToString()),
            Path.Combine(graphRoot, "config"), Path.Combine(graphRoot, "data"), "synthetic", DeploymentPlanIdentity: Wire.Hash("build-" + source));
        var a = Build('c'); var b = Build('a'); var currentBuild = Build('b') with { PreviousDeployment = b };
        DeploymentVersionFiles[] Inventory(DeploymentLocation deployment)
        {
            Directory.CreateDirectory(deployment.ReleaseRoot); var file = Path.Combine(deployment.ReleaseRoot, "Ipc.Synthetic.dll");
            File.WriteAllText(file, "1.0.0 source " + deployment.SourceCommit);
            return [new(deployment.ReleaseRoot, new() { ["Ipc.Synthetic.dll"] = Wire.FileHash(file) })];
        }
        var aFiles = Inventory(a); var bFiles = Inventory(b); _ = Inventory(currentBuild);
        DeploymentTransition[] chain = [new(a, b), new(b, currentBuild)];
        var generated = WindowsDeploymentSetup.BuildVersionPruningPlan("sportmaster", Wire.Id(), true, currentBuild, "registration", chain,
            [(a, aFiles), (b, bFiles)], [new(currentBuild.ReleaseRoot, "current"), new(b.ReleaseRoot, "registered rollback")], verifiedPredecessor: true);
        Check(generated.Allowed && generated.Delete.Single().Root == a.ReleaseRoot && generated.Retain.Any(r => r.Root == b.ReleaseRoot),
            "real plan generator selects oldest deployment among three same-version builds despite deliberately reversed commit ordering");
        var restoredCurrent = currentBuild with { DataRoot = Path.Combine(graphRoot, "restored-root"), RestoreHandoffHash = Wire.Hash("confirmed handoff") };
        var restoredChain = chain.Append(new DeploymentTransition(currentBuild, restoredCurrent)).ToArray();
        var afterRestore = WindowsDeploymentSetup.BuildVersionPruningPlan("sportmaster", Wire.Id(), true, restoredCurrent, "registration", restoredChain,
            [(a, aFiles), (b, bFiles)], [new(currentBuild.ReleaseRoot, "current"), new(b.ReleaseRoot, "rollback")], verifiedPredecessor: true);
        Check(afterRestore.Allowed && afterRestore.Delete.Single().Root == a.ReleaseRoot, "generated pruning plan preserves old-root ancestry after a verified restore changes data root");
        var noProof = WindowsDeploymentSetup.BuildVersionPruningPlan("sportmaster", Wire.Id(), true, restoredCurrent, "registration", chain,
            [(a, aFiles), (b, bFiles)], [new(currentBuild.ReleaseRoot, "current"), new(b.ReleaseRoot, "rollback")], verifiedPredecessor: true);
        Check(!noProof.Allowed && noProof.Retain.Any(r => r.Root == a.ReleaseRoot), "missing restore edge retains old builds rather than guessing a deployment order");
        var pinnedPlan = WindowsDeploymentSetup.BuildVersionPruningPlan("sportmaster", Wire.Id(), true, currentBuild, "registration", chain,
            [(a, aFiles), (b, bFiles)], [new(a.ReleaseRoot, "actual unresolved reference"), new(b.ReleaseRoot, "rollback")], verifiedPredecessor: true);
        Check(!pinnedPlan.Allowed, "a real retained reference wins over historical deployment eligibility in generated plan");
        var actualDeletion = WindowsDeploymentSetup.ApplyVersionPruning(new(1, DateTimeOffset.UtcNow, generated, "Prepared", [], "synthetic"), "generated-receipt", () => "registration", _ => { });
        Check(actualDeletion.Status == "Completed" && !Directory.Exists(a.ReleaseRoot) && Directory.Exists(b.ReleaseRoot) && Directory.Exists(currentBuild.ReleaseRoot),
            "generated plan drives actual deletion while current and registered rollback stay intact");

        await using var h = new ManualSupplyHarness(workspace, Path.Combine(root, "sqlite"), deferred: true);
        await h.StartAsync();
        await h.App.DisposeAsync();
        var directory = Path.Combine(h.Launch.DataRoot, h.Config.Mode.ToString(), h.Config.StationId, h.Config.ApplicationId);
        var database = Path.Combine(directory, h.Config.ApplicationId + ".db");
        var hash = Wire.FileHash(database);
        var deployment = WindowsDeploymentSetup.BuildVersionPruningPlan(h.Config.ApplicationId, Wire.Id(), false, currentBuild, "registration", chain,
            [(a, Inventory(a)), (b, bFiles)], [], automatic: true);
        Check(deployment is { Automatic: true, OrdinaryStartupConfirmed: false, Allowed: true } &&
            deployment.Delete.Single().Root == a.ReleaseRoot && deployment.Retain.Any(r => r.Root == b.ReleaseRoot),
            "automatic rotation selects only the older build without relying on manual confirmation");
        var rotation = WindowsDeploymentSetup.ApplyVersionPruning(new(1, DateTimeOffset.UtcNow, deployment, "Prepared", [], "synthetic"),
            "automatic-receipt", () => "registration", _ => { });
        Check(rotation.Status == "Completed" && !Directory.Exists(a.ReleaseRoot) && Directory.Exists(b.ReleaseRoot) &&
            Directory.Exists(currentBuild.ReleaseRoot) && Wire.FileHash(database) == hash,
            "automatic rotation leaves both active releases and the current business database unchanged");
        Console.WriteLine("IE01-PRUNE checks=" + checks + "; actual file/SQLite and locked files; protected catalog/Windows administrator/VM NOT_RUN");
    }
}
