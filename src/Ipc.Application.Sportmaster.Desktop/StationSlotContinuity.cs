using Ipc.Presentation.Wpf;
using Ipc.Application.ParcelFlow.Desktop;
using System.Diagnostics;
using Ipc.Application.Contracts;
using Ipc.Platform;

namespace Ipc.Application.Sportmaster.Desktop;

public sealed partial class SupplyStationPositionViewModel
{
    ParcelReadFeedback? readFeedback;
    sealed record RecentResult(Guid Runtime, string Reader, string Round, string? ArrivalGeneration, string Operation, string Slot, string Barcode, string Task, long ShownTicks);
    RecentResult? recentResult;
    // A blocked dispatcher must still get a full display interval. Previous
    // processes cannot supply a monotonic first-frame timestamp for this one.
    internal static bool SuccessDisplayFinished(bool sameRuntime, bool expired, TimeSpan? shown) =>
        !sameRuntime || expired && shown >= SportmasterFlow.SuccessDisplayDuration;
    bool WaitingForSuccessfulRemoval { get; set; }
    bool RefreshSuccessDisplay()
    {
        // Sample once for all bindings. The button and the chute must not see
        // opposite sides of the deadline during a single notification pass.
        var waiting = CurrentRound is { SuccessAt: not null } round &&
            SuccessDisplayFinished(round.SuccessClockRuntime == owner.Snapshot?.RuntimeId,
                owner.Snapshot?.Positions?.SingleOrDefault(p => p.Id == PositionId)?.ResultDisplayExpired == true,
                recentResult?.Round == round.Id ? Stopwatch.GetElapsedTime(recentResult.ShownTicks) : null);
        if (waiting == WaitingForSuccessfulRemoval) return false;
        WaitingForSuccessfulRemoval = waiting;
        return true;
    }

