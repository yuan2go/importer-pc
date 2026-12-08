using Ipc.Presentation.Wpf;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using Ipc.Application.Contracts;
using Ipc.Application.ParcelFlow.Desktop;

namespace Ipc.Application.Sportmaster.Desktop;

public partial class SupplyStationWindow
{
    readonly Grid workContent = new();
    IEnumerable<SupplyStationPosition> ActiveLanes => ShowingTote && toteWorkstation is { } tote
        ? [tote.Left, tote.Right] : work.Children.OfType<SupplyStationPosition>();
    bool WorkInputHasFocus => ShowingTote ? ActiveLanes.Any(lane => lane.IsKeyboardFocusWithin) : work.IsKeyboardFocusWithin;
    string recentInputPosition = "left";
    bool focusRestoreQueued;
    bool barcodeSelectionCancelled;
    int? barcodeKeyTimestamp;
    int? barcodeEnterTimestamp;
    readonly Queue<(int Key, int At)> barcodeNativeKeys = new();
    IntPtr barcodeWindowHandle;
    void CaptureBarcodeKey(ref MSG message, ref bool handled)
    {
        if (message.hwnd != barcodeWindowHandle || message.message is not (0x100 or 0x104)) return;
        if (barcodeNativeKeys.Count >= 8192) barcodeNativeKeys.Clear();
        barcodeNativeKeys.Enqueue((message.wParam.ToInt32(), message.time));
    }
    int? TakeNativeBarcodeKeyTime(Key key)
    {
        var code = KeyInterop.VirtualKeyFromKey(key);
        while (barcodeNativeKeys.TryDequeue(out var packet))
            if (packet.Key == code) return packet.At;
        return null;
    }
    internal int? TakeBarcodeEnterTimestamp()
    {
        var at = barcodeEnterTimestamp; barcodeEnterTimestamp = null; return at;
    }
    internal int? TakeBarcodeKeyTimestamp()
    {
        var timestamp = barcodeKeyTimestamp;
        barcodeKeyTimestamp = null;
        return timestamp;
    }
    void BuildOperatorWorkspace()
    {
        SourceInitialized += (_, _) => barcodeWindowHandle = new WindowInteropHelper(this).Handle;
        ComponentDispatcher.ThreadFilterMessage += CaptureBarcodeKey;
        Closed += (_, _) => { ComponentDispatcher.ThreadFilterMessage -= CaptureBarcodeKey; barcodeNativeKeys.Clear(); };
        InitializePace();
        workContent.Children.Add(work);
        Deactivated += (_, _) => CancelBarcodeSelection();
        Activated += (_, _) => RestoreBarcodeFocus();
        Loaded += (_, _) => RestoreBarcodeFocus();
        // F2 / F3 choose the left / right input position without the mouse. A scanner sends text and Enter only,
        // so it cannot trigger these keys; other pages, dialogs and owned windows keep their own keys.
        PreviewKeyDown += (_, args) =>
        {
            // Text composition can be dispatched later than the native key.
            // Use key timestamps for characters and Enter so dispatcher delays
            // do not turn one scanner burst into slow typing.
            // WPF can stage a KeyEventArgs after its native message was dispatched.
            // Capture MSG.time before staging rather than using dispatch-time stamps
            // or GetMessageTime(), which may already belong to a later message.
            var at = TakeNativeBarcodeKeyTime(args.Key);
            var eligible = !args.IsRepeat && ViewModel.SelectedPage == "workstation";
            barcodeKeyTimestamp = eligible && args.Key != Key.Enter ? at : null;
            barcodeEnterTimestamp = eligible && args.Key == Key.Enter ? at : null;
            if (ShowingTote && toteWorkstation is { } tote)
            {
                if (tote.FilterPlanKey(args.Key, at ?? args.Timestamp)) { args.Handled = true; return; }
                if (args.Key == Key.Escape && tote.EditorHasFocus) return;
                if (args.Key == Key.F4 && !args.IsRepeat && Keyboard.Modifiers == ModifierKeys.None &&
                    CanRestoreBarcodeFocus && tote.EditActiveContainer())
                { args.Handled = true; return; }
            }
            if (args.Key == Key.Escape && ViewModel.SelectedPage == "workstation" && ViewModel.InputTargetPosition.Length != 0)
            {
                args.Handled = true;
                if (!ShowingTote || RecentPosition()?.ClearToteDraft() != true) CancelBarcodeSelection();
                return;
            }
            if (args.Key is not (Key.F2 or Key.F3) || Keyboard.Modifiers != ModifierKeys.None || !CanRestoreBarcodeFocus) return;
            var id = args.Key == Key.F2 ? "left" : "right";
            if (ActiveLanes.FirstOrDefault(c => c.DataContext is SupplyStationPositionViewModel p && p.PositionId == id && p.SupplyEnabled) is not { IsVisible: true, IsEnabled: true } target) return;
            args.Handled = true;
            if (ShowingTote) toteWorkstation?.ChooseLane();
            recentInputPosition = id;
            target.FocusBarcodeInput();
        };
        PreviewMouseDown += (_, args) =>
        {
            if (ViewModel.SelectedPage != "workstation") return;
            for (var source = args.OriginalSource as DependencyObject; source is not null;
                source = source is System.Windows.Media.Visual or System.Windows.Media.Media3D.Visual3D ? System.Windows.Media.VisualTreeHelper.GetParent(source) : LogicalTreeHelper.GetParent(source))
                if (source is SupplyStationPosition lane)
                {
                    if (ShowingTote && lane.DataContext is SupplyStationPositionViewModel { SupplyEnabled: true })
                        toteWorkstation?.ChooseLane();
                    return;
                }
            CancelBarcodeSelection();
        };
        ViewModel.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(ViewModel.InputTargetPosition) && ViewModel.InputTargetPosition is "left" or "right")
            { barcodeSelectionCancelled = false; recentInputPosition = ViewModel.InputTargetPosition; }
            if (args.PropertyName == nameof(ViewModel.SelectedPage)) ViewModel.NotifyPaceVisibility();
            if (args.PropertyName == nameof(ViewModel.Fresh))
            {
                if (ViewModel.Fresh) ViewModel.NotifyPaceText();
                else ViewModel.SetPace(null);
            }
            if (args.PropertyName == nameof(ViewModel.SelectedPage) && ViewModel.SelectedPage != "workstation") CancelBarcodeSelection();
        };
        PreviewTextInput += (_, args) =>
        {
            if (ShowingTote && toteWorkstation?.FilterPlanText(args.Text, barcodeKeyTimestamp ?? args.Timestamp) == true)
            {
                args.Handled = true;
                TakeBarcodeKeyTimestamp();
                return;
            }
            // Route scanner text away from workspace actions before its Enter.
            // Explicit Tab/Enter navigation and other editors remain native.
            if (!CanRestoreBarcodeFocus || Keyboard.Modifiers.HasFlag(ModifierKeys.Control) || Keyboard.Modifiers.HasFlag(ModifierKeys.Alt) ||
                args.Text.Length == 0 || args.Text.Any(char.IsControl)) return;
            if (Keyboard.FocusedElement is TextBoxBase { IsReadOnly: false }) return;
            var routeClassic = ViewModel.InputTargetPosition is "left" or "right" && WorkInputHasFocus;
            var routeLockedTote = ShowingTote && toteWorkstation?.ContainerLocked == true;
            if ((routeClassic || routeLockedTote) && PreferredLane() is { } position && !position.IsBarcodeInputFocused)
            { args.Handled = true; position.ReceiveScannerText(args.Text, TakeBarcodeKeyTimestamp()); }
        };
    }
    void CancelBarcodeSelection()
    {
        barcodeKeyTimestamp = null;
        barcodeEnterTimestamp = null;
        barcodeNativeKeys.Clear();
        barcodeSelectionCancelled = true;
        if (WorkInputHasFocus)
        {
            Keyboard.ClearFocus(); FocusManager.SetFocusedElement(this, null);
            // Keep window shortcuts available after Esc without leaving a
            // barcode editor as the keyboard target or activating another HWND.
            if (IsActive) Focus();
        }
        ViewModel.SetInputTarget("");
    }
    void ShowPresentationPreferenceFailure(string detail)
    {
        ViewModel.SetPreferenceNotice("window", string.IsNullOrEmpty(detail) ? null : Ipc.Platform.DiagnosticText.Protect(detail));
    }
    void InitializePace()
    {
        try { ViewModel.SetPaceVisibility(Ipc.Platform.PresentationPreferences.Read("sportmaster", "pace") ?? true); }
        catch (Exception error) when (error is System.IO.IOException or System.IO.InvalidDataException or UnauthorizedAccessException or System.Text.Json.JsonException)
        { ViewModel.SetPreferenceNotice("pace", UiText.Get("Settings.PaceReadFailed")); }
        void Preference(string app, string surface, bool visible) { if (app == "sportmaster" && surface == "pace") Dispatcher.InvokeAsync(() => { ViewModel.SetPreferenceNotice("pace", null); ViewModel.SetPaceVisibility(visible); }); }
        Ipc.Platform.PresentationPreferences.DisplayChanged += Preference;
        Closed += (_, _) => Ipc.Platform.PresentationPreferences.DisplayChanged -= Preference;
        var paceTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        CancellationTokenSource? lifetime = null; bool reading = false; StationPace.Value? last = null;
        async Task Read()
        {
            ViewModel.SetPace(last);
            if (reading || lifetime is null || ViewModel.SelectedPage != "workstation" || !ViewModel.Fresh) return;
            reading = true; var token = lifetime.Token;
            try { var value = await StationPace.Read(ViewModel.Application).WaitAsync(token); if (!token.IsCancellationRequested) { last = value; ViewModel.SetPace(value); } }
            catch (OperationCanceledException) { }
            catch (Exception error) { last = null; ViewModel.SetPace(null); PaceBadge.ToolTip = ChineseInterfaceText.ParameterMessage(error.Message, UiText.Get("Work.PaceReadInterrupted")); }
            finally { reading = false; }
        }
        paceTimer.Tick += (_, _) => UiAsyncGuard.Run(() => Read(), "SupplyStationWindow.paceTimer.Tick");
        Loaded += (_, _) => UiAsyncGuard.Run(async () => { lifetime = new(); paceTimer.Start(); await Read(); }, "SupplyStationWindow.Loaded");
        Closed += (_, _) => { paceTimer.Stop(); lifetime?.Cancel(); lifetime?.Dispose(); lifetime = null; };
        var menu = new ContextMenu(); var hide = new MenuItem { Header = UiText.Get("Work.HidePace"), ToolTip = UiText.Get("Work.HidePaceUserHelp") };
        hide.Click += (_, _) => UiAsyncGuard.Run(async () => { try { await ViewModel.RequireManagementModeAsync(); Ipc.Platform.PresentationPreferences.Save("sportmaster", "pace", false); ViewModel.SetPaceVisibility(false); } catch (Exception error) { ViewModel.Message = error.Message; } }, "SupplyStationWindow.hide.Click"); menu.Items.Add(hide); PaceBadge.ContextMenu = menu;
    }
    bool CanRestoreBarcodeFocus => IsLoaded && IsActive && IsEnabled && !closing && !closed &&
        ViewModel.SelectedPage == "workstation" && ViewModel.ViewportReady && !OwnedWindows.OfType<Window>().Any(w => w.IsVisible && w.IsActive);
    SupplyStationPosition? RecentPosition() => ActiveLanes.FirstOrDefault(c =>
        c.DataContext is SupplyStationPositionViewModel p && p.PositionId == recentInputPosition && p.SupplyEnabled);
    SupplyStationPosition? PreferredLane() => RecentPosition() ?? ActiveLanes.FirstOrDefault(lane =>
        lane.DataContext is SupplyStationPositionViewModel { SupplyEnabled: true });

    internal void RefreshEnabledPositionFocus()
    {
        if (ViewModel.InputTargetPosition.Length == 0 || RecentPosition() is not null) return;
        CancelBarcodeSelection();
        if (!CanRestoreBarcodeFocus) return;
        var next = ActiveLanes.FirstOrDefault(c => c.DataContext is SupplyStationPositionViewModel { SupplyEnabled: true });
        next?.FocusBarcodeInput();
    }
    void RestoreBarcodeFocus()
    {
        if (focusRestoreQueued) return;
        focusRestoreQueued = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
        {
            focusRestoreQueued = false;
            if (!CanRestoreBarcodeFocus) return;
            if (ShowingTote) toteWorkstation?.FocusPreferredInput();
            else if (!barcodeSelectionCancelled) RecentPosition()?.FocusBarcodeInput();
        }));
    }
}
