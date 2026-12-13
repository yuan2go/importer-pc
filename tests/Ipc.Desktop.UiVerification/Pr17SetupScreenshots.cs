using System.IO.Compression;
using System.Reflection;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Ipc.Application.Contracts;
using Ipc.Platform;
using Ipc.Presentation.Wpf;

static partial class Program
{
    static async Task VerifyInstallerPages(string evidence, List<string> lines, string? frozenMedium = null)
    {
        var fonts = new List<object>();
        var dpi = await CaptureInstallerLanguage(evidence, lines, fonts);
        await CaptureCleanOverwriteSetup(evidence, lines, fonts, frozenMedium);
        WriteFontResolution(evidence, dpi, fonts, await VerifyFontResources(lines));
    }

    static async Task<double> CaptureInstallerLanguage(string evidence, List<string> lines, List<object>? fonts = null)
    {
        var picker = new Ipc.Desktop.InstallerLanguageWindow("ru-RU");
        var modal = picker.Dispatcher.InvokeAsync(() => picker.ShowDialog());
        try
        {
            await AwaitUi(() => picker.IsVisible);
            var options = ById<ComboBox>(picker, "Installer.LanguageSelection");
            if (picker.SelectedLanguage != "ru-RU" || options.Items.Count != 3 || options.ActualHeight < 44)
                throw new InvalidOperationException("The installer must show all three languages in a touch-sized selector and preselect Russian.");
            var surface = (FrameworkElement)picker.Content;
            if (fonts is not null)
            {
                RequireRenderedNoto(Visuals<TextBlock>(picker).Single(x => x.Text == UiText.Get("Installer.LanguagePrompt")),
                    "language/prompt", 500, fonts);
                RequireRenderedNoto(ById<Button>(picker, "Installer.LanguageContinue"), "language/continue", 500, fonts);
                RequireRenderedNoto(ById<Button>(picker, "Installer.LanguageCancel"), "language/cancel", 400, fonts);
                foreach (var code in new[] { "zh-CN", "en-US", "ru-RU" })
                {
                    options.SelectedValue = code;
                    await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                    if (picker.SelectedLanguage != code) throw new InvalidOperationException("Installer language selection did not change.");
                    RequireRenderedNoto(options, "language/" + code, 400, fonts);
                }
                lines.Add("PASS INSTALLER language renders all three choices and both actions with packaged Noto");
            }
            CaptureInternal(evidence, "installer-language-picker", surface, lines);
            var dpi = VisualTreeHelper.GetDpi(surface).DpiScaleX;
            if (fonts is not null)
            {
                var cancel = new ButtonAutomationPeer(ById<Button>(picker, "Installer.LanguageCancel"));
                ((IInvokeProvider)cancel.GetPattern(PatternInterface.Invoke)).Invoke();
                if (await modal.Task.WaitAsync(TimeSpan.FromSeconds(15)) == true)
                    throw new InvalidOperationException("Language cancellation confirmed the installer.");
                lines.Add("PASS INSTALLER language cancellation leaves the wizard unopened");
            }
            return dpi;
        }
        finally { if (picker.IsVisible) picker.Close(); }
    }