    internal bool NeedsFirstFrame => ShowConfirmedTask && recentResult?.Operation != Operation?.Id;
    internal void MarkSuccessShown()
    {
        if (NeedsFirstFrame && Operation is { } success && CurrentRound is { } round)
            recentResult = new(owner.Snapshot!.RuntimeId, ReaderId, round.Id, round.ArrivalGeneration, success.Id, success.Slot!, success.ParcelCode ?? "", TaskId, Stopwatch.GetTimestamp());
    }
    DateTimeOffset? PlacementClearedAt => owner.Snapshot?.Positions?.SingleOrDefault(p => p.Id == PositionId)?.PlacementClearedAt;
    ManualWorkCardExpiry? ExpiredManualResult => null;
    bool CameraObservationUnmatched => false;
    bool CameraAwaitingRead => false;
    // No-code is a frame fact, not a declaration that a parcel exists or has left.
    // Manual input has its own source and remains usable while the camera sees no code.
    bool CameraNoCode => false;
    DeviceState? fastReaderState;
    Guid fastReaderRuntime;
    DeviceState? CurrentReaderState
    {
        get
        {
            var published = owner.Snapshot?.Devices?.SingleOrDefault(d => d.DeviceId == ReaderId);
            return fastReaderState is { } fast && (published is null || fast.UpdatedAt >= published.UpdatedAt) ? fast : published;
        }
    }
    bool unreadFeedback => false;
    bool invalidReadFeedback => false;
    static string SingleDisplayCode(string? code) => code is { Length: > 0 and <= 4096 } && !code.Any(char.IsControl) ? code : "";
    string ObservedBarcode => CurrentRound?.SelectedCode ?? (CurrentRound is { } round ? string.Join(";", round.FormalCodes.Select(SingleDisplayCode)) : "");
    // Manual input remains available when the camera is offline, subject to the position's admission guards.
    bool ManualInputAvailable => owner.Snapshot?.Positions?.SingleOrDefault(p => p.Id == PositionId)?.BarcodeInput?.Manual == true;
    public string BarcodePlaceholder => !SupplyEnabled ? SupplyDisabling ? UiText.Get("Work.Disabling") : UiText.Get("Work.DisabledNoInput") : ReaderUnavailableForDisplay ? ManualInputAvailable ? UiText.Get("Work.CameraOfflineCanEnter") : UiText.Get("Work.CameraOfflinePlain") : (CurrentRound?.FormalCodes.Length ?? 0) > 1
        ? UiText.Get("Work.MultipleViewImage") : RoundReadActive ? CurrentRound!.AutoExpired ? CurrentRound.SafeContinuation ? UiText.Get("Work.RetryOrPda") : UiText.Get("Work.TimeoutPda") : UiText.Get("Work.ReadingAdjust") : HasCurrentInput ? UiText.Get("Work.RoundCode") : UiText.Get(CompactLocalizedGuidance ? "Work.CompactScanHint" : "Work.ScanOrType");
    public ParcelPictureQuery? CurrentPictureQuery => !owner.Fresh || CameraNoCode || CameraObservationUnmatched || unreadFeedback || IsProcessing ? null :
        Input is { Outcome: ParcelInputOutcome.Rejected or ParcelInputOutcome.Blocked, Observation.OperatorInput: null } unadmitted ? new(ObservationId: unadmitted.Observation.Id) : InputUnadmitted ? null :
        Input is { } resting && Operation is { } placed && ParcelInputReasons.IsSamePlacement(resting) && resting.OperationId == placed.Id ? new(OperationId: placed.Id) :
        Input is { } input && Operation is { } current && input.OperationId == current.Id &&
            (current.Acquisition is null || input.Observation.DeviceId == current.Acquisition.DeviceId &&
                input.Observation.Epoch == current.Acquisition.Epoch && input.Observation.SourceEventId == current.Acquisition.SourceEventId &&
                input.Observation.AdmissionId == current.Acquisition.AdmissionId) ? new(ObservationId: input.Observation.Id) :
        Input is null && Operation is { } operation ? new(OperationId: operation.Id) : null;
    public bool CanViewCurrentPicture => CurrentPictureQuery is not null;
    internal string? WorkDetailsOperationId =>
        CanReconcile && !ShowRecentChute && !(CameraNoCode && CenteredWaiting) ? Operation?.Id :
        ShowRcsGuidance && CurrentRound is null && owner.CanUseWorkspace && !owner.Busy ? Arrival?.TargetOperation : null;
    public bool CanViewWorkDetails => WorkDetailsOperationId is not null;
    public string PictureUnavailableReason => !owner.Fresh ? "SnapshotUnavailable" : CameraNoCode ? "NoCurrentCode" :
        CameraObservationUnmatched ? "CameraObservationAheadOfSnapshot" : unreadFeedback ? "ReadAheadOfSnapshot" :
        IsProcessing ? "Processing" : CurrentPictureQuery is null ? "NoPictureIdentity" : "Available";
    public string? BarcodeObservationKey => unreadFeedback ? ReadFeedbackKey : Input is { } input
        ? $"{owner.Snapshot?.RuntimeId}/{input.Observation.DeviceId}/{input.Observation.Epoch}/{input.Observation.Id}"
        : Operation is { } operation ? $"{owner.Snapshot?.RuntimeId}/{operation.Id}" : null;
    bool FastReaderBlocked => fastReaderState is { } state && (
        owner.Snapshot?.Devices?.SingleOrDefault(d => d.DeviceId == ReaderId) is not { } published ||
        published.Epoch != state.Epoch || published.UpdatedAt < state.UpdatedAt);
    bool ReaderUnavailableForDisplay => CurrentRound is null && owner.Fresh && (Input is not null || owner.Snapshot?.Positions?.SingleOrDefault(p => p.Id == PositionId)?.BarcodeInput?.Manual != true) && Input?.Observation.OperatorInput is null && !(unreadFeedback && readFeedback?.OperatorInput == true) &&
        (FastReaderBlocked || owner.Snapshot?.Devices?.SingleOrDefault(d => d.DeviceId == ReaderId)?.IsValid(DateTimeOffset.UtcNow) != true);
    bool OfflineCameraSurface => ReaderUnavailableForDisplay && !HasUncertainOriginal && Operation?.State != ParcelState.WcsRejected && Input?.Outcome != ParcelInputOutcome.Rejected;
    // Previous results are a bounded display-only summary; Operation and all
    // input/image/command identities continue to follow the current round.
    public bool SlotProvisional => false;
    public bool IsProcessing => CurrentRound?.State == SmRoundState.Submitted && !SupplyDisabled && owner.Fresh && !DisplayPaused && !ReaderUnavailableForDisplay && !HasUncertainOriginal &&
        !CameraNoCode && !invalidReadFeedback && (CurrentRound?.State == SmRoundState.Submitted);
    bool DisplayPaused => owner.Snapshot?.Paused == true;
    bool PausedAttention => DisplayPaused && (HasUncertainOriginal || !CameraNoCode && !CameraObservationUnmatched && !unreadFeedback &&
        (Input is { Outcome: ParcelInputOutcome.Rejected } rejected && !rejected.Reason.StartsWith("ObservationExpired;", StringComparison.Ordinal) || Operation?.State == ParcelState.WcsRejected));
    bool PausedReadBlocked => DisplayPaused && !CameraNoCode && !CameraObservationUnmatched && !unreadFeedback && Input?.Outcome == ParcelInputOutcome.Blocked;
    public bool ShowConfirmedTask => !SupplyDisabled && CurrentTaskAvailable && SlotAvailable && !unreadFeedback && !ReaderUnavailableForDisplay && !DisplayPaused && owner.ViewportReady;
    public bool ShowRecentChute => recentResult is { } recent && owner.Fresh && owner.ViewportReady &&
        !SupplyDisabled && !DisplayPaused && !RcsUnavailableForDisplay && Arrival?.RecoveryReason is null &&
        CurrentRound is null && Operation is null && Stopwatch.GetElapsedTime(recent.ShownTicks) < SportmasterFlow.SuccessDisplayDuration;
    public string RecentChuteBarcode => ShowRecentChute ? UiText.Format("Work.PreviousBarcodeTask", recentResult!.Barcode, recentResult.Task) : "";
    public string? SuccessIdentity => ShowConfirmedTask ? $"{owner.Snapshot?.RuntimeId}/{ReaderId}/{Operation?.Id}/{Operation?.Wcs?.Request.Id}" : null;
    // Unpack and rejection can replace one another without ever showing a successful chute.
    internal readonly record struct DestinationKey(Guid Runtime, string Position, string Round, long Version,
        string Operation, string Request, string PayloadHash, string? RemovalToken);
    internal DestinationKey? DestinationIdentity =>
        owner.Fresh && owner.Snapshot is { } snapshot && CurrentRound is { } round &&
        Operation is { Wcs.Request: { } request } op && op.RoundId == round.Id && round.OperationId == op.Id
            ? new(snapshot.RuntimeId, PositionId, round.Id, round.Version, op.Id, request.Id, request.PayloadHash, PlacementRemovalOperation)
            : null;
    public bool DisplaySlotVisible => !ShowRcsGuidance && (ShowConfirmedTask || IsProcessing || ShowRecentChute);
    public string DisplaySlot => IsProcessing ? UiText.Get("Work.ProcessingDots") : ShowConfirmedTask ? Slot : ShowRecentChute ? recentResult!.Slot : "";
    public ParcelStatusPresentation DisplayPresentation => !owner.Fresh ? ParcelPresentation.Stale() : ShowRecentChute ? ParcelPresentation.Neutral(UiText.Get("Work.PreviousChute")) : CenteredAttention
        ? CenteredAttentionTone == ParcelPresentationTone.Unknown ? ParcelPresentation.Unknown(CenteredStateTitle) : ParcelPresentation.Rejected(CenteredStateTitle) :
        ShowCenteredState ? ParcelPresentation.Neutral(CenteredStateTitle) : DisplayPaused && !PausedAttention ? ParcelPresentation.Neutral(PausedReadBlocked ? UiText.Get("Work.ScanPaused") : UiText.Get("Work.InductionPaused")) : HasUncertainOriginal ? Presentation : OfflineCameraSurface ? ParcelPresentation.Neutral(ManualInputAvailable ? UiText.Get("Work.WaitInput") : UiText.Get("Work.WaitForAdmission")) :
        CameraAwaitingRead && !HasUncertainOriginal ? ParcelPresentation.Neutral(UiText.Get("Work.WaitRescan")) : invalidReadFeedback ? ParcelPresentation.Unknown(UiText.Get("Work.StaleRead")) : IsProcessing ? ParcelPresentation.Pending(UiText.Get("Work.Processing")) : CurrentTaskAvailable && !SlotAvailable ? ParcelPresentation.Unknown(UiText.Get("Work.NoChute")) : Presentation;
    public string DisplaySlotLabel => ShowRecentChute ? UiText.Get("Work.PreviousChuteReadOnly") : IsProcessing ? UiText.Get("Work.ChuteNotYetAvailable") : UiText.Get("Work.CurrentChuteCopy");
    public string ContinuityNotice => "";
    public string DisplayStatus => SupplyDisabled ? UiText.Get("Work.Disabled") : ShowRecentChute ? UiText.Get("Work.PreviousChuteStatus") : ShowConfirmedTask ? UiText.Get("Work.ChuteReceived") : !owner.Fresh ? UiText.Get("Work.StateExpired") : DisplayPaused && !PausedAttention ? PausedReadBlocked ? UiText.Get("Work.ScanPaused") : UiText.Get("Work.InductionPaused") : OfflineCameraSurface ? ManualInputAvailable ? UiText.Get("Work.WaitInput") : UiText.Get("Work.NoNewCode") : HasUncertainOriginal ? Operation?.State == ParcelState.WcsUnknown ? UiText.Get("Work.ChuteResultUnconfirmed") : Status :
        CameraAwaitingRead ? UiText.Get("Work.WaitRescan") : CameraNoCode ? CenteredStateTitle : invalidReadFeedback ? UiText.Get("Work.StaleRead") : IsProcessing ? UiText.Get("Work.ProcessingCurrent") : Operation?.State == ParcelState.WcsRejected ? UiText.Get("Work.NoChute") : Status;
    public string DisplayAttentionReason => CenteredAttention && !CenteredRcsRejection ? CenteredStateReason :
        SupplyDisabled || DisplayPaused && !PausedAttention ? PausedReadBlocked ? UiText.Get("Work.NotSentViewImage") : "" : OfflineCameraSurface ? ManualInputAvailable ? UiText.Get("Work.EnterBarcodeManually") : AttentionReason :
        CameraAwaitingRead ? UiText.Get("Work.ReconnectedScanning") :
        unreadFeedback ? UiText.Get("Work.ReadNotConfirmed") : AttentionReason;
    public string DisplayNextStep => ShowRecentChute ? CanAdmit ? UiText.Get("Work.NowCanScanLoad") : CanSubmitBarcode ? UiText.Get("Work.NowCanManual") : UiText.Get("Work.NowPrefix") + CenteredStateTitle : CenteredAttention ? CenteredStateInstruction : SupplyDisabled ? "" : DisplayPaused ? PausedAttention
        ? UiText.Get("Work.PausedPrefix") + (HasUncertainOriginal ? NextStep : Input?.Outcome == ParcelInputOutcome.Rejected ? UiText.Get("Work.CheckImageBeforeNext") : NextStep)
        : PauseInstruction : ShowConfirmedTask ? "" : OfflineCameraSurface ? ManualInputAvailable ? UiText.Get("Work.SubmitFullBarcode") : NextStep :
        invalidReadFeedback ? UiText.Get("Work.RescanPendingResult") : !HasUncertainOriginal && IsProcessing ? UiText.Get("Work.NoPreviousDelivery") :
        !HasUncertainOriginal && Input?.Reason.StartsWith("ObservationExpired;", StringComparison.Ordinal) == true ? UiText.Get("Work.SkippedRemoveReload") :
        !HasUncertainOriginal && Input is { Outcome: ParcelInputOutcome.Rejected, BarcodeSelection.SelectedCode: null } ? UiText.Get("Work.NoChuteCheckImage") : NextStep;
    public double DisplaySlotFontSize => IsProcessing ? UiTypography.Placeholder : ShowRecentChute ? UiTypography.ResponsiveSlotSize(recentResult!.Slot, owner.ChuteScale) : SlotFontSize;
    public string CameraReadFeedback => readFeedback is { } read && CurrentRound?.Observation?.Id == read.ObservationId && Stopwatch.GetElapsedTime(read.DetectedTicks) < TimeSpan.FromSeconds(1)
        ? UiText.Get("Work.ReadWaitingResult") : "";
    public string? ReadFeedbackIdentity => CurrentRound?.Observation?.Id == readFeedback?.ObservationId ? readFeedback?.ObservationId : null;
    public string? ReadFeedbackKey => ReadFeedbackIdentity is not null && readFeedback is { } read ? $"{read.RuntimeId}/{read.DeviceId}/{read.Epoch}/{read.ObservationId}" : null;
    public string? RejectionIdentity => !OfflineCameraSurface && (!CameraNoCode || HasUncertainOriginal) && !unreadFeedback && (InputFailed || Operation?.State is ParcelState.WcsRejected or ParcelState.WcsUnknown or ParcelState.UnpackRequired || Operation?.Wcs?.State == StageState.Conflict)
        ? $"{owner.Snapshot?.RuntimeId}/{ReaderId}/{Input?.Observation.Epoch}/{Input?.Observation.Id ?? Operation?.Id}" : null;
    internal void ApplyReadFeedback(ParcelReadFeedback value)
    {
        if (!SupplyEnabled) return;
        if (value.RuntimeId != owner.Snapshot?.RuntimeId || value.DeviceId != ReaderId || value.PositionId != PositionId ||
            value.DetectedTicks <= 0 || value.DetectedTicks > Stopwatch.GetTimestamp() ||
            readFeedback is { } old && value.DetectedTicks < old.DetectedTicks) return;
        // A short-lived cue may expire while its observed identity still leads the
        // business consumer. Keep that watermark for late snapshots/new windows.
        readFeedback = value;
        RetireRecentResultForNewRead();
        NotifySlotDisplay();
    }
    void RetireRecentResultForNewRead()
    {
        if (CurrentRound is null && readFeedback is { HasFormalCandidates: true, ArrivalGeneration: { } generation } &&
            generation == Arrival?.Generation && recentResult?.ArrivalGeneration is { } previousGeneration && generation != previousGeneration)
            recentResult = null;
    }
    internal void ApplyReaderFeedback(Guid runtime, DeviceState value)
    {
        if (runtime != owner.Snapshot?.RuntimeId || value.DeviceId != ReaderId ||
            fastReaderState is { } old && old.UpdatedAt > value.UpdatedAt) return;
        fastReaderState = value;
        fastReaderRuntime = runtime;
        Update(owner.Snapshot, DateTimeOffset.UtcNow, owner.Fresh, owner.ViewportReady);
    }
    internal void ApplyCameraReadFeedback(Guid runtime, ParcelCameraReadFeedback value) { }
    void UpdateSlotMemory(ParcelSnapshot? snapshot, DateTimeOffset now, bool fresh, bool viewportReady)
    {
        // Display invalidation hides the summary through ShowRecentChute, but
        // must preserve the first-shown watermark for this same operation.
        if (snapshot?.RuntimeId != recentResult?.Runtime || ReaderId != recentResult?.Reader ||
            CurrentRound is { } current && current.Id != recentResult?.Round)
            recentResult = null;
        RefreshSuccessDisplay();
        if (readFeedback?.RuntimeId != snapshot?.RuntimeId || readFeedback?.DeviceId != ReaderId) readFeedback = null;
        if (fastReaderRuntime != snapshot?.RuntimeId || fastReaderState?.DeviceId != ReaderId) fastReaderState = null;
        if (fastReaderState is { } state && snapshot?.Devices?.SingleOrDefault(d => d.DeviceId == ReaderId) is { } acknowledged &&
            acknowledged.Epoch == state.Epoch && acknowledged.UpdatedAt >= state.UpdatedAt) fastReaderState = null;
        if (snapshot?.ReadFeedbacks.SingleOrDefault(r => r.PositionId == PositionId) is { } read) ApplyReadFeedback(read);
        RetireRecentResultForNewRead(); // A newer stream cue may precede this snapshot's round ending.
    }
    internal void RefreshTimedSlotDisplay()
    {
        // First display and read-only review share the same monotonic deadline.
        if (RefreshSuccessDisplay() ||
            !lastSlotView.Initialized || lastSlotView.ShowRecentChute != ShowRecentChute ||
            lastSlotView.CameraReadFeedback != CameraReadFeedback)
            NotifySlotDisplay();
    }

