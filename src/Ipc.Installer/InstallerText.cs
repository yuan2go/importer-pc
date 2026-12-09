using System.IO;
using System.Text.Json;
using Ipc.Platform;

namespace Ipc.Installer;

static class InstallerText
{
    static readonly Dictionary<string, string> Strings = Load();

    public static string Get(string key) => Strings[key];

    static Dictionary<string, string> Load()
    {
        var language = PresentationPreferences.ResolveInitialLanguage(null, null);
        using var stream = typeof(InstallerText).Assembly.GetManifestResourceStream("Ipc.Installer." + language + ".json")
            ?? throw new InvalidDataException("Missing installer localization: " + language);
        return JsonSerializer.Deserialize<Dictionary<string, string>>(stream)!;
    }
}
