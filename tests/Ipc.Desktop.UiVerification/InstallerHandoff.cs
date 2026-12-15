using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows.Automation;
using Ipc.Platform;

static partial class Program
{
    static int VerifyInstallerHandoff(string receiptFile, string medium, string output)
    {
        medium = Path.TrimEndingDirectorySeparator(Path.GetFullPath(medium));
        output = Path.GetFullPath(output);
        DeploymentPaths.RequireOrdinaryAncestors(output);
        if (output.StartsWith(medium + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Choose an output outside the frozen medium.");
        using var receipt = JsonDocument.Parse(File.ReadAllBytes(receiptFile));
        var record = receipt.RootElement;
        var exe = record.GetProperty("Installer").GetString()!;
        var hash = Wire.FileHash(exe);
        var payload = record.GetProperty("Payload");
        var source = record.GetProperty("SourceCommit").GetString()!;
        using var composition = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(medium, "ASSEMBLY.json")));
        var manifest = composition.RootElement;
        var desktop = manifest.GetProperty("DesktopEntryPoint").GetString()!;
        if (!hash.Equals(record.GetProperty("Sha256").GetString(), StringComparison.OrdinalIgnoreCase) ||
            !Wire.FileHash(medium + ".zip").Equals(payload.GetProperty("Sha256").GetString(), StringComparison.OrdinalIgnoreCase) ||
            payload.GetProperty("SourceCommit").GetString() != source || manifest.GetProperty("SourceCommit").GetString() != source ||
            desktop is not ("desktop/Ipc.Desktop.exe" or "desktop/Ipc.Desktop.Test.exe") || Path.Exists(output))
            throw new InvalidDataException("Installer, ZIP, output or source identity differs.");
        // Compare every file to the actual ZIP, including SHA256SUMS itself. The packaged shell
        // and wizard independently check their own (formal or test) release and entry points.
        var expected = new Dictionary<string, string>(StringComparer.Ordinal);
        var count = payload.GetProperty("FileCount").GetInt32();
        using (var archive = ZipFile.OpenRead(medium + ".zip"))
            foreach (var entry in archive.Entries)
            {
                if (!DeploymentPaths.SafePath(entry.FullName)) throw new InvalidDataException("Unsafe installer ZIP entry.");
                using var file = entry.Open();
                expected.Add(entry.FullName, Convert.ToHexString(SHA256.HashData(file)));
            }
        if (expected.Count != count || !expected.ContainsKey(desktop)) throw new InvalidDataException("Wrong frozen inventory.");
        var inventory = expected["SHA256SUMS"];
        CheckMedia(medium);
        Directory.CreateDirectory(output);
        var preparation = Run("prepare", 1602);
        var language = Run("handoff", 1602);
        var unknown = Run("unknown", 3);
        CheckMedia(medium);
        if (Wire.FileHash(exe) != hash ||
            !Wire.FileHash(medium + ".zip").Equals(payload.GetProperty("Sha256").GetString(), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Installer or ZIP changed during verification.");
        Wire.AtomicWrite(Path.Combine(output, "HANDOFF-RESULT.json"),
            new { Status = "PASS", SourceCommit = source, InstallerSha256 = hash, MediumInventorySha256 = inventory,
                Passed = 3, Preparation = preparation, Language = language, Unknown = unknown });
        return 0;

        void CheckMedia(string root)
        {
            DeploymentPaths.RequireOrdinaryAncestors(root);
            if (Path.Exists(Path.Combine(root, "app"))) throw new InvalidDataException("Expected desktop-only media.");
            var pending = new Stack<string>();
            pending.Push(root);
            var files = new Dictionary<string, string>(expected, StringComparer.Ordinal);
            while (pending.TryPop(out var directory))
                foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
                {
                    DeploymentPaths.RequireOrdinaryAncestors(entry);
                    if (Directory.Exists(entry)) pending.Push(entry);
                    else if (!files.Remove(Path.GetRelativePath(root, entry).Replace('\\', '/'), out var digest) ||
                        Wire.FileHash(entry) != digest)
                        throw new InvalidDataException("Unexpected media file or hash: " + entry);
                }
            if (files.Count != 0) throw new InvalidDataException("Missing media files: " + string.Join(", ", files));
        }

        object Run(string scenario, int expectedExit)
        {
            var temporary = Directory.CreateDirectory(Path.Combine(output, scenario + "-temp")).FullName;
            var start = new ProcessStartInfo(exe) { UseShellExecute = false };
            start.Environment["TEMP"] = temporary;
            start.Environment["TMP"] = temporary;
            if (scenario == "unknown") start.Environment["DOTNET_STARTUP_HOOKS"] = typeof(StartupHook).Assembly.Location;
            using var shell = Process.Start(start) ?? throw new InvalidOperationException("Installer did not start.");
            Process? child = null;
            try
            {
                using var job = InstallerNativeChecks.Track(shell);
                Console.WriteLine($"START HANDOFF {scenario} shell={shell.Id} temp={temporary}");
                var timer = Stopwatch.StartNew();
                string? action = null, image = null;
                while (!shell.HasExited && timer.Elapsed < TimeSpan.FromSeconds(90))
                {
                    if (scenario == "prepare")
                    {
                        if (InstallerNativeChecks.ProcessCount(job) != 1)
                            throw new InvalidOperationException("Preparation reached handoff before cancellation.");
                        if (Directory.EnumerateDirectories(temporary, "ipc-installer-*").Any(d => Directory.Exists(Path.Combine(d, "media"))))
                            action = InstallerNativeChecks.ClickPreparationCancel(shell.Id);
                    }
                    else
                    {
                        child ??= InstallerNativeChecks.FindChild(job, shell.Id);
                        if (child is { HasExited: false })
                        {
                            var id = scenario == "unknown" ? "Installer.LanguageContinue" : "Installer.LanguageCancel";
                            var windows = AutomationElement.RootElement.FindAll(TreeScope.Children,
                                new PropertyCondition(AutomationElement.ProcessIdProperty, child.Id));
                            var button = windows.Cast<AutomationElement>().Select(window => window.FindFirst(TreeScope.Descendants,
                                new PropertyCondition(AutomationElement.AutomationIdProperty, id))).FirstOrDefault(b => b is not null);
                            if (button?.GetCurrentPattern(InvokePattern.Pattern) is InvokePattern invoke)
                            {
                                _ = child.SafeHandle;
                                image = child.MainModule!.FileName;
                                var workspace = Directory.EnumerateDirectories(temporary, "ipc-installer-*").Single();
                                if (image != Path.GetFullPath(Path.Combine(workspace, "media", desktop)) ||
                                    Wire.FileHash(image) != expected[desktop] ||
                                    Wire.FileHash(Path.Combine(workspace, "media", "desktop", "Ipc.Desktop.dll")) != expected["desktop/Ipc.Desktop.dll"] ||
                                    scenario == "unknown" && File.ReadAllText(Path.Combine(temporary, "ready")) != child.Id.ToString())
                                    throw new InvalidDataException("Unexpected desktop or fixture identity.");
                                invoke.Invoke();
                                action = id;
                            }
                        }
                    }
                    if (action is not null || shell.WaitForExit(20)) break;
                }
                Console.WriteLine($"HANDOFF {scenario} action={action} desktop={child?.Id} image={image}");
                if (string.IsNullOrEmpty(action) || !shell.WaitForExit(45_000)) throw new TimeoutException("No completed action: " + scenario);
                var failure = Path.Combine(temporary, "fixture-error.log");
                if (File.Exists(failure)) throw new InvalidOperationException(File.ReadAllText(failure));
                var processes = InstallerNativeChecks.ProcessCount(job);
                if (child is not null && !child.WaitForExit(5_000)) throw new TimeoutException("Desktop still active.");
                Console.WriteLine($"HANDOFF {scenario} shellExit={shell.ExitCode} desktopExit={child?.ExitCode} processes={processes}");
                if (shell.ExitCode != expectedExit || processes != (scenario == "prepare" ? 1 : 2) ||
                    (scenario != "prepare" && child?.ExitCode != expectedExit))
                    throw new InvalidOperationException("Unexpected exit or process count: " + scenario);

                MissingReceipt? missing = null;
                if (scenario == "unknown")
                {
                    var retained = Path.Combine(Directory.EnumerateDirectories(temporary, "ipc-installer-*").Single(), "media");
                    var seed = Path.Combine(Directory.EnumerateDirectories(temporary, "ipc-install-seed-*").Single(), "business.json");
                    DeploymentPaths.RequireOrdinaryAncestors(seed);
                    missing = Wire.Decode<MissingReceipt>(File.ReadAllText(Path.Combine(temporary, "MISSING-RECEIPT.json")));
                    if (missing.Pid != child!.Id || missing.Argument != InstallationIdentity.InstallerHandoffArgument ||
                        missing.MediaRoot != retained || missing.SourceCommit != source || !Guid.TryParseExact(missing.OperationId, "N", out _) ||
                        missing.Attempts != 1 || missing.CanCleanPreparation || missing.Seed != seed ||
                        Wire.FileHash(seed) != missing.SeedSha256 || Path.GetFullPath(Path.Combine(retained, desktop)) != image)
                        throw new InvalidDataException("Unknown outcome does not match the original reviewed operation.");
                    CheckMedia(retained);
                }
                else if (Directory.EnumerateFileSystemEntries(temporary).Any())
                    throw new InvalidOperationException("Cancellation left staging: " + scenario);
                Console.WriteLine($"PASS HANDOFF {scenario} staging={(missing is null ? "clean" : "retained and verified")}");
                return new { Action = action, ShellPid = shell.Id, ShellExit = shell.ExitCode, DesktopPid = child?.Id,
                    DesktopExit = child?.ExitCode, Image = image, ProcessCount = processes, MissingReceipt = missing,
                    RetainedFiles = missing is null ? 0 : count, RetainedInventorySha256 = missing is null ? null : inventory };
            }
            finally
            {
                if (!shell.HasExited) shell.Kill(entireProcessTree: true);
                child?.Dispose();
            }
        }
    }
}
