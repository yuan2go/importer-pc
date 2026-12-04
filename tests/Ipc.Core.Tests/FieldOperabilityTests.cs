using System.Text;
using Ipc.Application.Contracts;
using Ipc.Application.Sportmaster.Desktop;
using Ipc.Operations;
using Ipc.Platform;
using Ipc.Presentation.Wpf;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Ipc.Core.Tests;

[TestClass]
public sealed class FieldOperabilityTests : CoreRegression
{
    [TestMethod]
    public Task CameraTelemetryUsesTheOwnedCaptureWorker() => RunSuite("--camera-telemetry");

    [TestMethod]
    public void ConfirmedConfigurationRetainsTheHashOfRetiredBackupMetadata()
    {
        var current = Wire.Encode(Site("other"));
        var retiredValue = Wire.Encode(new { Directory = @"D:\站点\private", IntervalMinutes = 1440, MaximumSets = 7 })
            .Replace("\n", "\n  ", StringComparison.Ordinal);
        var legacy = current.Insert(current.IndexOf("  \"StationCode\":", StringComparison.Ordinal),
            $"  \"BackupSchedule\": {retiredValue},{Environment.NewLine}");
        var confirmation = new ConfigurationEffectiveConfirmation("Seed", Wire.Hash(legacy), false, "Confirmed", []);
        var configuration = Wire.Decode<ParcelConfiguration>(legacy);
        Assert.AreEqual(legacy, Wire.Encode(configuration));
        var envelope = Wire.Encode(new ConfigurationRevision<ParcelConfiguration>(1, configuration, null, "Effective", null, Confirmation: confirmation));
        var read = ConfigurationRevisions<ParcelConfiguration>.ReadCurrentEnvelope(envelope);

        Assert.AreEqual(legacy, Wire.Encode(read.Effective));
        Assert.AreEqual(current, Wire.Encode(read.Effective.WithoutRetiredMetadata()));
        Assert.ThrowsExactly<InvalidDataException>(() => ConfigurationRevisions<ParcelConfiguration>.ReadCurrentEnvelope(
            envelope.Replace("\"IntervalMinutes\": 1440", "\"IntervalMinutes\": 1441", StringComparison.Ordinal)));
    }

    [TestMethod]
    public void StationTemplateRoundTripPreservesIdentitiesAndTechnicalOwnership()
    {
        var original = Site("original");
        var other = Site("other");
        var bytes = StationTemplateCodec.Export(original);
        var json = Encoding.UTF8.GetString(bytes);
        foreach (var forbidden in new[] { "StationId", "StationCode", "device.ip", "device.serial",
            "left-bcr-code", "right-bcr-code", "\"Target\"", "rcs.example", "SYNTH-TOKEN", "SYNTH-PASSWORD", "D:\\", "original" })
            Assert.IsFalse(json.Contains(forbidden, StringComparison.OrdinalIgnoreCase), forbidden);
        var template = StationTemplateCodec.Decode(bytes);
        var technical = StationTemplateCodec.ApplyToDraft(other, template, SmParameterAudience.Technical);
        OperationsParameterBoundary.RequireTechnical(other, technical);
        Assert.AreEqual(WorkstationPages.ToteStation, technical.WorkstationPage);
        Assert.AreEqual(1800, technical.ReadTimeoutMs);
        Assert.AreEqual(new BarcodeFilterPolicy("[0-9]{6}"), technical.BarcodeFilter);
        Assert.AreEqual(14, technical.Retention?.HistoryDays);
        Assert.AreEqual(true, technical.OperationsPolicy?.AutomaticHistoryCleanup);
        Assert.AreEqual("950", technical.Wcs!.Parameters["heartbeat-interval-ms"]);
        Assert.AreEqual("175", technical.Reader.Parameters!["motion.still-ms"]);
        Assert.AreEqual(other.StationId, technical.StationId);
        Assert.AreEqual(other.StationCode, technical.StationCode);
        Assert.AreEqual(other.Wcs!.Target, technical.Wcs.Target);
        CollectionAssert.AreEqual(other.OperationsPolicy!.Shifts, technical.OperationsPolicy!.Shifts);
        foreach (var key in new[] { "left-bcr-code", "right-bcr-code" })
            Assert.AreEqual(other.Wcs.Parameters[key], technical.Wcs.Parameters[key]);
        foreach (var (oldReader, newReader) in other.Topology!.Readers.Zip(technical.Topology!.Readers))
            foreach (var key in new[] { "device.ip", "device.serial" })
                Assert.AreEqual(oldReader.Parameters![key], newReader.Parameters![key]);
        var field = StationTemplateCodec.ApplyToDraft(other, template, SmParameterAudience.Field);
        Assert.AreEqual(other.ReadTimeoutMs, field.ReadTimeoutMs);
        Assert.AreEqual(other.Reader.Parameters!["motion.still-ms"], field.Reader.Parameters!["motion.still-ms"]);
    }

