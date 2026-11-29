using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace Ipc.Presentation.Wpf;

public partial class WorkstationToastHost : UserControl
{
    static readonly Geometry CheckIcon = (Geometry)Geometry.Parse("M 1,6 L 5,10 13,2").GetAsFrozen();
    static readonly Geometry WarningIcon = (Geometry)Geometry.Parse("M 7,1 L 7,8 M 7,11 L 7,12").GetAsFrozen();

    readonly DispatcherTimer hold = new() { Interval = TimeSpan.FromMilliseconds(1500) };
    DoubleAnimation? fade;

    public WorkstationToastHost()
    {
        InitializeComponent();
        hold.Tick += Fade;
        Unloaded += (_, _) => Dismiss();
    }

    public void Show(string message, bool warning = false)
    {
        Dismiss();
        if (!IsLoaded) return;
        Toast.SetResourceReference(StyleProperty, warning ? "StatusPillWarning" : "StatusPillSuccess");
        Icon.Data = warning ? WarningIcon : CheckIcon;
        Icon.SetResourceReference(Shape.StrokeProperty, warning ? "OperatorWarning" : "OperatorSuccess");
        Message.Text = message;
        Visibility = Visibility.Visible;
        if (UIElementAutomationPeer.CreatePeerForElement(Message) is { } peer)
            peer.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
        hold.Start();
    }

    void Fade(object? sender, EventArgs args)
    {
        hold.Stop();
        fade = new DoubleAnimation(0, TimeSpan.FromMilliseconds(180));
        fade.Completed += FadeCompleted;
        BeginAnimation(OpacityProperty, fade);
    }

    void FadeCompleted(object? sender, EventArgs args) => Dismiss();

    void Dismiss()
    {
        hold.Stop();
        if (fade is not null)
        {
            fade.Completed -= FadeCompleted;
            BeginAnimation(OpacityProperty, null);
            fade = null;
        }
        Visibility = Visibility.Collapsed;
        Message.Text = "";
    }
}
