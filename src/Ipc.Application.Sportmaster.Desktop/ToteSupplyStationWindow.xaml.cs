using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Ipc.Platform;

namespace Ipc.Application.Sportmaster.Desktop;

// A work surface in the existing window. The host owns device connections,
// settings/exit dialogs, sound, keyboard capture, and the publication stream.
public partial class ToteSupplyStationWindow : UserControl
{
    readonly SupplyStationWindow host;
    readonly IToteSessionController tote;
    readonly ToteStationLaneControl leftLane, rightLane;
    string? noticeKey;
    bool editingContainer, userSelectedLaneWithoutTote, updatingInputs;
    bool discardPlanScan;
    int? lastPlanCharacter;
    int fastPlanGaps;

    internal bool ContainerLocked => tote.ContainerCode.Length != 0 && !editingContainer;
    internal bool MatchesContainer(string code) => tote.ContainerCode.Length != 0 &&
        string.Equals(tote.ContainerCode, code.Trim(), StringComparison.OrdinalIgnoreCase);
    bool ContainerHasScans => tote.LeftHistory.Count != 0 || tote.RightHistory.Count != 0;

    internal SupplyStationPosition Left { get; }
    internal SupplyStationPosition Right { get; }

    internal ToteSupplyStationWindow(SupplyStationWindow host, IToteSessionController tote)
    {
        this.host = host;
        this.tote = tote;
        InitializeComponent();
        DataContext = host.ViewModel;
        leftLane = new(host, host.ViewModel.Left);
        rightLane = new(host, host.ViewModel.Right);
        Left = new(leftLane) { DataContext = host.ViewModel.Left, Margin = new(0, 0, 4, 0) };
        Right = new(rightLane) { DataContext = host.ViewModel.Right, Margin = new(4, 0, 0, 0) };
        Grid.SetColumn(Right, 1);
        Lanes.Children.Add(Left);
        Lanes.Children.Add(Right);
        RestoreInputs();
        ContainerInput.LostKeyboardFocus += (_, args) =>
        {
            if (updatingInputs || ContainerLocked) return;
            if (!editingContainer) CommitInputs();
            else if (!ReferenceEquals(args.NewFocus, PlanInput)) RestoreInputs();
        };
        PlanInput.LostKeyboardFocus += (_, args) =>
        {
            lastPlanCharacter = null; fastPlanGaps = 0;
            if (updatingInputs || discardPlanScan || ReferenceEquals(args.NewFocus, ContainerInput)) return;
            if (editingContainer) RestoreInputs();
            else CommitInputs();
        };
        DataObject.AddPastingHandler(ContainerInput, (_, args) =>
        {
            var text = args.SourceDataObject.GetData(DataFormats.UnicodeText) as string;
            if (text is not null && !text.Any(char.IsControl) &&
                ContainerInput.Text.Length - ContainerInput.SelectionLength + text.Length <= ContainerInput.MaxLength) return;
            args.CancelCommand();
            RejectInputs("Tote.InvalidCode");
        });
        ContainerInput.PreviewTextInput += (_, args) =>
        {
            if (!args.Text.Any(char.IsControl) &&
                ContainerInput.Text.Length - ContainerInput.SelectionLength + args.Text.Length <= ContainerInput.MaxLength) return;
            args.Handled = true;
            RejectInputs("Tote.InvalidCode");
        };
        PlanInput.PreviewTextInput += (_, args) =>
        {
            if (AcceptPlanInput(args.Text, host.TakeBarcodeKeyTimestamp())) return;
            args.Handled = true;
        };
        DataObject.AddPastingHandler(PlanInput, (_, args) =>
        {
            var text = args.SourceDataObject.GetData(DataFormats.UnicodeText) as string;
            if (AcceptPlanInput(text ?? "", null)) return;
            args.CancelCommand();
        });
        Loaded += (_, _) => Refresh();
    }

    internal void Refresh()
    {
        if (host.ViewModel is { Fresh: true, Snapshot: { } snapshot }) tote.Observe(snapshot.Operations);
        if (!IsVisible) return;
        UpdateContainerEditor();
        var assigned = tote.DispatchedCount;
        var plan = tote.PlannedCount;
        CountText.Text = plan is { } target ? UiText.Format("Tote.Progress", assigned, target) : UiText.Format("Tote.AssignedCount", assigned);
        ToteProgress.Maximum = plan ?? 1;
        ToteProgress.Value = plan is { } total ? Math.Min(total, assigned) : 0;
        ToteProgress.Visibility = plan is null ? Visibility.Collapsed : Visibility.Visible;
        SessionFeedback.Text = noticeKey is null ? "" : UiText.Get(noticeKey);
        leftLane.Refresh(tote.LeftHistory);
        rightLane.Refresh(tote.RightHistory);
    }

    internal void FocusPreferredInput()
    {
        if (editingContainer || tote.ContainerCode.Length == 0 && !userSelectedLaneWithoutTote)
            ContainerInput.Focus();
        else host.FocusToteLane();
    }

    internal void ChooseLane()
    {
        discardPlanScan = false;
        if (tote.ContainerCode.Length == 0) userSelectedLaneWithoutTote = true;
    }

    internal bool DiscardPlanText => discardPlanScan;
    internal bool EditorHasFocus => ContainerInput.IsKeyboardFocused || PlanInput.IsKeyboardFocused;

    internal bool ConsumePlanEnd(Key key)
    {
        if (!discardPlanScan || key is not (Key.Enter or Key.Escape)) return false;
        discardPlanScan = false;
        return true;
    }

