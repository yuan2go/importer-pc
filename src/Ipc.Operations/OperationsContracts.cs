using Ipc.Application.Contracts;
using Ipc.Platform;

namespace Ipc.Operations;

// Explicit read-only wire model. Never serialize ParcelSnapshot, configuration,
// frozen requests, images or credentials across the process boundary.
public sealed record OperationsChainNode(string Key, string State, string Detail);
public sealed record OperationsPosition(string Id, bool Admit, bool Manual, string Control,
    string? RoundId, string? OperationId, string? Vehicle, string? VehicleStatus, string[] Reasons)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public OperationsChainNode[]? Chain { get; init; }
}
public sealed record OperationsDevice(string Name, bool Ready, DateTimeOffset ConfirmedAt, DateTimeOffset ValidUntil);
public sealed record OperationsOverview(Guid RuntimeId, long Revision, DateTimeOffset CapturedAt,
    string Station, string Mode, string State, bool Paused, bool PendingConfiguration,
    int VisibleOperations, int UnconfirmedOperations, OperationsPosition[] Positions,
    OperationsDevice[] Devices, string[] Reasons)
{
    public long? FreeStorageBytes { get; init; }
    public long MinimumFreeBytes { get; init; }
    public int? ExecutingRequests { get; init; }
    public long? HistoricalUnknown { get; init; }
}

internal sealed record OperationsRequest(int Protocol, string Installation, string Permission, Guid RequestId, Guid RuntimeId);
internal sealed record OperationsReply(int Protocol, string Installation, string Permission, Guid RequestId,
    Guid RuntimeId, int ProcessId, long StartedTicks, OperationsOverview? Overview, string? Error);

public static class OperationsProtocol
{
    public const int Version = 1;
    public const string Permission = "RuntimeOverview.Read";
    public static readonly TimeSpan Freshness = TimeSpan.FromSeconds(5);
    internal const int MaximumFrame = 128 * 1024;

    internal static OperationsOverview Project(ParcelSnapshot snapshot, DateTimeOffset captured)
    {
        string Text(string text)
        {
            var safe = DiagnosticText.Protect(text);
            return safe.Length > 1024 ? safe[..1024] + "…（已截断）" : safe;
        }
        string[] Reasons(string[] reasons, int limit) => reasons.Length > limit ?
            [.. reasons.Take(limit).Select(Text), $"另有 {reasons.Length - limit} 项原因未列出，请在工作站查看完整信息。"] :
            reasons.Select(Text).ToArray();
        var config = snapshot.Configuration.Effective;
        return new OperationsOverview(snapshot.RuntimeId, snapshot.Revision, captured, config.StationId, config.Mode.ToString(),
            snapshot.State, snapshot.Paused, snapshot.HasPendingConfiguration == true, snapshot.Operations.Length,
            snapshot.Operations.Count(o => o.Wcs?.State == StageState.Unknown || o.Plc?.State == StageState.Unknown),
            (snapshot.Positions ?? []).Select(p => new OperationsPosition(p.Id, p.Admit, p.BarcodeInput?.Manual == true,
                p.SupplyControl?.Mode.ToString() ?? "Unknown", p.CurrentRoundId, p.CurrentOperation,
                p.Vehicle?.VehicleNo, p.Vehicle?.Status, Reasons(p.BlockingReasons, 16))
            {
                Chain = p.Id is "left" or "right" ? LaneChain(snapshot, p, captured) : null
            }).ToArray(),
            snapshot.Health.Take(32).Select(h => new OperationsDevice(
                h.InstanceId == config.Wcs?.InstanceId ? "RCS" :
                h.InstanceId == (snapshot.Positions ?? []).FirstOrDefault(p => p.Id == "left")?.ReaderDeviceId ? "左相机" :
                h.InstanceId == (snapshot.Positions ?? []).FirstOrDefault(p => p.Id == "right")?.ReaderDeviceId ? "右相机" : Text(h.InstanceId),
                h.Ready, h.ConfirmedAt, h.ValidUntil)).ToArray(), Reasons(snapshot.BlockingReasons, 32))
        {
            FreeStorageBytes = snapshot.Capacity?.FreeStorageBytes,
            MinimumFreeBytes = snapshot.Capacity?.MinimumFreeBytes ?? 0,
            ExecutingRequests = snapshot.Capacity?.ExecutingRequests,
            HistoricalUnknown = snapshot.Capacity?.HistoricalUnknown
        };
    }