    void NotifySlotDisplay()
    {
        var previous = lastSlotView;
        var current = lastSlotView = new SlotView(this);
        PublishChange(previous.Arrival, current.Arrival, nameof(Arrival), previous.Initialized);
        PublishChange(previous.SupplyEnabled, current.SupplyEnabled, nameof(SupplyEnabled), previous.Initialized);
        PublishChange(previous.SupplyInactive, current.SupplyInactive, nameof(SupplyInactive), previous.Initialized);
        PublishChange(previous.SupplyDisabling, current.SupplyDisabling, nameof(SupplyDisabling), previous.Initialized);
        PublishChange(previous.SupplyDisabled, current.SupplyDisabled, nameof(SupplyDisabled), previous.Initialized);
        PublishChange(previous.SupplyConfigured, current.SupplyConfigured, nameof(SupplyConfigured), previous.Initialized);
        PublishChange(previous.CanChangeSupply, current.CanChangeSupply, nameof(CanChangeSupply), previous.Initialized);
        PublishChange(previous.CanConfirmPlacementRemoval, current.CanConfirmPlacementRemoval, nameof(CanConfirmPlacementRemoval), previous.Initialized);
        PublishChange(previous.ShowConfirmedPlacementRemoval, current.ShowConfirmedPlacementRemoval, nameof(ShowConfirmedPlacementRemoval), previous.Initialized);
        PublishChange(previous.DisableLabel, current.DisableLabel, nameof(DisableLabel), previous.Initialized);
        PublishChange(previous.EnableLabel, current.EnableLabel, nameof(EnableLabel), previous.Initialized);
        PublishChange(previous.SupplyNotice, current.SupplyNotice, nameof(SupplyNotice), previous.Initialized);
        PublishChange(previous.SupplyStateText, current.SupplyStateText, nameof(SupplyStateText), previous.Initialized);
        PublishChange(previous.Barcode, current.Barcode, nameof(Barcode), previous.Initialized);
        PublishChange(previous.HasCurrentInput, current.HasCurrentInput, nameof(HasCurrentInput), previous.Initialized);
        PublishChange(previous.BarcodePlaceholder, current.BarcodePlaceholder, nameof(BarcodePlaceholder), previous.Initialized);
        PublishChange(previous.BarcodeObservationKey, current.BarcodeObservationKey, nameof(BarcodeObservationKey), previous.Initialized);
        PublishChange(previous.CanViewCurrentPicture, current.CanViewCurrentPicture, nameof(CanViewCurrentPicture), previous.Initialized);
        PublishChange(previous.CanViewWorkDetails, current.CanViewWorkDetails, nameof(CanViewWorkDetails), previous.Initialized);
        PublishChange(previous.PictureUnavailableReason, current.PictureUnavailableReason, nameof(PictureUnavailableReason), previous.Initialized);
        PublishChange(previous.CurrentTaskAvailable, current.CurrentTaskAvailable, nameof(CurrentTaskAvailable), previous.Initialized);
        PublishChange(previous.SlotAvailable, current.SlotAvailable, nameof(SlotAvailable), previous.Initialized);
        PublishChange(previous.Slot, current.Slot, nameof(Slot), previous.Initialized);
        PublishChange(previous.WaveNo, current.WaveNo, nameof(WaveNo), previous.Initialized);
        PublishChange(previous.TaskId, current.TaskId, nameof(TaskId), previous.Initialized);
        PublishChange(previous.SkuId, current.SkuId, nameof(SkuId), previous.Initialized);
        PublishChange(previous.ResponseQuantity, current.ResponseQuantity, nameof(ResponseQuantity), previous.Initialized);
        PublishChange(previous.IsProcessing, current.IsProcessing, nameof(IsProcessing), previous.Initialized);
        PublishChange(previous.SlotProvisional, current.SlotProvisional, nameof(SlotProvisional), previous.Initialized);
        PublishChange(previous.DisplaySlotVisible, current.DisplaySlotVisible, nameof(DisplaySlotVisible), previous.Initialized);
        PublishChange(previous.DisplaySlot, current.DisplaySlot, nameof(DisplaySlot), previous.Initialized);
        PublishChange(previous.ShowRecentChute, current.ShowRecentChute, nameof(ShowRecentChute), previous.Initialized);
        PublishChange(previous.RecentChuteBarcode, current.RecentChuteBarcode, nameof(RecentChuteBarcode), previous.Initialized);
        PublishChange(previous.DisplayPresentation, current.DisplayPresentation, nameof(DisplayPresentation), previous.Initialized);
        PublishChange(previous.SuccessIdentity, current.SuccessIdentity, nameof(SuccessIdentity), previous.Initialized);
        PublishChange(previous.DestinationIdentity, current.DestinationIdentity, nameof(DestinationIdentity), previous.Initialized);
        PublishChange(previous.DisplaySlotLabel, current.DisplaySlotLabel, nameof(DisplaySlotLabel), previous.Initialized);
        PublishChange(previous.ContinuityNotice, current.ContinuityNotice, nameof(ContinuityNotice), previous.Initialized);
        PublishChange(previous.ShowCenteredState, current.ShowCenteredState, nameof(ShowCenteredState), previous.Initialized);
        PublishChange(previous.CenteredAttention, current.CenteredAttention, nameof(CenteredAttention), previous.Initialized);
        PublishChange(previous.CenteredRcsRejection, current.CenteredRcsRejection, nameof(CenteredRcsRejection), previous.Initialized);
        PublishChange(previous.CenteredStateTitle, current.CenteredStateTitle, nameof(CenteredStateTitle), previous.Initialized);
        PublishChange(previous.ShowsWaitingToLoad, current.ShowsWaitingToLoad, nameof(ShowsWaitingToLoad), previous.Initialized);
        PublishChange(previous.CenteredStateForegroundKey, current.CenteredStateForegroundKey, nameof(CenteredStateForegroundKey), previous.Initialized);
        PublishChange(previous.ShowRcsGuidance, current.ShowRcsGuidance, nameof(ShowRcsGuidance), previous.Initialized);
        PublishChange(previous.RcsGuidanceTitle, current.RcsGuidanceTitle, nameof(RcsGuidanceTitle), previous.Initialized);
        PublishChange(previous.RcsGuidanceSummary, current.RcsGuidanceSummary, nameof(RcsGuidanceSummary), previous.Initialized);
        PublishChange(previous.RcsGuidanceBarcode, current.RcsGuidanceBarcode, nameof(RcsGuidanceBarcode), previous.Initialized);
        PublishChange(previous.RcsGuidanceBarcodeSuffix, current.RcsGuidanceBarcodeSuffix, nameof(RcsGuidanceBarcodeSuffix), previous.Initialized);
        PublishChange(previous.RcsGuidanceSecondStep, current.RcsGuidanceSecondStep, nameof(RcsGuidanceSecondStep), previous.Initialized);
        PublishChange(previous.CenteredStateReason, current.CenteredStateReason, nameof(CenteredStateReason), previous.Initialized);
        PublishChange(previous.CenteredStateInstruction, current.CenteredStateInstruction, nameof(CenteredStateInstruction), previous.Initialized);
        PublishChange(previous.CenteredStateFullInstruction, current.CenteredStateFullInstruction, nameof(CenteredStateFullInstruction), previous.Initialized);
        PublishChange(previous.DisplayStatus, current.DisplayStatus, nameof(DisplayStatus), previous.Initialized);
        PublishChange(previous.DisplayAttentionReason, current.DisplayAttentionReason, nameof(DisplayAttentionReason), previous.Initialized);
        PublishChange(previous.DisplayNextStep, current.DisplayNextStep, nameof(DisplayNextStep), previous.Initialized);
        PublishChange(previous.ShowConfirmedTask, current.ShowConfirmedTask, nameof(ShowConfirmedTask), previous.Initialized);
        PublishChange(previous.DisplaySlotFontSize, current.DisplaySlotFontSize, nameof(DisplaySlotFontSize), previous.Initialized);
        PublishChange(previous.CameraReadFeedback, current.CameraReadFeedback, nameof(CameraReadFeedback), previous.Initialized);
        PublishChange(previous.ReadFeedbackIdentity, current.ReadFeedbackIdentity, nameof(ReadFeedbackIdentity), previous.Initialized);
        PublishChange(previous.ReadFeedbackKey, current.ReadFeedbackKey, nameof(ReadFeedbackKey), previous.Initialized);
        PublishChange(previous.RejectionIdentity, current.RejectionIdentity, nameof(RejectionIdentity), previous.Initialized);
    }

