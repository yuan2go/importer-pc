using System.Net;
using System.Text.Json.Nodes;
using Ipc.Platform;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Ipc.Core.Tests;

[TestClass, DoNotParallelize]
public sealed class InstallationResourceIsolation
{
    string root = null!;
    DeploymentLocation peer = null!;
    Func<DeploymentLocation?>? originalReader;
    Func<string[]?>? originalRoots;
    [TestInitialize]
    public void Prepare()
    {
        root = Path.Combine(Path.GetTempPath(), "ipc-installation-boundary-" + Guid.NewGuid().ToString("N"));
        peer = new("sportmaster", new string('a', 40), Path.Combine(root, "release"), Path.Combine(root, "config"), Path.Combine(root, "data"), "S-1-5-32-545");
        Directory.CreateDirectory(peer.ConfigurationDirectory);
        originalReader = InstallationResourceBoundary.OtherInstallationForVerification;
        originalRoots = InstallationResourceBoundary.LeaseRootsForVerification;
        InstallationResourceBoundary.OtherInstallationForVerification = () => peer;
    }
    [TestCleanup]
    public void Restore()
    {
        InstallationResourceBoundary.OtherInstallationForVerification = originalReader;
        InstallationResourceBoundary.LeaseRootsForVerification = originalRoots;
    }

