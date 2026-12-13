using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using Ipc.Application.Contracts;
using Ipc.Application.ParcelFlow.Desktop;

namespace Ipc.Application.Sportmaster.Desktop;

public partial class ToteStationLaneControl : StationLaneControl
{
    readonly SupplyStationWindow host;
    readonly SupplyStationPositionViewModel lane;
    IReadOnlyList<ToteScanRecord>? shownHistory;
    string? shownLanguage;
    WcsUnpackDetails? shownUnpack;

    internal ToteStationLaneControl(SupplyStationWindow host, SupplyStationPositionViewModel lane)
    {
        this.host = host;
        this.lane = lane;
        InitializeComponent();
        InitializeLaneInput(BarcodeEntry, SubmitBarcode, RebaseInput, CurrentBarcode, InputFeedback, isTote: true);
        ScanEntry.IsKeyboardFocusWithinChanged += (_, _) =>
        {
            if (ScanEntry.IsKeyboardFocusWithin) LaneScroll.ScrollToTop();
        };
        LaneScroll.SizeChanged += (_, _) =>
        {
            if (ScanEntry.IsKeyboardFocusWithin) LaneScroll.ScrollToTop();
        };
        ScanEntry.RequestBringIntoView += (_, args) =>
        {
            if (!ScanEntry.IsKeyboardFocusWithin) return;
            args.Handled = true;
            LaneScroll.ScrollToTop();
        };
        DataContext = lane;
        PropertyChangedEventManager.AddHandler(lane, SuccessChanged, nameof(lane.SuccessIdentity));
    }

    // The confirmed chute can arrive after the history read. Match its SKU and
    // quantity to the same round immediately, keeping the unpack fallback below.
    void SuccessChanged(object? sender, PropertyChangedEventArgs args) => RefreshDestination();

    internal void Refresh(IReadOnlyList<ToteScanRecord> history)
    {
        var vm = host.ViewModel;
        var position = vm.Snapshot?.Positions?.SingleOrDefault(item => item.Id == lane.PositionId);
        var code = vm.Snapshot?.Configuration.Effective.Wcs?.Parameters.GetValueOrDefault(lane.PositionId + "-bcr-code");
        LaneName.Text = lane.Heading;
        CameraCode.Text = string.IsNullOrWhiteSpace(code) ? "" : UiText.Format("Tote.CameraCode", code);
        LastScanText.Text = UiText.Format("Tote.LastScan", lane.Input is null ? "—" : lane.ScanTime);
        var blocked = !vm.Fresh ? UiText.Get("Work.StateExpired")
            : !lane.SupplyEnabled || !lane.SupplyConfigured ? lane.SupplyNotice
            : vm.RcsEndpointInUse ? ""
            : vm.Snapshot?.Paused == true ? UiText.Get("Work.InductionPaused")
            : vm.RcsState is not (SupplyStationViewModel.RcsConnectionState.Online or SupplyStationViewModel.RcsConnectionState.Simulation) ? vm.RcsServiceStatus
            : position?.Arrival is not { Confirmed: true } ? UiText.Get("Tote.AgvBlocked")
            : !lane.CanAdmit && !lane.CanSubmitBarcode && lane.CurrentRound is null
                ? lane.DisplayAttentionReason : "";
        BlockedBanner.Visibility = blocked.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        BlockedReason.Text = blocked;
        ConfigureCameraCode.Visibility = vm.Fresh && !lane.SupplyConfigured ? Visibility.Visible : Visibility.Collapsed;
        RetryConnection.Visibility = vm.Fresh ? Visibility.Collapsed : Visibility.Visible;
        RetryConnection.IsEnabled = host.CanRetryWorkstationStatus;
        RefreshDestination();
        RefreshHistory(history);
    }