    [TestMethod]
    public void StationFormKeepsAdvancedEditsAndNormalizesTheHeartbeatUnit()
    {
        var original = Site("other");
        var legacyRcs = original.Wcs! with { Parameters = new(original.Wcs!.Parameters) };
        legacyRcs.Parameters.Remove("heartbeat-interval-ms");
        legacyRcs.Parameters["heartbeat-interval-seconds"] = "2";
        original = original with { Wcs = legacyRcs, CapabilityInstances = [legacyRcs] };

        var rcs = legacyRcs with { Parameters = new(legacyRcs.Parameters) { ["heartbeat-interval-ms"] = "1500" } };
        rcs.Parameters.Remove("heartbeat-interval-seconds");
        var readers = original.Topology!.Readers.Select((reader, index) => reader with
        {
            Parameters = new(reader.Parameters!) { ["motion.still-ms"] = index == 0 ? "300" : "450", ["code.encoding"] = "ascii" }
        }).ToArray();
        var edited = original with
        {
            Wcs = rcs, CapabilityInstances = [rcs], Reader = readers[0], Topology = original.Topology with { Readers = readers }
        };

        var candidate = SmParameterOwnership.ProjectCandidate(original, edited, SmParameterAudience.Field, includeStationAdvanced: true);
        Assert.AreEqual(1500, RcsRequestPolicy.HeartbeatMs(candidate.Wcs!));
        Assert.AreEqual(1500, RcsRequestPolicy.HeartbeatMs(candidate.CapabilityInstances!.Single()));
        Assert.AreEqual(2000, RcsRequestPolicy.HeartbeatMs(legacyRcs));
        Assert.AreEqual("300", candidate.Reader.Parameters!["motion.still-ms"]);
        Assert.AreEqual("450", candidate.Topology!.Readers[1].Parameters!["motion.still-ms"]);
        Assert.IsFalse(candidate.Reader.Parameters.ContainsKey("code.encoding"));
        var stationTemplateCandidate = SmParameterOwnership.ProjectCandidate(original, edited, SmParameterAudience.Field);
        Assert.AreEqual(2000, RcsRequestPolicy.HeartbeatMs(stationTemplateCandidate.Wcs!));
        Assert.AreEqual("250", stationTemplateCandidate.Reader.Parameters!["motion.still-ms"]);
    }

