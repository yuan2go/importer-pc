using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Ipc.Application.Contracts;
using Ipc.Presentation.Wpf;

namespace Ipc.Application.ParcelFlow.Desktop;

public sealed partial class ParameterSettingsControl
{
    void AddCameraDiscovery(ObjectPage page, ParameterEditorModel model)
    {
        var scan = new Button { Content = UiText.Get("Discovery.Title"), MinHeight = 44, Margin = new(12, 0, 0, 0) };
        AutomationProperties.SetAutomationId(scan, "CameraDiscovery.Open");
        var header = new DockPanel { Margin = new(0, 0, 0, 8) };
        var heading = (TextBlock)page.Body.Children[0];
        page.Body.Children.RemoveAt(0);
        heading.VerticalAlignment = VerticalAlignment.Center;
        DockPanel.SetDock(scan, Dock.Right);
        header.Children.Add(scan);
        header.Children.Add(heading);
        page.Body.Children.Insert(0, header);
        scan.Click += (_, _) =>
        {
            if (Window.GetWindow(this) is not { } owner || !ReferenceEquals(Model, model)) return;
            scan.IsEnabled = false;
            scan.Content = UiText.Get("Discovery.Scanning");
            try { ShowCameraDiscovery(owner, model); }
            finally { scan.Content = UiText.Get("Discovery.Title"); scan.IsEnabled = true; }
        };
    }

    sealed record DiscoveryEngine(string Id, string Label);