    SlotView lastSlotView;
    readonly struct SlotView(SupplyStationPositionViewModel source)
    {
        public readonly bool Initialized = true;
        public readonly SmArrivalSnapshot? Arrival = source.Arrival;
        public readonly bool SupplyEnabled = source.SupplyEnabled;
        public readonly bool SupplyInactive = source.SupplyInactive;
        public readonly bool SupplyDisabling = source.SupplyDisabling;
        public readonly bool SupplyDisabled = source.SupplyDisabled;
        public readonly bool SupplyConfigured = source.SupplyConfigured;
        public readonly bool CanChangeSupply = source.CanChangeSupply;
        public readonly bool CanConfirmPlacementRemoval = source.CanConfirmPlacementRemoval;
        public readonly bool ShowConfirmedPlacementRemoval = source.ShowConfirmedPlacementRemoval;
        public readonly string DisableLabel = source.DisableLabel;
        public readonly string EnableLabel = source.EnableLabel;
        public readonly string SupplyNotice = source.SupplyNotice;
        public readonly string SupplyStateText = source.SupplyStateText;
        public readonly string Barcode = source.Barcode;
        public readonly bool HasCurrentInput = source.HasCurrentInput;
        public readonly string BarcodePlaceholder = source.BarcodePlaceholder;
        public readonly string? BarcodeObservationKey = source.BarcodeObservationKey;
        public readonly bool CanViewCurrentPicture = source.CanViewCurrentPicture;
        public readonly bool CanViewWorkDetails = source.CanViewWorkDetails;
        public readonly string PictureUnavailableReason = source.PictureUnavailableReason;
        public readonly bool CurrentTaskAvailable = source.CurrentTaskAvailable;
        public readonly bool SlotAvailable = source.SlotAvailable;
        public readonly string Slot = source.Slot;
        public readonly string WaveNo = source.WaveNo;
        public readonly string TaskId = source.TaskId;
        public readonly string SkuId = source.SkuId;
        public readonly string ResponseQuantity = source.ResponseQuantity;
        public readonly bool IsProcessing = source.IsProcessing;
        public readonly bool SlotProvisional = source.SlotProvisional;
        public readonly bool DisplaySlotVisible = source.DisplaySlotVisible;
        public readonly string DisplaySlot = source.DisplaySlot;
        public readonly bool ShowRecentChute = source.ShowRecentChute;
        public readonly string RecentChuteBarcode = source.RecentChuteBarcode;
        public readonly ParcelStatusPresentation DisplayPresentation = source.DisplayPresentation;
        public readonly string? SuccessIdentity = source.SuccessIdentity;
        public readonly DestinationKey? DestinationIdentity = source.DestinationIdentity;
        public readonly string DisplaySlotLabel = source.DisplaySlotLabel;
        public readonly string ContinuityNotice = source.ContinuityNotice;
        public readonly bool ShowCenteredState = source.ShowCenteredState;
        public readonly bool CenteredAttention = source.CenteredAttention;
        public readonly bool CenteredRcsRejection = source.CenteredRcsRejection;
        public readonly string CenteredStateTitle = source.CenteredStateTitle;
        public readonly bool ShowsWaitingToLoad = source.ShowsWaitingToLoad;
        public readonly string CenteredStateForegroundKey = source.CenteredStateForegroundKey;
        public readonly bool ShowRcsGuidance = source.ShowRcsGuidance;
        public readonly string RcsGuidanceTitle = source.RcsGuidanceTitle;
        public readonly string RcsGuidanceSummary = source.RcsGuidanceSummary;
        public readonly string RcsGuidanceBarcode = source.RcsGuidanceBarcode;
        public readonly string RcsGuidanceBarcodeSuffix = source.RcsGuidanceBarcodeSuffix;
        public readonly string RcsGuidanceSecondStep = source.RcsGuidanceSecondStep;
        public readonly string CenteredStateReason = source.CenteredStateReason;
        public readonly string CenteredStateInstruction = source.CenteredStateInstruction;
        public readonly string CenteredStateFullInstruction = source.CenteredStateFullInstruction;
        public readonly string DisplayStatus = source.DisplayStatus;
        public readonly string DisplayAttentionReason = source.DisplayAttentionReason;
        public readonly string DisplayNextStep = source.DisplayNextStep;
        public readonly bool ShowConfirmedTask = source.ShowConfirmedTask;
        public readonly double DisplaySlotFontSize = source.DisplaySlotFontSize;
        public readonly string CameraReadFeedback = source.CameraReadFeedback;
        public readonly string? ReadFeedbackIdentity = source.ReadFeedbackIdentity;
        public readonly string? ReadFeedbackKey = source.ReadFeedbackKey;
        public readonly string? RejectionIdentity = source.RejectionIdentity;
    }


}
