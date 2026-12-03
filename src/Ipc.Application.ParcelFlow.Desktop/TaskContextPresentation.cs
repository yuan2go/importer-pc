using Ipc.Application.Contracts;
using Ipc.Platform;

namespace Ipc.Application.ParcelFlow.Desktop;

public partial class ParcelViewModel
{
    long globalOperationGeneration;
    long globalMessageRevision = -1;
    string feedbackContext = "workstation";
    long feedbackScope, messageScope;
    long? runningFeedbackScope;
    Exception? globalOperationError;
    sealed record GlobalOperationState(string ActionKey, BusinessReceipt? Receipt = null, string? DetailKey = null, string? DetailArg = null)
    {
        public bool Committed => Receipt?.Status == "Persisted" && DetailKey is null;

        public string Render()
        {
            var label = UiText.Get(ActionKey);
            if (Receipt is null && DetailKey is null) return UiText.Format("Work.Global.Running", label);
            var result = Receipt is null ? "" : RenderReceipt(Receipt);
            var detail = DetailKey is null ? "" : DetailArg is null ? UiText.Get(DetailKey) :
                UiText.Format(DetailKey, DiagnosticText.Protect(DetailArg));
            return label + " · " + (result.Length == 0 ? detail : detail.Length == 0 ? result : result + " " + detail);
        }

        static string RenderReceipt(BusinessReceipt receipt)
        {
            var status = receipt.Status switch
            {
                "Persisted" or "Accepted" => UiText.Get("Work.Global.Committed"),
                "Rejected" => UiText.Get("Work.Global.Rejected"),
                "Conflict" => UiText.Get("Work.Global.Conflict"),
                "NotReady" => UiText.Get("Work.Global.NotReady"),
                _ => DiagnosticText.Protect(receipt.Status)
            };
            var reason = receipt.Reason switch
            {
                "Application command committed" => "",
                "Refresh the current application projection" => UiText.Get("Work.Global.Refresh"),
                "Unsupported command or an application guard is closed" => UiText.Get("Work.Global.CheckGuards"),
                "Application stopped" => UiText.Get("Work.Global.AppStopped"),
                _ => DiagnosticText.Protect(receipt.Reason)
            };
            return reason.Length == 0 ? status : status + " · " + reason;
        }
    }

    GlobalOperationState? globalOperation;
    public void SetFeedbackContext(string context)
    {
        if (feedbackContext == context) return;
        feedbackContext = context; feedbackScope++;
        // A durable successful receipt has already been shown on its originating
        // page. Navigation can retire it; rejected/unknown/conflict replies persist.
        if (GlobalReceiptCommitted) SetGlobalFeedback(null);
        Changed(nameof(TaskFeedback));
    }
    public string GlobalOperationFeedback => globalOperation?.Render() ?? "";
    public bool GlobalReceiptCommitted => globalOperation?.Committed == true;
    public bool HasGlobalOperationFeedback => globalOperation is not null;
    long BeginGlobalOperation(string actionKey)
    {
        var generation = ++globalOperationGeneration;
        SetGlobalFeedback(new(actionKey));
        return generation;
    }
    void SetGlobalFeedback(GlobalOperationState? state)
    {
        globalOperation = state;
        Changed(nameof(GlobalOperationFeedback)); Changed(nameof(HasGlobalOperationFeedback)); Changed(nameof(GlobalReceiptCommitted));
    }
    void CompleteGlobalOperation(long generation, GlobalOperationState state)
    {
        // Only the latest global intent owns this banner.
        if (generation != globalOperationGeneration) return;
        globalMessageRevision = messageRevision + 1;
        Message = state.Render();
        SetGlobalFeedback(state);
        Changed(nameof(TaskFeedback));
    }
    public void DismissGlobalOperationFeedback() => SetGlobalFeedback(null);
    public bool HasCurrentOperation => Current is not null;
    public bool HasOperationalAttention => !Fresh || Snapshot?.Paused == true || Snapshot?.BlockingReasons.Length > 0 ||
        Snapshot?.Operations.Any(o => new[] { o.Wcs, o.Plc, o.Capture, o.Upload }.OfType<StageFact>()
            .Any(s => s.State is StageState.Unknown or StageState.Conflict)) == true;

    // Hide routine feedback already visible on the workstation. Rejections and pending results remain visible.
    public string TaskFeedback => (Busy ? runningFeedbackScope : messageScope) != feedbackScope ? "" :
        !Busy && messageRevision == globalMessageRevision ? "" : !Busy && MessageKind is (PresentationFeedbackKind.Idle or PresentationFeedbackKind.ConfigurationRead or PresentationFeedbackKind.ReadCompleted or PresentationFeedbackKind.ObservationQueued or PresentationFeedbackKind.ResultMirrored) ? "" : OperatorFeedback;
}