    void ShowCameraDiscovery(Window owner, ParameterEditorModel model)
    {
        var readers = model.Readers.Where(reader => reader.IsSimpleCamera && reader.Provider?.Implementation == "hikrobot-mvs-reader").ToArray();
        string Engine(CapabilityDraft reader) => ParameterEditorModel.CameraField(reader, "reader.engine");
        var engines = readers.Select(Engine).Distinct().Select(engine => new DiscoveryEngine(engine,
            UiText.Authored(engine == "mvid-native" ? "海康原生识码" : "软件识码"))).ToArray();
        var window = new Window
        {
            Owner = owner, Title = UiText.Get("Discovery.Title"), WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Width = 920, Height = 520, MinWidth = 740, MinHeight = 360, ShowInTaskbar = false
        };
        AutomationProperties.SetAutomationId(window, "CameraDiscovery.Dialog");
        UiTypography.Apply(window);
        window.SetResourceReference(BackgroundProperty, "Background");
        var panel = new DockPanel();
        window.Content = Themed(new Border { Padding = new(20), Child = panel }, Border.BackgroundProperty, "Background");
        var top = new DockPanel { Margin = new(0, 0, 0, 12) };
        var again = new Button { Content = UiText.Get("Discovery.Rescan"), MinHeight = 44, Margin = new(12, 0, 0, 0) };
        AutomationProperties.SetAutomationId(again, "CameraDiscovery.Rescan");
        DockPanel.SetDock(again, Dock.Right);
        top.Children.Add(again);
        var choice = new ComboBox { ItemsSource = engines, DisplayMemberPath = "Label", SelectedIndex = 0, MinHeight = 44,
            Visibility = engines.Length > 1 ? Visibility.Visible : Visibility.Collapsed };
        AutomationProperties.SetName(choice, UiText.Get("Discovery.Engine"));
        DockPanel.SetDock(choice, Dock.Right);
        top.Children.Add(choice);
        var status = Text("");
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        top.Children.Add(status);
        DockPanel.SetDock(top, Dock.Top);
        panel.Children.Add(top);

        var close = new Button { Content = UiText.Get("Common.Close"), IsCancel = true, MinHeight = 44, HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new(0, 12, 0, 0) };
        DockPanel.SetDock(close, Dock.Bottom);
        panel.Children.Add(close);
        var rows = new StackPanel();
        panel.Children.Add(new ScrollViewer { Content = rows, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        string Bound(DiscoveredCamera camera)
        {
            if (camera.HasIpConflict) return UiText.Get("Discovery.IpConflict");
            var sides = readers.Where(reader => ParameterEditorModel.CameraField(reader, "device.ip") == camera.Ip ||
                ParameterEditorModel.CameraField(reader, "device.serial") == camera.Serial).Select(reader => reader.Role == "left" ? UiText.Get("Common.CamerasLeft") : UiText.Get("Common.CamerasRight")).ToArray();
            return sides.Length == 0 ? UiText.Get("Discovery.Unassigned") : UiText.Format("Discovery.Assigned", string.Join(" · ", sides));
        }
        Grid Columns()
        {
            var row = new Grid();
            foreach (var width in new[] { 130, 126, 132, 174, 0 })
                row.ColumnDefinitions.Add(new() { Width = width == 0 ? new(1, GridUnitType.Star) : new(width) });
            return row;
        }
        static void Cell(Grid row, UIElement content, int column) { Grid.SetColumn(content, column); row.Children.Add(content); }
        bool scanning = false;
        async Task Scan()
        {
            if (scanning) return;
            rows.Children.Clear();
            if (choice.SelectedItem is not DiscoveryEngine target)
            { status.Text = UiText.Get("Discovery.NoEngine"); again.IsEnabled = false; return; }
            scanning = true; again.IsEnabled = choice.IsEnabled = false;
            status.Text = UiText.Get("Discovery.Scanning");
            try
            {
                var cameras = await model.CameraDiscoverer!(target.Id);
                if (!window.IsVisible) return;
                status.Text = cameras.Length == 0 ? UiText.Get("Discovery.NoCamera") :
                    UiText.Format("Discovery.CamerasFound", cameras.Length);
                if (cameras.Length == 0) return;
                var header = Columns();
                header.Margin = new(16, 0, 16, 0);
                foreach (var (label, index) in new[] { "IPv4 地址", UiText.Get("Discovery.Model"), UiText.Get("Discovery.Serial"), UiText.Get("Discovery.Status") }.Select((label, index) => (label, index)))
                    Cell(header, Text(label, true), index);
                rows.Children.Add(header);
                foreach (var camera in cameras)
                {
                    var row = Columns();
                    foreach (var (value, index) in new[] { camera.Ip, camera.Model, camera.Serial, Bound(camera) }.Select((value, index) => (value, index)))
                    {
                        var cell = Text(value); cell.VerticalAlignment = VerticalAlignment.Center; cell.Margin = new(0, 2, 8, 2);
                        if (index == 3 && camera.HasIpConflict)
                        {
                            AutomationProperties.SetAutomationId(cell, "CameraDiscovery.IpConflict");
                            cell.SetResourceReference(TextBlock.ForegroundProperty, "Danger");
                        }
                        Cell(row, cell, index);
                    }
                    var actions = new WrapPanel();
                    foreach (var side in new[] { "left", "right" })
                    {
                        var reader = readers.SingleOrDefault(reader => reader.Role == side);
                        var blocked = camera.HasIpConflict ? UiText.Get("Discovery.IpConflict") :
                            reader is null || Engine(reader) != target.Id ? UiText.Get("Discovery.RescanEngine") :
                            model.OtherCameraOwns(reader, camera) ? UiText.Get("Discovery.AssignedElsewhere") : "";
                        var bind = new Button { Content = side == "left" ? UiText.Get("Discovery.BindLeft") : UiText.Get("Discovery.BindRight"), MinHeight = 44,
                            IsEnabled = blocked.Length == 0, Margin = new(0, 2, 4, 2), ToolTip = blocked.Length == 0 ? null : blocked };
                        AutomationProperties.SetAutomationId(bind, side == "left" ? "CameraDiscovery.BindLeft" : "CameraDiscovery.BindRight");
                        ToolTipService.SetShowOnDisabled(bind, true);
                        bind.Click += (_, _) =>
                        {
                            try
                            {
                                if (!IsEnabled || !ReferenceEquals(Model, model)) throw new InvalidOperationException(UiText.Get("Discovery.UnlockAgain"));
                                model.BindDiscoveredCamera(reader!, camera, target.Id); window.Close();
                            }
                            catch (InvalidOperationException error) { status.Text = error.Message; }
                        };
                        actions.Children.Add(bind);
                    }
                    Cell(row, actions, 4);
                    rows.Children.Add(Card(row));
                }
            }
            catch (Exception error)
            {
                status.Text = ChineseInterfaceText.ParameterMessage(error.Message, UiText.Get("Discovery.ScanFailed"));
            }
            finally { scanning = false; again.IsEnabled = choice.IsEnabled = true; }
        }
        again.Click += async (_, _) => await Scan();
        choice.SelectionChanged += async (_, _) => { if (window.IsVisible) await Scan(); };
        window.Loaded += async (_, _) => { close.Focus(); await Scan(); };
        window.ShowDialog();
    }
}
