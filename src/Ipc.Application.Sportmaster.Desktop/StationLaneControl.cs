using Ipc.Presentation.Wpf;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using Ipc.Application.Contracts;

namespace Ipc.Application.Sportmaster.Desktop;

public abstract partial class StationLaneControl : UserControl
{
    TextBox barcodeEntry = null!;
    Button submitBarcode = null!, rebaseInput = null!, currentBarcode = null!;
    TextBlock inputFeedback = null!;
    LaneBarcodeInputController input = null!;
    bool toteLayout;

    protected void InitializeLaneInput(TextBox entry, Button submit, Button rebase, Button picture, TextBlock feedback, bool isTote = false)
    {
        barcodeEntry = entry; submitBarcode = submit; rebaseInput = rebase; currentBarcode = picture; inputFeedback = feedback;
        toteLayout = isTote;
        input = new(code => Host?.IsActiveToteCode(code) == true);
        InitializeCompositionFeedback();
        PreviewMouseLeftButtonDown += (_, e) =>
        {
            if (DataContext is not SupplyStationPositionViewModel p) return;
            p.SetInputFocused(true);
            // Buttons and selectable values keep their native mouse behaviour.
            // The rest of the card immediately becomes a barcode input surface.
            for (var source = e.OriginalSource as DependencyObject; source is not null && source != this;
                source = source is Visual ? VisualTreeHelper.GetParent(source) : LogicalTreeHelper.GetParent(source))
                if (source is ButtonBase or TextBoxBase or ComboBox or ScrollBar) return;
            FocusBarcodeInput();
            // ScrollViewer's default mouse handling would otherwise take focus
            // back from the barcode editor after this preview event.
            e.Handled = true;
        };
        IsKeyboardFocusWithinChanged += (_, _) =>
        {
            if (DataContext is SupplyStationPositionViewModel p) p.SetInputFocused(IsKeyboardFocusWithin);
        };
        DataContextChanged += (_, e) =>
        {
            ResetCompositionFeedback();
            input.ResetPdaDetection();
            if (e.OldValue is INotifyPropertyChanged old) old.PropertyChanged -= PositionChanged;
            if (e.NewValue is INotifyPropertyChanged current) current.PropertyChanged += PositionChanged;
            RefreshBarcodeDisplay(); RefreshSubmitAvailability();
        };
        Loaded += (_, _) => RefreshSubmitAvailability();
        Unloaded += (_, _) => { if (DataContext is SupplyStationPositionViewModel p) p.SetInputFocused(false); };
        barcodeEntry.LostKeyboardFocus += (_, _) => input.ResetPdaDetection();
        barcodeEntry.PreviewMouseDown += (_, _) => input.ResetPdaDetection();
        DataObject.AddPastingHandler(barcodeEntry, (_, e) =>
        {
            input.ResetPdaDetection();
            PrepareResultReplacement();
            var value = e.SourceDataObject.GetData(DataFormats.UnicodeText) as string;
            if (input.InputLocked || !LaneBarcodeInputController.AcceptsInsertion(barcodeEntry.Text.Length, barcodeEntry.SelectionLength, value))
            { e.CancelCommand(); input.RejectInsertion(); showingDraftNotice = false; RefreshSubmitAvailability(); inputFeedback.Text = UiText.Get("Tote.InvalidPaste"); }
        });
        if (toteLayout)
            PreviewKeyDown += (_, args) =>
            {
                if (args.Key == Key.Escape && IsBarcodeInputFocused) args.Handled = ClearToteDraft();
            };
    }

    internal bool ClearToteDraft()
    {
        if (!toteLayout || !input.IsEditing) return false;
        ClearInput_Click(this, new RoutedEventArgs());
        return true;
    }

    bool updatingDisplay, showingDraftNotice;

