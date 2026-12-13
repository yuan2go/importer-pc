using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

static partial class Program
{
    static void Press(Button button) =>
        button.Dispatcher.BeginInvoke(new Action(() => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent))));

    static async Task Capture(Window window, double width, double height, string evidence, string name, List<string> lines)
    {
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        var client = (FrameworkElement)window.Content;
        if (Math.Abs(client.ActualWidth - width) >= 1 || Math.Abs(client.ActualHeight - height) >= 1)
        {
            await NativeClientSize.Set(window, client, width, height);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        }
        window.UpdateLayout();
        CaptureInternal(evidence, name, client, lines);
    }

    static IEnumerable<T> Visuals<T>(DependencyObject root) where T : DependencyObject
    {
        if (root is T match) yield return match;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            foreach (var child in Visuals<T>(VisualTreeHelper.GetChild(root, i)))
                yield return child;
    }

    static T ById<T>(DependencyObject root, string id) where T : DependencyObject =>
        Visuals<T>(root).Single(element => System.Windows.Automation.AutomationProperties.GetAutomationId(element) == id);

    static async Task AwaitUi(Func<bool> ready)
    {
        var started = Stopwatch.GetTimestamp();
        do
        {
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            if (ready()) return;
            await Task.Delay(25);
        } while (Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(20));
        throw new TimeoutException("Native page did not become ready.");
    }
}
