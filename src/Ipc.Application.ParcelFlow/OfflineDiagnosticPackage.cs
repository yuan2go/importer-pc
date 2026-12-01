using System.IO.Compression;
using System.Text;
using Ipc.Application.Contracts;
using Ipc.Diagnostics;
using Ipc.Platform;

namespace Ipc.Application.ParcelFlow;

public static class OfflineDiagnosticPackage
{
    public static async Task ExportAsync(BusinessLaunch launch, string application, IStartupMaintenance maintenance,
        string destination, CancellationToken token)
    {
        var authority = LocalManagementMode.ForRoot(launch.DataRoot);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token, authority.Require());
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        var cancellation = timeout.Token;
        destination = ParcelRuntime.DiagnosticDestination(launch, destination);
        var document = await maintenance.ReadAsync().ConfigureAwait(false);
        var events = new List<object>();
        var rawLogs = new StringBuilder();
        var logBytes = 0;
        var cutoff = DateTimeOffset.UtcNow;
        var query = new SoftwareLogQuery(cutoff.AddHours(-24), cutoff);
        var coverage = "RuntimeDirectoryUnavailable";
        if (document.RuntimeDirectory is { } runtime)
        {
            using var logs = SoftwareLogReader.OperationalReadOnly(Path.Combine(runtime, "diagnostics"), authority.Require);
            var projection = new StationDiagnosticProjection();
            string? selection = null;
            for (var offset = 0; offset < 2000; offset += 200)
            {
                var page = await logs.QueryAsync(query, selection, offset, cancellation).ConfigureAwait(false);
                selection = page.Selection;
                foreach (var entry in page.Entries)
                {
                    events.Add(projection.Event(entry));
                    logBytes += Encoding.UTF8.GetByteCount(entry.Text) + 1;
                    if (logBytes <= ParcelRuntime.DiagnosticByteLimit / 2) rawLogs.Append(entry.Text).Append('\n');
                }
                coverage = page.HasMore || logBytes > ParcelRuntime.DiagnosticByteLimit / 2 ? "Truncated" : "RetainedWindowOnly";
                if (!page.HasMore) break;
            }
        }
        var files = ParcelRuntime.ReadDiagnosticConfiguration(launch.ConfigurationDirectory, document.RuntimeDirectory);
        var summary = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["runtime-logs.jsonl"] = Encoding.UTF8.GetBytes(rawLogs.ToString()),
            ["event-index.json"] = Encoding.UTF8.GetBytes(Wire.Encode(new { query.From, Cutoff = cutoff, Coverage = coverage, Events = events })),
            ["installation.json"] = Encoding.UTF8.GetBytes(Wire.Encode(StationDiagnosticProjection.Installation(application))),
            ["manifest.json"] = Encoding.UTF8.GetBytes(Wire.Encode(new { Schema = 1, Kind = "OfflineDiagnosticSummary", CapturedAt = cutoff }))
        };
        foreach (var (name, bytes) in summary) files.Add(name, bytes);
        if (files.Values.Sum(bytes => (long)bytes.Length) > ParcelRuntime.DiagnosticByteLimit)
            throw new IOException("Diagnostic archive exceeds the export budget.");
        using var publication = new ExportPublication(destination);
        var temporary = destination + ".partial-" + Wire.Id();
        try
        {
            cancellation.ThrowIfCancellationRequested();
            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            {
                using (var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
                    foreach (var (name, contents) in files)
                    {
                        using var entry = archive.CreateEntry(name).Open();
                        await entry.WriteAsync(contents, cancellation).ConfigureAwait(false);
                    }
                output.Flush(flushToDisk: true);
            }
            await ParcelRuntime.ValidateDiagnosticArchive(temporary, files, cancellation).ConfigureAwait(false);
            authority.Require();
            cancellation.ThrowIfCancellationRequested();
            _ = ParcelRuntime.DiagnosticDestination(launch, destination);
            authority.PublishExport(publication, temporary, new FileInfo(temporary).Length, Wire.FileHash(temporary));
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }
}