    void RefreshDestination()
    {
        // Bind the current round's actual response, even when NEED_UNPACK is
        // represented as a business rejection in the original operation.
        var operation = host.ViewModel.Fresh && lane.CurrentRound is { } active && lane.Operation?.RoundId == active.Id ? lane.Operation : null;
        var destination = operation?.Wcs is { } stage
            ? stage.Replies.LastOrDefault(reply => reply.RequestId == stage.Request.Id && reply.PayloadHash == stage.Request.PayloadHash)?.Destination
            : null;
        var unpack = destination is { Outcome: WcsDestinationOutcome.UnpackRequired } ? destination.Unpack : null;
        SkuText.Text = destination?.SkuId ?? unpack?.SkuId ?? "—";
        QuantityText.Text = destination?.Quantity ?? unpack?.ScanQty.ToString() ?? "—";
        UnpackCard.Visibility = unpack is null ? Visibility.Collapsed : Visibility.Visible;
        if (unpack is not null && unpack != shownUnpack) LaneScroll.ScrollToTop();
        TaskCard.Visibility = unpack is not null && string.IsNullOrEmpty(destination?.WaveNo) && string.IsNullOrEmpty(destination?.TaskId)
            ? Visibility.Collapsed : Visibility.Visible;
        ParcelRemoval.Visibility = unpack is null ? Visibility.Visible : Visibility.Collapsed;
        var languageChanged = shownLanguage != UiText.Language;
        if (unpack is not null && (unpack != shownUnpack || languageChanged))
        {
            ScanQuantityText.Text = UiText.Format("Tote.ScanQuantity", unpack.ScanQty);
            UnpackLines.ItemsSource = unpack.Chutes.Select(chute => UiText.Format("Tote.UnpackLine", chute.ChuteNo, chute.OrderNo, chute.Remaining)).ToArray();
        }
        RejectionMessage.Text = destination is { Outcome: WcsDestinationOutcome.Rejected, Message: { Length: > 0 } raw } ? raw : "";
        RejectionMessage.Visibility = RejectionMessage.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        shownUnpack = unpack;
    }

    void RefreshHistory(IReadOnlyList<ToteScanRecord> history)
    {
        if (!ReferenceEquals(history, shownHistory) || shownLanguage != UiText.Language)
        {
            shownHistory = history;
            ScanHistory.Header = UiText.Format("Tote.ScanHistoryCount", history.Count);
            EmptyHistory.Visibility = history.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            HistoryRows.ItemsSource = history.Select(row => new
            {
                Time = row.At.ToLocalTime().ToString("HH:mm:ss"), row.Barcode, Slot = row.Slot ?? "—",
                Status = UiText.Get(row.State switch
                {
                    ParcelState.SlotResolved => "Tote.RecordAssigned",
                    ParcelState.WcsUnknown => "Tote.RecordUnknown",
                    ParcelState.UnpackRequired => "Tote.Unpack",
                    _ => "Tote.RecordRejected"
                }),
                Tone = row.State == ParcelState.SlotResolved ? "OperatorSuccess" : row.State == ParcelState.WcsRejected ? "OperatorDanger" : "OperatorWarning"
            }).ToArray();
        }
        shownLanguage = UiText.Language;
    }

    internal void ResetHistory() => ScanHistory.IsExpanded = false;

    void Enable_Click(object sender, RoutedEventArgs args) => UiAsyncGuard.Run(() => lane.SetSupplyEnabledAsync(true), _ => host.ViewModel.Message = UiText.Get("Ops.ActionFailed"));
    void Disable_Click(object sender, RoutedEventArgs args) => UiAsyncGuard.Run(() => lane.SetSupplyEnabledAsync(false), _ => host.ViewModel.Message = UiText.Get("Ops.ActionFailed"));
    void ConfirmUnpack_Click(object sender, RoutedEventArgs args)
    => UiAsyncGuard.Run(async () =>
    {
        if (shownUnpack is not null) await lane.ConfirmPlacementRemovalAsync();
    }, _ => host.ViewModel.Message = UiText.Get("Ops.ActionFailed"));
    void CopyChute_Click(object sender, RoutedEventArgs args)
    {
        if (lane.ShowConfirmedTask) host.CopyChute(lane.DisplaySlot);
        host.FocusToteLane();
    }
    void RetryConnection_Click(object sender, RoutedEventArgs args) => UiAsyncGuard.Run(() => host.RetryWorkstationStatusAsync(), _ => host.ViewModel.Message = UiText.Get("Ops.ActionFailed"));

    void ConfigureCameraCode_Click(object sender, RoutedEventArgs args) => host.OpenStationSettings(lane.PositionId);
}
