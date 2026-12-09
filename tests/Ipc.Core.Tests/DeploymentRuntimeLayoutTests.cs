using Ipc.Platform;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Ipc.Core.Tests;

[TestClass]
public sealed class DeploymentRuntimeLayoutTests
{
    [TestMethod]
    public void SharedMediaCopiesBothEntriesAndRejectsChangedOrUnregisteredDlls()
    {
        var root = Path.Combine(Path.GetTempPath(), "ipc-layout-" + Guid.NewGuid().ToString("N"));
        var medium = Path.Combine(root, "medium");
        var runtime = Path.Combine(medium, "desktop");
        var installed = Path.Combine(root, "installed");
        Directory.CreateDirectory(Path.Combine(runtime, "config"));
        try
        {
            string[] names =
            [
                "Ipc.Assembly.exe", "Ipc.Assembly.dll", "Ipc.Assembly.deps.json", "Ipc.Assembly.runtimeconfig.json",
                InstallationIdentity.DesktopExecutable, "coreclr.dll", "hostfxr.dll", "config/business.json"
            ];
            var hashes = names.ToDictionary(name => name, name =>
            {
                var path = Path.Combine(runtime, name);
                File.WriteAllText(path, "Synthetic layout fixture " + name);
                return Wire.FileHash(path);
            });
            var registration = Path.Combine(runtime, "application-release.json");
            File.WriteAllText(registration, Wire.Encode(new ApplicationRelease(2, "sportmaster", new string('a', 40),
                ["workstation"], ["standard"], hashes, "1.0.0")));
            var inventory = Path.Combine(medium, "SHA256SUMS");
            Assert.ThrowsExactly<InvalidDataException>(() => DeploymentMedia.Inspect(medium, "sportmaster"));
            File.WriteAllLines(inventory, hashes.Append(new("application-release.json", Wire.FileHash(registration)))
                .Select(file => file.Value + "  desktop/" + file.Key));

            var media = DeploymentMedia.Inspect(medium, "sportmaster");
            media.CopyTo(installed);
            Assert.AreEqual(Path.Combine(installed, "desktop"), DeploymentMedia.ConsoleDirectory(installed));
            Assert.IsFalse(Directory.Exists(Path.Combine(installed, "app")));
            Assert.AreEqual(1, Directory.GetFiles(installed, "coreclr.dll", SearchOption.AllDirectories).Length);
            Assert.AreEqual(DeploymentMedia.InventoryIdentity(media),
                DeploymentMedia.InventoryIdentity(DeploymentMedia.Inspect(installed, "sportmaster")));
            File.Copy(Path.Combine(installed, "desktop", "coreclr.dll"), Path.Combine(installed, "desktop", "unregistered.dll"));
            Assert.ThrowsExactly<InvalidDataException>(() => DeploymentMedia.Inspect(installed, "sportmaster"));
            File.AppendAllText(Path.Combine(runtime, "Ipc.Assembly.dll"), " changed");
            Assert.ThrowsExactly<InvalidDataException>(() => DeploymentMedia.Inspect(medium, "sportmaster"));
        }
        finally { Directory.Delete(root, recursive: true); }
    }
}
