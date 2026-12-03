extern alias Fixture;
using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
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
        const string chuteCode = "Wi-08";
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
        container.Text = "TC-2024-0091";
        var plan = (TextBox)page.FindName("PlanInput");
        plan.Text = "3";
        container.Focus();
        plan.Focus();
        var left = await fixture.App.SubmitParcelBarcodeAsync(await fixture.Command("left", historyBarcode), default);
        if (left.OperationId is null) throw new InvalidOperationException(left.Detail);
        await AwaitUi(() => model.Left.ShowConfirmedTask &&
            ((TextBlock)page.FindName("CountText")).Text == UiText.Format("Tote.Progress", 1, 3));
        var leftLane = Visuals<ToteStationLaneControl>(page).Single(lane => ((SupplyStationPositionViewModel)lane.DataContext).PositionId == "left");
        var rightLane = Visuals<ToteStationLaneControl>(page).Single(lane => ((SupplyStationPositionViewModel)lane.DataContext).PositionId == "right");
        var leftHistory = ById<Expander>(leftLane, "Tote.ScanHistory");
        var leftCount = ById<TextBlock>(leftLane, "Tote.LanePaceText");
        if (model.Snapshot?.CurrentShiftAssignments?.GetValueOrDefault("left") != 1 ||
            leftCount.Text != UiText.Format("Work.LanePace", 1) || !Equals(leftHistory.Header, UiText.Format("Tote.ScanHistoryCount", 1)) ||
            ById<TextBlock>(rightLane, "Tote.LanePaceText").Text != UiText.Format("Work.LanePace", 0))
            throw new InvalidOperationException("Tote history and the shift totals are not from the same published frame.");
        lines.Add("PASS TOTE left chute, left shift total and left history advance together while the right total stays zero");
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
            var chute = ById<ChuteCodeCells>(leftLane, "Tote.ChuteValue");
            var copy = ById<Button>(leftLane, "Tote.TargetChute");
            var cellWidth = AssertChuteCells(chute, chuteCode);
            chute.MaxWidth = 3.1 * cellWidth;
            try
            {
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                AssertChuteCells(chute, "Wi…");
                if (!Equals(copy.ToolTip, chuteCode) || AutomationProperties.GetHelpText(copy) != chuteCode)
                    throw new InvalidOperationException("Trimming lost the original chute code in the tooltip or automation.");
                await CaptureChuteToast(window, copy, chuteCode, evidence, "tote-copy-toast", lines);
            }
            finally { chute.ClearValue(FrameworkElement.MaxWidthProperty); }
            lines.Add($"PASS TOTE mixed-case chute glyphs occupy equal {cellWidth:F2} DIP cells in shipped Medium, including the hyphen and digits; ellipsis leaves clipboard text unchanged");
            Apply("en-US", light);
            await Capture(window, 1366, 768, evidence, "pr7a-tote-en-light", lines);
            var rcsStatus = ById<Button>(page, "Workstation.RcsStatus");
            var settingsEntry = ById<Button>(page, "Workstation.Settings");
            var recordsEntry = ById<Button>(page, "Workstation.Records");
            var clock = ById<TextBlock>(page, "Tote.ClockText");
            var toolbar = new FrameworkElement[] { rcsStatus, settingsEntry, recordsEntry, clock };
            var centers = toolbar.Select(control => control.TranslatePoint(new Point(0, control.ActualHeight / 2), page).Y).ToArray();
            var clockRight = clock.TranslatePoint(new Point(clock.ActualWidth, 0), page).X;
            // Layout rounding can place the shorter clock up to a pixel from the button centers.
            var onePixel = 1 / VisualTreeHelper.GetDpi(page).DpiScaleY;
            if (Visuals<Button>(page).Any(button => AutomationProperties.GetAutomationId(button) is
                    "Workstation.CheckRcs" or "Workstation.Mute" or "Workstation.FaultGuide" or "Workstation.ActiveFaultGuide" or "Workstation.Exit") ||
                toolbar.Any(control => !control.IsVisible) || centers.Max() - centers.Min() > onePixel ||
                clockRight > page.ActualWidth - 4)
                throw new InvalidOperationException($"The tote top bar contains obsolete actions, wraps or clips its clock. Centers: {string.Join(", ", centers)}. Clock right: {clockRight:F1} / {page.ActualWidth:F1}.");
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
            await Capture(window, 1366, 768, evidence, "pr7a-tote-unpack-en-light", lines);
            AssertUnpackInView(rightLane);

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
            await AwaitUi(() => window.OwnedWindows.OfType<ToteEndSupplyConfirmWindow>().Any(dialog => dialog.IsVisible));
            var confirm = window.OwnedWindows.OfType<ToteEndSupplyConfirmWindow>().Single();
            var cancel = Visuals<Button>(confirm).Single(button => button.IsCancel);
            if (!cancel.IsDefault || !cancel.IsKeyboardFocused || localResets.Count != 0)
                throw new InvalidOperationException("Tote shortage confirmation must focus cancel and retain the session.");
            CaptureInternal(evidence, "tote-station-end-supply-modal-ru", (FrameworkElement)confirm.Content, lines);
            confirm.Close();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            if (localResets.Count != 0 || container.Text != "TC-2024-0091")
                throw new InvalidOperationException("Canceling shortage confirmation cleared the tote.");

            var beforeEnd = fixture.Peer.Requests.Count;
            Press(end);
            await AwaitUi(() => window.OwnedWindows.OfType<ToteEndSupplyConfirmWindow>().Any(dialog => dialog.IsVisible));
            confirm = window.OwnedWindows.OfType<ToteEndSupplyConfirmWindow>().Single();
            Press(Visuals<Button>(confirm).Single(button => AutomationProperties.GetAutomationId(button) == "Tote.ForceEnd"));
            await AwaitUi(() => localResets.Count == 1 && container.Text.Length == 0);
            if (localResets[0] != new ToteSessionSummary(1, 3) || fixture.Peer.Requests.Count != beforeEnd)
                throw new InvalidOperationException("Ending a local tote changed external requests or lost its count.");
            var removal = Visuals<Button>(page).Single(button => AutomationProperties.GetAutomationId(button) == "Tote.ConfirmUnpack" && button.IsVisible);
            if (!removal.IsEnabled) throw new InvalidOperationException("An actual NEED_UNPACK result did not permit removal confirmation.");
            Press(removal);
            await AwaitUi(() => model.Right.CurrentRound is null);
            if (fixture.Peer.Requests.Count != beforeEnd)
                throw new InvalidOperationException("Unpack removal issued a second destination request.");
        }
        finally { Apply("zh-CN", light); }
    }

    static double AssertChuteCells(ChuteCodeCells chute, string expected, double expectedEmSize = 34)
    {
        var glyphs = GlyphRuns(chute).ToArray();
        if (glyphs.Length != expected.Length)
            throw new InvalidOperationException($"Expected {expected.Length} rendered chute glyphs. Got {glyphs.Length}.");
        var dpi = VisualTreeHelper.GetDpi(chute);
        var cellWidth = Math.Ceiling(chute.FontSize * dpi.DpiScaleX) / dpi.DpiScaleX;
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

    static void AssertUnpackInView(ToteStationLaneControl lane)
    {
        var scroll = ById<ScrollViewer>(lane, "Tote.LaneScroll");
        var heading = ById<TextBlock>(lane, "Tote.ScanHeading");
        var apply = ById<Button>(lane, "Tote.ConfirmUnpack");
        var headingTop = heading.TranslatePoint(new Point(), scroll).Y;
        var applyBottom = apply.TranslatePoint(new Point(0, apply.ActualHeight), scroll).Y;
        if (scroll.VerticalOffset != 0 || scroll.ScrollableHeight > 1 || headingTop < 0 || applyBottom > scroll.ActualHeight)
            throw new InvalidOperationException($"Unpack must fit in one viewport: heading={headingTop}, button={applyBottom}, viewport={scroll.ActualHeight}, overflow={scroll.ScrollableHeight} DIP.");
    }
}