    [TestMethod]
    public void FormalPathsRejectEveryTestAreaAndItsParents()
    {
        foreach (var path in new[] { InstallationIdentity.TestProgramRoot, InstallationIdentity.TestProtectedAnchor,
            InstallationIdentity.TestDataArea, @"D:\ProgramData", @"D:\CainiaoSupplyStationTest\releases", @"D:\ProgramData\ImporterPc\..\ImporterPcTest\data" })
            Assert.ThrowsExactly<InvalidDataException>(() => InstallationIdentity.RequireOutsideTestStorage(path), path);
        InstallationIdentity.RequireOutsideTestStorage(@"D:\CainiaoSupplyStationTest-other");
        InstallationIdentity.RequireOutsideTestStorage(@"D:\ProgramData\ImporterPc\data");
    }
    [TestMethod]
    public void ExternalFileSelectionCannotCrossInstallationAreas()
    {
        InstallationResourceBoundary.OtherInstallationForVerification = () => null;
        if (InstallationIdentity.IsTest)
        {
            InstallationIdentity.RequireExternalFilePath(InstallationIdentity.TestDataArea + @"\backups\test.db");
            foreach (var path in new[] { @"D:\ProgramData\ImporterPc\data\Production\station-01\sportmaster\sportmaster.db", @"D:\SharedBackups\original.db" })
                Assert.ThrowsExactly<InvalidDataException>(() => InstallationIdentity.RequireExternalFilePath(path));
        }
        else
        {
            InstallationIdentity.RequireExternalFilePath(@"D:\DedicatedBackups\original.db");
            Assert.ThrowsExactly<InvalidDataException>(() => InstallationIdentity.RequireExternalFilePath(InstallationIdentity.TestDataArea + @"\backups\test.db"));
        }
    }
    [TestMethod]
    public void MaintenanceCannotBorrowAnotherConfigurationWhenItsRegistrationIsMissing()
    {
        InstallationResourceBoundary.OtherInstallationForVerification = () => null;
        if (InstallationIdentity.IsTest)
        {
            InstallationIdentity.RequireIndependentPath(InstallationIdentity.TestProtectedAnchor + @"\Machine\configuration\sportmaster");
            Assert.ThrowsExactly<InvalidDataException>(() => InstallationIdentity.RequireIndependentPath(@"D:\ImporterPc\Machine\configuration\sportmaster"));
            Assert.ThrowsExactly<InvalidDataException>(() => InstallationIdentity.RequireIndependentPath(Path.Combine(root, "unregistered-config")));
        }
        else
        {
            Assert.ThrowsExactly<InvalidDataException>(() => InstallationIdentity.RequireIndependentPath(InstallationIdentity.TestProtectedAnchor + @"\Machine\configuration\sportmaster"));
        }
    }
    [TestMethod]
    public void LegacyPeerRegistrationAndPreviousDeploymentStillOwnTheirPaths()
    {
        var legacy = peer with { DataRoot = InstallationIdentity.TestDataArea + @"\data" };
        Assert.ThrowsExactly<InvalidDataException>(() => InstallationIdentity.RequireOutsideOtherInstallation(InstallationIdentity.TestDataArea + @"\data\new", legacy));
        var previous = peer with { ReleaseRoot = Path.Combine(root, "previous"), MaintenanceRoot = Path.Combine(root, "old-cache") };
        Assert.ThrowsExactly<InvalidDataException>(() => InstallationIdentity.RequireOutsideOtherInstallation(Path.Combine(root, "old-cache", "desktop"), peer with { PreviousDeployment = previous }));
        InstallationIdentity.RequireOutsideOtherInstallation(Path.Combine(root, "independent"), peer);
    }
    [TestMethod]
    public void SeedEffectiveAndPendingReportSharedAddressesWithoutOwningResources()
    {
        var formal = Path.Combine(root, "formal-leases");
        var test = Path.Combine(root, "test-leases");
        InstallationResourceBoundary.LeaseRootsForVerification = () => [test, formal, test];
        WriteSeed(Config("192.0.2.10", "SEED", "http://192.0.2.20/rcs/sorter/api"));
        var area = Path.Combine(peer.DataRoot, "Production", "station-01", "sportmaster");
        Directory.CreateDirectory(area);
        File.WriteAllText(Path.Combine(area, "configuration.json"), new JsonObject
        {
            ["Effective"] = Config("192.0.2.11", "EFFECTIVE", "http://192.0.2.21/rcs/sorter/api"),
            ["Pending"] = Config("192.0.2.12", "PENDING", "http://192.0.2.22/rcs/sorter/api")
        }.ToJsonString());
        foreach (var (suffix, serial) in new[] { (0, "SEED"), (1, "EFFECTIVE"), (2, "PENDING") })
        {
            var endpoint = $"http://192.0.2.{20 + suffix}/rcs/sorter/api";
            Assert.IsTrue(InstallationResourceBoundary.TryDetectPeerSharedTargets(endpoint, []));
            Assert.IsTrue(InstallationResourceBoundary.TryDetectPeerSharedTargets(null, [$"192.0.2.{10 + suffix}"]));
            using var rcs = RcsEndpointOwnership.Acquire(new(endpoint));
            using var camera = PhysicalCameraOwnership.Acquire(serial);
        }
        Assert.IsFalse(InstallationResourceBoundary.TryDetectPeerSharedTargets("http://192.0.2.99/rcs/sorter/api", ["192.0.2.99"]));
        CollectionAssert.AreEqual(new[] { formal, test }, InstallationResourceBoundary.ResolveSharedLeaseRoots());
    }

    [TestMethod]
    public void UnavailablePeerEvidenceNeverBlocksLocalRuntimeLeases()
    {
        var local = Path.Combine(root, "local-leases");
        InstallationResourceBoundary.LeaseRootsForVerification = () => [local];
        var endpoint = new Uri("http://192.0.2.20/rcs/sorter/api");
        void VerifyLocalLease()
        {
            Assert.IsFalse(InstallationResourceBoundary.TryDetectPeerSharedTargets(endpoint.ToString(), ["192.0.2.10"]));
            CollectionAssert.AreEqual(new[] { local }, InstallationResourceBoundary.ResolveSharedLeaseRoots());
            using var rcs = RcsEndpointOwnership.Acquire(endpoint);
            using var camera = PhysicalCameraOwnership.Acquire("SYNTHETIC");
        }
        var area = Path.Combine(peer.DataRoot, "Production", "station-01", "sportmaster");
        Directory.CreateDirectory(area);
        File.WriteAllText(Path.Combine(area, "sportmaster.db"), "synthetic DB without peer configuration.json");
        VerifyLocalLease();
        File.Delete(Path.Combine(area, "sportmaster.db"));
        var old = Config("192.0.2.10", "SYNTHETIC", endpoint.ToString());
        old["SchemaVersion"] = 2;
        WriteSeed(old);
        VerifyLocalLease();
        File.WriteAllText(Path.Combine(peer.ConfigurationDirectory, "business.json"), "{broken");
        VerifyLocalLease();
        InstallationResourceBoundary.OtherInstallationForVerification = () => throw new UnauthorizedAccessException("Synthetic peer registration denial");
        VerifyLocalLease();
        InstallationResourceBoundary.OtherInstallationForVerification = () => peer with { LifecycleState = "Purged" };
        VerifyLocalLease();
    }