    void PositionChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SupplyStationPositionViewModel.Arrival) &&
            DataContext is SupplyStationPositionViewModel current && input.PlacementChanged(current.Arrival?.Generation, current.Arrival?.PlacementBoundary))
        {
            rebaseInput.Visibility = Visibility.Visible;
            inputFeedback.Text = UiText.Get("Tote.VehicleChanged");
        }
        if (e.PropertyName is nameof(SupplyStationPositionViewModel.ShowCenteredState) or nameof(SupplyStationPositionViewModel.CenteredAttention)) RefreshDraftNoticeVisibility();
        if (e.PropertyName == nameof(SupplyStationPositionViewModel.SupplyEnabled))
        {
            if (DataContext is not SupplyStationPositionViewModel { SupplyEnabled: true }) input.ResetPdaDetection();
            RefreshSubmitAvailability();
            Host?.RefreshEnabledPositionFocus();
        }
        if (e.PropertyName == nameof(SupplyStationPositionViewModel.CanSubmitBarcode)) RefreshSubmitAvailability();
        if (e.PropertyName is nameof(SupplyStationPositionViewModel.CanViewCurrentPicture) or nameof(SupplyStationPositionViewModel.PictureUnavailableReason)) RefreshPictureAvailability();
        if (e.PropertyName is nameof(SupplyStationPositionViewModel.SuccessIdentity) or nameof(SupplyStationPositionViewModel.ReadFeedbackKey) or nameof(SupplyStationPositionViewModel.RejectionIdentity) or nameof(SupplyStationPositionViewModel.ShowConfirmedTask)) ObservePresentation();
        if (e.PropertyName is nameof(SupplyStationPositionViewModel.Barcode) or nameof(SupplyStationPositionViewModel.HasCurrentInput) or nameof(SupplyStationPositionViewModel.BarcodeObservationKey))
        {
            RefreshBarcodeDisplay();
            if (input.IsEditing && showingDraftNotice) inputFeedback.Text = DraftNotice;
            RefreshDraftNoticeVisibility();
        }
    }
    void RefreshBarcodeDisplay()
    {
        if (input.IsEditing || input.InputLocked) return;
        if (input.RetainsTerminalText)
        {
            var position = DataContext as SupplyStationPositionViewModel;
            if (input.RetainDisplayedText(position?.BarcodeObservationKey, position is not null)) return;
            rebaseInput.Visibility = Visibility.Collapsed;
        }
        var value = DataContext is SupplyStationPositionViewModel { HasCurrentInput: true } p ? p.Barcode : "";
        if (barcodeEntry.Text != value)
        {
            updatingDisplay = true;
            try { barcodeEntry.Text = value; }
            finally { updatingDisplay = false; }
        }
        PrepareResultReplacement();
        RefreshPictureAvailability();
    }
    // A displayed result is replaced by the first character or paste. A draft
    // keeps ordinary WPF editing and selection.
    void PrepareResultReplacement()
    {
        if (input.PrepareResultReplacement()) barcodeEntry.SelectAll();
    }

    internal void FocusBarcodeInput()
    {
        if (!IsVisible || !IsEnabled || DataContext is not SupplyStationPositionViewModel { SupplyEnabled: true }) return;
        barcodeEntry.Focus(); PrepareResultReplacement();
    }
    internal bool IsBarcodeInputFocused => barcodeEntry.IsKeyboardFocused;
    internal void ReceiveScannerText(string text, int? timestamp)
    {
        FocusBarcodeInput();
        if (input.InputLocked || barcodeEntry.IsReadOnly) return;
        if (!LaneBarcodeInputController.AcceptsInsertion(barcodeEntry.Text.Length, barcodeEntry.SelectionLength, text))
        { input.RejectInsertion(); inputFeedback.Text = UiText.Get("Work.BarcodeTooLong"); RefreshSubmitAvailability(); return; }
        ExpectKeyboardText(text, timestamp);
        var caret = barcodeEntry.SelectionStart + text.Length;
        barcodeEntry.SelectedText = text;
        barcodeEntry.Select(caret, 0);
    }
    protected void Entry_GotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        PrepareResultReplacement();
        if (DataContext is SupplyStationPositionViewModel p) p.SetInputFocused(true);
    }
    void RefreshSubmitAvailability()
    {
        if (submitBarcode is null) return;
        var available = DataContext is SupplyStationPositionViewModel p && p.CanSubmitBarcode;
        barcodeEntry.IsReadOnly = input.InputLocked || DataContext is not SupplyStationPositionViewModel { SupplyEnabled: true };
        barcodeEntry.IsTabStop = DataContext is SupplyStationPositionViewModel { SupplyEnabled: true };
        if (input.PendingRequest is not null) available = Host?.ViewModel is { CanUseWorkspace: true, CanStartOperation: true };
        submitBarcode.IsEnabled = !input.IsSubmitting && available && (input.PendingRequest is not null || input.IsEditing && !input.Overflow && barcodeEntry.Text.Length > 0);
        RefreshPictureAvailability();
        RefreshDraftNoticeVisibility();
    }
    void RefreshDraftNoticeVisibility()
    {
        if (inputFeedback is null) return;
        if (showingDraftNotice && inputFeedback.Text == DraftNotice &&
            DataContext is SupplyStationPositionViewModel { ShowCenteredState: true, CenteredAttention: false })
            inputFeedback.Visibility = Visibility.Collapsed;
        else inputFeedback.ClearValue(VisibilityProperty);
    }
    void RefreshPictureAvailability()
    {
        if (currentBarcode is null || DataContext is not SupplyStationPositionViewModel position) return;
        var reason = input.IsEditing ? "Editing" : input.RetainsTerminalText ? "ManualTextRetained" :
            input.InputLocked ? "ManualSubmissionPending" : position.PictureUnavailableReason;
        currentBarcode.IsEnabled = reason == "Available";
        if (Host?.ViewModel is { Snapshot: { } snapshot } vm && vm.Application is Ipc.Application.Contracts.IParcelPresentationDiagnostics diagnostics)
            diagnostics.ReportPicturePresentation(new(snapshot.RuntimeId, position.PositionId, snapshot.Revision,
                position.Input?.Observation.Id, position.ReadFeedbackIdentity, position.CurrentPictureQuery?.ObservationId,
                currentBarcode.IsEnabled, reason));
    }
    LaneBarcodeInputController.InputBasis? CurrentBasis()
    {
        if (Host?.ViewModel is not { Fresh: true, Snapshot: { } snapshot } || DataContext is not SupplyStationPositionViewModel p) return null;
        return new(snapshot.RuntimeId, snapshot.Configuration.Revision, p.Input?.Observation.Id, p.Operation?.Id, p.CurrentRound?.Id, p.Arrival?.Generation, p.Arrival?.PlacementBoundary);
    }
    string DraftNotice => DataContext is SupplyStationPositionViewModel { HasCurrentInput: true } p
        ? p.ShowConfirmedTask ? UiText.Format("Work.InputDraftChute", p.Barcode) : UiText.Format("Work.InputDraftCurrentRead", p.Barcode.Length == 0 ? UiText.Get("Work.InputDraftInvalidRead") : p.Barcode)
        : UiText.Get("Work.InputDraft");
    protected void InputChanged(object sender, TextChangedEventArgs e)
    {
        if (barcodeEntry is null || updatingDisplay || input.InputLocked) return;
        input.ChangeText(barcodeEntry.Text, input.Basis is null ? CurrentBasis() : null);
        rebaseInput.Visibility = Visibility.Collapsed;
        showingDraftNotice = input.IsEditing;
        inputFeedback.Text = input.IsEditing ? DraftNotice : UiText.Get("Work.InputCleared");
        if (!input.IsEditing && DataContext is SupplyStationPositionViewModel { Input.Observation.OperatorInput: null })
        {
            // Restore the current camera projection after the editor finishes clearing.
            Dispatcher.BeginInvoke(new Action(RefreshBarcodeDisplay));
        }
        RefreshSubmitAvailability();
    }
    protected void RebaseInput_Click(object sender, RoutedEventArgs e)
    {
        showingDraftNotice = false;
        if (input.InputLocked) { inputFeedback.Text = UiText.Get("Tote.ClearBlocked"); return; }
        input.Rebase(barcodeEntry.Text, CurrentBasis());
        rebaseInput.Visibility = Visibility.Collapsed; inputFeedback.Text = UiText.Get("Tote.Rebased"); barcodeEntry.Focus(); RefreshSubmitAvailability();
    }
    protected void ClearInput_Click(object sender, RoutedEventArgs e)
    {
        showingDraftNotice = false;
        if (input.InputLocked)
        {
            inputFeedback.Text = UiText.Get("Tote.ClearBlocked");
            return;
        }
        if (toteLayout && !input.IsEditing) return;
        input.ClearDraft();
        barcodeEntry.Clear();
        inputFeedback.Text = UiText.Get("Tote.ClearFeedback"); barcodeEntry.Focus(); RefreshSubmitAvailability();
    }
    protected void BarcodeEntry_KeyDown(object sender, KeyEventArgs e)
    => UiAsyncGuard.Run(async () =>
    {
        if (e.Key is Key.Back or Key.Delete or Key.Left or Key.Right or Key.Up or Key.Down or Key.Home or Key.End)
            input.ResetPdaDetection();
        if (e.Key != Key.Enter || Keyboard.Modifiers != ModifierKeys.None) return;
        e.Handled = true; if (!e.IsRepeat) await SubmitBarcodeAsync(Host?.TakeBarcodeEnterTimestamp() ?? e.Timestamp);
    }, _ => inputFeedback.Text = UiText.Get("Ops.ActionFailed"));
    protected void Entry_PreviewTextInput(object sender, TextCompositionEventArgs e)
    {
        if (input.InputLocked)
        { e.Handled = true; inputFeedback.Text = UiText.Get("Work.PreviousSubmissionBusy"); return; }
        PrepareResultReplacement();
        if (!LaneBarcodeInputController.AcceptsInsertion(barcodeEntry.Text.Length, barcodeEntry.SelectionLength, e.Text))
        { e.Handled = true; input.RejectInsertion(); showingDraftNotice = false; RefreshSubmitAvailability(); inputFeedback.Text = UiText.Get("Work.BarcodeTooLongOrInvalid"); }
        else ExpectKeyboardText(e.Text, Host?.TakeBarcodeKeyTimestamp());
    }
    void ExpectKeyboardText(string text, int? timestamp) =>
        input.ExpectKeyboardText(text, timestamp, barcodeEntry.Text.Length, barcodeEntry.SelectionStart, barcodeEntry.SelectionLength);

    protected void SubmitBarcode_Click(object sender, RoutedEventArgs e) => UiAsyncGuard.Run(() => SubmitBarcodeAsync(), _ => inputFeedback.Text = UiText.Get("Ops.ActionFailed"));
    protected void ConfirmPlacementRemoval_Click(object sender, RoutedEventArgs e)
    => UiAsyncGuard.Run(async () =>
    {
        if (DataContext is SupplyStationPositionViewModel p) await p.ConfirmPlacementRemovalAsync();
    }, _ => inputFeedback.Text = UiText.Get("Ops.ActionFailed"));
    async Task SubmitBarcodeAsync(int? enterTimestamp = null)
    {
        showingDraftNotice = false;
        RefreshDraftNoticeVisibility();
        if (input.IsSubmitting || Host is not { } host || DataContext is not SupplyStationPositionViewModel p) return;
        if (toteLayout && input.RejectActiveContainer(barcodeEntry.Text, p.BarcodeObservationKey))
        {
            inputFeedback.Text = UiText.Get("Tote.ScanIsContainer");
            PrepareResultReplacement();
            RefreshSubmitAvailability();
            return;
        }
        var vm = host.ViewModel;
        if (!vm.CanStartOperation || !vm.Fresh || vm.Application is not IParcelWorkstation service)
        { inputFeedback.Text = UiText.Get("Tote.SubmitWait"); return; }
        if (input.PendingRequest is null)
        {
            if (!p.CanSubmitBarcode) { inputFeedback.Text = UiText.Get("Tote.LaneBlocked"); RefreshSubmitAvailability(); return; }
            if (!input.IsEditing) { inputFeedback.Text = UiText.Get("Tote.OldBarcode"); return; }
            if (input.Overflow) { inputFeedback.Text = UiText.Get("Tote.IncompleteBarcode"); return; }
            if (barcodeEntry.Text.Length == 0) { inputFeedback.Text = UiText.Get("Tote.EnterFullBarcode"); return; }
            if (input.Basis is null) input.CaptureBasis(CurrentBasis());
            if (!input.MatchesPlacement(p.Arrival?.Generation, p.Arrival?.PlacementBoundary))
            {
                input.ResetPdaDetection(); rebaseInput.Visibility = Visibility.Visible;
                inputFeedback.Text = UiText.Get("Tote.VehicleRecheck");
                return;
            }
            if (input.Basis is null) { inputFeedback.Text = UiText.Get("Tote.NoInputBasis"); return; }
        }
        var request = input.BeginSubmission(p.PositionId, barcodeEntry.Text, enterTimestamp);
        barcodeEntry.IsReadOnly = true;
        submitBarcode.IsEnabled = false; rebaseInput.IsEnabled = false;
        inputFeedback.Text = UiText.Get("Tote.Submitting");
        // Submission ownership is local to this position; management Busy remains global.
        try
        {
            var receipt = await vm.ServiceAsync(() => service.SubmitParcelBarcodeAsync(request, CancellationToken.None));
            inputFeedback.Text = receipt.Status switch
            {
                "Admitted" => UiText.Get("Tote.Submitted"),
                "Rejected" => UiText.Get("Tote.Refused"),
                "Blocked" => UiText.Get("Tote.Blocked"),
                "Conflict" => UiText.Get("Tote.LaneChanged"),
                "Duplicate" => UiText.Get("Tote.Duplicate"),
                _ => SubmissionUnconfirmed
            };
            vm.ReportBarcodeFeedback(receipt, inputFeedback.Text);
            if (receipt.Status is "Admitted" or "Rejected" or "Blocked" or "Conflict" or "Duplicate")
            {
                input.CompleteSubmission(p.BarcodeObservationKey);
                PrepareResultReplacement();
                if (receipt.Status == "Conflict") rebaseInput.Visibility = Visibility.Visible;
                if (receipt.Status == "Admitted") inputFeedback.Text = "";
            }
        }
        catch (Exception)
        {
            // The Application journals the original exception and command.
            // Exception type alone cannot prove that no intent was committed.
            inputFeedback.Text = SubmissionUnconfirmed;
            vm.Message = inputFeedback.Text;
        }
        try { await vm.RefreshAsync(); }
        catch (Exception error) { vm.MarkReadFailure(UiText.Format("Work.StatusAfterSubmitFailed", error.Message)); }
        finally
        {
            input.FinishSubmission(); barcodeEntry.IsReadOnly = input.PendingRequest is not null;
            submitBarcode.SetResourceReference(ContentControl.ContentProperty,
                input.PendingRequest is not null ? "Tote.CheckSubmission" : toteLayout ? "Tote.Dispatch" : "Work.Submit");
            RefreshSubmitAvailability(); rebaseInput.IsEnabled = input.PendingRequest is null; RefreshBarcodeDisplay(); PrepareResultReplacement();
            if (toteLayout && host.IsActive && IsKeyboardFocusWithin)
                host.FocusToteLane();
        }
    }
    static string SubmissionUnconfirmed => UiText.Get("Tote.UnconfirmedSubmit");
    protected void Picture_Click(object sender, RoutedEventArgs e)
    {
        if (input.IsEditing || input.RetainsTerminalText || input.InputLocked || Host is not { } host ||
            DataContext is not SupplyStationPositionViewModel { CurrentPictureQuery: { } query } p) return;
        Ipc.Application.ParcelFlow.Desktop.ParcelPictureWindow.Open(host, host.ViewModel, query, p.Barcode);
    }
    protected SupplyStationWindow? Host => Window.GetWindow(this) as SupplyStationWindow;
    protected void Details_Click(object sender, RoutedEventArgs e)
    => UiAsyncGuard.Run(async () =>
    {
        if (Host is { } host && DataContext is SupplyStationPositionViewModel { WorkDetailsOperationId: { } operationId })
            await host.ShowDetailsAsync(operationId);
    }, _ => inputFeedback.Text = UiText.Get("Ops.ActionFailed"));
}