    // Node details are fixed protocol tokens. Never include observations, rules,
    // configuration values, raw receipts or credentials in this projection.
    static OperationsChainNode[] LaneChain(ParcelSnapshot snapshot, PositionSnapshot lane, DateTimeOffset now)
    {
        var config = snapshot.Configuration.Effective;
        var device = snapshot.Devices?.FirstOrDefault(d => d.DeviceId == lane.ReaderDeviceId);
        CapabilityHealth? Health(string? id) => id is null ? null : snapshot.Health.FirstOrDefault(h => h.InstanceId == id);
        bool Valid(CapabilityHealth? h) => h is { Ready: true } && h.ConfirmedAt <= now && h.ValidUntil > now;
        bool Blocks(ParcelInputBlockReason reason) => lane.BlockingReasons.Contains(reason.ToString()) ||
            lane.BarcodeInput?.ManualBlockingReasons.Contains(reason.ToString()) == true;
        var disabled = lane.SupplyControl?.Mode == StationPositionMode.Disabled;
        var simulated = config.Mode == RunMode.Simulation;
        var camera = disabled ? ("Muted", "Disabled") : device?.IsValid(now) ?? Valid(Health(lane.ReaderDeviceId))
            ? ("Ok", "Ready") : ("Fault", "CameraOffline");
        var tray = simulated ? ("Muted", "Simulation") : disabled ? ("Muted", "Disabled") :
            lane.TrayPresence?.Calibrating == true ? ("Warning", "Calibrating") :
            lane.TrayPresence?.Calibrated == true ? ("Ok", "Ready") : ("Warning", "NeedsCalibration");

        bool Recent(DateTimeOffset at) => at <= now && now - at < Freshness;
        var input = snapshot.Inputs?.Where(x => x.PositionId == lane.Id && Recent(x.Observation.ObservedAt) &&
            (device is null || x.Observation.Epoch == device.Epoch))
            .MaxBy(x => x.Observation.ObservedAt);
        var frame = snapshot.CameraReads.Where(x => x.PositionId == lane.Id && Recent(x.Frame.ObservedAt) &&
            (device is null || x.Frame.Epoch == device.Epoch)).MaxBy(x => x.Frame.ObservedAt);
        var read = snapshot.ReadFeedbacks.Where(x => x.PositionId == lane.Id && Recent(x.ObservedAt) &&
            (device is null || x.Epoch == device.Epoch)).MaxBy(x => x.ObservedAt);
        var latestReadAt = new[] { input?.Observation.ObservedAt, frame?.Frame.ObservedAt, read?.ObservedAt }.Max();
        var selection = input?.Observation.ObservedAt == latestReadAt ? input?.BarcodeSelection?.Outcome : null;
        var multiple = selection is "MultipleCodes" or "AmbiguousCodes" || selection is null &&
            (frame?.Frame.ObservedAt == latestReadAt && frame?.Frame.CandidateCount > 1 ||
             read?.ObservedAt == latestReadAt && read?.CandidateCount > 1);
        var rule = disabled ? ("Muted", "Disabled") :
            selection is "InvalidPattern" or "FilterTimeout" ? ("Fault", "InvalidRule") :
            Blocks(ParcelInputBlockReason.InputOverload) || Blocks(ParcelInputBlockReason.CapacityExhausted)
                ? ("Fault", "Overload") : multiple ? ("Warning", "MultipleCodes") :
            lane.BarcodeInput?.Camera == true ? ("Ok", "Ready") : ("Muted", "ReadWaiting");

        var vehicle = disabled ? ("Muted", "Disabled") :
            lane.Arrival?.Confirmed == true && lane.Vehicle is { } car && car.ReceivedAt <= now && car.ValidUntil > now
            ? car.Status switch { "IDLE" => ("Ok", "Ready"), "TASKING" => ("Warning", "VehicleBusy"), _ => ("Warning", "VehicleWaiting") }
            : ("Warning", "VehicleWaiting");
        var operation = lane.Arrival?.TargetOperation is { } target ? snapshot.Operations.FirstOrDefault(o => o.Id == target) : null;
        var unknown = lane.Arrival?.TargetOperation is not null &&
            (operation?.Wcs?.State == StageState.Unknown || operation?.State == ParcelState.WcsUnknown ||
             lane.Arrival?.RecoveryReason is not null || Blocks(ParcelInputBlockReason.PreviousResultUnconfirmed));
        var fence = unknown ? ("Fault", "ReviewRequired") :
            lane.SupplyControl?.Mode == StationPositionMode.Disabling ? ("Warning", "Disabling") :
            disabled ? ("Muted", "Disabled") :
            lane.PlacementRemovalOperation is not null ? ("Warning", "RemoveParcel") :
            lane.Arrival?.TargetOperation is not null ? ("Warning", "RequestPending") :
            snapshot.Paused ? ("Muted", "Paused") : ("Ok", "Ready");
        var health = Health(config.Wcs?.InstanceId);
        var unconfirmed = snapshot.Operations.Count(o => o.Wcs?.State == StageState.Unknown);
        var rcs = simulated ? ("Muted", "Simulation") : config.Wcs is null ? ("Muted", "NotConfigured") :
            !Valid(health) ? ("Fault", "RcsOffline") :
            health?.RemoteConfirmation != RemoteConnectionConfirmation.ResponseReceived ? ("Warning", "RcsWaiting") :
            unconfirmed > 0 ? ("Warning", "ReviewRequired") : ("Ok", "Ready");

        return [Node("Camera", camera), Node("EmptyTray", tray), Node("ReadRule", rule),
            Node("Vehicle", vehicle), Node("Fence", fence), Node("Rcs", rcs)];

        static OperationsChainNode Node(string key, (string State, string Detail) value) => new(key, value.State, value.Detail);
    }
}
