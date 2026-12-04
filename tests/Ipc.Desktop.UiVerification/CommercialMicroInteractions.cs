extern alias Fixture;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Threading;
using Ipc.Presentation.Wpf;
using Ipc.Application.Sportmaster.Desktop;
using ManualSupplyHarness = Fixture::ManualSupplyHarness;

static partial class Program
{
    static async Task CaptureClassicCopyEvidence(string root, string evidence, List<string> lines)
    {
        const string chuteCode = "Wi-08";
        var resources = System.Windows.Application.Current.Resources;
        var themes = new WorkstationThemeManager();
        var localization = new WorkstationLocalizationManager();
        var light = WorkstationThemeManager.BuiltInThemes.Single(theme => theme.Id == WorkstationThemeManager.IndustrialLightId);
        var dark = WorkstationThemeManager.BuiltInThemes.Single(theme => theme.Id == WorkstationThemeManager.IndustrialDarkId);
        try
        {
            foreach (var (locale, theme, file) in new[]
            {
                ("zh-CN", light, "zh-light"),
                ("en-US", light, "en-light"),
                ("ru-RU", dark, "ru-dark")
            })
            {
                await using var fixture = new ManualSupplyHarness(root, Path.Combine(evidence, file + "-fixture"), deferred: false);
                fixture.Peer.HeartbeatTransform = body => body.Replace("\"TASKING\"", "\"IDLE\"", StringComparison.Ordinal);
                fixture.Peer.ReplySlot = chuteCode;
                await fixture.StartAsync();
                foreach (var camera in fixture.Factory.Cameras.Values) camera.ConfirmConnected();
                localization.Apply(resources, locale);
                themes.Apply(resources, theme);
                var window = new SupplyStationWindow(fixture.App, null, "standard");
                await using var owner = new NativeWindowOwner(window);
                window.Show();
                await AwaitUi(() => window.ViewModel.Left.CanSubmitBarcode);
                await NativeClientSize.Set(window, (FrameworkElement)window.Content, 1366, 768);
                var result = await fixture.App.SubmitParcelBarcodeAsync(await fixture.Command("left", "6950123456833"), default);
                if (result.OperationId is null) throw new InvalidOperationException(result.Detail);
                await AwaitUi(() => window.ViewModel.Left.ShowConfirmedTask);
                var shiftCount = window.ViewModel.Snapshot?.CurrentShiftAssignments?.GetValueOrDefault("left");
                var paceBadge = ById<TextBlock>(window, "Workstation.PaceBadge");
                var compact = window.ViewModel.IsCompact;
                var totalPrefix = UiText.Format(compact ? "Work.PaceCompact" : "Work.Pace", 1, "\t").Split('\t')[0];
                if (shiftCount != 1 || !paceBadge.Text.StartsWith(totalPrefix, StringComparison.Ordinal))
                    throw new InvalidOperationException("Classic total and lane count differ in the same snapshot.");
                var notReturned = UiText.Get("Work.NotReturned");
                if (window.ViewModel.Left.WaveNo != notReturned || window.ViewModel.Left.ResponseQuantity != notReturned ||
                    (locale == "ru-RU" && System.Text.RegularExpressions.Regex.IsMatch(notReturned, @"\p{IsCJKUnifiedIdeographs}")))
                    throw new InvalidOperationException("Classic missing task fields did not use the current language.");
                var copy = Visuals<Button>(window).Single(button => button.IsVisible &&
                    System.Windows.Automation.AutomationProperties.GetAutomationId(button) == "Workstation.CopyChute");
                var rendered = Visuals<ChuteCodeCells>(window).Single(element => element.IsVisible &&
                    AutomationProperties.GetAutomationId(element) == "Workstation.CurrentSlot");
                var fullWidth = AssertChuteCells(rendered, chuteCode, window.ViewModel.Left.DisplaySlotFontSize);
                if ((UIElementAutomationPeer.CreatePeerForElement(rendered)?.GetName()) != chuteCode ||
                    (string?)copy.ToolTip != chuteCode || AutomationProperties.GetName(copy) != chuteCode)
                    throw new InvalidOperationException("The classic chute lost its accessible full code.");
                await Capture(window, 1366, 768, evidence, "pr7b-supply-chute-cells-" + file, lines);
                if (!rendered.IsVisible)
                    throw new InvalidOperationException("The classic chute cleared before the evidence was captured.");
                if (!double.IsPositiveInfinity(rendered.MaxWidth))
                    throw new InvalidOperationException("The normal chute cells must let the enclosing Viewbox fit the full code.");
                rendered.MaxWidth = 3.1 * fullWidth;
                try
                {
                    await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                    AssertChuteCells(rendered, "Wi…", window.ViewModel.Left.DisplaySlotFontSize);
                    await CaptureChuteToast(window, copy, chuteCode, evidence, "supply-copy-trimmed-" + file, lines);
                }
                finally { rendered.ClearValue(FrameworkElement.MaxWidthProperty); }
                await CaptureChuteToast(window, copy, chuteCode, evidence, "pr7a-supply-" + file, lines);

                var before = await fixture.App.SnapshotAsync();
                var requests = fixture.Peer.Requests.Count;
                Press(ById<Button>(window, "Workstation.Settings"));
                await AwaitUi(() => window.OwnedWindows.OfType<StationSettingsWindow>().Any(settings => settings.IsVisible));
                var settings = window.OwnedWindows.OfType<StationSettingsWindow>().Single();
                await using var settingsOwner = new NativeWindowOwner(settings);
                var entry = ById<Button>(settings, "Settings.FaultGuide");
                Press(entry);
                await AwaitUi(() => settings.OwnedWindows.OfType<FaultQuickReferenceWindow>().Any(guide => guide.IsVisible));
                var guide = settings.OwnedWindows.OfType<FaultQuickReferenceWindow>().Single();
                var cards = ById<ItemsControl>(guide, "FaultGuide.Cards");
                var search = ById<TextBox>(guide, "FaultGuide.Search");
                search.Text = "CP-STORAGE";
                await AwaitUi(() => cards.Items.Count == 1);
                search.Text = UiText.Get("Field.Fault.HEALTH.Symptom");
                await AwaitUi(() => cards.Items.Count == 1);
                search.Clear();
                await AwaitUi(() => cards.Items.Count == 5);
                await Capture(guide, 1120, 710, evidence, "pr7b-fault-guide-" + file, lines);
                await Capture(guide, 1120, 710, evidence, "fault-guide-" + locale[..2], lines);
                var stepLists = Visuals<ItemsControl>(cards).Where(list => !ReferenceEquals(list, cards)).ToArray();
                if (stepLists.Length != 5 || !stepLists.Select(list => list.Items.Count).Order().SequenceEqual(new[] { 2, 3, 3, 3, 3 }))
                    throw new InvalidOperationException("The fault guide must render each action as an individual numbered step.");
                var scroll = Visuals<ScrollViewer>(guide).Single(view => ReferenceEquals(view.Content, cards));
                if (scroll.ScrollableHeight > 1 || !window.IsEnabled || !settings.IsEnabled)
                    throw new InvalidOperationException($"Fault guide extra scroll: {scroll.ScrollableHeight:F1} DIP, workstation enabled: {window.IsEnabled}.");
                guide.Close();
                var after = await fixture.App.SnapshotAsync();
                var assignment = await fixture.App.OperationAsync(result.OperationId);
                if (before.RuntimeId != after.RuntimeId || before.Paused != after.Paused ||
                    requests != fixture.Peer.Requests.Count || assignment is not { State: Ipc.Application.Contracts.ParcelState.SlotResolved } ||
                    assignment.Slot != chuteCode)
                    throw new InvalidOperationException($"Fault guide changed runtime/pause, request count or assignment: pause {before.Paused}->{after.Paused}, requests {requests}->{fixture.Peer.Requests.Count}, operation {assignment?.State}.");
                lines.Add($"PASS FIELD {locale} classic chute cells and modeless five-card fault guide; scroll {scroll.ScrollableHeight:F1} DIP");
            }
        }
        finally
        {
            localization.Apply(resources, "zh-CN");
            themes.Apply(resources, light);
        }
    }

