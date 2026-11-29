using System.IO;
using System.Windows;
using Ipc.Application.Contracts;
using Ipc.Platform;
using Ipc.Presentation.Wpf;
using Microsoft.Win32;

namespace Ipc.Application.ParcelFlow.Desktop;

internal static class StationTemplateFiles
{
    internal static string? Select(Window owner, bool export)
    {
        FileDialog picker = export ? new SaveFileDialog { FileName = "station-template.json" } : new OpenFileDialog();
        picker.Title = UiText.Get(export ? "Field.ExportTemplate" : "Field.ImportTemplate");
        picker.Filter = UiText.Get("Field.TemplateFilter");
        picker.DefaultExt = ".json";
        if (InstallationIdentity.IsTest) picker.InitialDirectory = InstallationIdentity.TestDataArea;
        return picker.ShowDialog(owner) == true ? picker.FileName : null;
    }

    internal static async Task<StationTemplate> ReadAsync(string path)
    {
        InstallationIdentity.RequireExternalFilePath(path);
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, useAsync: true);
        var bytes = new byte[StationTemplateCodec.MaximumBytes + 1];
        var count = await file.ReadAtLeastAsync(bytes, bytes.Length, throwOnEndOfStream: false);
        return StationTemplateCodec.Decode(bytes.AsSpan(0, count));
    }

    internal static void Write(string path, byte[] bytes)
    {
        InstallationIdentity.RequireExternalFilePath(path);
        ExtensionStore.AtomicWriteBytes(path, bytes, createDirectory: false, overwrite: false);
    }
}
