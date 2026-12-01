using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Ipc.Platform;
using Ipc.Presentation.Wpf;

namespace Ipc.Application.ParcelFlow.Desktop;

// A compact view of the existing authority. It owns no session or renewal state.
public sealed class ManagementModeMenu : Button
{
    public static readonly DependencyProperty StatusProperty = DependencyProperty.Register(nameof(Status), typeof(ManagementModeStatus), typeof(ManagementModeMenu),
        new PropertyMetadata(new ManagementModeStatus(false, false, null), (owner, _) => ((ManagementModeMenu)owner).Refresh()));
    public ManagementModeStatus Status { get => (ManagementModeStatus)GetValue(StatusProperty); set => SetValue(StatusProperty, value); }
    string? unauthorizedLabel;
    public string UnauthorizedLabel { get => unauthorizedLabel ?? UiText.Get("Ops.ReadOnly"); set { unauthorizedLabel = value; Refresh(); } }
    public event RoutedEventHandler? ModeActionRequested;
    public event RoutedEventHandler? RenewalRequested;
    readonly System.Windows.Threading.DispatcherTimer countdown = new() { Interval = TimeSpan.FromSeconds(1) };
    readonly MenuItem renew = new();
    readonly TextBlock label = new();
    readonly MenuItem expires = new() { IsEnabled = false };
    readonly MenuItem action = new();
    readonly ContextMenu menu = new() { FontFamily = UiTypography.Interface, FontSize = UiTypography.Body };
    public ManagementModeMenu()
    {
        SetResourceReference(FocusVisualStyleProperty, "FocusRing");
        FontSize = UiTypography.Body; FontWeight = FontWeights.Normal; MinHeight = 44; Padding = new(10, 6, 10, 6);
        SetResourceReference(BackgroundProperty, "Soft"); SetResourceReference(ForegroundProperty, "Muted"); BorderBrush = Brushes.Transparent;
        var content = new StackPanel { Orientation = Orientation.Horizontal };
        content.Children.Add(new System.Windows.Shapes.Path { Data = Geometry.Parse("M3,7 V4 A4,4 0 0 1 11,4 V7 M1,7 H13 V17 H1 Z M7,10 V14"), Width = 14, Height = 17, StrokeThickness = 1.3, Stretch = Stretch.Uniform, Margin = new(0, 0, 7, 0) });
        content.Children.Add(label);
        content.Children.Add(new System.Windows.Shapes.Path { Data = Geometry.Parse("M0,0 L4,4 L8,0"), Width = 8, Height = 4, StrokeThickness = 1.3, Stretch = Stretch.Uniform, Margin = new(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center });
        foreach (var icon in content.Children.OfType<System.Windows.Shapes.Path>())
            icon.SetBinding(System.Windows.Shapes.Shape.StrokeProperty, new System.Windows.Data.Binding(nameof(Foreground)) { Source = this });
        Content = content;
        menu.Items.Add(expires); menu.Items.Add(renew); menu.Items.Add(action);
        renew.Click += (_, _) => RenewalRequested?.Invoke(this, new RoutedEventArgs());
        countdown.Tick += (_, _) => Refresh();
        Loaded += (_, _) => { countdown.Start(); Refresh(); };
        Unloaded += (_, _) => { countdown.Stop(); menu.IsOpen = false; };
        action.Click += (_, _) => ModeActionRequested?.Invoke(this, new RoutedEventArgs());
        ContextMenu = menu; Refresh();
        SetResourceReference(System.Windows.Automation.AutomationProperties.NameProperty, "Management.Menu");
    }
    protected override void OnClick()
    {
        Refresh(); menu.PlacementTarget = this; menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom; menu.IsOpen = true;
    }
    void Refresh()
    {
        if (label is null) return;
        var current = Status;
        var remaining = (current.ExpiresAt - DateTimeOffset.UtcNow).GetValueOrDefault();
        var granted = current.Authorized && remaining > TimeSpan.Zero;
        var expiring = granted && remaining < TimeSpan.FromMinutes(5);
        label.Text = !current.Available ? UiText.Get("Management.Unavailable") : granted ?
            UiText.Format("Management.Remaining", (int)remaining.TotalMinutes, remaining.Seconds) : UnauthorizedLabel;
        SetResourceReference(ForegroundProperty, expiring ? "OperatorWarning" : "Muted");
        ToolTip = UiText.Get(expiring ? "Management.ExpirySoon" : "Management.Menu");
        renew.Header = UiText.Get("Ops.RenewAccess");
        renew.Visibility = granted && RenewalRequested is not null ? Visibility.Visible : Visibility.Collapsed;
        expires.Visibility = granted ? Visibility.Visible : Visibility.Collapsed;
        expires.Header = UiText.Format("Ops.GrantExpires", current.ExpiresAt?.ToLocalTime().ToString("HH:mm"));
        action.Header = UiText.Get(granted ? "Management.Exit" : current.Configured || current.HasUnsupportedCredentials ? "Ops.VerifyPassword" : "Management.SetPassword");
        action.IsEnabled = current.Available;
    }
}
