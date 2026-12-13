extern alias Fixture;
using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Ipc.Application.Contracts;
using Ipc.Application.Sportmaster.Desktop;
using Ipc.Platform;
using Ipc.Presentation.Wpf;
using ManualSupplyHarness = Fixture::ManualSupplyHarness;
using ManagementModeFixture = Fixture::ManagementModeFixture;
using HeartbeatClock = Fixture::SportmasterRcs.RequestClock;

static partial class Program
{
    static async Task CaptureWorkstationSyncing(SupplyStationWindow window, ToteSupplyStationWindow page, string evidence, List<string> lines)
    {
        var surface = (FrameworkElement)window.Content;
        await NativeClientSize.Set(window, surface, 1366, 768);
        // Expire a settled read. Production deliberately disables manual retry while
        // the periodic read still owns the shared refresh slot.
        var pendingRead = typeof(SupplyStationWindow).GetField("pendingRefresh", BindingFlags.Instance | BindingFlags.NonPublic)!;
        await AwaitUi(() => window.ViewModel.Fresh && window.ViewModel.Left.CanSubmitBarcode &&
            pendingRead.GetValue(window) is Task { IsCompleted: true });
        var refresh = typeof(ToteSupplyStationWindow).GetMethod("Refresh", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var retries = Visuals<Button>(page).Where(button =>
            AutomationProperties.GetAutomationId(button) == "Tote.RetryConnection").ToArray();
        if (retries.Length != 2 || retries.Any(button => button.IsVisible))
            throw new InvalidOperationException("Fresh workstation status should hide the reconnect controls.");
        window.ViewModel.RefreshFreshness(DateTimeOffset.UtcNow.AddSeconds(4));
        try
        {
            refresh.Invoke(page, null);
            window.UpdateLayout();
            if (window.ViewModel.Fresh || window.ViewModel.Left.CanSubmitBarcode ||
                !Visuals<TextBlock>(page).Any(item => item.IsVisible &&
                    AutomationProperties.GetAutomationId(item) == "Tote.BlockedReason" && item.Text == UiText.Get("Work.StateExpired")))
                throw new InvalidOperationException("An overdue snapshot must stop submissions and show the syncing banner.");
            var taskValues = Visuals<TextBlock>(page).Where(text =>
                text.GetBindingExpression(TextBlock.TextProperty)?.ParentBinding.Path?.Path
                    is nameof(SupplyStationPositionViewModel.WaveNo) or nameof(SupplyStationPositionViewModel.TaskId)).ToArray();
            foreach (var value in taskValues) value.GetBindingExpression(TextBlock.TextProperty)!.UpdateTarget();
            if (taskValues.Length != 4 || taskValues.Any(text => !text.IsVisible || text.Text != UiText.Get("Common.Expired")) ||
                retries.Any(button => !button.IsVisible || !button.IsEnabled || !Equals(button.Content, UiText.Get("Work.RetryConnection"))) ||
                Visuals<Button>(page).Any(button => button.IsVisible &&
                    AutomationProperties.GetAutomationId(button) == "Tote.ConfigureCameraCode"))
                throw new InvalidOperationException("Both lanes must show syncing task values and offer only the reconnect action. " +
                    $"Values: {string.Join(", ", taskValues.Select(item => $"{item.Text}/{item.IsVisible}"))}. " +
                    $"Retry: {string.Join(", ", retries.Select(button => $"{button.Content}/{button.IsVisible}/{button.IsEnabled}"))}.");

            CaptureInternal(evidence, "pr12-workstation-syncing-zh", surface, lines);
            foreach (var retry in retries) retry.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (!window.ViewModel.Fresh && retries.Any(button => button.IsEnabled))
                throw new InvalidOperationException("A manual status read must disable both retry buttons while it is running.");
            await AwaitUi(() => window.ViewModel.Fresh && window.ViewModel.Left.CanSubmitBarcode && retries.All(button => !button.IsVisible));
        }
        finally
        {
            window.ViewModel.RefreshFreshness();
            refresh.Invoke(page, null);
        }
        lines.Add("PASS PR12 the tote workstation shows syncing task values and the shared reconnect action restores readiness and hides both buttons");
    }

    static async Task CaptureToteStation(string root, string evidence, List<string> lines)
    {
        const string chuteCode = "LANE-NORTH-02";
        const string historyBarcode = "6950123456833";
        await using var fixture = new ManualSupplyHarness(root, Path.Combine(evidence, "tote"), deferred: false)
        {
            // Drive this fixture with explicit heartbeats so fast probes cannot race the manual button assertion.
            RcsHeartbeatSchedule = new HeartbeatClock()
        };
        fixture.Peer.HeartbeatTransform = body => body.Replace("\"TASKING\"", "\"IDLE\"", StringComparison.Ordinal);
        fixture.Peer.ReplyWaveNo = "WAVE-001";
        fixture.Peer.ReplyQuantity = "1";
        fixture.Peer.ReplySlot = chuteCode;
        await fixture.StartAsync();
        foreach (var camera in fixture.Factory.Cameras.Values) camera.ConfirmConnected();

        var resources = System.Windows.Application.Current.Resources;
        var palette = new WorkstationThemeManager();
        var language = new WorkstationLocalizationManager();
        var window = new SupplyStationWindow(fixture.App, null, "standard", followEffectivePage: true);
        await using var owner = new NativeWindowOwner(window);
        var localResets = new List<ToteSessionSummary>();
        window.RecordToteSession = localResets.Add;
        window.Show();
        var model = window.ViewModel;
        await AwaitUi(() => model.Fresh && model.Left.CanSubmitBarcode);
        if (window.ActiveWorkstationPage != WorkstationPages.SupplyStation)
            throw new InvalidOperationException("Expected classic workstation view before the operations save.");
        var original = await fixture.App.SnapshotAsync();
        var blocker = new Window { Owner = window, Width = 300, Height = 150 };
        blocker.Show();
        try
        {
            await ManagementModeFixture.Authorize(fixture.App);
            var full = await fixture.App.SnapshotAsync();
            var saved = await fixture.App.StageConfigurationAsync(full.Configuration.Revision,
                full.Configuration.Effective with { WorkstationPage = WorkstationPages.ToteStation }, "WorkstationPage");
            if (saved.Status != "Effective") throw new InvalidOperationException(saved.Status + " " + saved.Reason);
            await fixture.App.ExitManagementModeAsync();
            await AwaitUi(() => model.Snapshot?.Configuration.Effective.WorkstationPage == WorkstationPages.ToteStation);
            if (window.ActiveWorkstationPage != WorkstationPages.SupplyStation)
                throw new InvalidOperationException("The workstation changed while an owned window was open.");
        }
        finally { blocker.Close(); }
        await AwaitUi(() => Visuals<ToteSupplyStationWindow>(window).Any() && model.Left.CanSubmitBarcode);
        var switched = await fixture.App.SnapshotAsync();
        if (window.ActiveWorkstationPage != WorkstationPages.ToteStation || !ReferenceEquals(model, window.ViewModel) ||
            switched.RuntimeId != original.RuntimeId || !Devices(switched).SequenceEqual(Devices(original)))
            throw new InvalidOperationException("Idle hot-swap replaced an application, view model, or device session.");
        var page = Visuals<ToteSupplyStationWindow>(window).Single();
        await CaptureWorkstationSyncing(window, page, evidence, lines);
        var container = Visuals<TextBox>(page).Single(box => AutomationProperties.GetAutomationId(box) == "Tote.ContainerInput");
        var plan = ById<TextBox>(page, "Tote.PlanInput");
        var leftEntry = ById<TextBox>(page, "Tote.Left.BarcodeInput");
        var edit = ById<Button>(page, "Tote.EditContainer");
        var feedback = (TextBlock)page.FindName("SessionFeedback");
        var box = ((Grid)page.Content).Children.OfType<Border>().Single();
        var laneBorder = ById<Border>((ToteStationLaneControl)Visuals<ToteStationLaneControl>(page).First(), "Tote.LaneCard");
        await AwaitUi(() => container.IsKeyboardFocused);
        if (box.BorderThickness != new Thickness(2) || container.IsReadOnly || !container.IsTabStop || plan.IsTabStop)
            throw new InvalidOperationException("An unopened tote must target the editable box number and reserve the plan for explicit edits.");

        PreviewKey(container, Key.F2);
        await AwaitUi(() => leftEntry.IsKeyboardFocused);
        if (container.Text.Length != 0) throw new InvalidOperationException("Explicit lane selection opened a tote.");
        if (model.Left.CameraAddress != UiText.Get("Work.CameraAddress") + "192.0.2.21" ||
            model.Left.ReaderIdentity != "192.0.2.21 · " + model.Left.ReaderId)
            throw new InvalidOperationException("The built-in Hikrobot address is missing from the camera presentation.");
        lines.Add("PASS PR18 built-in Hikrobot camera shows its IP and reader identity");

        await ManagementModeFixture.Authorize(fixture.App);
        await model.PauseAsync();
        var resume = ById<Button>(window, "Workstation.ResumeSupply");
        await AwaitUi(() => resume.IsVisible && resume.IsEnabled);
        Press(resume);
        await AwaitUi(() => model.Snapshot?.Paused == false && !resume.IsVisible && model.Left.CanSubmitBarcode);
        await fixture.App.ExitManagementModeAsync();
        lines.Add("PASS PR18 tote uses the shared workstation pause and resume controls");

        container.Focus();
        container.Text = "TC-2024-0091";
        plan.Text = "3";
        plan.Focus();
        if (!container.IsReadOnly || container.IsTabStop || container.Focusable || !edit.IsVisible || !edit.IsEnabled)
            throw new InvalidOperationException("Losing focus with the initial box code must commit and lock it.");
        PreviewKey(plan, Key.F4);
        if (!container.IsKeyboardFocused || container.IsReadOnly || container.SelectionLength != container.Text.Length)
            throw new InvalidOperationException("F4 must unlock an unused box and select its full code.");
        container.Text = "CANCELLED";
        PreviewKey(container, Key.Escape);
        if (!leftEntry.IsKeyboardFocused || container.Text != "TC-2024-0091" || !container.IsReadOnly)
            throw new InvalidOperationException("Esc must restore the original box code and return to the active lane.");
        if (box.BorderThickness != new Thickness(1) || laneBorder.BorderThickness != new Thickness(2))
            throw new InvalidOperationException("The locked box card and active lane must have mutually exclusive focus outlines.");

        var requestsBeforeGuard = fixture.Peer.Requests.Count;
        leftEntry.Text = " tc-2024-0091 ";
        PreviewKey(leftEntry, Key.Enter);
        var leftPosition = Visuals<ToteStationLaneControl>(page).Single(lane => ReferenceEquals(lane.DataContext, window.ViewModel.Left));
        if (!ReferenceEquals(leftPosition.FindName("BarcodeEntry"), leftEntry) || Visuals<SupplyStationPosition>(page).Any())
            throw new InvalidOperationException("The tote lane must own its native barcode editor without a classic card.");
        var laneFeedback = (TextBlock)leftPosition.FindName("InputFeedback");
        if (laneFeedback.Text != UiText.Get("Tote.ScanIsContainer") || leftEntry.SelectionLength != leftEntry.Text.Length ||
            fixture.Peer.Requests.Count != requestsBeforeGuard)
            throw new InvalidOperationException("A repeat scan of the active box must be rejected locally and selected for replacement.");

        var keyAt = Environment.TickCount;
        const string laneDraft = "6950123456802";
        leftEntry.Text = laneDraft;
        var hwnd = new WindowInteropHelper(window).Handle;
        var captureNativeKey = typeof(SupplyStationWindow).GetMethod("CaptureBarcodeKey", BindingFlags.Instance | BindingFlags.NonPublic)!;
        void StartPlanEdit()
        {
            plan.Focus();
            plan.SelectAll();
            keyAt += 500;
        }
        bool KeyAt(FrameworkElement focused, Key key, int gap)
        {
            var message = new MSG { hwnd = hwnd, message = 0x100, wParam = KeyInterop.VirtualKeyFromKey(key), time = keyAt += gap };
            // Supply the hardware timestamp without dispatching a second key to the editor.
            captureNativeKey.Invoke(window, [message, false]);
            return PreviewKey(focused, key);
        }
        void Type(char character, int gap = 12)
        {
            var focused = (TextBox)Keyboard.FocusedElement;
            var key = char.IsAsciiDigit(character) ? Key.D0 + (character - '0') : Key.A;
            KeyAt(focused, key, gap);
            TextCompositionManager.StartComposition(new TextComposition(InputManager.Current, focused, character.ToString()));
        }
        void FinishPlanBurst(Key terminator, int gap = 12)
        {
            var handled = KeyAt((FrameworkElement)Keyboard.FocusedElement, terminator, gap);
            if (!handled || !leftEntry.IsKeyboardFocused || leftEntry.IsReadOnly ||
                plan.Text != "3" || leftEntry.Text != laneDraft || feedback.Text != UiText.Get("Tote.PlanScanDiscarded") ||
                fixture.Peer.Requests.Count != requestsBeforeGuard)
                throw new InvalidOperationException($"Plan scan rollback failed after {terminator}. Handled: {handled}, lane focused: {leftEntry.IsKeyboardFocused}, plan: '{plan.Text}', lane draft restored: {leftEntry.Text == laneDraft}, feedback: '{feedback.Text}'.");
        }

        StartPlanEdit();
        foreach (var character in "6950123456789") Type(character, gap: character == '0' ? 80 : 12);
        FinishPlanBurst(Key.Enter);
        StartPlanEdit();
        foreach (var character in "A123") Type(character);
        FinishPlanBurst(Key.Tab);
        StartPlanEdit();
        foreach (var character in "1234") Type(character);
        FinishPlanBurst(Key.Enter);
        StartPlanEdit();
        Type('8');
        if (plan.Text != "8") throw new InvalidOperationException("The first digit must reach the plan editor before its terminator.");
        FinishPlanBurst(Key.Enter, gap: 65);

        StartPlanEdit();
        foreach (var character in "A19") Type(character);
        if (!leftEntry.IsKeyboardFocused || leftEntry.Text != laneDraft || plan.Text != "3")
            throw new InvalidOperationException("The unterminated plan burst leaked into a draft.");
        leftEntry.SelectAll();
        Type('7', gap: 251);
        if (leftEntry.Text != "7") throw new InvalidOperationException("A new lane input was lost after the scan went quiet.");

        StartPlanEdit();
        Type('1');
        Type('2', gap: 100);
        KeyAt(plan, Key.Enter, 150);
        if (!leftEntry.IsKeyboardFocused || plan.Text != "12") throw new InvalidOperationException("Manual plan input did not commit.");
        StartPlanEdit();
        var previousClipboard = Clipboard.GetDataObject();
        try
        {
            Clipboard.SetText("3");
            plan.Paste();
        }
        finally
        {
            if (previousClipboard is null) Clipboard.Clear();
            else Clipboard.SetDataObject(previousClipboard, copy: true);
        }
        KeyAt(plan, Key.Enter, 100);
        if (!leftEntry.IsKeyboardFocused || plan.Text != "3") throw new InvalidOperationException("Pasting a valid plan did not commit.");

        plan.Focus();
        container.Text = "dirty-code";
        plan.Text = "0000";
        PreviewKey(plan, Key.Enter);
        if (container.Text != "TC-2024-0091" || plan.Text != "3" || feedback.Text != UiText.Get("Tote.InvalidPlan"))
            throw new InvalidOperationException("Invalid input must restore both authoritative values.");
        leftEntry.Focus();
        lines.Add("PASS TOTE short, mixed and jittered plan scans discard the full burst through Enter/Tab, recover after silence and preserve typing, paste and the lane draft");
        var leftLane = Visuals<ToteStationLaneControl>(page).Single(lane => ((SupplyStationPositionViewModel)lane.DataContext).PositionId == "left");
        var rightLane = Visuals<ToteStationLaneControl>(page).Single(lane => ((SupplyStationPositionViewModel)lane.DataContext).PositionId == "right");
        var leftHistory = ById<Expander>(leftLane, "Tote.ScanHistory");
        var leftCount = ById<TextBlock>(leftLane, "Tote.LanePaceText");
        var rightCount = ById<TextBlock>(rightLane, "Tote.LanePaceText");
        var sku = ById<TextBlock>(leftLane, "Tote.SkuText");
        var quantity = ById<TextBlock>(leftLane, "Tote.QuantityText");
        var progress = (TextBlock)page.FindName("CountText");
        var emptySnapshot = model.Snapshot!;
        var oneAssigned = UiText.Format("Work.LanePace", 1);
        var noneAssigned = UiText.Format("Work.LanePace", 0);
        string Values() => $"revision={model.Snapshot?.Revision}, left={model.Snapshot?.CurrentShiftAssignments?.GetValueOrDefault("left")}/{leftCount.Text}, " +
            $"right={model.Snapshot?.CurrentShiftAssignments?.GetValueOrDefault("right")}/{rightCount.Text}, history={leftHistory.Header}, " +
            $"box={progress.Text}, sku={sku.Text}, quantity={quantity.Text}";
        bool sawConfirmedFrame = false;
        string? mixedFrame = null;
        void CheckFrame(object? sender, EventArgs args)
        {
            if (!model.Left.ShowConfirmedTask) return;
            sawConfirmedFrame = true;
            if (leftCount.Text != oneAssigned || rightCount.Text != noneAssigned || sku.Text != "SYNTH-SKU" || quantity.Text != "1")
                mixedFrame ??= Values();
        }
        CompositionTarget.Rendering += CheckFrame;
        try
        {
            leftEntry.Text = historyBarcode;
            PreviewKey(leftEntry, Key.Enter);
            await AwaitUi(() => mixedFrame is not null || sawConfirmedFrame && model.Left.ShowConfirmedTask &&
                progress.Text == UiText.Format("Tote.Progress", 1, 3));
        }
        finally { CompositionTarget.Rendering -= CheckFrame; }
        if (mixedFrame is not null || model.Snapshot?.CurrentShiftAssignments?.GetValueOrDefault("left") != 1 ||
            leftCount.Text != oneAssigned || !Equals(leftHistory.Header, UiText.Format("Tote.ScanHistoryCount", 1)) || rightCount.Text != noneAssigned)
        {
            CaptureInternal(evidence, "tote-first-shift-mismatch", (FrameworkElement)window.Content, lines);
            throw new InvalidOperationException("Tote history and the shift totals are not from the same published frame. " + (mixedFrame ?? Values()));
        }
        var firstAssignment = model.Snapshot!;
        window.UpdateLayout();
        CaptureInternal(evidence, "tote-first-shift-assignment-zh", (FrameworkElement)window.Content, lines);
        lines.Add("PASS TOTE left chute, left shift total and left history advance together while the right total stays zero");
        if (edit.IsEnabled || !edit.IsVisible || !Equals(edit.ToolTip, UiText.Get("Tote.FinishBeforeChanging")))
            throw new InvalidOperationException("A tote with a scan record must prevent editing the box.");
        var before = await fixture.App.SnapshotAsync();

        void Apply(string code, UiThemeDescriptor theme)
        {
            language.Apply(resources, code);
            palette.Apply(resources, theme);
        }
        var light = WorkstationThemeManager.BuiltInThemes.Single(theme => theme.Id == WorkstationThemeManager.IndustrialLightId);
        var dark = WorkstationThemeManager.BuiltInThemes.Single(theme => theme.Id == WorkstationThemeManager.IndustrialDarkId);
        try
        {
            Apply("zh-CN", light);
            var leftBarcodeEntry = ById<TextBox>(leftLane, "Tote.Left.BarcodeInput");
            leftBarcodeEntry.Focus();
            await AwaitUi(() => leftBarcodeEntry.IsKeyboardFocused);
            await Capture(window, 1366, 768, evidence, "pr7a-tote-zh-light", lines);
            await Capture(window, 1366, 768, evidence, "pr18-tote-locked-zh", lines);
            var chute = ById<ChuteCodeCells>(leftLane, "Tote.ChuteValue");
            var copy = ById<Button>(leftLane, "Tote.TargetChute");
            var cellWidth = AssertChuteCells(chute, chuteCode);
            chute.MaxWidth = 3.1 * cellWidth;
            try
            {
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                AssertChuteCells(chute, "LA…");
                if (!Equals(copy.ToolTip, chuteCode) || AutomationProperties.GetHelpText(copy) != chuteCode)
                    throw new InvalidOperationException("Trimming lost the original chute code in the tooltip or automation.");
                await CaptureChuteToast(window, copy, chuteCode, evidence, "tote-copy-toast", lines);
            }
            finally { chute.ClearValue(FrameworkElement.MaxWidthProperty); }
            lines.Add($"PASS TOTE mixed-case chute glyphs occupy equal {cellWidth:F2} DIP cells in shipped Medium, including the hyphen and digits; ellipsis leaves clipboard text unchanged");
            Apply("en-US", light);
            await Capture(window, 1366, 768, evidence, "pr7a-tote-en-light", lines);
            var rcsStatus = ById<Button>(window, "Workstation.RcsStatus");
            var settingsEntry = ById<Button>(window, "Workstation.Settings");
            var recordsEntry = ById<Button>(window, "Workstation.Records");
            var clock = ById<TextBlock>(window, "Workstation.StationClock");
            var footer = (Border)window.FindName("WorkstationFooter");
            var navigationToggle = ById<Button>(window, "Workstation.NavigationToggle");
            var chrome = new FrameworkElement[] { rcsStatus, settingsEntry, recordsEntry, clock, footer, navigationToggle };
            if (chrome.Any(control => !control.IsVisible) || clock.Text.Length == 0 ||
                Visuals<TextBlock>(page).Any(text => AutomationProperties.GetAutomationId(text) == "Tote.ClockText"))
                throw new InvalidOperationException("Tote must show the shared status, clock, navigation and footer without duplicate chrome.");
            Apply("ru-RU", light);
            var global = ById<TextBox>(window, "Workstation.GlobalOperationFeedback");
            await AwaitUi(() => global.IsVisible && global.Text == UiText.Get("Work.Resume") + " · " + UiText.Get("Work.Global.Committed"));
            if (System.Text.RegularExpressions.Regex.IsMatch(global.Text, @"[\u3400-\u9fff]"))
                throw new InvalidOperationException("The Russian resume notice still contains Chinese.");
            await Capture(window, 1366, 768, evidence, "pr18-tote-locked-ru", lines);
            await Capture(window, 1366, 768, evidence, "pr19-tote-locked-ru", lines);
            Apply("en-US", light);
            var heartbeats = fixture.Peer.HeartbeatRequests.Count;
            var requests = fixture.Peer.Requests.Count;
            Press(rcsStatus);
            var toast = ById<WorkstationToastHost>(window, "Workstation.Toast");
            await AwaitUi(() => fixture.Peer.HeartbeatRequests.Count > heartbeats && toast.IsVisible &&
                ById<TextBlock>(toast, "Workstation.ToastMessage").Text == UiText.Get("Work.RcsReplyReceived"));
            if (fixture.Peer.HeartbeatRequests.Count != heartbeats + 1 || fixture.Peer.Requests.Count != requests)
                throw new InvalidOperationException("The status button did not send exactly one heartbeat.");
            await AwaitUi(() => !toast.IsVisible);

            leftHistory.IsExpanded = true;
            var rightHistory = ById<Expander>(rightLane, "Tote.ScanHistory");
            rightHistory.IsExpanded = true;
            await AwaitUi(() => Visuals<DataGrid>(leftHistory).Any(grid => grid.Items.Count == 1));
            var table = ById<DataGrid>(leftHistory, "Tote.ScanHistoryTable");
            var empty = ById<TextBlock>(rightHistory, "Tote.ScanHistoryEmpty");
            if (table.Columns.Count != 4 || table.MaxHeight != 156 || !empty.IsVisible || empty.Text != UiText.Get("Tote.HistoryEmpty") ||
                Visuals<Button>(page).Any(button => AutomationProperties.GetAutomationId(button) == "Tote.Records"))
                throw new InvalidOperationException("Tote history is missing its bounded four-column list or empty state.");
            leftHistory.BringIntoView();
            rightHistory.BringIntoView();
            await Capture(window, 1366, 768, evidence, "pr8-tote-history-en", lines);
            var barcodeColumn = table.Columns.Single(column => Equals(column.Header, UiText.Get("Tote.HistoryBarcode")));
            var barcodeCell = barcodeColumn.GetCellContent(table.Items[0]);
            if (barcodeCell is null || Visuals<ChuteCodeCells>(barcodeCell).Any() ||
                Visuals<TextBlock>(barcodeCell).SingleOrDefault(text => text.Text == historyBarcode) is not { IsVisible: true } barcodeText ||
                !Equals(barcodeText.ToolTip, historyBarcode) || !FitsOneLine(barcodeText, historyBarcode, barcodeText.ActualWidth))
                throw new InvalidOperationException("The 13-digit barcode must fit in the scan history cell and remain fully available in its tooltip.");
            lines.Add("PASS TOTE the complete 13-digit barcode fits on one line in scan history");
            leftHistory.IsExpanded = rightHistory.IsExpanded = false;
            lines.Add("PASS PR8 Tote single-row toolbar, one manual heartbeat, populated history and empty state");

            fixture.Peer.Mode = "unpack";
            var right = await fixture.App.SubmitParcelBarcodeAsync(await fixture.Command("right", "6950123456826"), default);
            if (right.OperationId is null) throw new InvalidOperationException(right.Detail);
            await AwaitUi(() => Visuals<Button>(page).Any(button => button.IsVisible &&
                AutomationProperties.GetAutomationId(button) == "Tote.ConfirmUnpack"));
            if (ById<TextBlock>(rightLane, "Tote.SkuText").Text != "SYNTH-SKU" ||
                ById<TextBlock>(rightLane, "Tote.QuantityText").Text != "5")
                throw new InvalidOperationException("NEED_UNPACK lost its own SKU or scan quantity.");
            await Capture(window, 1366, 768, evidence, "pr7a-tote-unpack-en-light", lines);
            AssertUnpackInView(rightLane);
            var scale = VisualTreeHelper.GetDpi(window);
            Apply("zh-CN", light);
            await Capture(window, 1366 / scale.DpiScaleX, 768 / scale.DpiScaleY, evidence, "pr18-tote-unpack-zh", lines);
            // Enter the lane from outside so its focus handler resets scrolling after the preview and theme changes.
            if (!navigationToggle.Focus()) throw new InvalidOperationException("Could not move focus outside the lane before testing its scroll reset.");
            leftBarcodeEntry.Focus();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            window.UpdateLayout();
            AssertUnpackInView(rightLane);
            AssertVisibleInLane(leftLane, ById<TextBlock>(leftLane, "Tote.VehicleText"), insideScroll: true);
            AssertVisibleInLane(leftLane, ById<TextBlock>(leftLane, "Tote.ScanHeading"), insideScroll: true);
            AssertVisibleInLane(rightLane, ById<Button>(rightLane, "Tote.ViewImage"), insideScroll: true);
            AssertVisibleInLane(rightLane, ById<Button>(rightLane, "Tote.ViewDetails"), insideScroll: true);
            var clearAction = ById<Button>(rightLane, "Tote.ClearButton");
            var submitAction = (Button)((ContentControl)rightLane.FindName("DispatchAction")).Content;
            AssertVisibleInLane(rightLane, clearAction, insideScroll: false);
            AssertVisibleInLane(rightLane, submitAction, insideScroll: false);
            if (clearAction.ActualHeight < 44 || submitAction.ActualHeight < 44 || !leftBarcodeEntry.IsKeyboardFocused ||
                ById<ScrollViewer>(leftLane, "Tote.LaneScroll").VerticalOffset != 0)
                throw new InvalidOperationException("The focused left lane or the right lane's 44 DIP actions did not fit at the physical screen size.");
            await Capture(window, 1366 / scale.DpiScaleX, 768 / scale.DpiScaleY, evidence, "pr19-tote-unpack-1366x768-zh", lines);
            lines.Add("PASS PR19 the physical 1366×768 view keeps vehicle status, scan tools, unpack and primary actions in view");

            Apply("ru-RU", dark);
            await Capture(window, 1366, 768, evidence, "pr7a-tote-unpack-ru-dark", lines);
            AssertUnpackInView(rightLane);
            foreach (var lane in new[] { leftLane, rightLane })
            {
                foreach (var id in new[] { "Tote.VehicleText", "Tote.CameraStatus" })
                {
                    var status = ById<TextBlock>(lane, id);
                    if (status.TextWrapping != TextWrapping.NoWrap || status.TextTrimming != TextTrimming.CharacterEllipsis ||
                        status.Parent is not Border { IsHitTestVisible: true, ToolTip: string { Length: > 0 } })
                        throw new InvalidOperationException("A device status is not a read-only, single-line badge with full tooltip.");
                }
                var clear = ById<Button>(lane, "Tote.ClearButton");
                var submit = (Button)((ContentControl)lane.FindName("DispatchAction")).Content;
                if (clear.ActualHeight < 44 || submit.ActualHeight < 44 || Math.Abs(submit.ActualWidth / (clear.ActualWidth + 6) - 1.4) > 0.05)
                    throw new InvalidOperationException("Tote action row lost its 44 DIP targets or its 1:1.4 column ratio.");
            }
            lines.Add("PASS TOTE both themes keep the scan heading and unpack confirmation in view with single-line device badges and 44 DIP actions");
            if (before.RuntimeId != (await fixture.App.SnapshotAsync()).RuntimeId || !ReferenceEquals(page, Visuals<ToteSupplyStationWindow>(window).Single()))
                throw new InvalidOperationException("Theme or language replaced the workstation instance.");

            var end = Visuals<Button>(page).Single(button => AutomationProperties.GetAutomationId(button) == "Tote.EndSupply");
            Press(end);
        // The dialog sets the keyboard target in Loaded, after it becomes visible.
        await AwaitUi(() => window.OwnedWindows.OfType<ToteEndSupplyConfirmWindow>().Any(dialog => dialog.IsVisible && dialog.IsLoaded));
            var confirm = window.OwnedWindows.OfType<ToteEndSupplyConfirmWindow>().Single();
            var cancel = Visuals<Button>(confirm).Single(button => button.IsCancel);
            if (!cancel.IsDefault || !cancel.IsKeyboardFocused || localResets.Count != 0)
            throw new InvalidOperationException("Tote shortage confirmation must focus cancel and retain the session. " +
                $"active={confirm.IsActive}, default={cancel.IsDefault}, focused={cancel.IsKeyboardFocused}, resets={localResets.Count}");
            CaptureInternal(evidence, "tote-station-end-supply-modal-ru", (FrameworkElement)confirm.Content, lines);
            confirm.Close();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            if (localResets.Count != 0 || container.Text != "TC-2024-0091")
                throw new InvalidOperationException("Canceling shortage confirmation cleared the tote.");

            var beforeEnd = fixture.Peer.Requests.Count;
            Press(end);
        await AwaitUi(() => window.OwnedWindows.OfType<ToteEndSupplyConfirmWindow>().Any(dialog => dialog.IsVisible && dialog.IsLoaded));
            confirm = window.OwnedWindows.OfType<ToteEndSupplyConfirmWindow>().Single();
            Press(Visuals<Button>(confirm).Single(button => AutomationProperties.GetAutomationId(button) == "Tote.ForceEnd"));
            await AwaitUi(() => localResets.Count == 1 && container.Text.Length == 0 && container.IsKeyboardFocused);
            if (container.IsReadOnly || !container.IsTabStop || leftEntry.IsKeyboardFocused)
                throw new InvalidOperationException("Finishing the tote must restore the box number as the next scanner target.");
            if (localResets[0] != new ToteSessionSummary(1, 3) || fixture.Peer.Requests.Count != beforeEnd)
                throw new InvalidOperationException("Ending a local tote changed external requests or lost its count.");
            var removal = Visuals<Button>(page).Single(button => AutomationProperties.GetAutomationId(button) == "Tote.ConfirmUnpack" && button.IsVisible);
            if (!removal.IsEnabled) throw new InvalidOperationException("An actual NEED_UNPACK result did not permit removal confirmation.");
            var firstUnpack = model.Snapshot!;
            Press(removal);
            await AwaitUi(() => model.Right.CurrentRound is null);
            if (fixture.Peer.Requests.Count != beforeEnd)
                throw new InvalidOperationException("Unpack removal issued a second destination request.");

            fixture.Peer.Mode = "assigned";
            await fixture.NextVehicleAsync("left");
            await AwaitUi(() => model.Left.CanSubmitBarcode);
            const string unboxedBarcode = "6950123456840";
            PreviewKey(container, Key.F2);
            await AwaitUi(() => leftEntry.IsKeyboardFocused);
            leftEntry.Text = unboxedBarcode;
            PreviewKey(leftEntry, Key.Enter);
            await AwaitUi(() => model.Left.ShowConfirmedTask &&
                model.Snapshot?.CurrentShiftAssignments?.GetValueOrDefault("left") == 2 &&
                Equals(leftHistory.Header, UiText.Format("Tote.ScanHistoryCount", 1)));
            leftHistory.IsExpanded = true;
            var historyBarcodes = table.Items.Cast<object>()
                .Select(row => row.GetType().GetProperty("Barcode")?.GetValue(row)).ToArray();
            var countText = ById<TextBlock>(page, "Tote.CountText");
            if (historyBarcodes.Length != 1 || !Equals(historyBarcodes[0], unboxedBarcode) ||
                countText.Text != UiText.Format("Tote.AssignedCount", 0) ||
                container.IsReadOnly || container.Text.Length != 0 || fixture.Peer.Requests.Count != beforeEnd + 1)
                throw new InvalidOperationException("A completed unboxed scan must appear in its lane without counting or locking the box.");

            container.Focus();
            container.Text = "TC-2024-0092";
            leftEntry.Focus();
            await AwaitUi(() => container.IsReadOnly && edit.IsEnabled &&
                Equals(leftHistory.Header, UiText.Format("Tote.ScanHistoryCount", 0)));
            if (container.Text != "TC-2024-0092" || !leftEntry.IsKeyboardFocused ||
                countText.Text != UiText.Format("Tote.AssignedCount", 0) || fixture.Peer.Requests.Count != beforeEnd + 1)
                throw new InvalidOperationException("Opening a tote after unboxed scans must keep the new tote empty and return focus to the lane.");
            lines.Add("PASS TOTE unboxed scans appear in lane history and do not lock, count toward, or block opening the next tote");
            await VerifyUnpackOwnership(fixture, model, firstUnpack, lines);
        }
        finally { Apply("zh-CN", light); }
        await VerifyTotePublicationOrder(fixture.App, emptySnapshot, firstAssignment, lines);
    }

    static async Task VerifyUnpackOwnership(ManualSupplyHarness fixture, SupplyStationViewModel live, ParcelSnapshot first, List<string> lines)
    {
        // Replay on a second WPF surface without a timer. Only our explicit publications
        // can change the card between input events. Commands still reach the real runtime.
        var replay = new SupplyStationWindow(fixture.App, null, "standard", workstationPage: WorkstationPages.ToteStation);
        await using var owner = new NativeWindowOwner(replay);
        var vm = replay.ViewModel;
        vm.SetViewport(1366, 768);
        var page = (ToteSupplyStationWindow)((ContentControl)replay.FindName("PageHost")).Content;
        var lane = (ToteStationLaneControl)((Grid)page.FindName("Lanes")).Children[1];
        var card = (Border)lane.FindName("UnpackCard");
        Button Confirm() => ById<Button>(card, "Tote.ConfirmUnpack");
        async Task Publish(ParcelSnapshot value)
        {
            await vm.AcceptPublishedSnapshotAsync(value with { PublishedTicks = System.Diagnostics.Stopwatch.GetTimestamp() });
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        }
        await Publish(first);
        typeof(ToteStationLaneControl).GetMethod("Refresh", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(lane, [Array.Empty<ToteScanRecord>()]);
        var old = Confirm();
        var original = vm.Right.CurrentRound?.Id;
        if (original is null || !old.IsEnabled || card.Visibility != Visibility.Visible)
            throw new InvalidOperationException("Expected an actionable first unpack card.");
        old.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 1, MouseButton.Left) { RoutedEvent = Mouse.PreviewMouseDownEvent });

        fixture.Peer.Mode = "unpack";
        await fixture.NextVehicleAsync("right");
        var next = await fixture.App.SubmitParcelBarcodeAsync(await fixture.Command("right", "6950123456826"), default);
        if (next.OperationId is null) throw new InvalidOperationException(next.Detail);
        await AwaitUi(() => live.Right.Operation is { State: ParcelState.UnpackRequired } op &&
            op.Id == next.OperationId && live.Right.CanConfirmPlacementRemoval);
        await Publish(live.Snapshot!);
        var current = vm.Right.CurrentRound?.Id;
        if (current is null || current == original || !vm.Right.CanConfirmPlacementRemoval ||
            card.Visibility != Visibility.Visible || !Confirm().IsEnabled)
            throw new InvalidOperationException("Expected a second actionable unpack with identical barcode and chute details.");
        var calls = fixture.Peer.Requests.Count;
        old.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 2, MouseButton.Left) { RoutedEvent = Mouse.PreviewMouseUpEvent });
        // Even a queued Click on the old action must not resolve to the latest token.
        old.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await vm.DrainAsync();
        if ((await fixture.App.SnapshotAsync()).Positions!.Single(p => p.Id == "right").CurrentRoundId != current)
            throw new InvalidOperationException("StaleUnpackCardCannotRemoveNewPlacement: the old click ended the second round.");
        if (ReferenceEquals(old, Confirm()))
            throw new InvalidOperationException("A pressed unpack button was reused across rounds.");
        Confirm().RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await vm.DrainAsync();
        await AwaitUi(() => live.Right.CurrentRound is null);
        if (fixture.Peer.Requests.Count != calls) throw new InvalidOperationException("Unpack confirmation repeated a destination request.");
        await Publish(live.Snapshot!);
        if (card.Visibility != Visibility.Collapsed)
            throw new InvalidOperationException("The last unpack survived the end of its round.");
        lines.Add("PASS TOTE identical consecutive unpack cards reject a cross-round release and only the current action removes the parcel");

        fixture.Peer.Mode = "reject";
        var rejection = (TextBox)lane.FindName("RejectionMessage");
        foreach (var message in new[] { "REJECT-1", "REJECT-2" })
        {
            await fixture.NextVehicleAsync("right");
            fixture.Peer.RejectionMessage = message;
            var result = await fixture.App.SubmitParcelBarcodeAsync(await fixture.Command("right", "6950123456826"), default);
            if (result.OperationId is null) throw new InvalidOperationException(result.Detail);
            await AwaitUi(() => live.Right.Operation is { State: ParcelState.WcsRejected } op && op.Id == result.OperationId);
            await Publish(live.Snapshot!);
            if (rejection.Text != message || rejection.Visibility != Visibility.Visible || card.Visibility != Visibility.Collapsed)
                throw new InvalidOperationException($"Expected current rejection {message}, got {rejection.Text}.");
        }
        lines.Add("PASS TOTE consecutive rejections immediately replace the previous response without a history refresh");
    }

    static async Task VerifyTotePublicationOrder(IParcelApplication application, ParcelSnapshot before, ParcelSnapshot after, List<string> lines)
    {
        // Replay the two captured publications without opening a window: no live subscription
        // or fallback timer can mask a stale binding between the two deliveries.
        var op = after.Operations.Single(o => o.PositionId == "left" && o.State == ParcelState.SlotResolved);
        ToteScanRecord[] rows = [new(op.Id, op.ObservedAt, op.ParcelCode, op.Slot, op.State)];
        var refresh = typeof(ToteStationLaneControl).GetMethod("Refresh", BindingFlags.Instance | BindingFlags.NonPublic)!;
        foreach (var historyFirst in new[] { true, false })
        {
            var replay = new SupplyStationWindow(application, null, "standard", workstationPage: WorkstationPages.ToteStation);
            await using var owner = new NativeWindowOwner(replay);
            var vm = replay.ViewModel;
            vm.SetViewport(1366, 768);
            var page = (ToteSupplyStationWindow)((ContentControl)replay.FindName("PageHost")).Content;
            var lane = (ToteStationLaneControl)((Grid)page.FindName("Lanes")).Children[0];
            var count = (TextBlock)lane.FindName("LanePaceText");
            var history = (Expander)lane.FindName("ScanHistory");
            Task Publish(ParcelSnapshot snapshot) => vm.AcceptPublishedSnapshotAsync(snapshot with
                { PublishedTicks = System.Diagnostics.Stopwatch.GetTimestamp() });
            await Publish(before);
            refresh.Invoke(lane, [Array.Empty<ToteScanRecord>()]);
            if (historyFirst) refresh.Invoke(lane, [rows]);
            await Publish(after);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var sku = (TextBlock)lane.FindName("SkuText");
            var quantity = (TextBlock)lane.FindName("QuantityText");
            if (!vm.Left.ShowConfirmedTask || count.Text != UiText.Format("Work.LanePace", 1) || sku.Text != "SYNTH-SKU" || quantity.Text != "1")
                throw new InvalidOperationException($"Tote snapshot historyFirst={historyFirst}: task={vm.Left.ShowConfirmedTask}, count={count.Text}, sku={sku.Text}, quantity={quantity.Text}");
            if (!historyFirst) refresh.Invoke(lane, [rows]);
            if (!Equals(history.Header, UiText.Format("Tote.ScanHistoryCount", 1)) || count.Text != UiText.Format("Work.LanePace", 1))
                throw new InvalidOperationException($"Tote historyFirst={historyFirst}: history={history.Header}, count={count.Text}");
            lines.Add($"PASS TOTE historyFirst={historyFirst} the visible shift count follows the confirmed chute without a timer tick");
        }
    }

    static bool PreviewKey(FrameworkElement control, Key key)
    {
        var input = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(control)!, Environment.TickCount, key)
        { RoutedEvent = Keyboard.PreviewKeyDownEvent };
        control.RaiseEvent(input);
        return input.Handled;
    }

    static double AssertChuteCells(ChuteCodeCells chute, string expected, double expectedEmSize = UiTypography.Barcode)
    {
        var glyphs = GlyphRuns(chute).ToArray();
        if (glyphs.Length != expected.Length)
            throw new InvalidOperationException($"Expected {expected.Length} rendered chute glyphs. Got {glyphs.Length}.");
        var dpi = VisualTreeHelper.GetDpi(chute);
        var cellWidth = Math.Ceiling(0.64 * chute.FontSize * dpi.DpiScaleX) / dpi.DpiScaleX;
        var firstCenter = (chute.ActualWidth - (expected.Length - 1) * cellWidth) / 2;
        for (var i = 0; i < glyphs.Length; i++)
        {
            var run = glyphs[i];
            var font = run.GlyphTypeface;
            var center = run.BaselineOrigin.X + run.AdvanceWidths.Sum() / 2;
            if (!font.FontUri.ToString().EndsWith("notosanscjksc-medium.otf", StringComparison.OrdinalIgnoreCase) ||
                font.Weight.ToOpenTypeWeight() != 500 || Math.Abs(run.FontRenderingEmSize - expectedEmSize) > 0.05 ||
                !run.GlyphIndices.SequenceEqual(new[] { font.CharacterToGlyphMap[expected[i]] }) ||
                Math.Abs(center - (firstCenter + i * cellWidth)) > 0.05)
                throw new InvalidOperationException($"Chute glyph '{expected[i]}' has the wrong face, size or cell center ({center:F2} DIP).");
        }
        return cellWidth;
    }

    static void AssertVisibleInLane(ToteStationLaneControl lane, FrameworkElement element, bool insideScroll)
    {
        var viewport = insideScroll ? (FrameworkElement)ById<ScrollViewer>(lane, "Tote.LaneScroll") : lane;
        var topLeft = element.TranslatePoint(new Point(), viewport);
        var bottomRight = element.TranslatePoint(new Point(element.ActualWidth, element.ActualHeight), viewport);
        if (!element.IsVisible || topLeft.Y < -1 || topLeft.X < -1 ||
            bottomRight.Y > viewport.ActualHeight + 1 || bottomRight.X > viewport.ActualWidth + 1)
            throw new InvalidOperationException($"The lane clips {AutomationProperties.GetAutomationId(element)}: {topLeft}–{bottomRight} in {viewport.RenderSize}.");
    }

    static void AssertUnpackInView(ToteStationLaneControl lane)
    {
        var scroll = ById<ScrollViewer>(lane, "Tote.LaneScroll");
        var heading = ById<TextBlock>(lane, "Tote.ScanHeading");
        var apply = ById<Button>(lane, "Tote.ConfirmUnpack");
        var headingTop = heading.TranslatePoint(new Point(), scroll).Y;
        var applyBottom = apply.TranslatePoint(new Point(0, apply.ActualHeight), scroll).Y;
        if (scroll.VerticalOffset != 0 || headingTop < 0 || applyBottom > scroll.ActualHeight)
            throw new InvalidOperationException($"Unpack must fit in one viewport: heading={headingTop}, button={applyBottom}, viewport={scroll.ActualHeight}, overflow={scroll.ScrollableHeight} DIP.");
    }
}
