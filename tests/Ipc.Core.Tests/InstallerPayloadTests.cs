using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Ipc.Installer;
using Microsoft.VisualStudio.TestTools.UnitTesting;

[TestClass]
public sealed class InstallerPayloadTests
{
    const string ApplicationId = "sportmaster";
    const string BusinessVersion = "test";
    static readonly string SourceCommit = new('a', 40);
    const string Executable = "desktop/Ipc.Desktop.exe";

    [TestMethod]
    public async Task VerifiedPayloadPreservesFilesAndCannotBeOverwritten()
    {
        var target = NewDirectoryPath();
        var payload = Zip(Files());
        var descriptor = Describe(payload);
        List<PreparationProgress> progress = [];
        try
        {
            var executable = await InstallerPayload.PrepareAsync(new MemoryStream(payload), descriptor, target,
                new ImmediateProgress(progress.Add), default);
            CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, File.ReadAllBytes(executable));
            Assert.AreEqual("合成配置", File.ReadAllText(Path.Combine(target, "config/中文.json")));
            Assert.IsTrue(progress[0].Percent >= 0 && progress[^1].Percent == 100 &&
                progress.Zip(progress.Skip(1)).All(pair => pair.First.Percent <= pair.Second.Percent));
            await Assert.ThrowsExactlyAsync<IOException>(() =>
                InstallerPayload.PrepareAsync(new MemoryStream(payload), descriptor, target, null, default));
            CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, File.ReadAllBytes(executable));
        }
        finally { if (Directory.Exists(target)) Directory.Delete(target, recursive: true); }
    }

    [TestMethod]
    public async Task UnsafeOrCancelledPayloadCannotReturnVerifiedHandoff()
    {
        var workspace = NewDirectoryPath();
        Directory.CreateDirectory(workspace);
        string NextTarget() => Path.Combine(workspace, Guid.NewGuid().ToString("N"));
        Task Reject(byte[] payload, PayloadDescriptor descriptor, string reason) =>
            Assert.ThrowsExactlyAsync<InvalidDataException>(() =>
                InstallerPayload.PrepareAsync(new MemoryStream(payload), descriptor, NextTarget(), null, default), reason);

        try
        {
            var files = Files();
            var valid = Zip(files);
            var descriptor = Describe(valid);
            await Reject(valid, descriptor with { Sha256 = new string('0', 64) }, "Aggregate payload hash differs.");
            await Reject(valid, descriptor with { UnpackedBytes = descriptor.UnpackedBytes - 1 }, "Unpacked size differs.");
            await Reject(valid, descriptor with { FileCount = descriptor.FileCount + 1 }, "File count differs.");
            await Reject(valid, descriptor with { SourceCommit = new string('b', 40) }, "Release source differs.");
            await Reject(valid, descriptor with { BusinessVersion = "other" }, "Business version differs.");

            foreach (var name in new[] { "../escape", "/absolute", "C:/drive", "a\\escape", "a/../escape", "a//file",
                "a/file.", "a/file ", "CON.txt", "AUX/file", "a/evil:stream", "a/COM1", "DESKTOP/ipc.desktop.EXE" })
            {
                var archive = Zip(files, name, listExtra: true);
                await Reject(archive, Describe(archive), "Unsafe or duplicate path: " + name);
            }

            var link = Zip(files, "link", 0xA000 << 16, listExtra: true);
            await Reject(link, Describe(link), "Archive entry is a symbolic link.");
            var unlisted = Zip(files, "unlisted.dll");
            await Reject(unlisted, Describe(unlisted), "File is missing from the inventory.");
            var missingFiles = new Dictionary<string, byte[]>(files);
            missingFiles.Remove(Executable);
            var missing = Zip(missingFiles);
            await Reject(missing, Describe(missing), "An inventoried file is missing.");
            var changed = Zip(new(files) { [Executable] = [9] });
            await Reject(changed, Describe(changed), "Per-file hash differs despite a valid aggregate hash.");
            Assert.IsFalse(File.Exists(Path.Combine(workspace, "escape")));

            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            var target = NextTarget();
            await Assert.ThrowsAsync<OperationCanceledException>(() =>
                InstallerPayload.PrepareAsync(new MemoryStream(valid), descriptor, target, null, cancelled.Token));
            Assert.IsFalse(File.Exists(Path.Combine(target, Executable)));

            using var interrupted = new CancellationTokenSource();
            target = NextTarget();
            await Assert.ThrowsAsync<OperationCanceledException>(() => InstallerPayload.PrepareAsync(new MemoryStream(valid),
                descriptor, target, new ImmediateProgress(value => { if (value.Percent >= 15) interrupted.Cancel(); }), interrupted.Token));
            Assert.IsFalse(File.Exists(Path.Combine(target, Executable)));
        }
        finally { Directory.Delete(workspace, recursive: true); }
    }

    [TestMethod]
    public async Task DesktopOnlyExtractionCancellationCannotReachHandoff()
    {
        var target = NewDirectoryPath();
        var files = Files();
        files.Remove("app/application-release.json");
        files.Remove("SHA256SUMS");
        files["SHA256SUMS"] = Encoding.UTF8.GetBytes(string.Concat(files.Select(file => $"{Hash(file.Value)}  {file.Key}\\n")));
        var payload = Zip(files);
        using var cancel = new CancellationTokenSource();
        string? lastExtracted = null;
        try
        {
            await Assert.ThrowsAsync<OperationCanceledException>(() => InstallerPayload.PrepareAsync(new MemoryStream(payload),
                Describe(payload), target, new ImmediateProgress(value =>
                {
                    if (value.Stage != "正在准备安装文件") return;
                    lastExtracted = value.File;
                    cancel.Cancel();
                }), cancel.Token));
            Assert.AreEqual("desktop/application-release.json", lastExtracted);
            Assert.IsTrue(File.Exists(Path.Combine(target, "desktop/application-release.json")));
            Assert.IsFalse(File.Exists(Path.Combine(target, Executable)));
        }
        finally { if (Directory.Exists(target)) Directory.Delete(target, recursive: true); }
    }

    static Dictionary<string, byte[]> Files()
    {
        var release = JsonSerializer.SerializeToUtf8Bytes(new { ApplicationId, SourceCommit, BusinessVersion });
        var files = new Dictionary<string, byte[]>
        {
            ["app/application-release.json"] = release,
            ["desktop/application-release.json"] = release,
            [Executable] = [1, 2, 3],
            ["config/中文.json"] = Encoding.UTF8.GetBytes("合成配置")
        };
        files["SHA256SUMS"] = Encoding.UTF8.GetBytes(string.Concat(files.Select(file => $"{Hash(file.Value)}  {file.Key}\n")));
        return files;
    }

    static byte[] Zip(Dictionary<string, byte[]> files, string? extra = null, int attributes = 0, bool listExtra = false)
    {
        if (listExtra && extra is not null)
            files = new(files) { ["SHA256SUMS"] = [.. files["SHA256SUMS"], .. Encoding.UTF8.GetBytes($"{Hash([1])}  {extra}\n")] };
        using var output = new MemoryStream();
        using (var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, content) in files)
            {
                using var entry = archive.CreateEntry(name).Open();
                entry.Write(content);
            }
            if (extra is not null)
            {
                var entry = archive.CreateEntry(extra);
                entry.ExternalAttributes = attributes;
                using var stream = entry.Open();
                stream.WriteByte(1);
            }
        }
        return output.ToArray();
    }

    static PayloadDescriptor Describe(byte[] payload)
    {
        using var archive = new ZipArchive(new MemoryStream(payload));
        return new(ApplicationId, SourceCommit, BusinessVersion, Hash(payload), payload.Length,
            archive.Entries.Sum(file => file.Length), archive.Entries.Count);
    }

    static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    static string NewDirectoryPath() => Path.Combine(Path.GetTempPath(), "ipc-installer-tests-" + Guid.NewGuid().ToString("N"));

    sealed class ImmediateProgress(Action<PreparationProgress> report) : IProgress<PreparationProgress>
    {
        public void Report(PreparationProgress value) => report(value);
    }
}
