using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Ipc.Application.Contracts;
using Ipc.Application.ParcelFlow;
using Ipc.Platform;

static class IndustrialDiagnostics
{
    public static async Task Run(string workspace, string root)
    {
        var checks = 0;
        void Check(bool value, string message)
        {
            if (!value) throw new InvalidDataException("FAIL IE01-DIAGNOSTICS " + message);
            checks++; Console.WriteLine("PASS IE01-DIAGNOSTICS " + message);
        }
        async Task Reject<T>(Func<Task> action, string message) where T : Exception
        {
            try { await action(); } catch (T) { Check(true, message); return; }
            throw new InvalidDataException("Expected " + typeof(T).Name + ": " + message);
        }
        bool NoPartials() => !Directory.EnumerateFiles(root, "*.partial-*").Any();
        await using var h = new ManualSupplyHarness(workspace, Path.Combine(root, "live"), deferred: true);
        await h.StartAsync();
        var api = (IDiagnosticPackageApplication)h.App;
        var denied = Path.Combine(root, "denied.zip");
        await Reject<UnauthorizedAccessException>(() => api.ExportDiagnosticPackageReportAsync(denied, default), "ordinary user cannot read detailed sources");
        Check(!File.Exists(denied) && NoPartials(), "unauthorized export creates no output");
        var overviewPath = Path.Combine(root, "ordinary-overview.zip");
        h.App.Boundary = phase =>
        {
            if (phase == "SnapshotGateAcquired") throw new InvalidOperationException("ordinary overview must not build detailed snapshot");
        };
        DiagnosticPackageReceipt overview;
        try
        {
            var information = await api.ReadDiagnosticProductInformationAsync(default);
            Check(information.ApplicationId == "sportmaster" && !string.IsNullOrWhiteSpace(information.BusinessVersion) &&
                information.BinarySha256.Length == 64 && information.BinarySha256.All(char.IsAsciiHexDigit),
                "ordinary product information reads actual version and binary hash without detailed snapshot");
            overview = await api.ExportDiagnosticOverviewAsync(overviewPath, default);
        }
        finally { h.App.Boundary = null; }
        Check(overview.Status == DiagnosticPackageStatus.Partial && overview.From == overview.Cutoff,
            "ordinary overview exports without authority and never claims 24-hour coverage");
        Check(overview.Sha256 == Wire.FileHash(overviewPath) && overview.Bytes == new FileInfo(overviewPath).Length,
            "ordinary receipt binds actual published bytes");
        using (var archive = ZipFile.OpenRead(overviewPath))
        {
            Check(archive.Entries.Select(e => e.FullName).Order().SequenceEqual(new[] { "environment.json", "manifest.json", "overview.json", "release.json" }),
                "ordinary package excludes log, configuration, operations and protected registration sources");
            using var manifest = JsonDocument.Parse(archive.GetEntry("manifest.json")!.Open());
            Check(manifest.RootElement.GetProperty("Schema").GetInt32() == 3 &&
                manifest.RootElement.GetProperty("Authority").GetString() == "Operator" &&
                manifest.RootElement.GetProperty("Privacy").GetString() == "overview-v1", "ordinary privacy profile explicit");
            using var view = JsonDocument.Parse(archive.GetEntry("overview.json")!.Open());
            Check(view.RootElement.GetProperty("Admission").GetString() == "NotAssessed" &&
                view.RootElement.GetProperty("FaultDetails").GetString() == "NotCollected", "health counts do not imply admission or complete fault collection");
        }
        await Reject<UnauthorizedAccessException>(() => api.ExportDiagnosticPackageReportAsync(denied, default),
            "ordinary overview does not grant detailed source access");
        await ManagementModeFixture.Authorize(h.App);
        var canary = "SYNTHETIC-PLAIN-BARCODE";
        var managerPassword = "SYNTHETIC-MANAGEMENT-ONLY";
        var managerHash = "SYNTHETIC-MANAGEMENT-HASH";
        const string requestUrl = "http://192.0.2.35:18849/rcs/sorter/api?token=keep";
        using var credential = JsonDocument.Parse(File.ReadAllText(Path.Combine(h.Launch.DataRoot, "security", "management-mode.json")));
        var passwordHash = credential.RootElement.GetProperty("Credential").GetProperty("Hash").GetString()!;
        var logs = Path.Combine(h.Launch.DataRoot, h.Config.Mode.ToString(), h.Config.StationId, h.Config.ApplicationId, "diagnostics");
        for (var i = 0; i < 2005; i++)
            RuntimeJournal.AppendMetadata(logs, new
            {
                At = DateTimeOffset.UtcNow.AddSeconds(-1),
                Source = "RCS结果",
                Level = "信息",
                Event = canary,
                Detail = Wire.Encode(new
                {
                    OperationId = Wire.Id(),
                    RequestId = canary,
                    PositionId = canary,
                    Result = new { ManagementPassword = managerPassword, ManagementPasswordHash = managerHash },
                    NextAction = canary,
                    Authorization = "Bearer " + canary,
                    Url = requestUrl,
                    StationPath = h.Launch.DataRoot,
                    Error = "SyntheticException\n   at Original.Stack()"
                })
            });
        var requests = h.Peer.Requests.Count;
        var overviewCanary = Path.Combine(root, "overview-canary.zip");
        await h.App.ExitManagementModeAsync();
        var ordinaryAfterLogs = await api.ExportDiagnosticOverviewAsync(overviewCanary, default);
        using (var archive = ZipFile.OpenRead(overviewCanary))
            foreach (var entry in archive.Entries)
            {
                using var reader = new StreamReader(entry.Open());
                var text = await reader.ReadToEndAsync();
                Check(!text.Contains(canary) && !text.Contains(h.Peer.Endpoint) && !text.Contains(h.Launch.DataRoot),
                    "ordinary allowlist excludes log canary and local identity: " + entry.FullName);
            }
        var target = Path.Combine(root, "diagnostics.ZIP");
        await ManagementModeFixture.Authorize(h.App);
        var receipt = await api.ExportDiagnosticPackageReportAsync(target, default);
        Check(receipt.Path == target && receipt.Status == DiagnosticPackageStatus.Partial, "receipt explicitly reports retained-window partial package");
        Check(receipt.Bytes == new FileInfo(target).Length && receipt.Sha256 == Wire.FileHash(target), "receipt identifies actual committed ZIP bytes");
        Check(receipt.Cutoff - receipt.From == TimeSpan.FromHours(24), "one fixed 24-hour cutoff for all log pages");
        using (var archive = ZipFile.OpenRead(target))
        {
            var expectedFiles = new[] { "environment.json", "installation.json", "event-index.json", "release.json", "station.json", "business.json", "configuration.json", "runtime-logs.jsonl" };
            Check(archive.Entries.Select(e => e.FullName).Order().SequenceEqual(expectedFiles.Append("manifest.json").Order()), "authorized archive contains only station diagnostics and the expected inventory");
            using var manifest = JsonDocument.Parse(archive.GetEntry("manifest.json")!.Open());
            Check(manifest.RootElement.GetProperty("Schema").GetInt32() == 2 && manifest.RootElement.GetProperty("Status").GetString() == "Partial", "manifest records privacy version and partial status");
            Check(manifest.RootElement.GetProperty("Files").EnumerateObject().Select(p => p.Name).Order().SequenceEqual(expectedFiles.Order()), "manifest hashes cover exactly every expected non-manifest artifact");
            foreach (var file in manifest.RootElement.GetProperty("Files").EnumerateObject())
            {
                using var input = archive.GetEntry(file.Name)!.Open();
                Check(Convert.ToHexString(SHA256.HashData(input)) == file.Value.GetString(), "actual artifact hash: " + file.Name);
            }
            foreach (var entry in archive.Entries)
            {
                using var reader = new StreamReader(entry.Open());
                var text = await reader.ReadToEndAsync();
                Check(!text.Contains(managerPassword) && !text.Contains(managerHash) && !text.Contains(passwordHash), "management credentials stay out of " + entry.FullName);
                if (entry.FullName == "runtime-logs.jsonl")
                {
                    var line = text.Split('\n').First(line => line.Contains(canary, StringComparison.Ordinal));
                    using var record = JsonDocument.Parse(line);
                    using var detail = JsonDocument.Parse(record.RootElement.GetProperty("Detail").GetString()!);
                    Check(detail.RootElement.GetProperty("RequestId").GetString() == canary &&
                        detail.RootElement.GetProperty("Url").GetString() == requestUrl &&
                        detail.RootElement.GetProperty("StationPath").GetString() == h.Launch.DataRoot &&
                        detail.RootElement.GetProperty("Error").GetString()!.Contains("Original.Stack()", StringComparison.Ordinal),
                        "runtime log contains original barcode, URL, path and stack");
                }
                if (entry.FullName == "business.json")
                    Check(text == File.ReadAllText(Path.Combine(h.Launch.ConfigurationDirectory, "business.json")) && text.Contains(h.Peer.Endpoint),
                        "published configuration preserves complete source contents and endpoint");
            }
            using var index = JsonDocument.Parse(archive.GetEntry("event-index.json")!.Open());
            Check(index.RootElement.GetProperty("Truncated").GetBoolean() && index.RootElement.GetProperty("Events").GetArrayLength() == 2000, "log limit reports exact truncation instead of complete success");
        }
        Check(h.Peer.Requests.Count == requests, "export causes no business RCS calls");
        await Reject<IOException>(() => api.ExportDiagnosticPackageReportAsync(target, default), "existing ZIP cannot be overwritten");
        Check(Wire.FileHash(target) == receipt.Sha256, "existing committed ZIP bytes unchanged");
        await Reject<IOException>(() => api.ExportDiagnosticPackageReportAsync(Path.Combine(h.Launch.DataRoot, "inside.zip"), default), "managed data root is not an export destination");
        await Reject<IOException>(() => api.ExportDiagnosticPackageReportAsync("relative.zip", default), "relative paths rejected");

        using (var cancelled = new CancellationTokenSource())
        {
            cancelled.Cancel();
            await Reject<OperationCanceledException>(() => api.ExportDiagnosticPackageReportAsync(Path.Combine(root, "cancelled.zip"), cancelled.Token), "cancel before source read honored");
        }
        var damaged = Path.Combine(root, "damaged.zip");
        h.App.Boundary = phase =>
        {
            if (phase == "AfterDiagnosticPackageWrite")
                using (var stream = new FileStream(Directory.GetFiles(root, "damaged.zip.partial-*").Single(), FileMode.Open, FileAccess.Write)) stream.SetLength(0);
        };
        try { await Reject<InvalidDataException>(() => api.ExportDiagnosticPackageReportAsync(damaged, default), "closed ZIP is verified before atomic publication"); }
        finally { h.App.Boundary = null; }
        Check(!File.Exists(damaged) && NoPartials(), "failed validation removes temporary output");
        var duplicate = Path.Combine(root, "duplicate.zip");
        h.App.Boundary = phase =>
        {
            if (phase != "AfterDiagnosticPackageWrite") return;
            using var archive = ZipFile.Open(Directory.GetFiles(root, "duplicate.zip.partial-*").Single(), ZipArchiveMode.Update);
            byte[] bytes;
            using (var input = archive.GetEntry("release.json")!.Open())
            using (var memory = new MemoryStream()) { input.CopyTo(memory); bytes = memory.ToArray(); }
            archive.GetEntry("environment.json")!.Delete();
            using var output = archive.CreateEntry("release.json").Open();
            output.Write(bytes);
        };
        try { await Reject<InvalidDataException>(() => api.ExportDiagnosticOverviewAsync(duplicate, default), "same-count duplicate ZIP names cannot hide a missing source"); }
        finally { h.App.Boundary = null; }
        Check(!File.Exists(duplicate) && NoPartials(), "duplicate archive is never published");
        var lateDamage = Path.Combine(root, "late-damage.zip");
        h.App.Boundary = phase =>
        {
            if (phase == "BeforeDiagnosticPackagePublish") File.WriteAllText(Directory.GetFiles(root, "late-damage.zip.partial-*").Single(), "changed");
        };
        try { await Reject<InvalidDataException>(() => api.ExportDiagnosticOverviewAsync(lateDamage, default), "bytes rechecked after publication boundary"); }
        finally { h.App.Boundary = null; }
        Check(!File.Exists(lateDamage) && NoPartials(), "late damage removes only unpublished temporary bytes");
        var revoked = Path.Combine(root, "revoked.zip");
        h.App.Boundary = phase => { if (phase == "BeforeDiagnosticPackagePublish") LocalManagementMode.ForRoot(h.Launch.DataRoot).Exit(); };
        try
        {
            try { await api.ExportDiagnosticPackageReportAsync(revoked, default); throw new Exception("revoked export published"); }
            catch (Exception error) when (error is OperationCanceledException or UnauthorizedAccessException) { Check(true, "authority rechecked at actual publication"); }
        }
        finally { h.App.Boundary = null; }
        Check(!File.Exists(revoked) && NoPartials(), "revoked export releases source custody and temporary file");
        await ManagementModeFixture.Authorize(h.App);
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        h.App.Boundary = phase => { if (phase == "BeforeDiagnosticPackagePublish") { reached.TrySetResult(); if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("fixture publish gate"); } };
        var first = api.ExportDiagnosticPackageReportAsync(Path.Combine(root, "single.zip"), default);
        try
        {
            await reached.Task.WaitAsync(TimeSpan.FromSeconds(20));
            await Reject<InvalidOperationException>(() => api.ExportDiagnosticPackageReportAsync(Path.Combine(root, "parallel.zip"), default), "parallel export rejected without waiting queue");
            await Reject<InvalidOperationException>(() => api.ExportDiagnosticOverviewAsync(Path.Combine(root, "parallel-overview.zip"), default), "ordinary and detailed export share ownership");
        }
        finally { release.Set(); await first; h.App.Boundary = null; }
        Check(!File.Exists(Path.Combine(root, "parallel.zip")) && NoPartials(), "single owner releases after actual completion");
        var collision = Path.Combine(root, "overview-collision.zip");
        h.App.Boundary = phase => { if (phase == "BeforeDiagnosticPackagePublish") File.WriteAllText(collision, "foreign"); };
        try { await Reject<IOException>(() => api.ExportDiagnosticOverviewAsync(collision, default), "ordinary publication cannot overwrite a late destination"); }
        finally { h.App.Boundary = null; }
        Check(File.ReadAllText(collision) == "foreign" && NoPartials(), "ordinary publication preserves foreign bytes and removes only its temporary file");
        using (var cancelledOverview = new CancellationTokenSource())
        {
            cancelledOverview.Cancel();
            await Reject<OperationCanceledException>(() => api.ExportDiagnosticOverviewAsync(Path.Combine(root, "cancelled-overview.zip"), cancelledOverview.Token), "ordinary cancellation before source read honored");
        }
        Console.WriteLine("IE01-DIAGNOSTICS checks=" + checks + "; actual ZIP/SQLite/loopback; native/system/real devices NOT_RUN");
    }
}
