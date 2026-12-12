using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Ipc.Application.ParcelFlow.Desktop;
using Ipc.Application.Contracts;
using Ipc.Platform;
using Ipc.Presentation.Wpf;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Ipc.Core.Tests;

[TestClass]
public sealed class LocalizationTests : CoreRegression
{
    [STATestMethod]
    public void OperatorEvidenceLogAndValidationAreLocalized()
    {
        _ = System.Windows.Application.Current ?? new System.Windows.Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        foreach (var language in WorkstationLocalizationManager.Languages.Where(l => l.Code is "zh-CN" or "ru-RU"))
        {
            var dictionary = new ResourceDictionary { Source = language.ResourceUri };
            foreach (var prefix in new[] { "Evidence.", "LogQuery.", "DraftError." })
            {
                var keys = dictionary.Keys.Cast<string>().Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToArray();
                Assert.IsTrue(keys.Length >= 10, prefix);
                foreach (var key in keys)
                {
                    var value = (string)dictionary[key];
                    Assert.IsFalse(Regex.IsMatch(value, "MinimumFreeMiB|CleanupTimeZoneId|WeightRange|HistoryDays"), key);
                    if (language.Code == "ru-RU") Assert.IsFalse(Regex.IsMatch(value, @"[\u3400-\u9fff]"), key);
                }
            }
        }
    }

