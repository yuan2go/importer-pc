using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Ipc.Platform;

namespace Ipc.Installer;

static class Program
{
    [STAThread]
    static int Main(string[] args)
    {
        try { return InstallerCommandLine.IsQuiet(args) ? RunQuiet(args) : RunWizard(); }
        catch (Exception error)
        {
            Trace.TraceError(DiagnosticText.Protect(error.Message));
            return 1603;
        }
    }

    static int RunQuiet(string[] args)
    {
        InstallerCommandLine command;
        try { command = InstallerCommandLine.Parse(args); }
        catch (ArgumentException) { return 87; }
        if (command.Action == "Uninstall")
            return WindowsQuietDeployment.RunAsync(ProductDeploymentCatalog.RegisteredIds.Single(), args).GetAwaiter().GetResult();

        InstallerPreparation? preparation = null;
        var result = 1603;
        var cleanup = true;
        try
        {
            preparation = new InstallerPreparation();
            var executable = preparation.PrepareAsync(null, default).GetAwaiter().GetResult();
            using var child = Launch(executable, args);
            cleanup = false;
            child.WaitForExit();
            result = child.ExitCode;
            cleanup = result is 0 or 87 or 740 or 1602 or 1603 or 1618;
        }
        catch (Exception error) { Trace.TraceError(DiagnosticText.Protect(error.Message)); }
        finally
        {
            try { if (cleanup) preparation?.Cleanup(); }
            catch (Exception error) { Trace.TraceError(DiagnosticText.Protect(error.Message)); result = 1603; }
        }
        return result;
    }

    static int RunWizard()
    {
        InstallerPreparation? preparation = null;
        var result = 2;
        var cleanup = true;
        try
        {
            preparation = new InstallerPreparation();
            string executable;
            using (var progress = new PreparationDialog())
                executable = progress.Prepare(preparation);
            using var child = Launch(executable, [InstallationIdentity.InstallerHandoffArgument]);
            cleanup = false;
            child.WaitForExit();
            result = child.ExitCode;
            cleanup = result is 0 or 1602;
        }
        catch (OperationCanceledException) { result = 1602; }
        catch (Exception error) { MessageBox(0, DiagnosticText.Protect(error.Message), InstallerText.Get("Setup.PackageUnavailable"), 0x10); }
        finally
        {
            try { if (cleanup) preparation?.Cleanup(); }
            catch (Exception error)
            {
                MessageBox(0, DiagnosticText.Protect(error.Message), InstallerText.Get("Setup.CleanupFailed"), 0x30);
                result = 2;
            }
        }
        return result;
    }

    static Process Launch(string executable, string[] arguments)
    {
        var start = new ProcessStartInfo(executable) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(executable)! };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        return Process.Start(start) ?? throw new IOException(InstallerText.Get("Setup.PackageUnavailable"));
    }

    [DllImport("user32.dll", EntryPoint = "MessageBoxW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    static extern int MessageBox(nint owner, string text, string caption, uint type);
}
