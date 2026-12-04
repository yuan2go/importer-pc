namespace Ipc.Drivers.Hikrobot.Mvs;

internal static class ReaderSettings
{
    internal const string Engine = "mvid-native";
    internal static bool SupportsEngine(string? value) => string.IsNullOrEmpty(value) || value == Engine;

    internal static void ValidateEngine(string? value)
    {
        if (value == "zxing-cpp")
            throw new InvalidDataException("reader.engine: 软件识码路线已移除，请使用海康原生识码（mvid-native）并重新保存配置。");
        if (!SupportsEngine(value))
            throw new InvalidDataException("reader.engine: 仅支持海康原生识码（mvid-native）。");
    }
}
