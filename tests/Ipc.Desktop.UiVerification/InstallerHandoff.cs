using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows.Automation;
using Ipc.Platform;

static partial class Program
{
    static int VerifyInstallerHandoff(string receiptFile, string medium, string output)
    {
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
        output = Directory.CreateDirectory(output).FullName;

        Run(cancelPreparation: true);
        Run(cancelPreparation: false);
        Wire.AtomicWrite(Path.Combine(output, "HANDOFF-RESULT.json"),
            new { Status = "PASS", SourceCommit = source, InstallerSha256 = hash, MediumInventorySha256 = Wire.FileHash(Path.Combine(medium, "SHA256SUMS")),
                Passed = 2, PreparationCancelled = true, LanguageCancelled = true });
        return 0;

        void Run(bool cancelPreparation)
        {
            var temporary = Directory.CreateDirectory(Path.Combine(output, cancelPreparation ? "prepare-temp" : "handoff-temp")).FullName;
            var start = new ProcessStartInfo(exe) { UseShellExecute = false };
            start.Environment["TEMP"] = temporary;
            start.Environment["TMP"] = temporary;
            using var shell = Process.Start(start) ?? throw new InvalidOperationException("Installer did not start.");
            Process? child = null;
            try
            {
                var timer = Stopwatch.StartNew();
                var invoked = false;
                while (!shell.HasExited && timer.Elapsed < TimeSpan.FromSeconds(90))
                {
                    if (cancelPreparation)
                    {
                        var button = NativeCancelButton(shell.Id);
                        if (button != 0) { invoked = PostMessage(button, 0x00F5, 0, 0); break; } // BM_CLICK
                    }
                    else
                    {
                        child ??= FindPreparedDesktop(temporary, desktop);
                        if (child is { HasExited: false })
                        {
                            var windows = AutomationElement.RootElement.FindAll(TreeScope.Children,
                                new PropertyCondition(AutomationElement.ProcessIdProperty, child.Id));
                            var cancelButton = windows.Cast<AutomationElement>().Select(window => window.FindFirst(TreeScope.Descendants,
                                new PropertyCondition(AutomationElement.AutomationIdProperty, "Installer.LanguageCancel")))
                                .FirstOrDefault(button => button is not null);
                            if (cancelButton?.GetCurrentPattern(InvokePattern.Pattern) is InvokePattern cancel)
                            {
                                if (Wire.FileHash(child.MainModule!.FileName) != Wire.FileHash(Path.Combine(medium, desktop)))
                                    throw new InvalidDataException("Handoff launched different desktop bytes.");
                                cancel.Invoke();
                                invoked = true;
                                break;
                            }
                        }
                    }
                    if (shell.WaitForExit(20)) break;
                }
                if (!invoked || !shell.WaitForExit(30_000) || shell.ExitCode != 1602 ||
                    (child is not null && (!child.WaitForExit(5_000) || child.ExitCode != 1602)) ||
                    Directory.EnumerateFileSystemEntries(temporary).Any())
                    throw new InvalidOperationException($"Installer cancellation did not produce exit 1602 and clean staging. Preparation={cancelPreparation}, Invoked={invoked}.");
                Console.WriteLine(cancelPreparation
                    ? "PASS HANDOFF Windows preparation cancel returns 1602 and cleans staging"
                    : "PASS HANDOFF exact desktop EXE opened the WPF language picker; cancel acknowledged and cleaned staging");
            }
            finally
            {
                if (!shell.HasExited) shell.Kill(entireProcessTree: true);
                child?.Dispose();
            }
        }
    }

    static Process? FindPreparedDesktop(string temporary, string desktop)
    {
        var relative = Path.Combine("media", desktop.Replace('/', Path.DirectorySeparatorChar));
        foreach (var process in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(desktop)))
        {
            try
            {
                var path = process.MainModule?.FileName;
                if (path is not null)
                {
                    var fromTemp = Path.GetRelativePath(temporary, path);
                    var split = fromTemp.IndexOf(Path.DirectorySeparatorChar);
                    if (split > 0 && fromTemp.StartsWith("ipc-installer-", StringComparison.Ordinal) &&
                        fromTemp[(split + 1)..].Equals(relative, StringComparison.OrdinalIgnoreCase)) return process;
                }
            }
            catch (System.ComponentModel.Win32Exception) { }
            catch (InvalidOperationException) { }
            process.Dispose();
        }
        return null;
    }

    static nint NativeCancelButton(int pid)
    {
        nint button = 0;
        EnumWindows((window, _) =>
        {
            GetWindowThreadProcessId(window, out var owner);
            if (owner != pid || !IsWindowVisible(window)) return true;
            button = GetDlgItem(window, 2); // IDCANCEL in the native progress dialog.
            if (button != 0 && IsWindowVisible(button)) return false;
            button = 0;
            return true;
        }, 0);
        return button;
    }

    delegate bool WindowVisitor(nint window, nint parameter);
    [DllImport("user32.dll")] static extern bool EnumWindows(WindowVisitor visit, nint parameter);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(nint window, out int pid);
    [DllImport("user32.dll")] static extern nint GetDlgItem(nint window, int id);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(nint window);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool PostMessage(nint window, uint message, nint param, nint lParam);
}
