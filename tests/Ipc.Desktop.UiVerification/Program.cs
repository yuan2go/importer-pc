using System.Windows;
using Ipc.Platform;

static partial class Program
{
    [STAThread]
    static int Main(string[] args)
    {
        if (args is ["--installer-handoff", var receipt, var medium, var output])
            return VerifyInstallerHandoff(receipt, medium, output);
        if (args is not ["--typography" or "--smoke-screenshots" or "--installer-screenshots" or "--pr9-screenshots" or "--pr309-screenshots"])
        {
            Console.Error.WriteLine("Usage: Ipc.Desktop.UiVerification --typography | --smoke-screenshots | --installer-screenshots | --pr9-screenshots | --pr309-screenshots");
            return 2;
        }

        var root = new DirectoryInfo(Environment.GetEnvironmentVariable("IPC_REPO_ROOT") ?? AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root.FullName, "ImporterPc.slnx")) && root.Parent is { } parent)
            root = parent;
        var evidenceRoot = Environment.GetEnvironmentVariable("IPC_UI_EVIDENCE") ?? Path.Combine(root.FullName, ".artifacts", "window-native");
        var evidence = Path.Combine(evidenceRoot, args[0][2..] + "-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(evidence);
        InstallationResourceBoundary.LeaseRootsForVerification = () => [Path.Combine(evidence, "device-leases")];
        WindowsStoragePaths.UserRootForVerification = () => Path.Combine(evidence, "isolated-user-root");
        typeof(PresentationPreferences).GetField("UserRootForVerification", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!
            .SetValue(null, (Func<string>)(() => Path.Combine(evidence, "user-preferences")));
        var lines = new List<string>();
        var installer = args[0] == "--installer-screenshots";
        var app = new System.Windows.Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.Resources.MergedDictionaries.Add(new() { Source = new Uri("/Ipc.Presentation.Wpf;component/Themes/Workstation.xaml", UriKind.Relative) });
        using var watchdog = new Timer(_ => Environment.FailFast("UI verification exceeded five minutes."), null, TimeSpan.FromMinutes(5), Timeout.InfiniteTimeSpan);
        app.Startup += async (_, _) =>
        {
            var code = 0;
            try
            {
                if (args[0] == "--typography") await VerifyTypography(evidence, lines);
                else if (installer)
                {
                    await VerifyInstallerPages(evidence, lines);
                }
                else if (args[0] == "--pr9-screenshots")
                {
                    await VerifyFirstConfigErrorVisibility(evidence, lines);
                    await CaptureRcsLeaseConflict(root.FullName, evidence, lines);
                }
                else if (args[0] == "--pr309-screenshots")
                {
                    await VerifyPr10Settings(root.FullName, evidence, lines);
                    await CaptureClassicCopyEvidence(root.FullName, evidence, lines);
                }
                else await SmokeScreenshots(root.FullName, evidence, lines);
            }
            catch (Exception error)
            {
                Console.Error.WriteLine(error);
                lines.Add(error.ToString());
                code = 1;
            }
            finally
            {
                File.WriteAllLines(Path.Combine(evidence, "WINDOWS-WPF.log"), lines);
                Console.WriteLine($"Evidence: {evidence}");
                app.Shutdown(code);
            }
        };
        return app.Run();
    }

}
