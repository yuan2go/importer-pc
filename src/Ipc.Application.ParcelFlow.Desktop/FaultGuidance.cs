using Ipc.Application.Contracts;
using Ipc.Presentation.Wpf;

namespace Ipc.Application.ParcelFlow.Desktop;

public partial class ParcelViewModel
{
    public string NextAction
    {
        get
        {
            if (!Fresh) return UiText.Get("Work.WaitForStatusBeforeFeeding");
            if (Snapshot is not { } s) return UiText.Get("Work.WaitForStartupChecks");
            var sm = BusinessDesktopCatalog.For(s.ApplicationId).UsesSmUnknownFaultGuidance;
            if (s.Operations.Any(op => new[] { op.Wcs, op.Plc, op.Capture, op.Upload }.OfType<StageFact>().Any(stage => stage.State is StageState.Unknown or StageState.Conflict)))
                return "CP-UNKNOWN · " + UiText.Get(sm ? "Work.SmUnknownAction" : "Work.UnknownAction");
            if (s.Configuration.Confirmation?.Required == true) return "CP-CONFIG · " + UiText.Get("Work.ConfigurationAction");
            if (s.BlockingReasons.Any(r => r.StartsWith("RestoreHandoffRequired", StringComparison.Ordinal))) return "CP-RESTORE · " + UiText.Get("Work.RestoreAction");
            if (s.Capacity is { Available: false }) return "CP-STORAGE · " + UiText.Get("Work.StorageAction");
            if (s.Health.Any(h => !h.Ready)) return "CP-HEALTH · " + UiText.Get("Work.HealthAction");
            if (s.Paused) return UiText.Get("Work.PauseSafetyAction");
            return UiText.Get(s.Availability?.Admit == true ? sm ? "Work.SmReadyAction" : "Work.ReadyAction" : "Work.BlockedAction");
        }
    }
}