    static async Task CaptureCleanOverwriteSetup(string evidence, List<string> lines, List<object>? fonts = null, string? frozenMedium = null)
    {
        var root = Path.Combine(evidence, "pr17-setup-fixture");
        var mediaRoot = frozenMedium ?? Path.Combine(root, "media");
        var sourceCommit = frozenMedium is null ? new string('a', 40) : DeploymentMedia.Inspect(mediaRoot, "sportmaster").SourceCommit;
        var application = Ipc.Assembly.ParcelStartupServices.ApplicationId;
        if (frozenMedium is null)
        {
            foreach (var (area, executable) in new[] { ("app", "Ipc.Assembly.exe"), ("desktop", InstallationIdentity.DesktopExecutable) })
            {
                var folder = Directory.CreateDirectory(Path.Combine(root, "media", area, "config")).Parent!.FullName;
                File.WriteAllText(Path.Combine(folder, executable), "Synthetic apphost, never executed");
                File.WriteAllText(Path.Combine(folder, "config", "business.json"),
                    Wire.Encode(new Ipc.Application.Sportmaster.SportmasterFlow().InitialConfiguration()));
                var names = new[] { executable, "config/business.json" };
                Wire.AtomicWrite(Path.Combine(folder, "application-release.json"),
                    new ApplicationRelease(2, application, sourceCommit, ["fixture"], ["standard"],
                        names.ToDictionary(name => name, name => Wire.FileHash(Path.Combine(folder, name))), "1.0.0"));
            }
        }

        var manager = new WorkstationLocalizationManager();
        var resources = System.Windows.Application.Current.Resources;
        var original = new DeploymentLocation(application, sourceCommit,
            Path.Combine(InstallationIdentity.DefaultProgramRoot, "releases", "synthetic-previous"), Path.Combine(root, "old-config"),
            Path.Combine(InstallationIdentity.DefaultDataRoot, "synthetic-previous"), MachineRuntimePolicy.SharedUsersSid, Shortcuts: new(true, true));
        string[] namesToArchive = ["pr17-setup-preserve-zh", "pr17-setup-clean-zh", "pr17-setup-clean-confirm-zh", "pr17-setup-clean-ru"];
        try
        {
            foreach (var (language, unknown) in fonts is not null
                ? new[] { ("zh-CN", false), ("en-US", false), ("ru-RU", false), ("zh-CN", true) }
                : new[] { ("zh-CN", false), ("ru-RU", false) })
            {
                manager.Apply(resources, language);
                var wizard = new Ipc.Desktop.StartupSetupWindow(new BusinessLaunch(root, root, null, null),
                    (_, _) => Task.FromResult(mediaRoot), initialLanguage: language);
                var type = typeof(Ipc.Desktop.StartupSetupWindow);
                const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
                type.GetProperty("CurrentInstallation", flags)!.SetValue(wizard,
                    (Func<string, DeploymentLocation?>)(_ => original));
                WindowsDeploymentRequest? reviewed = null;
                Func<DeploymentMedia, string, string, string, string?, string[], bool, string?, CancellationToken, bool, WindowsDeploymentRequest> review =
                    (media, sid, data, seed, trust, packages, repair, program, token, clean) =>
                        reviewed = new(media.Root, application, sourceCommit, sid, data, seed, RunMode.Production,
                            null, null, [], ProgramRoot: program, OperationId: Wire.Id()) { CleanOverwrite = clean };
                type.GetProperty("Review", flags)!.SetValue(wizard, review);
                wizard.Show();
                try
                {
                    await AwaitUi(() => Visuals<RadioButton>(wizard).Any(button => button.Content.Equals(UiText.Get("Setup.CleanOverwrite"))));
                    if (ById<RadioButton>(wizard, "Installation.PreserveSiteData").IsChecked != true ||
                        !ById<TextBox>(wizard, "Installation.DataDirectory").IsReadOnly)
                        throw new InvalidOperationException("Preserve data must be preselected, with the original data path locked.");
                    if (fonts is not null && !unknown)
                        await CaptureInstallerStage(wizard, language, "options", "Setup.Options",
                            UiText.Get("Setup.ActionLabel") + UiText.Get(original.SourceCommit == sourceCommit ? "Setup.Repair" : "Setup.Update") +
                            UiText.Get("Setup.KeepExisting"), evidence, lines, fonts);
                    else if (fonts is null && language == "zh-CN")
                        await Capture(wizard, 1000, 690, evidence, namesToArchive[0], lines);
                    ById<RadioButton>(wizard, "Installation.CleanOverwrite").IsChecked = true;
                    await AwaitUi(() => Visuals<TextBlock>(wizard).Any(block =>
                        System.Windows.Automation.AutomationProperties.GetAutomationId(block) == "Installation.CleanOverwriteWarning" && block.IsVisible));
                    var data = ById<TextBox>(wizard, "Installation.DataDirectory");
                    if (data.IsReadOnly || ById<TextBox>(wizard, "Installation.ProgramDirectory").IsReadOnly)
                        throw new InvalidOperationException("Clean overwrite must permit choosing new data and program roots.");
                    if (fonts is null)
                        await Capture(wizard, 1000, 690, evidence, language == "zh-CN" ? namesToArchive[1] : namesToArchive[3], lines);
                    data.Text = Path.Combine(InstallationIdentity.DefaultDataRoot, "synthetic-replacement");
                    Press(ById<Button>(wizard, "Installation.Next"));
                    await AwaitUi(() => ById<Button>(wizard, "Installation.Next").Content.Equals(UiText.Get("Setup.ConfirmCleanOverwrite")));
                    if (reviewed is not { CleanOverwrite: true } ||
                        !Path.GetFileName(reviewed.DataRoot).Equals("synthetic-replacement", StringComparison.Ordinal) ||
                        !ById<TextBox>(wizard, "Installation.DataDirectory").IsReadOnly ||
                        ById<Button>(wizard, "Installation.Next").IsDefault)
                        throw new InvalidOperationException("Confirmation must retain the reviewed destructive action and path without making it the default button.");
                    if (unknown)
                    {
                        var attempts = 0;
                        Func<WindowsDeploymentRequest, IProgress<WindowsInstallationStage>, IProgress<MaintenanceProgress>,
                            CancellationToken, Task<DeploymentLocation>> loseReceipt = (request, _, _, _) =>
                            {
                                if (reviewed?.OperationId != request.OperationId) throw new InvalidOperationException("Reviewed operation changed.");
                                attempts++;
                                return Task.FromException<DeploymentLocation>(new InstallationOutcomeUnknownException("Synthetic terminal receipt unavailable"));
                            };
                        type.GetProperty("Install", flags)!.SetValue(wizard, loseReceipt);
                        Press(ById<Button>(wizard, "Installation.Next"));
                        await AwaitUi(() => StartupText(wizard, "InstallationHeading").Text == UiText.Get("Setup.PendingResult"));
                        var next = ById<Button>(wizard, "Installation.Next");
                        if (next.IsVisible || wizard.CanCleanPreparation || attempts != 1 ||
                            !Visuals<TextBlock>(wizard).Any(row => row.IsVisible && row.Text == UiText.Get("Setup.NoRepeat")))
                            throw new InvalidOperationException("Unknown installation must retain the original operation and remove the execute action.");
                        await Capture(wizard, 1000, 690, evidence, "installer-unknown-zh-CN", lines);
                        lines.Add("PASS INSTALLER unknown result retains preparation, preserves identity and prevents re-execution");
                    }
                    else if (fonts is not null)
                    {
                        await CaptureInstallerStage(wizard, language, "review", "Setup.Options", UiText.Get("Setup.ReviewReady"), evidence, lines, fonts);
                        Func<WindowsDeploymentRequest, IProgress<WindowsInstallationStage>, IProgress<MaintenanceProgress>,
                            CancellationToken, Task<DeploymentLocation>> install = (_, _, _, _) =>
                                Task.FromResult(original with { DataRoot = root });
                        type.GetProperty("Install", flags)!.SetValue(wizard, install);
                        Press(ById<Button>(wizard, "Installation.Next"));
                        await AwaitUi(() => Equals(ById<Button>(wizard, "Installation.Next").Content, UiText.Get("Common.Finish")));
                        await CaptureInstallerStage(wizard, language, "complete", "Setup.Complete", UiText.Get("Setup.Installed"), evidence, lines, fonts);
                    }
                    else if (language == "zh-CN")
                        await Capture(wizard, 1000, 690, evidence, namesToArchive[2], lines);
                    lines.Add("PASS SETUP clean overwrite is opt-in, shows the removal scope, and requires explicit confirmation in " + language);
                }
                finally { wizard.Close(); }
            }
        }
        finally { manager.Apply(resources, "zh-CN"); }

        if (fonts is not null) return;
        using var archive = ZipFile.Open(Path.Combine(evidence, "PR17-setup-125dpi.zip"), ZipArchiveMode.Create);
        foreach (var name in namesToArchive)
            archive.CreateEntryFromFile(Path.Combine(evidence, name + ".png"), name + ".png", CompressionLevel.Optimal);
    }

    static async Task CaptureInstallerStage(Ipc.Desktop.StartupSetupWindow wizard, string language, string stage,
        string headingKey, string expectedStatus, string evidence, List<string> lines, List<object> fonts)
    {
        await Capture(wizard, 1000, 690, evidence, $"installer-{stage}-{language}", lines);
        var heading = StartupText(wizard, "InstallationHeading");
        var status = StartupText(wizard, "Status");
        if (!heading.IsVisible || heading.Text != UiText.Get(headingKey) || !status.IsVisible || status.Text != expectedStatus)
            throw new InvalidOperationException($"Unexpected {stage} heading or status in {language}: {heading.Text} | {status.Text}");
        var scene = language + "/" + stage;
        RequireRenderedNoto(heading, scene + "/heading", 500, fonts);
        RequireRenderedNoto(status, scene + "/status", 400, fonts);
        lines.Add($"PASS INSTALLER {stage} in {language} renders actual packaged 400/500 Noto glyphs");
    }

    static TextBlock StartupText(Ipc.Desktop.StartupSetupWindow wizard, string field) =>
        (TextBlock)typeof(Ipc.Desktop.StartupWorkflowWindow)
            .GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(wizard)!;
}
