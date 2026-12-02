using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Ipc.Platform;
using Microsoft.VisualStudio.TestTools.UnitTesting;

[TestClass]
public sealed class PlatformSlimmingTests
{
    [TestMethod]
    [TestCategory("Core")]
    [TestCategory("Platform")]
    public async Task ElevatedMaintenanceRequiresMatchingResultAndHonorsCancellation()
    {
        const string hash = "synthetic-request-hash";
        var complete = new WindowsMaintenanceResult(hash, 0, "committed", null);
        Assert.AreEqual("committed", WindowsMaintenanceProcess.CompleteResult(complete, hash, 0));
        Assert.ThrowsExactly<InstallationOutcomeUnknownException>(() => WindowsMaintenanceProcess.CompleteResult(null, hash, 0));
        Assert.ThrowsExactly<InstallationOutcomeUnknownException>(() => WindowsMaintenanceProcess.CompleteResult(complete, "another-request", 0));
        Assert.ThrowsExactly<InstallationOutcomeUnknownException>(() => WindowsMaintenanceProcess.CompleteResult(complete, hash, 2));
        Assert.ThrowsExactly<IOException>(() => WindowsMaintenanceProcess.CompleteResult(complete with { ExitCode = 2 }, hash, 2));
        Assert.ThrowsExactly<MaintenanceCancelledException>(() => WindowsMaintenanceProcess.CompleteResult(complete with { ExitCode = 3 }, hash, 3));
        if (OperatingSystem.IsWindows())
            await Assert.ThrowsExactlyAsync<MaintenanceCancelledException>(() => WindowsMaintenanceProcess.RunElevatedAsync(
                Path.Combine(Path.GetTempPath(), Wire.Id() + ".exe"), [], TimeSpan.FromSeconds(5), new CancellationToken(true)));
    }

