using Ipc.Application.Contracts;
using Ipc.Platform;

namespace Ipc.Application.Sportmaster;

public static class SportmasterOperationsOverview
{
    static readonly TimeSpan ReadEvidenceFreshness = TimeSpan.FromSeconds(5);

    public static IReadOnlyDictionary<string, (string Key, string State, string Detail)[]> Project(
        ParcelSnapshot snapshot, DateTimeOffset capturedAt) =>
        (snapshot.Positions ?? []).Where(lane => lane.Id is "left" or "right")
            .ToDictionary(lane => lane.Id, lane => LaneChain(snapshot, lane, capturedAt));

    public static string DeviceName(ParcelSnapshot snapshot, string instanceId)
    {
        if (instanceId == snapshot.Configuration.Effective.Wcs?.InstanceId) return "RCS";
        return snapshot.Positions?.FirstOrDefault(lane => lane.ReaderDeviceId == instanceId)?.Id switch
        {
            "left" => "左相机",
            "right" => "右相机",
            _ => instanceId
        };
    }

    // Node details are fixed protocol tokens. Never include observations, rules,
    // configuration values, raw receipts or credentials in this projection.
    static (string Key, string State, string Detail)[] LaneChain(ParcelSnapshot snapshot, PositionSnapshot lane, DateTimeOffset now)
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

        bool Recent(DateTimeOffset at) => at <= now && now - at < ReadEvidenceFreshness;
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
        var rcs = simulated ? ("Muted", "Simulation") : config.Wcs is null ? ("Muted", "NotConfigured") :
            !Valid(health) ? ("Fault", "RcsOffline") :
            health?.RemoteConfirmation != RemoteConnectionConfirmation.ResponseReceived ? ("Warning", "RcsWaiting") :
            ("Ok", "Ready");

        return [Node("Camera", camera), Node("EmptyTray", tray), Node("ReadRule", rule),
            Node("Vehicle", vehicle), Node("Fence", fence), Node("Rcs", rcs)];

        static (string Key, string State, string Detail) Node(string key, (string State, string Detail) value) =>
            (key, value.State, value.Detail);
    }
}