    [TestMethod]
    public void StationTemplateRejectsUnknownDuplicateForeignAndOverLimitInput()
    {
        var current = Site("original");
        var json = Encoding.UTF8.GetString(StationTemplateCodec.Export(current));
        Assert.ThrowsExactly<InvalidDataException>(() => StationTemplateCodec.Decode(new byte[StationTemplateCodec.MaximumBytes + 1]));
        Assert.ThrowsExactly<InvalidDataException>(() => StationTemplateCodec.Decode("{"u8));
        Assert.ThrowsExactly<InvalidDataException>(() => StationTemplateCodec.Decode(Encoding.UTF8.GetBytes(json.Replace("{", "{\"StationId\":\"forged\",", StringComparison.Ordinal))));
        Assert.ThrowsExactly<InvalidDataException>(() => StationTemplateCodec.Decode(Encoding.UTF8.GetBytes(json.Replace("\"SchemaVersion\": 1", "\"SchemaVersion\": 1, \"SchemaVersion\": 1", StringComparison.Ordinal))));
        Assert.ThrowsExactly<InvalidDataException>(() => StationTemplateCodec.Decode(Encoding.UTF8.GetBytes(json.Replace("\"SchemaVersion\": 1", "\"SchemaVersion\": 2", StringComparison.Ordinal))));
        var template = StationTemplateCodec.Decode(Encoding.UTF8.GetBytes(json));
        Assert.ThrowsExactly<InvalidDataException>(() => StationTemplateCodec.ApplyToDraft(current with { ApplicationId = "unknown-business" }, template, SmParameterAudience.Technical));
        template.CameraSharedParameters["device.ip"] = "192.0.2.99";
        Assert.ThrowsExactly<InvalidDataException>(() => StationTemplateCodec.ApplyToDraft(current, template, SmParameterAudience.Complete));
        template.CameraSharedParameters.Remove("device.ip");
        template.RcsSharedParameters["request-timeout-ms"] = "abc";
        Assert.ThrowsExactly<InvalidDataException>(() => StationTemplateCodec.ApplyToDraft(current, template, SmParameterAudience.Technical));
    }

    [TestMethod]
    public void FaultGuideListsAllCurrentOperatorCodes()
    {
        var docs = File.ReadAllText(Path.Combine(RepositoryRoot(), "docs", "operator", "fault-codes.md"));
        var codes = System.Text.RegularExpressions.Regex.Matches(docs, @"(?m)^\| (CP-[A-Z]+) \|")
            .Select(match => match.Groups[1].Value).ToArray();
        Assert.HasCount(5, codes);
        CollectionAssert.AreEquivalent(codes, FaultQuickReference.Codes.ToArray());
        foreach (var code in codes)
            foreach (var section in new[] { "Title", "Symptom", "Actions", "Escalate" })
                Assert.IsFalse(string.IsNullOrWhiteSpace(UiText.Get("Field.Fault." + code[3..] + "." + section)), code + "." + section);
    }

    static ParcelConfiguration Site(string site)
    {
        var exporting = site == "original";
        DeviceBinding Reader(string side, int address) => new("parcel-reader", "hikrobot-mvs-reader", side, "1")
        {
            Parameters = new Dictionary<string, string> { ["device.ip"] = "192.0.2." + address,
                ["device.serial"] = site + "-SERIAL-" + side, ["motion.still-ms"] = exporting ? "175" : "250" }
        };
        var left = Reader("left", exporting ? 10 : 20);
        var right = Reader("right", exporting ? 11 : 21);
        var rcs = new CapabilityBinding("integration", "sportmaster-rcs", "1.0.0", "rcs", $"https://{site}.rcs.example/path",
            RcsRequestPolicy.Contract, new() { ["left-bcr-code"] = site + "-L", ["right-bcr-code"] = site + "-R",
                ["heartbeat-interval-ms"] = exporting ? "950" : "500" }, null, null, true);
        return new(3, ProductDeploymentCatalog.IsolatedWorkstation.ApplicationId, site, RunMode.Production,
            new(WeightSource.Disabled, WeightUnit.Kg, 0), left, null, rcs, null,
            CapabilityInstances: [rcs], Topology: new([left, right], [new("left", "left"), new("right", "right")]),
            Retention: new(HistoryDays: exporting ? 14 : 21, DiagnosticLogDays: 14),
            StationCode: site + "-STATION",
            BarcodeFilter: exporting ? new("[0-9]{6}") : null)
        {
            WorkstationPage = exporting ? WorkstationPages.ToteStation : WorkstationPages.SupplyStation,
            ReadTimeoutMs = exporting ? 1800 : 1200,
            OperationsPolicy = StationShiftSchedule.Default with { AutomaticHistoryCleanup = exporting }
        };
    }
}
