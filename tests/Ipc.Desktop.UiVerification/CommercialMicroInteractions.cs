extern alias Fixture;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Ipc.Presentation.Wpf;
using Ipc.Application.Sportmaster.Desktop;
using ManualSupplyHarness = Fixture::ManualSupplyHarness;

static partial class Program
{
    static async Task CaptureClassicCopyEvidence(string root, string evidence, List<string> lines)
    {
        var resources = System.Windows.Application.Current.Resources;
        var themes = new WorkstationThemeManager();
        var localization = new WorkstationLocalizationManager();
        var light = WorkstationThemeManager.BuiltInThemes.Single(theme => theme.Id == WorkstationThemeManager.IndustrialLightId);
        var dark = WorkstationThemeManager.BuiltInThemes.Single(theme => theme.Id == WorkstationThemeManager.IndustrialDarkId);
        try
        {
            foreach (var (locale, theme, file) in new[]
            {
                ("zh-CN", light, "pr7a-supply-zh-light"),
                ("ru-RU", dark, "pr7a-supply-ru-dark")
            })
            {
                await using var fixture = new ManualSupplyHarness(root, Path.Combine(evidence, file + "-fixture"), deferred: false);
                fixture.Peer.HeartbeatTransform = body => body.Replace("\"TASKING\"", "\"IDLE\"", StringComparison.Ordinal);
                fixture.Peer.ReplySlot = "CH-08";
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
                await CaptureChuteToast(window, copy, "CH-08", evidence, file, lines);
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
            Press(copy);
            await AwaitUi(() => toast.IsVisible);
            var message = ById<TextBlock>(toast, "Workstation.ToastMessage").Text;
            if (message != UiText.Format("Work.ChuteCopied", expected) || Clipboard.GetText() != expected)
                throw new InvalidOperationException("Chute copy did not return the exact code: " + message);
            if (!ReferenceEquals(focus, Keyboard.FocusedElement) || toast.IsHitTestVisible || toast.Focusable)
                throw new InvalidOperationException("Chute feedback interrupted the focused input or accepted input itself.");
            await Capture(window, 1366, 768, evidence, file, lines);
            if (!toast.IsVisible) throw new InvalidOperationException("The toast expired before the requested evidence could be captured.");
        }
        finally
        {
            if (clipboard is null) Clipboard.Clear();
            else Clipboard.SetDataObject(clipboard, copy: true);
        }
        await AwaitUi(() => !toast.IsVisible);
        lines.Add("PASS TOAST exact chute copied, focus retained, feedback faded");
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
