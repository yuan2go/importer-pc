using Ipc.Application.Contracts;
using Ipc.Platform;
using Ipc.Presentation.Wpf;

namespace Ipc.Application.ParcelFlow.Desktop;

public sealed record ParameterDiagnosticTarget(string InstanceId, string? DeviceId, string Label);
public sealed record ParameterConnectionPresentation(string Status, string Address, string Details, string Notice, string Tone)
{
    public string Summary => Status + (Address.Length == 0 ? "" : "\n" + UiText.Format("Runtime.Address", Address)) +
        (Details.Length == 0 ? "" : "\n" + Details) + (Notice.Length == 0 ? "" : "\n" + Notice);
}

public partial class ParcelViewModel
{
    public string AutomaticCleanupStatusText => Snapshot?.AutomaticCleanup is not { } state ? UiText.Get("Runtime.CleanupWaiting") :
        UiText.Format("Runtime.CleanupStatus", UiText.Authored(state.State)) +
        (state.LastCompleted is { } last ? UiText.Format("Runtime.CleanupLastCompleted", last.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"))
            : UiText.Get("Runtime.CleanupNeverCompleted")) +
        (state.NextCheck is { } next ? UiText.Format("Runtime.CleanupNext", next.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss")) : "") +
        (state.Enabled && !string.IsNullOrWhiteSpace(state.Detail) ? "\n" + (UiText.Language == "zh-CN"
            ? ChineseInterfaceText.ParameterMessage(state.Detail) : UiText.Get("Runtime.CleanupDiagnostics")) : "");

    public string ParameterRuntimeSummary(ParameterDiagnosticTarget target) => ParameterConnection(target).Summary;
    public ParameterConnectionPresentation ParameterConnection(ParameterDiagnosticTarget target)
    {
        if (Snapshot is not { } snapshot)
            return new(UiText.Get("Runtime.CheckingDevices"), "", "", UiText.Get("Runtime.WaitingForDevices"), "neutral");
        if (!Fresh)
            return new(UiText.Get("Runtime.CheckingDevices"), "", "", UiText.Get("Runtime.SyncingDevices"), "warning");

        var current = snapshot.Configuration;
        var effective = current.Effective;
        if (ParcelConnectionSetup.IsDeferred(effective, target.DeviceId ?? target.InstanceId))
            return new(UiText.Get("Param.ConnectionPending"), "", "", UiText.Get("Param.ConnectionSaveHint"), "warning");
        var now = DateTimeOffset.UtcNow;
        var stationCameras = BusinessDesktopCatalog.For(snapshot.ApplicationId).UsesStationCameraConfiguration;
        string identity, address, status, evidence = "";
        List<string> notices = [];
        bool ready;
        if (target.DeviceId is { } device)
        {
            var reader = ParcelBindings.Readers(effective).SingleOrDefault(r => r.DeviceId == device);
            if (reader is null)
                return new(UiText.Get("Runtime.CameraNotActive"), "", "", UiText.Get("Runtime.CameraNotApplied"), "warning");
            var extension = effective.Extensions?.Instances.SingleOrDefault(x => reader.Driver == "extension:" + x.Id);
            var package = effective.Extensions?.Packages.SingleOrDefault(x => x.Id == extension?.PackageId);
            identity = package is null ? reader.Driver : package.Id + " @ " + package.Version;
            var tcp = reader.Driver == "tcp-line";
            address = reader.Parameters?.GetValueOrDefault("device.ip") is { } ip
                ? tcp ? ip + ":" + reader.Parameters.GetValueOrDefault("device.port") : ip
                : extension?.Parameters.GetValueOrDefault("device.ip") ?? UiText.Format("Runtime.CameraNoAddress", device);
            var health = snapshot.Devices?.SingleOrDefault(x => x.DeviceId == device);
            ready = health?.IsValid(now) == true;
            status = UiText.Get(ready ? tcp ? "Runtime.TcpConnected" : "Runtime.DeviceConfirmed" : "Runtime.NotReady");
            if (!ready)
                notices.Add(UiText.Get(health?.ResourceInUse == true ? "Work.CameraInUse" : "Runtime.DeviceUnconfirmed"));
            if (tcp)
                notices.Add(UiText.Get("Runtime.TcpNotice"));
            if (reader.Driver is "hikrobot-idmvs" or "hikrobot-mvs-reader" || extension?.PackageId == "hikrobot.idmvs-reader")
            {
                if (ready) status = UiText.Get("Runtime.SdkConnected");
                var mode = (reader.Parameters ?? extension!.Parameters).GetValueOrDefault("entity.mode", reader.Driver == "hikrobot-mvs-reader" ? "read-result" : "observe-only");
                notices.Add(UiText.Get(mode switch
                {
                    "observe-only" => "Runtime.ObserveOnly",
                    "read-result" => stationCameras ? "Runtime.StationReading" : "Runtime.EachReading",
                    _ => "Runtime.TriggerReading"
                }));
            }
            if (reader.Driver == "hikrobot-mvs" || extension?.PackageId == "hikrobot.mvs-acquisition")
            {
                status = UiText.Get(health?.Health == DeviceHealth.Faulted ? "Runtime.CaptureFailed" : "Runtime.CaptureOnly");
                notices.Add(UiText.Get("Runtime.CaptureNotice"));
            }
            if (IsManagementMode && health is not null)
                evidence = UiText.Format("Runtime.DeviceEvidence", health.ConfirmedAt?.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss zzz"),
                    health.Epoch, health.Sequence, health.Source) + (health.ValidityReason(now) is { } reason ? "\n" + reason : "");
            if (!ready && health?.ResourceInUse != true)
                notices.Add(UiText.Get(stationCameras ? "Runtime.AutoReconnectCamera" : "Runtime.CheckCameraConnection"));
        }
        else
        {
            var binding = ParcelBindings.Bound(effective).SingleOrDefault(x => x.InstanceId == target.InstanceId);
            if (binding is null)
                return new(UiText.Get("Runtime.ServiceUnbound"), "", "", UiText.Get("Runtime.ConfigureService"), "warning");
            identity = binding.Implementation + " @ " + binding.Version;
            address = binding.Target;
            var health = snapshot.Health.SingleOrDefault(x => x.InstanceId == binding.InstanceId);
            ready = health is { Ready: true } && health.ConfirmedAt <= now && health.ValidUntil > now && health.ValidUntil > health.ConfirmedAt;
            status = UiText.Get(ready ? "Runtime.ServiceReady" : "Runtime.NotReady");
            evidence = UiText.Format("Runtime.ServiceEvidence", health?.Detail ?? UiText.Get("Runtime.NoServiceConfirmation"));
            var rcs = stationCameras && binding == effective.Wcs;
            notices.Add(UiText.Get(rcs ? health?.ResourceInUse == true ? "Work.RcsInUse"
                : ready ? "Runtime.CheckServiceHeartbeat" : "Runtime.CheckServiceConnection"
                : ready ? "Runtime.ServiceLoaded" : "Runtime.CheckGenericService"));
        }
        // The envelope revision is not an Effective version. Use the actual
        // Effective fingerprint, never the edited candidate or Pending identity.
        var fingerprint = Wire.Hash(Wire.Encode(effective))[..12];
        var confirmation = current.Status == "ActivationFailed" || current.Confirmation is not { Required: false } ? UiText.Get("Runtime.StartCheckPending") : "";
        if (current.Pending is not null) notices.Add(UiText.Get("Param.ConnectionPendingHint"));
        return new(UiText.Format("Runtime.ConnectionStatus", status, confirmation), address,
            UiText.Format("Runtime.VersionEvidence", identity, fingerprint) + evidence, string.Join("\n", notices),
            !ready || confirmation.Length > 0 ? "warning" : "ready");
    }
}
