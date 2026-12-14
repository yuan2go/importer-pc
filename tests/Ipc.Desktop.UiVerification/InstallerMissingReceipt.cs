using System.Reflection;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using Ipc.Desktop;
using Ipc.Platform;
using Ipc.Presentation.Wpf;

// Test-only .NET startup hook. The self-contained shell inherits it too, but has no WPF runtime.
// Only the isolated desktop handoff binds the wizard's existing test delegates.
internal static class StartupHook
{
    public static void Initialize()
    {
        if (Environment.GetCommandLineArgs() is not [_, InstallationIdentity.InstallerHandoffArgument]) return;
        var root = Path.TrimEndingDirectorySeparator(Path.GetTempPath());
        var relative = Path.GetRelativePath(root, Environment.ProcessPath!).Split(Path.DirectorySeparatorChar);
        if (Path.GetFileName(root) != "unknown-temp" ||
            relative is not [var workspace, "media", "desktop", "Ipc.Desktop.exe" or "Ipc.Desktop.Test.exe"] ||
            !workspace.StartsWith("ipc-installer-", StringComparison.Ordinal) ||
            !Guid.TryParseExact(workspace["ipc-installer-".Length..], "N", out _))
            throw new InvalidOperationException("Missing-receipt fixture requires an isolated handoff.");
        Environment.SetEnvironmentVariable("DOTNET_STARTUP_HOOKS", null);
        Register(root);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void Register(string root)
    {
        WindowsStoragePaths.UserRootForVerification = () => Path.Combine(root, "user");
        EventManager.RegisterClassHandler(typeof(StartupSetupWindow), FrameworkElement.LoadedEvent,
            new RoutedEventHandler((sender, _) => Program.VerifyMissingReceipt((StartupSetupWindow)sender, root)));
        File.WriteAllText(Path.Combine(root, "ready"), Environment.ProcessId.ToString());
    }
}

internal sealed record MissingReceipt(int Pid, string Argument, string MediaRoot, string SourceCommit,
    string OperationId, int Attempts, string Seed, string SeedSha256, bool CanCleanPreparation);

static partial class Program
{
    internal static async void VerifyMissingReceipt(StartupSetupWindow wizard, string root)
    {
        try
        {
            var dataRoot = Path.Combine(root, "synthetic-data");
            var programRoot = Path.Combine(root, "synthetic-program");
            WindowsDeploymentRequest? reviewed = null;
            string? seedHash = null;
            var attempts = 0;
            void Bind(string name, Delegate replacement)
            {
                var property = typeof(StartupSetupWindow).GetProperty(name, BindingFlags.Instance | BindingFlags.NonPublic)!;
                property.SetValue(wizard, replacement);
                if (!ReferenceEquals(property.GetValue(wizard), replacement)) throw new InvalidOperationException(name);
            }
            Bind("CurrentInstallation", (string _) => (DeploymentLocation?)null);
            Bind("Review", (DeploymentMedia media, string sid, string data, string seed, string? trust,
                string[] packages, bool repair, string? program, CancellationToken token, bool clean) =>
            {
                if (clean || program != programRoot || data != dataRoot || reviewed is not null ||
                    Path.GetDirectoryName(seed) != root) throw new InvalidOperationException("Unexpected review.");
                seedHash = Wire.FileHash(Path.Combine(seed, "business.json"));
                return reviewed = new WindowsDeploymentRequest(media.Root, media.ApplicationId, media.SourceCommit,
                    sid, data, seed, RunMode.Production, null, null, [], ProgramRoot: program, OperationId: Wire.Id());
            });
            Bind("Install", (WindowsDeploymentRequest request, IProgress<WindowsInstallationStage> stages,
                IProgress<MaintenanceProgress> progress, CancellationToken token) =>
            {
                if (reviewed is null || reviewed.OperationId != request.OperationId || ++attempts != 1)
                    throw new InvalidOperationException("Unexpected installation operation.");
                // Exercise the real receipt classifier. No elevated helper or deployment runs.
                WindowsMaintenanceProcess.CompleteResult(null, Wire.Hash(Wire.Encode(request)), 0);
                return Task.FromException<DeploymentLocation>(new InvalidOperationException("Missing receipt accepted."));
            });

            await AwaitUi(() => Visuals<RadioButton>(wizard).Any(x => x.IsChecked == true));
            if (ById<RadioButton>(wizard, "Installation.PreserveSiteData").IsChecked != true)
                throw new InvalidOperationException("Expected the default preserve mode.");
            ById<TextBox>(wizard, "Installation.ProgramDirectory").Text = programRoot;
            ById<TextBox>(wizard, "Installation.DataDirectory").Text = dataRoot;
            var next = ById<Button>(wizard, "Installation.Next");
            Press(next);
            await AwaitUi(() => reviewed is not null && next.IsEnabled && next.Content.Equals(UiText.Get("Setup.Install")));
            Press(next);
            await AwaitUi(() => ById<Button>(wizard, "Installation.InspectOriginal").IsVisible);
            if (next.IsVisible || wizard.CanCleanPreparation || attempts != 1 ||
                !Visuals<TextBlock>(wizard).Any(t => t.IsVisible && t.Text == UiText.Get("Setup.NoRepeat")))
                throw new InvalidOperationException("The wizard did not protect the unresolved installation.");
            var seed = Path.Combine(reviewed!.ConfigurationSource, "business.json");
            Wire.AtomicWrite(Path.Combine(root, "MISSING-RECEIPT.json"), new MissingReceipt(Environment.ProcessId,
                Environment.GetCommandLineArgs()[1], reviewed.MediaRoot, reviewed.SourceCommit, reviewed.OperationId!,
                attempts, seed, seedHash!, wizard.CanCleanPreparation));
            Press(ById<Button>(wizard, "Installation.Cancel"));
        }
        catch (Exception error)
        {
            File.WriteAllText(Path.Combine(root, "fixture-error.log"), error.ToString());
            Application.Current.Shutdown(2);
        }
    }
}
