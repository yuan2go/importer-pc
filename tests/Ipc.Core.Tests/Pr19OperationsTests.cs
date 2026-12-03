using System.Text.Json;
using Ipc.Application.Contracts;
using Ipc.Operations;
using Ipc.Platform;
using Microsoft.VisualStudio.TestTools.UnitTesting;

[TestClass]
public sealed class Pr19OperationsTests : CoreRegression
{
    [TestMethod]
    public Task GlobalOperationFeedbackLocalizesAndReprojectsAcrossLanguages() => RunSuite("--global-operation-language");

    [TestMethod]
    public void TroubleshootingTopicsMatchLongRecordsWithoutRegularExpressions()
    {
        var now = DateTimeOffset.UtcNow;
        var cameraQuery = new SoftwareLogQuery(now.AddHours(-1), now) { Topic = SoftwareLogTopic.CameraDrops };
        var rcsQuery = cameraQuery with { Topic = SoftwareLogTopic.RcsFaults };
        var text = string.Concat(Enumerable.Repeat("CameraFrameAccepted ", 10_000));
        var camera = new SoftwareLogEntry(new("fixture", 1, "hash"), "相机通信", now.AddMinutes(-1), "Warning", text);
        Assert.IsFalse(SoftwareLogFacts.Matches(camera, cameraQuery));
        Assert.IsTrue(SoftwareLogFacts.Matches(camera with { Text = text + "CameraDisconnected" }, cameraQuery));
        var rcs = camera with { Source = "RCS", Text = "RCS_REQUEST_TIMEOUT" };
        Assert.IsTrue(SoftwareLogFacts.Matches(rcs, rcsQuery));
        Assert.IsFalse(SoftwareLogFacts.Matches(rcs, cameraQuery));
    }

    [TestMethod]
    public void OperationsOverviewProjectsSixNodeLaneChainWithinFrameBudget()
    {
        var now = DateTimeOffset.UtcNow;
        var config = Wire.Decode<ParcelConfiguration>(File.ReadAllText(Path.Combine(RepositoryRoot(),
            "tests", "Ipc.Application.Verification", "sportmaster.synthetic.json"))) with { Mode = RunMode.Production };
        var lanes = config.Topology!.Positions.Select(lane =>
            new PositionSnapshot(lane.Id, lane.ReaderDeviceId, true, null, [], false, false)
            {
                BarcodeInput = new(true, true, []),
                SupplyControl = new(lane.Id, StationPositionMode.Enabled, 0, null, null, null, null),
                Vehicle = new("S01", "CAM", "CAR", "IDLE", now, now.AddSeconds(20)),
                Arrival = new("CAR", "current", true, false, true, null, null),
                TrayPresence = new("Calibrated", true, false, null, 32, 32, TrayPresence.Absent, TrayPresence.Absent, 3, 800, 0, 0, true)
            }).ToArray();
        var snapshot = new ParcelSnapshot(Guid.NewGuid(), config.ApplicationId, 1, "Ready", false, [], [],
            [new(config.Wcs!.InstanceId, true, now, now.AddSeconds(20), "") { RemoteConfirmation = RemoteConnectionConfirmation.ResponseReceived }],
            new(1, config, null, "Effective", null), Positions: lanes,
            Devices: lanes.Select(lane => new DeviceState(lane.ReaderDeviceId, "epoch", 1, DeviceHealth.Ready, now,
                now, now.AddSeconds(20), "camera")).ToArray())
        {
            CameraReads = [new("left", new(lanes[0].ReaderDeviceId, "epoch", 1, "opaque", now, 0, 1, ObservationReadOutcome.Codes)
            { Codes = ["PR19FORBIDDENRAWBARCODE"] })]
        };
        var baseline = Project(snapshot);
        CollectionAssert.AreEqual(new[] { "Camera", "EmptyTray", "ReadRule", "Vehicle", "Fence", "Rcs" },
            baseline.Select(node => node.Key).ToArray());
        Assert.IsTrue(baseline.All(node => node.State == "Ok"));
        var left = lanes.Single(lane => lane.Id == "left");
        Verify(left with { TrayPresence = left.TrayPresence! with { Calibrated = false } }, "EmptyTray", "Warning");
        Verify(left with { Vehicle = null, Arrival = left.Arrival! with { Confirmed = false } }, "Vehicle", "Warning");
        Verify(left with { Arrival = left.Arrival! with { TargetOperation = "original", RecoveryReason = "external proof required" } }, "Fence", "Fault");
        var offline = Project(snapshot with { Devices = snapshot.Devices!.Select(d => d.DeviceId == left.ReaderDeviceId
            ? d with { Health = DeviceHealth.Disconnected } : d).ToArray() });
        Assert.AreEqual("Fault", offline.Single(node => node.Key == "Camera").State);

        void Verify(PositionSnapshot position, string key, string expected) =>
            Assert.AreEqual(expected, Project(snapshot with
            { Positions = lanes.Select(lane => lane.Id == position.Id ? position : lane).ToArray() }).Single(node => node.Key == key).State);

        OperationsChainNode[] Project(ParcelSnapshot source)
        {
            var overview = OperationsProtocol.Project(source, now);
            Assert.AreEqual(2, overview.Positions.Length);
            Assert.IsTrue(overview.Positions.All(position => position.Chain?.Length == 6));
            var wire = JsonSerializer.SerializeToUtf8Bytes(overview);
            Assert.IsTrue(wire.Length < OperationsProtocol.MaximumFrame / 8);
            Assert.IsFalse(System.Text.Encoding.UTF8.GetString(wire).Contains("PR19FORBIDDENRAWBARCODE", StringComparison.Ordinal));
            return overview.Positions.Single(position => position.Id == "left").Chain!;
        }
    }
}