    [STATestMethod]
    public void DictionariesAgreeOnKeysAndFormatArguments()
    {
        _ = System.Windows.Application.Current ?? new System.Windows.Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        var dictionaries = WorkstationLocalizationManager.Languages.Select(language =>
        {
            var dictionary = new ResourceDictionary { Source = language.ResourceUri };
            return dictionary.Keys.Cast<string>().ToDictionary(key => key, key => (string)dictionary[key], StringComparer.Ordinal);
        }).ToArray();

        Assert.IsTrue(dictionaries[0].Count > 0);
        foreach (var dictionary in dictionaries)
        {
            CollectionAssert.AreEquivalent(dictionaries[0].Keys.ToArray(), dictionary.Keys.ToArray());
            foreach (var (key, value) in dictionary)
            {
                Assert.IsFalse(string.IsNullOrWhiteSpace(value), key);
                var indices = Arguments(value);
                CollectionAssert.AreEqual(Arguments(dictionaries[0][key]), indices, key);
                Assert.AreEqual(indices.Length == 0 ? 0 : indices[^1] + 1, CompositeFormat.Parse(value).MinimumArgumentCount, key);
            }
        }

        foreach (var state in Enum.GetNames<ParcelState>().Append("All"))
            Assert.IsTrue(dictionaries[0].ContainsKey("HistoryState." + state), state);

        // These four installer controls show all three languages before one is selected.
        string[] trilingualPicker = ["Installer.LanguageTitle", "Installer.LanguagePrompt", "Installer.CancelTrilingual", "Installer.ContinueTrilingual"];
        foreach (var dictionary in dictionaries.Skip(1))
            foreach (var (key, value) in dictionary)
                if (!trilingualPicker.Contains(key, StringComparer.Ordinal))
                    Assert.IsFalse(Regex.IsMatch(value, @"[\u3400-\u9fff]"), key);

        var russian = dictionaries[Array.FindIndex(WorkstationLocalizationManager.Languages.ToArray(), language => language.Code == "ru-RU")];
        foreach (var key in russian.Keys.Where(key => key.StartsWith("Field.", StringComparison.Ordinal) ||
            key.StartsWith("Debug.Tray", StringComparison.Ordinal) || key.StartsWith("Debug.Preview", StringComparison.Ordinal) ||
            key is "Param.EnableCleanup" or "Param.StopForCleanup" or "Param.BackupCustodyAction" ||
            key is "Debug.MeasuredFps" or "Debug.DeviceFps" or "Debug.ExposureTime" or "Debug.CameraGain" or "Debug.TelemetryHelp"
                or "Debug.CaptureDiagnostics" or "Debug.LiveFrameAt" or "Debug.CalibratingStatus" or "Debug.CalibrationFailed" or "Debug.ParcelPresent" or "Debug.ReceivedShort"))
            Assert.IsFalse(Regex.IsMatch(russian[key], @"[㐀-鿿]"), key);
        foreach (var key in new[]
        {
            "Param.SearchPlaceholder", "Param.AllApplied", "Param.DirtyCount", "Settings.SavingAndApplying",
            "Settings.RestartRequired", "Settings.ReloadConfiguration", "Management.MinutesLeft",
            "Param.DiscardChanges", "Param.ViewChanges", "Param.SaveApply", "Param.SaveAndLeave", "Param.KeepEditing",
            "Ops.GrantExpires", "Ops.StationName", "Ops.VerifyPassword", "Advanced.RestoreReviewHelp", "Work.NotReturned",
            "Work.RetryConnection", "Ops.ReconnectNow"
        })
        {
            Assert.IsFalse(string.IsNullOrWhiteSpace(russian[key]), key);
            Assert.IsFalse(Regex.IsMatch(russian[key], @"[\u3400-\u9fff]"), key);
        }

        static int[] Arguments(string value) => Regex.Matches(value, @"(?<!\{)\{(\d+)(?:[,:}])")
            .Select(match => int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture)).Order().ToArray();
    }

    [STATestMethod]
    public void CommercialCopyExcludesAuditJargon()
    {
        _ = System.Windows.Application.Current ?? new System.Windows.Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        var chinese = WorkstationLocalizationManager.Languages.Single(language => language.Code == "zh-CN");
        var dictionary = new ResourceDictionary { Source = chinese.ResourceUri };
        string[] banned = ["已失效", "状态已失效", "状态已过期", "保存回执", "当前责任条件", "原库存", "原件保留", "原文件保留", "不代表", "不表示", "核对原"];
        var violations = (from key in dictionary.Keys.Cast<string>()
            from phrase in banned
            where ((string)dictionary[key]).Contains(phrase, StringComparison.Ordinal)
            select $"{key}: {phrase}").ToArray();
        Assert.HasCount(0, violations, string.Join(Environment.NewLine, violations));
    }

    [TestMethod]
    public void FullSourceExcludesAuditJargon()
    {
        var root = Path.Combine(RepositoryRoot(), "src");
        string[] banned = ["原件保留", "原文件保留", "核对原", "结果未确认", "不代表", "不自动重发", "不重复提交", "状态已失效", "状态已过期"];
        string[] desktopBanned = ["不表示", "已失效"];
        // Recognize quoted values before comment delimiters so an inline URL or a
        // sample containing slashes does not hide the rest of its source line.
        var tokens = new Regex("""(?<comment>//[^\r\n]*|/\*[\s\S]*?\*/)|(?<quotes>"{3,})[\s\S]*?\k<quotes>|@"(?:""|[^"])*"|"(?:\\.|[^"\\])*"|'(?:\\.|[^'\\])*'""");
        var violations = new List<string>();
        foreach (var file in Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(root, file);
            var parts = relative.Split(Path.DirectorySeparatorChar);
            if (parts.Any(part => part is "bin" or "obj" or ".artifacts")) continue;
            var phrases = parts[0] is "Ipc.Application.Sportmaster.Desktop" or "Ipc.Application.ParcelFlow.Desktop"
                ? banned.Concat(desktopBanned) : banned;
            var code = tokens.Replace(File.ReadAllText(file), match => match.Groups["comment"].Success
                ? string.Concat(match.Value.Where(c => c is '\r' or '\n')) : match.Value);
            foreach (var phrase in phrases.Where(phrase => code.Contains(phrase, StringComparison.Ordinal)))
                violations.Add($"src/{relative}: {phrase}");
        }
        Assert.HasCount(0, violations, string.Join(Environment.NewLine, violations));
    }

    [STATestMethod]
    public void SwitchLanguageUpdatesLiveControlsWithoutLeakingSlots()
    {
        var parent = new StackPanel();
        var caption = new TextBlock();
        var codeCaption = new TextBlock();
        caption.SetResourceReference(TextBlock.TextProperty, "Work.WaitingToLoad");
        WorkstationLocalizationManager.Bind(codeCaption, TextBlock.TextProperty, "Work.WaitingToLoad");
        parent.Children.Add(caption);
        parent.Children.Add(codeCaption);
        var baseline = new ResourceDictionary { Source = WorkstationLocalizationManager.Languages[0].ResourceUri };
        parent.Resources.MergedDictionaries.Add(baseline);
        var manager = new WorkstationLocalizationManager();
        var applied = new List<string>();
        var originalCulture = CultureInfo.CurrentUICulture;
        var originalLanguage = UiText.Language;
        manager.LanguageApplied += applied.Add;
        try
        {
            foreach (var (locale, expectedCode, title) in new[]
            {
                ("zh-CN", "zh-CN", "等待投包"),
                ("en-US", "en-US", "Waiting for a parcel"),
                ("ru-RU", "ru-RU", "Ожидается посылка"),
                ("zh-CN", "zh-CN", "等待投包"),
                ("unavailable", "zh-CN", "等待投包")
            })
            {
                var previous = parent.Resources.MergedDictionaries.Skip(1).SingleOrDefault();
                manager.Apply(parent.Resources, locale);
                Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                Assert.AreEqual(expectedCode, manager.CurrentLanguage);
                Assert.AreEqual(expectedCode, CultureInfo.CurrentUICulture.Name);
                Assert.AreEqual(title, caption.Text);
                Assert.AreEqual(title, codeCaption.Text);
                Assert.AreEqual(2, parent.Resources.MergedDictionaries.Count);
                Assert.AreSame(baseline, parent.Resources.MergedDictionaries[0]);
                if (previous is not null) Assert.IsFalse(parent.Resources.MergedDictionaries.Contains(previous));
            }
            CollectionAssert.AreEqual(new[] { "zh-CN", "en-US", "ru-RU", "zh-CN", "zh-CN" }, applied);
        }
        finally
        {
            manager.LanguageApplied -= applied.Add;
            manager.Apply(parent.Resources, originalLanguage);
            CultureInfo.CurrentUICulture = originalCulture;
        }
    }

    [TestMethod]
    [DataRow(null, "ru-UA", "ru-RU")]
    [DataRow(null, "en-GB", "en-US")]
    [DataRow(null, "zh-TW", "zh-CN")]
    [DataRow("it-IT", "de-DE", "zh-CN")]
    [DataRow("ru-RU", "en-GB", "ru-RU")]
    public void SetupPrefersExplicitSupportedLanguageThenOs(string? explicitCode, string culture, string expected) =>
        Assert.AreEqual(expected, PresentationPreferences.ResolveInitialLanguage(explicitCode, culture));

    [TestMethod]
    public void UserPreferenceStoresOnlyLanguageAndKeepsCorruptOriginalBytes()
    {
        var pathRoot = Path.Combine(Path.GetTempPath(), "ipc-language-" + Guid.NewGuid().ToString("N"));
        var field = typeof(PresentationPreferences).GetField("UserRootForVerification",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;
        var original = field.GetValue(null);
        field.SetValue(null, (Func<string>)(() => pathRoot));
        var changed = new List<(string, string)>();
        void Saved(string app, string code) => changed.Add((app, code));
        PresentationPreferences.LanguageChanged += Saved;
        try
        {
            const string app = "sportmaster";
            var path = PresentationPreferences.LanguagePreferenceFile(app);
            Assert.AreEqual("zh-CN", PresentationPreferences.ReadLanguage(app));
            Assert.AreEqual("en-US", PresentationPreferences.ReadLanguage(app, "en-US"));
            Assert.IsFalse(File.Exists(path));
            Assert.ThrowsExactly<InvalidDataException>(() => PresentationPreferences.SaveLanguage(app, "ru"));
            var draft = new SmDisplayPreferenceDraft(app) { Language = "ru-RU" };
            Assert.AreEqual(nameof(draft.Language), draft.Changes().Single().Path);
            Assert.AreEqual("Saved", draft.Save().Single().State);
            Assert.IsFalse(draft.HasChanges);
            Assert.AreEqual("ru-RU", PresentationPreferences.ReadLanguage(app));
            Assert.AreEqual("zh-CN", PresentationPreferences.ReadLanguage("unknown-business"));
            PresentationPreferences.RefreshSaved(app, "language");
            CollectionAssert.AreEqual(new[] { (app, "ru-RU"), (app, "ru-RU") }, changed);
            CollectionAssert.AreEqual(new[] { path }, Directory.GetFiles(Path.GetDirectoryName(path)!));
            foreach (var bytes in new[] { "{broken"u8.ToArray(), """{"Schema":1,"Language":"x-custom"}"""u8.ToArray(), new byte[16384] })
            {
                File.WriteAllBytes(path, bytes);
                Assert.ThrowsExactly<InvalidDataException>(() => PresentationPreferences.ReadLanguage(app));
                Assert.ThrowsExactly<InvalidDataException>(() => PresentationPreferences.SaveLanguage(app, "zh-CN"));
                CollectionAssert.AreEqual(bytes, File.ReadAllBytes(path));
                Assert.HasCount(2, changed);
            }
        }
        finally
        {
            PresentationPreferences.LanguageChanged -= Saved;
            field.SetValue(null, original);
            if (Directory.Exists(pathRoot)) Directory.Delete(pathRoot, recursive: true);
        }
    }

    [TestMethod]
    public void QuietInstallerAcceptsOnlySupportedLanguageCodes()
    {
        Assert.IsNull(InstallerCommandLine.Parse(["/quiet"]).Language);
        foreach (var code in PresentationPreferences.SupportedLanguages)
        {
            Assert.AreEqual(code, InstallerCommandLine.Parse(["/quiet", "--lang", code]).Language);
            Assert.AreEqual(code, InstallerCommandLine.Parse(["/quiet", "--lang=" + code]).Language);
        }
        foreach (var invalid in new[]
        {
            new[] { "--lang" }, ["--lang", "ru"], ["--lang=", "/norestart"], ["--lang", "RU-RU"],
            ["--lang", "ru-RU", "--lang=en-US"], ["--lang", "/norestart"]
        })
            Assert.ThrowsExactly<ArgumentException>(() => InstallerCommandLine.Parse(["/quiet", .. invalid]));
    }
}
