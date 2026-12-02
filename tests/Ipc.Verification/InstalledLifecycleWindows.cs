using System.Reflection;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Ipc.Platform;
using Microsoft.Win32;

// Real protected deployment/ARP/Unicode shortcut transactions, with a unique
// synthetic product. No application-ID override, global policy replacement or
// production runtime/SDK is used to make the lifecycle pass.
[SupportedOSPlatform("windows")]
static class InstalledLifecycleWindows
{
    sealed record ChildReceipt(bool AdminEnabled, bool ProgramWriteDenied, bool NoDuplicate, string Source, string Data, bool CredentialReadable, bool CredentialWriteDenied);
    public static void Child(string[] args)
    {
        var options = args[1..].Chunk(2).ToDictionary(p => p[0], p => p[1]);
        MachineRuntimeSetup.EnsureRuntimeIdentity(_ => throw new Exception("Original installed machine policy must not be replaced"));
        using var identity = WindowsIdentity.GetCurrent();
        var admin = new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        if (admin) throw new Exception("Daily child is still elevated");
        var denied = false;
        try { File.AppendAllText(options["--program"], "UNEXPECTED WRITE"); }
        catch (UnauthorizedAccessException) { denied = true; }
        if (!denied) throw new Exception("Ordinary child changed a protected program file");
        var source = File.ReadAllText(options["--program"]);
        var data = File.ReadAllText(options["--data"]);
        var credential = options["--credential"];
        var credentialReadable = File.ReadAllText(credential).Contains("\"Credential\"", StringComparison.Ordinal);
        var credentialWriteDenied = false;
        try { using var writer = new FileStream(credential, FileMode.Open, FileAccess.Write); }
        catch (UnauthorizedAccessException) { credentialWriteDenied = true; }
        Wire.AtomicWrite(options["--receipt"], new ChildReceipt(admin, denied,
            !OrdinaryRuntimeProcess.RelaunchCurrentIfElevated([]), source, data, credentialReadable, credentialWriteDenied));
    }
    static void UpgradeAutoPrunesOlderVersionsAndKeepsPreviousForRollback(string evidence, string dataParent, string programRoot, SecurityIdentifier sid)
    {
        void Check(bool ok, string reason) { if (!ok) throw new Exception(reason); Console.WriteLine("PASS INSTALLED-MAINTENANCE " + reason); }
        var application = "maintenance-" + Wire.Id()[..12];
        var data = Path.Combine(dataParent, application); var seeds = Directory.CreateDirectory(Path.Combine(evidence, application + "-seed")).FullName;
        File.WriteAllText(Path.Combine(seeds, "business.json"), "{\"SyntheticMaintenance\":true}");
        DeploymentMedia Media(char source)
        {
            var root = Directory.CreateDirectory(Path.Combine(evidence, application + "-media-" + source)).FullName;
            foreach (var area in new[] { "app", "desktop" })
            {
                var directory = Directory.CreateDirectory(Path.Combine(root, area)).FullName;
                var names = area == "app" ? new[] { "Ipc.Assembly.exe", "Ipc.Assembly.dll", "Ipc.Platform.dll", "config/business.json" } : new[] { "Ipc.Desktop.exe", "config/business.json" };
                foreach (var name in names)
                {
                    var file = Path.Combine(directory, name); Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                    if (name.EndsWith("business.json", StringComparison.Ordinal)) File.Copy(Path.Combine(seeds, "business.json"), file);
                    else File.WriteAllText(file, "SYNTHETIC NEVER EXECUTED " + source);
                }
                var files = names.ToDictionary(n => n, n => Wire.FileHash(Path.Combine(directory, n)));
                var contract = Wire.Hash("same current contract");
                var compatibility = new DeploymentRuntimeCompatibility(1, 14, 3, LocalManagementMode.CredentialSchemaVersion,
                    LocalManagementMode.AuthorityVersion, RecoverySecurityPolicy.CurrentEpoch, DeploymentRuntimeCompatibility.CurrentLifecycleProtocol,
                    "1.0.0", contract, DeploymentRuntimeCompatibility.DependencyHash(files));
                Wire.AtomicWrite(Path.Combine(directory, DeploymentRuntimeCompatibility.FileName), compatibility);
                files.Add(DeploymentRuntimeCompatibility.FileName, Wire.FileHash(Path.Combine(directory, DeploymentRuntimeCompatibility.FileName)));
                Wire.AtomicWrite(Path.Combine(directory, "application-release.json"), new ApplicationRelease(2, application, new string(source, 40), ["synthetic"], ["standard"], files, source == 'b' ? "1.2.0" : source == 'a' ? "1.1.0" : "1.0.0", CompatibilitySha256: contract));
            }
            return DeploymentMedia.Inspect(root, application);
        }
        WindowsDeploymentRequest Request(DeploymentMedia medium) => new(medium.Root, application, medium.SourceCommit, sid.Value, data, seeds, RunMode.Simulation,
            null, null, [], ConfigurationHashes: new() { ["business.json"] = Wire.FileHash(Path.Combine(seeds, "business.json")) }, ProgramRoot: programRoot,
            ExpectedRegistrationHash: File.Exists(WindowsDeploymentSetup.Registration(application)) ? Wire.FileHash(WindowsDeploymentSetup.Registration(application)) : null,
            Shortcuts: new(false, false), OperationId: Wire.Id())
        { Recovery = new() };
        DeploymentLocation Install(WindowsDeploymentRequest request, Action<DeploymentLocation>? projection = null) => WindowsDeploymentSetup.Install(request, _ => { }, projection ?? (_ => { }));
        var oldest = Install(Request(Media('c'))); var previous = Install(Request(Media('a')));
        var marker = Path.Combine(data, "original-request.txt"); File.WriteAllText(marker, "SYNTHETIC");
        var locked = Path.Combine(oldest.ReleaseRoot, "app", "Ipc.Platform.dll");
        DeploymentLocation current;
        using (var hold = new FileStream(locked, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            current = Install(Request(Media('b')));
            Check(Directory.Exists(oldest.ReleaseRoot) && current.PreviousDeployment?.ReleaseRoot == previous.ReleaseRoot,
                "locked old release is retained without blocking the upgrade");
        }
        var cachedMarker = Path.Combine(oldest.MaintenanceRoot!, "installed-inventory.json");
        var original = File.ReadAllText(locked);
        File.AppendAllText(locked, " changed");
        WindowsDeploymentSetup.PruneOldVersions(application);
        Check(File.Exists(locked) && File.Exists(cachedMarker), "altered files and their original inventory are retained");
        File.WriteAllText(locked, original);
        WindowsDeploymentSetup.PruneOldVersions(application);
        Check(!Directory.Exists(oldest.ReleaseRoot) && !Directory.Exists(oldest.MaintenanceRoot) &&
            Directory.Exists(current.ReleaseRoot) && Directory.Exists(previous.ReleaseRoot) && File.ReadAllText(marker) == "SYNTHETIC",
            "verified old program and cache are pruned while current, previous and business data remain");
        var rollback = WindowsDeploymentSetup.PlanRollback(application);
        Check(rollback.Allowed, "registered previous version is complete and compatible");
        var restored = WindowsDeploymentSetup.Rollback(rollback, _ => { });
        Check(restored.ReleaseRoot == previous.ReleaseRoot && WindowsDeploymentSetup.Current(application)?.ReleaseRoot == previous.ReleaseRoot &&
            File.ReadAllText(marker) == "SYNTHETIC", "direct rollback selects the previous program without changing business data");
        _ = WindowsDeploymentSetup.Uninstall(application, Wire.FileHash(WindowsDeploymentSetup.Registration(application)), false, _ => { });
    }

    public static void Run()
    {
        void Check(bool ok, string reason) { if (!ok) throw new Exception(reason); Console.WriteLine("PASS INSTALLED-LIFECYCLE " + reason); }
        MachineRuntimePolicy.RequireExtensionInstallerAuthority();
        if (WindowsStoragePaths.ProtectedAnchor is null) throw new InvalidOperationException("Initialize an isolated D-drive storage location on CI; do not change the existing local anchor");
        var machine = WindowsDeploymentSetup.MachineRoot;
        var policyFile = Path.Combine(machine, "runtime-policy.json");
        if (!File.Exists(policyFile))
        {
            if (Directory.Exists(Path.Combine(machine, "deployments")) && Directory.EnumerateFiles(Path.Combine(machine, "deployments"), "*.json").Any())
                throw new InvalidOperationException("Existing deployment without policy retained; verification cannot replace it");
            MachineRuntimeSetup.InstallForAccount(MachineRuntimePolicy.SharedUsersSid);
        }
        var policy = Wire.Decode<MachineRuntimePolicy>(File.ReadAllText(policyFile));
        var sid = new SecurityIdentifier(policy.RuntimeAccountSid);
        var originalPolicy = Wire.FileHash(policyFile);
        var productionFile = WindowsDeploymentSetup.Registration("sportmaster");
        var originalProduction = File.Exists(productionFile) ? Wire.FileHash(productionFile) : null;
        var production = WindowsDeploymentSetup.Current("sportmaster");
        var programRoot = production is null ? TrustedProgramRoots.Default : Directory.GetParent(Directory.GetParent(production.ReleaseRoot)!.FullName)!.FullName;
        var appId = "lifecycle-" + Wire.Id()[..12];
        var privateRoot = Path.Combine(Path.GetTempPath(), appId); Directory.CreateDirectory(privateRoot);
        var dataParent = Path.Combine(machine, "lifecycle-verification"); WindowsStoragePaths.PrepareProtectedDirectory(dataParent, sid);
        var dataRoot = Path.Combine(dataParent, appId);
        var seedRoot = Path.Combine(privateRoot, "seed"); Directory.CreateDirectory(seedRoot);
        var seed = Path.Combine(seedRoot, "business.json"); File.WriteAllText(seed, "{\"SyntheticLifecycle\":true}");
        var menu = Path.Combine(privateRoot, "开始菜单"); var desktop = Path.Combine(privateRoot, "桌面");
        var mediaA = Medium("a", new string('a', 40)); var mediaB = Medium("b", new string('b', 40));
        // Keep the protected lifecycle registration unique. Project the current
        // workstation's shortcuts only into this fixture's private folders.
        static DeploymentLocation ShortcutLocation(DeploymentLocation location) =>
            location with { ApplicationId = "sportmaster", PreviousDeployment = null };
        DeploymentLocation? prior = null;
        void Project(DeploymentLocation location)
        {
            DeploymentShortcuts.Create(ShortcutLocation(location), menu, desktop, prior is null ? null : ShortcutLocation(prior));
            if (prior is not null && prior.ReleaseRoot != location.ReleaseRoot) DeploymentShortcuts.Remove(ShortcutLocation(prior), menu, desktop);
        }
        WindowsDeploymentRequest Request(DeploymentMedia media) => new(media.Root, appId, media.SourceCommit, sid.Value, dataRoot, seedRoot,
            RunMode.Simulation, null, null, [], ConfigurationHashes: new() { ["business.json"] = Wire.FileHash(seed) }, ProgramRoot: programRoot,
            ExpectedRegistrationHash: File.Exists(WindowsDeploymentSetup.Registration(appId)) ? Wire.FileHash(WindowsDeploymentSetup.Registration(appId)) : null,
            Shortcuts: new(true, true), OperationId: Wire.Id())
        { Recovery = new() };
        DeploymentLocation Install(WindowsDeploymentRequest request, Action<DeploymentLocation>? project = null, Action<WindowsInstallationStage>? progress = null)
            => WindowsDeploymentSetup.Install(request, _ => { }, project ?? Project, progress);
        var firstRequest = Request(mediaA); var first = Install(firstRequest); prior = first;
        Check(WindowsDeploymentSetup.ReadInstalledResult(firstRequest)?.ReleaseRoot == first.ReleaseRoot && first.LifecycleState == "Installed", "fresh protected install commits one authoritative deployment and complete receipt");
        Check(!File.ReadAllText(WindowsDeploymentSetup.Registration(appId)).Contains("\"InstallationOperationId\"", StringComparison.Ordinal) &&
            WindowsDeploymentSetup.MatchesInstalledOperation(first, firstRequest.OperationId!) &&
            !WindowsDeploymentSetup.MatchesInstalledOperation(first, Wire.Id()),
            "peer-compatible registration omits the operation ID and the protected release descriptor matches only the committed operation");
        VerifyMaintenanceHelper(first);
        LocalManagementMode.Provision(dataRoot);
        new LocalManagementMode(dataRoot).ConfigurePassword("Synthetic-" + Wire.Id());
        var credential = Path.Combine(LocalManagementMode.ProtectedRoot(dataRoot), "management-mode.json");
        var credentialHash = Wire.FileHash(credential);
        var data = Path.Combine(dataRoot, "original-request.json"); File.WriteAllText(data, "SYNTHETIC original request and response custody");
        var dataHash = Wire.FileHash(data); var configHash = Wire.FileHash(Path.Combine(first.ConfigurationDirectory, "business.json"));
        var rootsFile = Path.Combine(machine, "trusted-program-roots.json"); var rootsHash = Wire.FileHash(rootsFile);
        VerifyOrdinary(first, "first");
        var repair = Install(Request(mediaA));
        VerifyMaintenanceHelper(repair);
        try { WindowsDeploymentSetup.RequireProtectedMaintenanceHelper(appId, Path.Combine(first.MaintenanceRoot!, "app"), ["Ipc.Assembly.exe"]); throw new Exception("Retired helper cache accepted"); }
        catch (UnauthorizedAccessException) { Check(true, "superseded cache cannot impersonate the current installed maintenance helper"); }
        Check(repair.ReleaseRoot != first.ReleaseRoot && repair.DataRoot == first.DataRoot && repair.ConfigurationDirectory == first.ConfigurationDirectory &&
            Wire.FileHash(data) == dataHash && Wire.FileHash(Path.Combine(repair.ConfigurationDirectory, "business.json")) == configHash && Wire.FileHash(rootsFile) == rootsHash,
            "same-source reinstall keeps account/data/configuration and does not rewrite unchanged trusted roots");
        Check(Wire.FileHash(credential) == credentialHash, "same-source repair leaves the original protected password unchanged");
        VerifyShortcuts(repair); VerifyOrdinary(repair, "repair"); prior = repair;
        var before = Wire.FileHash(WindowsDeploymentSetup.Registration(appId));
        var failed = Request(mediaB);
        try { Install(failed, progress: stage => { if (stage == WindowsInstallationStage.CopyingFiles) throw new IOException("synthetic precommit failure"); }); throw new Exception("Expected precommit failure"); }
        catch (IOException)
        {
            Check(Wire.FileHash(WindowsDeploymentSetup.Registration(appId)) == before && WindowsDeploymentSetup.ReadInstalledResult(failed) is null && Wire.FileHash(data) == dataHash,
            "precommit failure preserves the installed deployment, original data and failed operation receipt");
        }
        var unknown = Request(mediaB);
        try { Install(unknown, _ => throw new IOException("synthetic committed shortcut interruption")); throw new Exception("Expected projection interruption"); }
        catch (IOException) { Check(WindowsDeploymentSetup.ReadInstalledResult(unknown)?.SourceCommit == mediaB.SourceCommit, "postcommit interruption is inspected as committed and requires projection repair rather than repeat install"); }
        var updated = WindowsDeploymentSetup.Current(appId)!;
        Check(updated.SourceCommit == mediaB.SourceCommit && updated.DataRoot == dataRoot && Wire.FileHash(data) == dataHash, "source update commits the new program while retaining original data and account");
        var committedHash = Wire.FileHash(WindowsDeploymentSetup.Registration(appId));
        Check(WindowsDeploymentSetup.ReadInstalledResult(unknown with { DataRoot = dataRoot + "-other" }) is null,
            "different request cannot claim the installed registration");
        try { WindowsDeploymentSetup.RepairSystemRegistration(appId, committedHash, _ => throw new IOException("synthetic repair failure")); throw new Exception("Expected repair failure"); }
        catch (IOException) { Check(Wire.FileHash(WindowsDeploymentSetup.Registration(appId)) == committedHash, "failed shortcut repair preserves authoritative registration"); }
        Check(Install(unknown).ReleaseRoot == updated.ReleaseRoot && Wire.FileHash(WindowsDeploymentSetup.Registration(appId)) == committedHash,
            "repeating the committed install repairs shortcuts without writing a second program version");
        WindowsDeploymentSetup.RepairSystemRegistration(appId, committedHash, Project);
        Check(Wire.FileHash(data) == dataHash, "repeated projection repair preserves business data");
        VerifyShortcuts(updated); VerifyOrdinary(updated, "update-repaired"); prior = updated;
        var displaced = Request(mediaA) with { DataRoot = Path.Combine(dataParent, appId + "-different") };
        try { Install(displaced); throw new Exception("Unexpected data switch"); }
        catch (Exception error) when (error is InvalidDataException or InstallationOutcomeUnknownException) { Check(Wire.FileHash(WindowsDeploymentSetup.Registration(appId)) == committedHash && Wire.FileHash(data) == dataHash, "normal repair/update cannot silently switch the original data root"); }
        var foreign = Path.Combine(updated.ReleaseRoot, "foreign-evidence.txt"); File.WriteAllText(foreign, "retain outside inventory");
        var outside = Path.Combine(dataParent, appId + "-outside.txt"); File.WriteAllText(outside, "outside this installation");
        try { WindowsDeploymentSetup.Uninstall(appId, new string('a', 64), true, _ => { }); throw new Exception("Removal accepted stale registration"); }
        catch (InvalidOperationException) { Check(Wire.FileHash(data) == dataHash && File.Exists(foreign) && File.Exists(outside), "stale uninstall is refused before any deletion"); }
        var symbol = Path.Combine(dataRoot, "outside-link.txt");
        File.CreateSymbolicLink(symbol, outside);
        try
        {
            WindowsDeploymentSetup.Uninstall(appId, committedHash, true, _ => throw new Exception("Removal projected shortcuts before rejecting the link"));
            throw new Exception("Site deletion accepted a symbolic link");
        }
        catch (InvalidDataException error) when (error.Message.Contains(symbol, StringComparison.OrdinalIgnoreCase))
        {
            Check(Wire.FileHash(WindowsDeploymentSetup.Registration(appId)) == committedHash && Wire.FileHash(data) == dataHash &&
                File.ReadAllText(outside) == "outside this installation", "protected uninstall refuses an actual symbolic link before modifying registration, data or its external target");
        }
        finally { File.Delete(symbol); }
        var removed = WindowsDeploymentSetup.Uninstall(appId, committedHash, false, d => DeploymentShortcuts.Remove(ShortcutLocation(d), menu, desktop));
        Check(removed.Status == "Partial" && File.ReadAllText(foreign) == "retain outside inventory" && Wire.FileHash(data) == dataHash &&
            File.ReadAllText(outside) == "outside this installation" && DeploymentShortcuts.Plan(ShortcutLocation(updated), menu, desktop).All(entry => !File.Exists(entry.Path)),
            "uninstall preserves data and unlisted or external files while removing its own shortcuts and listed program files");
        using (var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
        using (var arp = hklm.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall\ImporterPc." + appId))
            Check(arp is null, "retired deployment is removed from the real Windows installed-product projection");
        Check(WindowsDeploymentSetup.InspectRemoval(appId).RemainingFiles.Contains(updated.ReleaseRoot), "inspection reports the retained directory without following links");
        var reinstall = Install(Request(mediaB)); prior = reinstall;
        VerifyShortcuts(reinstall); VerifyOrdinary(reinstall, "reinstall-after-remove");
        Check(reinstall.ConfigurationDirectory == first.ConfigurationDirectory && Wire.FileHash(data) == dataHash && File.Exists(foreign), "uninstall then reinstall retains original seed/data/evidence and starts with ordinary privileges again");
        _ = WindowsDeploymentSetup.Uninstall(appId, Wire.FileHash(WindowsDeploymentSetup.Registration(appId)), true, d => DeploymentShortcuts.Remove(ShortcutLocation(d), menu, desktop));
        Check(!File.Exists(data) && File.Exists(outside) && File.Exists(foreign), "site deletion leaves external and unrelated retained program files intact");
        UpgradeAutoPrunesOlderVersionsAndKeepsPreviousForRollback(privateRoot, dataParent, programRoot, sid);
        Check(Wire.FileHash(policyFile) == originalPolicy && (File.Exists(productionFile) ? Wire.FileHash(productionFile) : null) == originalProduction && Wire.FileHash(rootsFile) == rootsHash,
            "complete lifecycle leaves the real sportmaster deployment, machine runtime policy and trusted-root bytes unchanged");
        Console.WriteLine("EVIDENCE " + privateRoot);
        Console.WriteLine("BOUNDARY unique synthetic product; actual protected D-drive files/ARP/COM shortcuts/ordinary Windows processes. Business/SDK/RCS, actual restart queue and target-site acceptance NOT_RUN.");

        void VerifyMaintenanceHelper(DeploymentLocation location)
        {
            var directory = Path.Combine(location.MaintenanceRoot!, "app");
            var required = new[] { "Ipc.Assembly.exe", "Ipc.Assembly.dll", "Ipc.Platform.dll", "application-release.json" };
            WindowsDeploymentSetup.RequireProtectedMaintenanceHelper(appId, directory, required);
            Check(true, "fresh and repaired maintenance caches work without adding program-root approvals");
            try { WindowsDeploymentSetup.RequireProtectedMaintenanceHelper(appId, directory, ["../installed-inventory.json"]); throw new Exception("Unlisted helper dependency accepted"); }
            catch (InvalidDataException) { Check(true, "maintenance helper rejects files outside its installed component inventory"); }
            var binary = Path.Combine(directory, "Ipc.Assembly.dll"); var bytes = File.ReadAllBytes(binary);
            try
            {
                File.AppendAllText(binary, "SYNTHETIC CHANGED BY TEST ADMIN");
                try { WindowsDeploymentSetup.RequireProtectedMaintenanceHelper(appId, directory, required); throw new Exception("Changed helper accepted"); }
                catch (InvalidDataException) { Check(true, "maintenance helper checks installed bytes rather than trusting cache location alone"); }
            }
            finally { File.WriteAllBytes(binary, bytes); }
        }
        DeploymentMedia Medium(string name, string source)
        {
            var root = Path.Combine(privateRoot, "media-" + name);
            foreach (var area in new[] { "app", "desktop" })
            {
                var folder = Path.Combine(root, area); Directory.CreateDirectory(folder);
                var names = area == "app"
                    ? new[] { "Ipc.Assembly.exe", "Ipc.Assembly.dll", "Ipc.Platform.dll", "config/business.json" }
                    : new[] { "Ipc.Desktop.exe", "Ipc.Operations.Desktop.dll", "uninstall.ico", "config/business.json" };
                foreach (var file in names)
                {
                    var destination = Path.Combine(folder, file); Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                    if (file == "config/business.json") File.Copy(seed, destination); else File.WriteAllText(destination, "SYNTHETIC NEVER EXECUTED " + source);
                }
                Wire.AtomicWrite(Path.Combine(folder, "application-release.json"), new ApplicationRelease(2, appId, source, ["synthetic"], ["standard"], names.ToDictionary(n => n, n => Wire.FileHash(Path.Combine(folder, n))), name == "a" ? "1.0.0" : "1.0.1"));
            }
            return DeploymentMedia.Inspect(root, appId);
        }
        void VerifyShortcuts(DeploymentLocation location)
        {
            var uninstall = DeploymentShortcuts.Plan(ShortcutLocation(location), menu, desktop)
                .Single(item => item.Arguments == InstallationIdentity.UninstallArgument);
            using (var link = new ShellLinkFile(uninstall.Path))
            using (var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
            using (var arp = hklm.OpenSubKey(InstallationIdentity.UninstallKeyPrefix + appId))
            {
                var icon = Path.Combine(location.MaintenanceRoot!, "desktop", "uninstall.ico");
                Check(link.Arguments == "--product-maintenance" && link.WorkingDirectory == location.MaintenanceRoot &&
                    link.IconLocation == icon + ",0" && File.Exists(icon) &&
                    (string?)arp?.GetValue("UninstallString") == "\"" + link.TargetPath + "\" --product-maintenance" &&
                    (string?)arp?.GetValue("DisplayIcon") == Path.Combine(location.ReleaseRoot, "desktop", InstallationIdentity.DesktopExecutable),
                    "real Start Menu uninstall shortcut and ARP share the independent cache entry; only the shortcut uses the uninstall icon");
            }
            foreach (var item in DeploymentShortcuts.Plan(ShortcutLocation(location), menu, desktop))
            {
                using var link = new ShellLinkFile(item.Path);
                Check(link.TargetPath == item.Target && link.Arguments == item.Arguments && link.WorkingDirectory == item.WorkingDirectory, "real Unicode shortcut follows the current authoritative release: " + Path.GetFileName(item.Path));
            }
        }
        void VerifyOrdinary(DeploymentLocation location, string stage)
        {
            var receipt = Path.Combine(dataRoot, "ordinary-" + stage + ".json");
            var executable = Environment.ProcessPath!;
            var prefix = Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase) ? new[] { Assembly.GetExecutingAssembly().Location } : [];
            using var child = OrdinaryRuntimeProcess.Start(executable, [.. prefix, "--lifecycle-ordinary-child", "--program", Path.Combine(location.ReleaseRoot, "app", "Ipc.Platform.dll"), "--data", data, "--receipt", receipt, "--credential", credential], Environment.CurrentDirectory);
            Check(child.Wait(30000) == 0, "actual daily process passes installed machine identity after " + stage);
            var proof = Wire.Decode<ChildReceipt>(File.ReadAllText(receipt));
            Check(!proof.AdminEnabled && proof.ProgramWriteDenied && proof.CredentialReadable && proof.CredentialWriteDenied && proof.NoDuplicate && proof.Source.Contains(location.SourceCommit) && proof.Data == File.ReadAllText(data), "ordinary daily process can read its current program/write data, cannot mutate protected program or relaunch recursively after " + stage);
        }
    }
}
