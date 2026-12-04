using System.Text.Json;
using Ipc.Application.Contracts;
using Ipc.Application.Sportmaster;
using Ipc.Diagnostics;
using Ipc.Operations;
using Ipc.Platform;
using Microsoft.VisualStudio.TestTools.UnitTesting;

[TestClass]
public sealed class Pr19OperationsTests : CoreRegression
{
    [TestMethod]
    public Task GlobalOperationFeedbackLocalizesAndReprojectsAcrossLanguages() => RunSuite("--global-operation-language");

    [TestMethod]
    public void OperationsAssemblyHasNoSportmasterDependency()
    {
        Assert.IsFalse(typeof(OperationsProtocol).Assembly.GetReferencedAssemblies().Any(reference =>
            reference.Name?.StartsWith("Ipc.Application.Sportmaster", StringComparison.Ordinal) == true));
    }

    [TestMethod]
    public async Task SportmasterPresetsFilterBeforePaginationInBothLogReaders()
    {
        var root = Path.Combine(Path.GetTempPath(), "ipc-pr309-logs-" + Wire.Id());
        var directory = Path.Combine(root, "diagnostics");
        Directory.CreateDirectory(directory);
        var now = DateTimeOffset.UtcNow;
        try
        {
            var entries = Enumerable.Range(0, 205).SelectMany(i => new[]
            {
                new { At = now.AddSeconds(-20), Level = "Error", Source = "RCS", Event = "RcsRequestRejected", Message = $"Rcs structured {i}" },
                new { At = now.AddSeconds(-20), Level = "Info", Source = "Camera", Event = "CameraDisconnected", Message = $"Camera structured {i}" },
                new { At = now.AddSeconds(-20), Level = "Info", Source = "Runtime", Event = "", Message = $"RCS timeout legacy {i}" },
                new { At = now.AddSeconds(-20), Level = "Info", Source = "Runtime", Event = "", Message = $"Camera reconnect legacy {i}" },
                new { At = now.AddSeconds(-20), Level = "Info", Source = "RCS", Event = "", Message = "Healthy link" },
                new { At = now.AddMinutes(-90), Level = "Error", Source = "RCS", Event = "RcsRequestRejected", Message = "Outside range" }
            });
            File.WriteAllLines(Path.Combine(directory, "runtime.jsonl"), entries.Select(entry => JsonSerializer.Serialize(entry)));
            var authority = new LocalManagementMode(Path.Combine(root, "authorization"));
            const string password = "SYNTH-PR309-LOGS";
            authority.ConfigurePassword(password);
            Assert.IsTrue(authority.Enter(password));
            using var online = new SoftwareLogReader(directory, authority);
            using var offline = SoftwareLogReader.OperationalReadOnly(directory, () => CancellationToken.None);
            foreach (var preset in SportmasterLogPresets.All)
            {
                var query = new SoftwareLogQuery(now.AddMinutes(-preset.Minutes), now)
                { Levels = preset.Levels, AnyOf = preset.Filters };
                SoftwareLogPage? active = null, saved = null;
                var count = 0;
                for (var offset = 0; ; offset += 200)
                {
                    active = await online.QueryAsync(query, active?.Selection, offset, TestContext.CancellationToken);
                    saved = await offline.QueryAsync(query, saved?.Selection, offset, TestContext.CancellationToken);
                    CollectionAssert.AreEqual(active.Entries.Select(entry => entry.Text).ToArray(),
                        saved.Entries.Select(entry => entry.Text).ToArray());
                    Assert.AreEqual(active.HasMore, saved.HasMore);
                    count += active.Entries.Length;
                    if (!active.HasMore) break;
                    Assert.HasCount(200, active.Entries);
                }
                Assert.AreEqual(preset.Key == "RecentErrors" ? 205 : 410, count, preset.Key);
                online.Release(active.Selection);
                offline.Release(saved!.Selection);
            }
            var source = File.ReadAllText(Path.Combine(RepositoryRoot(), "src", "Ipc.Application.Contracts", "SoftwareLogFacts.cs"));
            foreach (var term in new[] { "CameraDrops", "RcsFaults", "RCS", "Hikrobot", "相机" })
                Assert.IsFalse(source.Contains(term, StringComparison.OrdinalIgnoreCase), term);
        }
        finally { Directory.Delete(root, recursive: true); }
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
        Assert.IsTrue(OperationsProtocol.Project(snapshot, now).Positions.All(position => position.Chain is null));
        var baseline = Project(snapshot);
        CollectionAssert.AreEqual(new[] { "Camera", "EmptyTray", "ReadRule", "Vehicle", "Fence", "Rcs" },
            baseline.Select(node => node.Key).ToArray());
        Assert.IsTrue(baseline.All(node => node.State == "Ok"));
        var left = lanes.Single(lane => lane.Id == "left");
        Verify(left with { TrayPresence = left.TrayPresence! with { Calibrated = false } }, "EmptyTray", "Warning");
        Verify(left with { Vehicle = null, Arrival = left.Arrival! with { Confirmed = false } }, "Vehicle", "Warning");
        Verify(left with { Arrival = left.Arrival! with { TargetOperation = "original", RecoveryReason = "external proof required" } }, "Fence", "Fault");
        var original = new ParcelOperation("original", "admission", "SYNTH", "observation", now, "configuration",
            config, [], config.Weight, null, ParcelState.WcsUnknown, null,
            new(new("request", config.ApplicationId, "original", "admission", "Wcs", config.Wcs!,
                "implementation", "configuration", "payload", "hash", now), StageState.Unknown, 1, []), null, null,
            PositionId: left.Id);
        var unknown = snapshot with
        {
            Operations = [original],
            Positions = [left with { Arrival = left.Arrival! with { TargetOperation = original.Id } }, lanes.Single(lane => lane.Id == "right")],
            Capacity = new(1, 1, 9, 10, true, "fixture") { HistoricalUnknown = 9 }
        };
        var unknownOverview = ProjectOverview(unknown);
        Assert.AreEqual(1, unknownOverview.UnconfirmedOperations);
        Assert.AreEqual(9L, unknownOverview.HistoricalUnknown);
        Assert.AreEqual("Fault", unknownOverview.Positions.Single(position => position.Id == "left").Chain!.Single(node => node.Key == "Fence").State);
        Assert.AreEqual("Ok", unknownOverview.Positions.Single(position => position.Id == "right").Chain!.Single(node => node.Key == "Fence").State);
        Assert.IsTrue(unknownOverview.Positions.All(position => position.Chain!.Single(node => node.Key == "Rcs").State == "Ok"));
        var expired = unknown with { Health = [unknown.Health[0] with { ValidUntil = now }] };
        Assert.IsTrue(ProjectOverview(expired).Positions.All(position => position.Chain!.Single(node => node.Key == "Rcs").State == "Fault"));
        var offline = Project(snapshot with { Devices = snapshot.Devices!.Select(d => d.DeviceId == left.ReaderDeviceId
            ? d with { Health = DeviceHealth.Disconnected } : d).ToArray() });
        Assert.AreEqual("Fault", offline.Single(node => node.Key == "Camera").State);

        void Verify(PositionSnapshot position, string key, string expected) =>
            Assert.AreEqual(expected, Project(snapshot with
            { Positions = lanes.Select(lane => lane.Id == position.Id ? position : lane).ToArray() }).Single(node => node.Key == key).State);

        OperationsChainNode[] Project(ParcelSnapshot source) => ProjectOverview(source).Positions.Single(position => position.Id == "left").Chain!;

        OperationsOverview ProjectOverview(ParcelSnapshot source)
        {
            var overview = OperationsProtocol.Project(source, now, (value, at) => SportmasterOperationsOverview.Project(value, at)
                .ToDictionary(lane => lane.Key, lane => lane.Value.Select(node => new OperationsChainNode(node.Key, node.State, node.Detail)).ToArray()));
            Assert.AreEqual(2, overview.Positions.Length);
            Assert.IsTrue(overview.Positions.All(position => position.Chain?.Length == 6));
            var wire = JsonSerializer.SerializeToUtf8Bytes(overview);
            Assert.IsTrue(wire.Length < OperationsProtocol.MaximumFrame);
            Assert.IsFalse(System.Text.Encoding.UTF8.GetString(wire).Contains("PR19FORBIDDENRAWBARCODE", StringComparison.Ordinal));
            return overview;
        }
    }
}