    static async Task CaptureChuteToast(Window window, Button copy, string expected, string evidence, string file, List<string> lines)
    {
        var toast = ById<WorkstationToastHost>(window, "Workstation.Toast");
        var focus = Keyboard.FocusedElement;
        var clipboard = Clipboard.GetDataObject();
        try
        {
            var message = "";
            var confirmation = UiText.Format("Work.ChuteCopied", expected);
            var copied = false;
            for (var attempt = 0; attempt < 3 && !copied; attempt++)
            {
                await AwaitUi(() => !toast.IsVisible);
                Press(copy);
                await AwaitUi(() => toast.IsVisible);
                message = ById<TextBlock>(toast, "Workstation.ToastMessage").Text;
                // A desktop clipboard monitor can hold the clipboard between the
                // click and the test read. Keep requiring the exact code and toast.
                for (var read = 0; read < 6 && !copied; read++)
                {
                    try { copied = message == confirmation && Clipboard.GetText() == expected; }
                    catch (System.Runtime.InteropServices.COMException error) when (ClipboardBusy(error)) { }
                    if (!copied) await Task.Delay(50);
                }
            }
            if (!copied) throw new InvalidOperationException("Chute copy did not return the exact code: " + message);
            if (!ReferenceEquals(focus, Keyboard.FocusedElement) || toast.IsHitTestVisible || toast.Focusable)
                throw new InvalidOperationException("Chute feedback interrupted the focused input or accepted input itself.");
            await Capture(window, 1366, 768, evidence, file, lines);
            if (!toast.IsVisible) throw new InvalidOperationException("The toast expired before the requested evidence could be captured.");
        }
        finally
        {
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    if (clipboard is null) Clipboard.Clear();
                    else Clipboard.SetDataObject(clipboard, copy: true);
                    break;
                }
                catch (System.Runtime.InteropServices.COMException error) when (ClipboardBusy(error) && attempt < 9)
                {
                    await Task.Delay(50);
                }
            }
        }
        await AwaitUi(() => !toast.IsVisible);
        lines.Add("PASS TOAST exact chute copied, focus retained, feedback faded");

        static bool ClipboardBusy(System.Runtime.InteropServices.COMException error) => error.HResult == unchecked((int)0x800401D0);
    }

    static async Task VerifyToastLifetime(List<string> lines)
    {
        var parent = new StackPanel();
        var window = new Window { Content = parent, Width = 320, Height = 120, ShowInTaskbar = false };
        window.Show();
        try
        {
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var detached = ShowAndDetachToast(parent);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            for (var attempt = 0; attempt < 3 && detached.IsAlive; attempt++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            }
            if (detached.IsAlive) throw new InvalidOperationException("A detached toast host was retained by its timer or animation.");
            lines.Add("PASS TOAST dismiss on unload releases the toast host");
        }
        finally { window.Close(); }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static WeakReference ShowAndDetachToast(StackPanel parent)
    {
        var host = new WorkstationToastHost();
        parent.Children.Add(host);
        Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
        host.Show("CH-08");
        if (!host.IsVisible) throw new InvalidOperationException("The toast lifetime fixture did not start its timer.");
        parent.Children.Remove(host);
        return new(host);
    }
}