    [TestMethod]
    public void RcsEndpointAliasesShareTheActualLeaseUntilRelease()
    {
        var formal = Path.Combine(root, "formal-leases");
        var test = Path.Combine(root, "test-leases");
        var loopback = new Uri("http://127.0.0.1:18849/rcs/sorter/api");
        var localhost = new Uri("http://localhost:18849/rcs/sorter/api");
        using (RcsEndpointOwnership.Acquire(loopback, [formal, test]))
        {
            Assert.ThrowsExactly<RcsEndpointInUseException>(() => RcsEndpointOwnership.Acquire(localhost, [test, formal]));
            Assert.ThrowsExactly<RcsEndpointInUseException>(() => RcsEndpointOwnership.Acquire(new("http://[::ffff:127.0.0.1]:18849/"), [formal]));
            Assert.ThrowsExactly<RcsEndpointInUseException>(() => RcsEndpointOwnership.Acquire(new("http://rcs.example:18849/"),
                [formal], [IPAddress.Loopback]));
            using var independent = RcsEndpointOwnership.Acquire(new("http://localhost:18850/"), [formal, test]);
        }
        using var takeover = RcsEndpointOwnership.Acquire(localhost, [test, formal]);
        Assert.ThrowsExactly<RcsEndpointInUseException>(() => RcsEndpointOwnership.Acquire(loopback, [test]));
    }

    [TestMethod]
    public void CameraOwnershipSharesTheOriginalLeaseAndReleasesPartialAcquisition()
    {
        var formal = Path.Combine(root, "a-formal-leases"); var test = Path.Combine(root, "b-test-leases");
        Directory.CreateDirectory(formal); Directory.CreateDirectory(test);
        using (var oldClient = new ResourceLease(test, ["device:hikrobot-gige:SYNTHETIC"]))
        {
            Assert.ThrowsExactly<PhysicalCameraInUseException>(() => PhysicalCameraOwnership.Acquire("SYNTHETIC", [formal, test]));
            using var rolledBack = new ResourceLease(formal, ["device:hikrobot-gige:SYNTHETIC"]);
        }
        using (var owner = PhysicalCameraOwnership.Acquire("SYNTHETIC", [test, formal]))
        {
            Assert.ThrowsExactly<IOException>(() => new ResourceLease(formal, ["device:hikrobot-gige:SYNTHETIC"]));
            Assert.ThrowsExactly<IOException>(() => new ResourceLease(test, ["device:hikrobot-gige:SYNTHETIC"]));
        }
        using var released = PhysicalCameraOwnership.Acquire("SYNTHETIC", [formal, test]);
    }
    void WriteSeed(JsonObject config) => File.WriteAllText(Path.Combine(peer.ConfigurationDirectory, "business.json"), config.ToJsonString());
    static JsonObject Config(string ip, string serial, string rcs) => new()
    {
        ["SchemaVersion"] = 3, ["ApplicationId"] = "sportmaster",
        ["Reader"] = new JsonObject { ["Parameters"] = new JsonObject { ["device.ip"] = ip, ["device.serial"] = serial } },
        ["Wcs"] = new JsonObject { ["Target"] = rcs }
    };
}
