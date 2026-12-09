using System.IO.Compression;
using System.Reflection;
using System.Windows.Controls;
using Ipc.Application.Contracts;
using Ipc.Platform;
using Ipc.Presentation.Wpf;

static partial class Program
{
    static async Task CaptureCleanOverwriteSetup(string evidence, List<string> lines, bool verifySystemFont = false)
    {
        var root = Path.Combine(evidence, "pr17-setup-fixture");
        var sourceCommit = new string('a', 40);
        var application = Ipc.Assembly.ParcelStartupServices.ApplicationId;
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

        var manager = new WorkstationLocalizationManager();
        var resources = System.Windows.Application.Current.Resources;
        var original = new DeploymentLocation(application, sourceCommit,
            Path.Combine(InstallationIdentity.DefaultProgramRoot, "releases", "synthetic-previous"), Path.Combine(root, "old-config"),
            Path.Combine(InstallationIdentity.DefaultDataRoot, "synthetic-previous"), MachineRuntimePolicy.SharedUsersSid, Shortcuts: new(true, true));
        string[] namesToArchive = ["pr17-setup-preserve-zh", "pr17-setup-clean-zh", "pr17-setup-clean-confirm-zh", "pr17-setup-clean-ru"];
        try
        {
            foreach (var language in verifySystemFont ? new[] { "zh-CN", "en-US", "ru-RU" } : new[] { "zh-CN", "ru-RU" })
            {
                manager.Apply(resources, language);
                var wizard = new Ipc.Desktop.StartupSetupWindow(new BusinessLaunch(root, root, null, null),
                    (_, _) => Task.FromResult(Path.Combine(root, "media")), initialLanguage: language);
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
                    if (verifySystemFont)
                        await CaptureInstallerStage(wizard, language, "options", "Setup.Options", evidence, lines);
                    else if (language == "zh-CN")
                        await Capture(wizard, 1000, 690, evidence, namesToArchive[0], lines);
                    ById<RadioButton>(wizard, "Installation.CleanOverwrite").IsChecked = true;
                    await AwaitUi(() => Visuals<TextBlock>(wizard).Any(block =>
                        System.Windows.Automation.AutomationProperties.GetAutomationId(block) == "Installation.CleanOverwriteWarning" && block.IsVisible));
                    var data = ById<TextBox>(wizard, "Installation.DataDirectory");
                    if (data.IsReadOnly || ById<TextBox>(wizard, "Installation.ProgramDirectory").IsReadOnly)
                        throw new InvalidOperationException("Clean overwrite must permit choosing new data and program roots.");
                    if (!verifySystemFont)
                        await Capture(wizard, 1000, 690, evidence, language == "zh-CN" ? namesToArchive[1] : namesToArchive[3], lines);
                    data.Text = Path.Combine(InstallationIdentity.DefaultDataRoot, "synthetic-replacement");
                    Press(ById<Button>(wizard, "Installation.Next"));
                    await AwaitUi(() => ById<Button>(wizard, "Installation.Next").Content.Equals(UiText.Get("Setup.ConfirmCleanOverwrite")));
                    if (reviewed is not { CleanOverwrite: true } ||
                        !Path.GetFileName(reviewed.DataRoot).Equals("synthetic-replacement", StringComparison.Ordinal) ||
                        !ById<TextBox>(wizard, "Installation.DataDirectory").IsReadOnly ||
                        ById<Button>(wizard, "Installation.Next").IsDefault)
                        throw new InvalidOperationException("Confirmation must retain the reviewed destructive action and path without making it the default button.");
                    if (verifySystemFont)
                    {
                        await CaptureInstallerStage(wizard, language, "review", "Setup.Options", evidence, lines);
                        Func<WindowsDeploymentRequest, IProgress<WindowsInstallationStage>, IProgress<MaintenanceProgress>,
                            CancellationToken, Task<DeploymentLocation>> install = (_, _, _, _) =>
                                Task.FromResult(original with { DataRoot = root });
                        type.GetProperty("Install", flags)!.SetValue(wizard, install);
                        Press(ById<Button>(wizard, "Installation.Next"));
                        await AwaitUi(() => Equals(ById<Button>(wizard, "Installation.Next").Content, UiText.Get("Common.Finish")));
                        await CaptureInstallerStage(wizard, language, "complete", "Setup.Complete", evidence, lines);
                    }
                    else if (language == "zh-CN")
                        await Capture(wizard, 1000, 690, evidence, namesToArchive[2], lines);
                    lines.Add("PASS SETUP clean overwrite is opt-in, shows the removal scope, and requires explicit confirmation in " + language);
                }
                finally { wizard.Close(); }
            }
        }
        finally { manager.Apply(resources, "zh-CN"); }

        if (verifySystemFont) return;
        using var archive = ZipFile.Open(Path.Combine(evidence, "PR17-setup-125dpi.zip"), ZipArchiveMode.Create);
        foreach (var name in namesToArchive)
            archive.CreateEntryFromFile(Path.Combine(evidence, name + ".png"), name + ".png", CompressionLevel.Optimal);
    }

    static async Task CaptureInstallerStage(Ipc.Desktop.StartupSetupWindow wizard, string language, string stage,
        string headingKey, string evidence, List<string> lines)
    {
        await Capture(wizard, 1000, 690, evidence, $"installer-{stage}-{language}", lines);
        var headings = Visuals<TextBlock>(wizard).Where(block => block.IsVisible && block.Text == UiText.Get(headingKey));
        var glyphs = headings.SelectMany(GlyphRuns).ToArray();
        if (glyphs.Length == 0 || glyphs.Any(run => run.GlyphIndices.Any(glyph => glyph == 0) ||
            !run.GlyphTypeface.FontUri.IsFile || run.GlyphTypeface.FontUri.ToString().Contains("NotoSansCJK", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException($"Installer {stage} in {language} did not render with Windows fonts.");
        lines.Add($"PASS INSTALLER {stage} in {language} uses Windows fonts with no missing glyphs");
    }
}