    [TestMethod]
    public void LocalManagementModeVerifiesPbkdf2PasswordWithoutWindowsService()
    {
        var root = Path.Combine(Path.GetTempPath(), "ipc-local-authority-" + Wire.Id());
        try
        {
            var now = DateTimeOffset.UtcNow;
            var owner = new LocalManagementMode(root) { Clock = () => now };
            var observer = new LocalManagementMode(root) { Clock = () => now };
            const string password = "local-only-synthetic";
            const string replacement = "local-updated-synthetic";
            Assert.IsFalse(owner.Status().Configured);
            owner.ConfigurePassword(password);
            var path = Path.Combine(root, "security", "management-mode.json");
            var bytes = File.ReadAllText(path);
            Assert.IsFalse(bytes.Contains(password, StringComparison.Ordinal));
            using var json = JsonDocument.Parse(bytes);
            var credential = json.RootElement.GetProperty("Credential");
            var salt = Convert.FromBase64String(credential.GetProperty("Salt").GetString()!);
            var hash = Convert.FromBase64String(credential.GetProperty("Hash").GetString()!);
            CollectionAssert.AreEqual(Rfc2898DeriveBytes.Pbkdf2(password, salt, 600_000, HashAlgorithmName.SHA256, 32), hash);
            Assert.IsFalse(observer.Enter("incorrect synthetic password"));
            Assert.AreEqual(now.AddMinutes(60), owner.EnterSession(password)?.ExpiresAt);
            Assert.IsFalse(observer.Status().Authorized);
            now = now.AddMinutes(10);
            Assert.AreEqual(now.AddMinutes(60), owner.Renew().ExpiresAt);
            Assert.IsTrue(observer.Enter(password));

            var granted = observer.Require();
            owner.ChangePassword(replacement);
            Assert.IsFalse(observer.Status().Authorized);
            Assert.IsTrue(granted.IsCancellationRequested);
            Assert.IsFalse(owner.Enter(password));
            Assert.IsTrue(owner.Enter(replacement));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
    }

    [TestMethod]
    public void SafeDirectoryRemoverRefusesSymlinksJunctionsAndForeignRoots()
    {
        var root = Path.Combine(Path.GetTempPath(), "ipc-safe-removal-" + Wire.Id());
        var data = Directory.CreateDirectory(Path.Combine(root, "owned")).FullName;
        var peer = Directory.CreateDirectory(Path.Combine(root, "peer")).FullName;
        var outside = Path.Combine(peer, "original.txt");
        var inside = Path.Combine(data, "owned.txt");
        File.WriteAllText(outside, "peer or external original");
        File.WriteAllText(inside, "same installation");
        var link = Path.Combine(data, "linked");
        try
        {
            Assert.ThrowsExactly<UnauthorizedAccessException>(() => SafeDirectoryRemover.Inspect(peer, [data]));
            if (OperatingSystem.IsWindows())
            {
                var cmd = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"))
                {
                    UseShellExecute = false, CreateNoWindow = true
                };
                foreach (var value in new[] { "/d", "/c", "mklink", "/j", link, peer }) cmd.ArgumentList.Add(value);
                using var create = Process.Start(cmd)!;
                Assert.IsTrue(create.WaitForExit(10_000));
                Assert.AreEqual(0, create.ExitCode);
                Assert.ThrowsExactly<InvalidDataException>(() => SafeDirectoryRemover.Inspect(data, [data]));
                Directory.Delete(link, recursive: false);
            }
            try { Directory.CreateSymbolicLink(link, peer); }
            catch (Exception error) when (OperatingSystem.IsWindows() &&
                (error is UnauthorizedAccessException || error is IOException && (error.HResult & 0xffff) == 1314))
            { Console.WriteLine("Windows did not grant symbolic-link creation in this fixture; junction rejection already ran."); }
            if ((new DirectoryInfo(link)).Exists)
            {
                Assert.ThrowsExactly<InvalidDataException>(() => SafeDirectoryRemover.Inspect(data, [data]));
                Directory.Delete(link, recursive: false);
            }
            Assert.IsTrue(File.Exists(inside));
            if (OperatingSystem.IsWindows())
            {
                using var open = new FileStream(inside, FileMode.Open, FileAccess.Read, FileShare.Read);
                var remaining = SafeDirectoryRemover.Remove(SafeDirectoryRemover.Inspect(data, [data]));
                CollectionAssert.Contains(remaining, inside);
            }
            Assert.AreEqual(0, SafeDirectoryRemover.Remove(SafeDirectoryRemover.Inspect(data, [data])).Length);
            Assert.IsFalse(Directory.Exists(data));
            Assert.AreEqual("peer or external original", File.ReadAllText(outside));
        }
        finally
        {
            if (new DirectoryInfo(link).Exists) Directory.Delete(link, recursive: false);
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task CrashWatchdogRestartsBoundedTimesAndStopsOnCleanExit()
    {
        var policy = new DesktopRecoveryOptions(Enabled: true, RestartDelaySeconds: 1);
        var exits = new List<(int Exit, bool Blocked)>();
        var launches = 0;
        var code = await DesktopRecoverySupervisor.WatchAsync(() =>
        {
            launches++;
            return Task.FromResult(9);
        }, (exit, blocked) => exits.Add((exit, blocked)), policy, TimeProvider.System);
        Assert.AreEqual(4, launches);
        Assert.AreEqual(DesktopRecoverySupervisor.LoopBlockedExitCode, code);
        CollectionAssert.AreEqual(new[] { (9, false), (9, false), (9, false), (9, true) }, exits);

        launches = 0;
        exits.Clear();
        code = await DesktopRecoverySupervisor.WatchAsync(() =>
        {
            launches++;
            return Task.FromResult(0);
        }, (exit, blocked) => exits.Add((exit, blocked)), policy, TimeProvider.System);
        Assert.AreEqual(1, launches);
        Assert.AreEqual(0, code);
        Assert.AreEqual(0, exits.Count);
    }
}