    internal bool EditActiveContainer()
    {
        if (!ContainerLocked) return false;
        if (ContainerHasScans) { ShowNotice("Tote.FinishBeforeChanging"); return true; }
        if (PlanInput.IsKeyboardFocused && !CommitInputs()) return true;
        editingContainer = true;
        UpdateContainerEditor();
        ContainerInput.Focus();
        ContainerInput.SelectAll();
        return true;
    }

    void EditContainer_Click(object sender, RoutedEventArgs args) => EditActiveContainer();

    void UpdateContainerEditor()
    {
        var locked = ContainerLocked;
        ContainerInput.IsReadOnly = locked;
        ContainerInput.IsTabStop = ContainerInput.Focusable = !locked;
        if (locked) ContainerInput.SetResourceReference(BackgroundProperty, "Soft");
        else ContainerInput.ClearValue(BackgroundProperty);
        EditContainer.Visibility = locked ? Visibility.Visible : Visibility.Collapsed;
        EditContainer.IsEnabled = !ContainerHasScans;
        EditContainer.SetResourceReference(ToolTipProperty, ContainerHasScans ? "Tote.FinishBeforeChanging" : "Tote.EditContainerHelp");
    }

    void RestoreInputs()
    {
        updatingInputs = true;
        try
        {
            ContainerInput.Text = tote.ContainerCode;
            PlanInput.Text = tote.PlannedCount?.ToString(CultureInfo.InvariantCulture) ?? "";
            editingContainer = false;
            lastPlanCharacter = null; fastPlanGaps = 0;
            UpdateContainerEditor();
        }
        finally { updatingInputs = false; }
    }

    bool RejectInputs(string key)
    {
        ShowNotice(key);
        RestoreInputs();
        return false;
    }

    internal bool AcceptPlanInput(string text, int? timestamp)
    {
        if (text.Length == 0 || text.Any(c => c is < '0' or > '9'))
        {
            RejectInputs("Tote.InvalidPlan");
            return false;
        }
        if (timestamp is { } at && text.Length == 1)
        {
            fastPlanGaps = lastPlanCharacter is { } previous && unchecked((uint)(at - previous)) <= 35
                ? fastPlanGaps + 1 : 0;
            lastPlanCharacter = at;
        }
        else { lastPlanCharacter = null; fastPlanGaps = 0; }
        if (fastPlanGaps < 4 && PlanInput.Text.Length - PlanInput.SelectionLength + text.Length <= PlanInput.MaxLength) return true;

        // Keep discarding the burst after moving focus, through its terminating Enter.
        // An explicit lane choice is also a safe delimiter for scanners without Enter.
        discardPlanScan = true;
        RejectInputs("Tote.PlanScanDiscarded");
        host.FocusToteLane();
        return false;
    }

    internal bool CommitInputs()
    {
        var plan = PlanInput.Text;
        int? count = null;
        if (plan.Length != 0)
        {
            if (plan.Length > 4 || plan.Any(c => c is < '0' or > '9') ||
                !int.TryParse(plan, NumberStyles.None, CultureInfo.InvariantCulture, out var value) || value is < 1 or > 9999)
                return RejectInputs("Tote.InvalidPlan");
            count = value;
        }
        var code = ContainerInput.Text.Trim();
        if (ContainerLocked && code != tote.ContainerCode)
            return RejectInputs(ContainerHasScans ? "Tote.FinishBeforeChanging" : "Tote.ContainerLocked");
        try { tote.ContainerCode = code; }
        catch (ArgumentException) { return RejectInputs("Tote.InvalidCode"); }
        catch (InvalidOperationException) { return RejectInputs("Tote.FinishBeforeChanging"); }
        tote.PlannedCount = count;
        RestoreInputs();
        ShowNotice(null);
        Refresh();
        return true;
    }

    void ShowNotice(string? key)
    {
        noticeKey = key;
        SessionFeedback.Text = key is null ? "" : UiText.Get(key);
    }

    void ToteInput_KeyDown(object sender, KeyEventArgs args)
    {
        if (args.Key == Key.Tab && Keyboard.Modifiers == ModifierKeys.None && sender == ContainerInput && !ContainerLocked)
        {
            args.Handled = true;
            PlanInput.Focus();
            return;
        }
        if (args.Key == Key.Escape)
        {
            args.Handled = true;
            RestoreInputs();
            ShowNotice(null);
            host.FocusToteLane();
            return;
        }
        if (args.Key != Key.Enter) return;
        args.Handled = true;
        if (!args.IsRepeat && CommitInputs()) host.FocusToteLane();
    }

    void EndSupply_Click(object sender, RoutedEventArgs args)
    {
        if (!CommitInputs()) return;
        Refresh();
        if (tote.HasShortage && new ToteEndSupplyConfirmWindow(tote) { Owner = host }.ShowDialog() != true)
        {
            host.FocusToteLane();
            return;
        }
        try { tote.ResetSession(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            System.Diagnostics.Trace.TraceError("ToteSessionEnded: {0}", DiagnosticText.Protect(error.Message));
            ShowNotice("Tote.EndFailed");
            return;
        }
        userSelectedLaneWithoutTote = false;
        discardPlanScan = false;
        RestoreInputs();
        leftLane.ResetHistory();
        rightLane.ResetHistory();
        ShowNotice("Tote.Ended");
        Refresh();
        FocusPreferredInput();
    }
}
