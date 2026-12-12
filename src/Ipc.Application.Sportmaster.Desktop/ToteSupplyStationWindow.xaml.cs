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
    string? noticeKey;
    bool editingContainer, userSelectedLaneWithoutTote, updatingInputs;
    const uint RapidPlanInputMs = 35, PlanTerminatorGapMs = 100, PlanBurstGapMs = 250;
    int? lastPlanCharacterAt, discardedPlanInputAt;

    internal bool ContainerLocked => tote.ContainerCode.Length != 0 && !editingContainer;
    internal bool MatchesContainer(string code) => tote.ContainerCode.Length != 0 &&
        string.Equals(tote.ContainerCode, code.Trim(), StringComparison.OrdinalIgnoreCase);
    bool ContainerHasScans => tote.ContainerCode.Length != 0 &&
        (tote.LeftHistory.Count != 0 || tote.RightHistory.Count != 0);

    internal ToteStationLaneControl Left { get; }
    internal ToteStationLaneControl Right { get; }

    internal ToteSupplyStationWindow(SupplyStationWindow host, IToteSessionController tote)
    {
        this.host = host;
        this.tote = tote;
        InitializeComponent();
        DataContext = host.ViewModel;
        Left = new(host, host.ViewModel.Left) { Margin = new(0, 0, 4, 0) };
        Right = new(host, host.ViewModel.Right) { Margin = new(4, 0, 0, 0) };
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
            var rapid = IsRecentPlanInput(args.Timestamp, RapidPlanInputMs);
            lastPlanCharacterAt = null;
            if (updatingInputs || discardedPlanInputAt is not null) return;
            if (rapid)
            {
                DiscardPlanScan(args.Timestamp);
                return;
            }
            if (ReferenceEquals(args.NewFocus, ContainerInput)) return;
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
        DataObject.AddPastingHandler(PlanInput, (_, args) =>
        {
            if (IsDiscardingPlanScan(Environment.TickCount))
            {
                args.CancelCommand();
                return;
            }
            lastPlanCharacterAt = null;
            var text = args.SourceDataObject.GetData(DataFormats.UnicodeText) as string;
            if (text is { Length: > 0 } && IsValidPlanText(text)) return;
            args.CancelCommand();
            RejectInputs("Tote.InvalidPlan");
        });
        Loaded += (_, _) => Refresh();
    }

    internal void Refresh()
    {
        if (host.ViewModel.Fresh)
            UiAsyncGuard.Run(async () => { await tote.RefreshAsync(); Render(); }, _ => ShowNotice("Tote.EndFailed"));
        else Render();
    }

    void Render()
    {
        if (!IsVisible) return;
        UpdateContainerEditor();
        var assigned = tote.DispatchedCount;
        var plan = tote.PlannedCount;
        CountText.Text = plan is { } target ? UiText.Format("Tote.Progress", assigned, target) : UiText.Format("Tote.AssignedCount", assigned);
        ToteProgress.Maximum = plan ?? 1;
        ToteProgress.Value = plan is { } total ? Math.Min(total, assigned) : 0;
        ToteProgress.Visibility = plan is null ? Visibility.Collapsed : Visibility.Visible;
        SessionFeedback.Text = noticeKey is null ? "" : UiText.Get(noticeKey);
        Left.Refresh(tote.LeftHistory);
        Right.Refresh(tote.RightHistory);
    }

    internal void FocusPreferredInput()
    {
        if (editingContainer || tote.ContainerCode.Length == 0 && !userSelectedLaneWithoutTote)
            ContainerInput.Focus();
        else host.FocusToteLane();
    }

    internal void ChooseLane()
    {
        if (tote.ContainerCode.Length == 0) userSelectedLaneWithoutTote = true;
    }

    internal bool EditorHasFocus => ContainerInput.IsKeyboardFocused || PlanInput.IsKeyboardFocused;

    internal bool FilterPlanKey(Key key, int at)
    {
        if (key is Key.Enter or Key.Tab or Key.Escape)
        {
            if (discardedPlanInputAt is not null)
            {
                discardedPlanInputAt = null;
                return true;
            }
            if (PlanInput.IsKeyboardFocused && key != Key.Escape && IsRecentPlanInput(at, PlanTerminatorGapMs))
            {
                DiscardPlanScan(at);
                host.FocusToteLane();
                discardedPlanInputAt = null;
                return true;
            }
        }
        if (PlanInput.IsKeyboardFocused && key is (Key.Back or Key.Delete or Key.Left or Key.Right or Key.Home or Key.End))
            lastPlanCharacterAt = null;
        return false;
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
            lastPlanCharacterAt = null;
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

    internal bool FilterPlanText(string text, int at)
    {
        if (text.Length == 0) return false;
        if (IsDiscardingPlanScan(at))
        {
            discardedPlanInputAt = at;
            return true;
        }
        if (!PlanInput.IsKeyboardFocused) return false;
        if (IsValidPlanText(text) && !IsRecentPlanInput(at, RapidPlanInputMs))
        {
            lastPlanCharacterAt = at;
            return false;
        }
        DiscardPlanScan(at);
        host.FocusToteLane();
        return true;
    }

    bool IsValidPlanText(string text) => text.All(c => c is >= '0' and <= '9') &&
        PlanInput.Text.Length - PlanInput.SelectionLength + text.Length <= PlanInput.MaxLength;

    bool IsRecentPlanInput(int at, uint maximumMs) => lastPlanCharacterAt is { } last && WithinPlanInputGap(at, last, maximumMs);

    // Use native message time for consecutive keys, including the tail after a focus change.
    static bool WithinPlanInputGap(int at, int last, uint maximumMs) => unchecked((uint)(at - last)) <= maximumMs;

    bool IsDiscardingPlanScan(int at)
    {
        if (discardedPlanInputAt is not { } last) return false;
        if (WithinPlanInputGap(at, last, PlanBurstGapMs)) return true;
        discardedPlanInputAt = null;
        return false;
    }

    void DiscardPlanScan(int at)
    {
        discardedPlanInputAt = at;
        RejectInputs("Tote.PlanScanDiscarded");
    }

    internal bool CommitInputs()
    {
        if (finishing) return false;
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

    bool finishing;
    void EndSupply_Click(object sender, RoutedEventArgs args)
    {
        if (finishing || !CommitInputs()) return;
        UiAsyncGuard.Run(async () =>
        {
            finishing = true;
            try { await FinishAsync(); }
            finally { finishing = false; }
        }, _ => ShowNotice("Tote.EndFailed"));
    }

    async Task FinishAsync()
    {
        await tote.ReconcileAsync();
        Render();
        if (tote.HasShortage && new ToteEndSupplyConfirmWindow(tote) { Owner = host }.ShowDialog() != true)
        {
            host.FocusToteLane();
            return;
        }
        try { await tote.FinishAsync(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            System.Diagnostics.Trace.TraceError("ToteSessionEnded: {0}", DiagnosticText.Protect(error.Message));
            ShowNotice("Tote.EndFailed");
            return;
        }
        userSelectedLaneWithoutTote = false;
        RestoreInputs();
        Left.ResetHistory();
        Right.ResetHistory();
        ShowNotice("Tote.Ended");
        Refresh();
        FocusPreferredInput();
    }
}
