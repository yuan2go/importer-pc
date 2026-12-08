using Ipc.Platform;
namespace Ipc.Application.Contracts;

public enum SmParameterAudience { Complete, Field, Technical }

// The stored document and schema remain complete. This is the common editing
// responsibility of existing fields, independent of activation timing.
public static class SmParameterOwnership
{
    public static IReadOnlyList<string> StationRcsAdvancedKeys { get; } =
        Array.AsReadOnly(new[] { "request-timeout-ms", "heartbeat-interval-ms" });
    public static IReadOnlyList<string> StationCameraAdvancedKeys { get; } =
        Array.AsReadOnly(new[] { "motion.still-ms", "presence.empty-ms", "image.maximum-payload-bytes" });

    public static ParcelConfiguration ProjectCandidate(ParcelConfiguration original, ParcelConfiguration edited,
        SmParameterAudience audience, bool includeStationAdvanced = false)
    {
        if (audience == SmParameterAudience.Complete || ProductDeploymentCatalog.Find(original.ApplicationId)?.SupportsStationParameterTemplates != true) return edited;
        var field = audience == SmParameterAudience.Field;
        var stationAdvanced = field && includeStationAdvanced;
        Dictionary<string, string>? Parameters(Dictionary<string, string>? before, Dictionary<string, string>? after,
            IReadOnlyList<string>? advanced = null)
        {
            if (before is null && after is null) return null;
            var result = new Dictionary<string, string>(before ?? [], StringComparer.Ordinal);
            foreach (var key in (before?.Keys.AsEnumerable() ?? []).Union(after?.Keys.AsEnumerable() ?? []))
                if (FieldParameter(key) == field || advanced?.Contains(key) == true)
                {
                    if (after is not null && after.TryGetValue(key, out var value)) result[key] = value;
                    else result.Remove(key);
                }
            return result;
        }
        Ipc.Platform.DeviceBinding Reader(Ipc.Platform.DeviceBinding before)
        {
            var after = ParcelBindings.Readers(edited).SingleOrDefault(r => r.DeviceId == before.DeviceId)
                ?? throw new InvalidDataException("设置模板不能改变现有相机归属。");
            return before with
            {
                Parameters = Parameters(before.Parameters, after.Parameters, stationAdvanced ? StationCameraAdvancedKeys : null)
            };
        }
        CapabilityBinding? Binding(CapabilityBinding? before, CapabilityBinding? after)
        {
            if (before is null) return null;
            if (after?.InstanceId != before.InstanceId) throw new InvalidDataException("设置模板不能改变现有组件归属。");
            var includeRcsAdvanced = stationAdvanced && before.InstanceId == original.Wcs?.InstanceId && before.Contract == RcsRequestPolicy.Contract;
            var parameters = Parameters(before.Parameters, after.Parameters, includeRcsAdvanced ? StationRcsAdvancedKeys : null)!;
            // The current RCS draft edits milliseconds. Remove the legacy unit together with that value.
            if (includeRcsAdvanced && after.Parameters.ContainsKey("heartbeat-interval-ms") &&
                !after.Parameters.ContainsKey("heartbeat-interval-seconds"))
                parameters.Remove("heartbeat-interval-seconds");
            return before with { Target = field ? after.Target : before.Target, Parameters = parameters };
        }
        var result = original with
        {
            StationCode = field ? edited.StationCode : original.StationCode,
            DeferredConnections = field ? edited.DeferredConnections : original.DeferredConnections,
            ReadTimeoutMs = field ? original.ReadTimeoutMs : edited.ReadTimeoutMs,
            WorkstationPage = field ? original.WorkstationPage : edited.WorkstationPage,
            BarcodeFilter = field ? original.BarcodeFilter : edited.BarcodeFilter,
            Retention = field ? original.Retention : edited.Retention,
            OperationsPolicy = field ? original.OperationsPolicy : edited.OperationsPolicy,
            Images = field ? original.Images : edited.Images,
            Reader = Reader(original.Reader),
            Topology = original.Topology is { } topology ? topology with { Readers = topology.Readers.Select(Reader).ToArray() } : null,
            Wcs = Binding(original.Wcs, edited.Wcs),
            CapabilityInstances = original.CapabilityInstances?.Select(b => Binding(b, edited.CapabilityInstances?.SingleOrDefault(c => c.InstanceId == b.InstanceId))!).ToArray()
        };
        return result;
    }
    public static bool FieldParameter(string key) => key is
        "device.ip" or "device.serial" or "zone-id" or "project-id" or
        "left-bcr-code" or "right-bcr-code" or "destination-mode" or "destination-chute-code" or "no-dest-to-exp";

    public static bool FieldEditor(string path) => FieldParameter(path.Split('/').Last()) || path.Split('/').Last() is
        "StationCode" or "Target" or "ConfigureLater" or "ReadSerial" or
        "ShowPace" or "WindowOpeningMode" or "CueVolume";

    public static bool Show(SmParameterAudience audience, string path) => audience == SmParameterAudience.Complete ||
        FieldEditor(path) == (audience == SmParameterAudience.Field);
}
