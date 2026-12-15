using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Ipc.Presentation.Wpf;
using Ipc.Platform;

static partial class Program
{
    // Exercise actual WPF font resolution. Constants alone cannot prove that a
    // packaged face was loaded instead of silently falling back to a system font.
    static async Task VerifyTypography(string evidence, List<string> lines)
    {
        void Check(bool ok, string reason) { if (!ok) throw new InvalidOperationException(reason); lines.Add("PASS FONT " + reason); }
        var panel = new StackPanel();
        panel.SetResourceReference(Panel.BackgroundProperty, "Surface");
        TextBlock Sample(string text, FontFamily family, FontWeight weight)
        {
            var block = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, FontFamily = family, FontSize = 24, FontWeight = weight, Margin = new Thickness(0, 4, 0, 8) };
            panel.Children.Add(block); return block;
        }
        var regular = Sample("供包台 当前格口 包裹 异常 参数 保存核对 0123456789", UiTypography.Interface, FontWeights.Normal);
        var medium = Sample("供包台 当前格口 包裹 异常 参数 保存核对 0123456789", UiTypography.Interface, FontWeights.Medium);
        var code = Sample("I l 1 | O 0 8 B S 5 Z 2 · 条码与日志原文", UiTypography.Code, FontWeights.Normal);
        var codeMedium = Sample("000123456789 · 任务与格口", UiTypography.Code, FontWeights.Medium);
        const string latin = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz";
        const string cyrillic = "АБВГДЕЁЖЗИЙКЛМНОПРСТУФХЦЧШЩЪЫЬЭЮЯабвгдеёжзийклмнопрстуфхцчшщъыьэюя";
        var englishRegular = Sample(latin, UiTypography.Interface, FontWeights.Normal);
        var englishMedium = Sample(latin, UiTypography.Interface, FontWeights.Medium);
        var russianRegular = Sample(cyrillic, UiTypography.Interface, FontWeights.Normal);
        var russianMedium = Sample(cyrillic, UiTypography.Interface, FontWeights.Medium);
        var window = new Window { Title = "Typography synthetic verification", Width = 1260, Height = 600, Content = panel };
        UiTypography.Apply(window); window.Show(); await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        var fontRows = new List<object>();
        var manager = new WorkstationThemeManager();
        foreach (var theme in WorkstationThemeManager.BuiltInThemes)
        {
            manager.Apply(System.Windows.Application.Current.Resources, theme);
            await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            foreach (var (block, name, expectedFile, expectedWeight) in new[] {
                (regular, "regular", "notosanscjksc-regular.otf", 400), (medium, "medium", "notosanscjksc-medium.otf", 500),
                (code, "code", "notosanscjksc-regular.otf", 400), (codeMedium, "code-medium", "notosanscjksc-medium.otf", 500),
                (englishRegular, "Latin regular", "notosanscjksc-regular.otf", 400), (englishMedium, "Latin medium", "notosanscjksc-medium.otf", 500),
                (russianRegular, "Cyrillic regular", "notosanscjksc-regular.otf", 400), (russianMedium, "Cyrillic medium", "notosanscjksc-medium.otf", 500) })
            {
                block.UpdateLayout();
                var runs = GlyphRuns(block).ToArray();
                Check(runs.Length > 0 && runs.All(r => r.GlyphIndices.All(g => g != 0)), theme.Id + " " + name + " has actual glyphs without .notdef");
                Check(runs.Any(r => r.GlyphTypeface.FontUri.ToString().Contains(expectedFile, StringComparison.OrdinalIgnoreCase) && r.GlyphTypeface.Weight.ToOpenTypeWeight() == expectedWeight), theme.Id + " " + name + " resolves expected font file and real weight");
                Check(runs.All(r => r.GlyphTypeface.FontUri.ToString().Contains(expectedFile, StringComparison.OrdinalIgnoreCase)), theme.Id + " " + name + " uses only the shipped face, including identifiers and technical text");
                if (ReferenceEquals(block, russianRegular) || ReferenceEquals(block, russianMedium))
                    Check(cyrillic.Length == 66 && cyrillic.All(character => runs[0].GlyphTypeface.CharacterToGlyphMap.TryGetValue(character, out var glyph) && glyph != 0),
                        theme.Id + " " + name + " provides all 66 Cyrillic letters");
                foreach (var run in runs) fontRows.Add(new { Theme = theme.Id, Role = name, Sample = block.Text, Characters = run.Characters is null ? null : new string(run.Characters.ToArray()), FontUri = run.GlyphTypeface.FontUri.ToString(), Weight = run.GlyphTypeface.Weight.ToOpenTypeWeight(), run.GlyphTypeface.Version, GlyphCount = run.GlyphIndices.Count });
            }
            CaptureInternal(evidence, theme.Id == WorkstationThemeManager.IndustrialLightId ? "typography-font-resolution" : "typography-font-resolution-dark", panel, lines);
        }
        var resources = await VerifyFontResources(lines);
        WriteFontResolution(evidence, VisualTreeHelper.GetDpi(window).DpiScaleX, fontRows, resources);
        window.Close();
    }

    static async Task<object[]> VerifyFontResources(List<string> lines)
    {
        const string fonts = "pack://application:,,,/Ipc.Presentation.Wpf;component/Fonts/";
        var resources = new List<object>();
        foreach (var (file, expected) in new[] { ("Regular", "2c76254f6fc379fddfce0a7e84fb5385bb135d3e399294f6eeb6680d0365b74b"), ("Medium", "ca094f6b0001fb048ca39ddd797a0cdb0179e1e55c6561e111c49c3e6a61d7b7") })
        {
            var uri = new Uri(fonts + $"NotoSansCJKsc-{file}.otf");
            using var stream = Application.GetResourceStream(uri)!.Stream;
            var hash = Convert.ToHexStringLower(SHA256.HashData(stream));
            if (hash != expected) throw new InvalidDataException(file + " embedded font bytes differ from the official SHA256");
            resources.Add(new { Uri = uri.ToString(), Sha256 = hash });
            lines.Add("PASS FONT " + file + " embedded bytes match official SHA256");
        }
        var licenseUri = new Uri(fonts + "OFL.txt");
        using var license = Application.GetResourceStream(licenseUri)!.Stream;
        using var bytes = new MemoryStream();
        await license.CopyToAsync(bytes);
        if (!System.Text.Encoding.UTF8.GetString(bytes.ToArray()).Contains("SIL OPEN FONT LICENSE Version 1.1"))
            throw new InvalidDataException("Embedded OFL 1.1 is missing");
        resources.Add(new { Uri = licenseUri.ToString(), Sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes.ToArray())) });
        lines.Add("PASS FONT offline OFL license is embedded");
        return resources.ToArray();
    }

    static void WriteFontResolution(string evidence, double dpi, List<object> fonts, object[] resources,
        string name = "FONT-RESOLUTION.json") =>
        File.WriteAllText(Path.Combine(evidence, name), JsonSerializer.Serialize(new
        {
            OperatingSystem = Environment.OSVersion.ToString(), Dpi = dpi, Assembly = typeof(UiTypography).Assembly.Location,
            AssemblySha256 = Wire.FileHash(typeof(UiTypography).Assembly.Location), Resources = resources, Fonts = fonts
        }, new JsonSerializerOptions { WriteIndented = true }));

    static void RequireRenderedNoto(FrameworkElement visual, string scene, int weight, List<object> rows)
    {
        var runs = GlyphRuns(visual).ToArray();
        var face = weight == 400 ? "regular" : "medium";
        var uri = "pack://application:,,,/Ipc.Presentation.Wpf;component/fonts/notosanscjksc-" + face + ".otf";
        if (runs.Length == 0 || runs.Any(run => run.GlyphIndices.Count == 0 || run.GlyphIndices.Any(glyph => glyph == 0) ||
            !run.GlyphTypeface.FontUri.ToString().Equals(uri, StringComparison.OrdinalIgnoreCase) ||
            run.GlyphTypeface.Weight.ToOpenTypeWeight() != weight || run.GlyphTypeface.StyleSimulations != StyleSimulations.None))
            throw new InvalidOperationException($"{scene} did not render entirely with packaged Noto {weight}: " +
                string.Join(", ", runs.Select(run => $"{run.GlyphTypeface.FontUri} / {run.GlyphTypeface.Weight.ToOpenTypeWeight()}")));
        foreach (var run in runs)
            rows.Add(new { Scene = scene, FontUri = run.GlyphTypeface.FontUri.ToString(), Weight = weight,
                Characters = run.Characters is null ? null : new string(run.Characters.ToArray()), GlyphCount = run.GlyphIndices.Count,
                Dpi = VisualTreeHelper.GetDpi(visual).DpiScaleX });
    }

    static IEnumerable<GlyphRun> GlyphRuns(Visual visual)
    {
        static IEnumerable<GlyphRun> Runs(Drawing? drawing)
        {
            if (drawing is GlyphRunDrawing glyph) yield return glyph.GlyphRun;
            if (drawing is DrawingGroup group) foreach (var child in group.Children) foreach (var run in Runs(child)) yield return run;
        }
        foreach (var run in Runs(VisualTreeHelper.GetDrawing(visual))) yield return run;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(visual); i++)
            if (VisualTreeHelper.GetChild(visual, i) is Visual child) foreach (var run in GlyphRuns(child)) yield return run;
    }
}
