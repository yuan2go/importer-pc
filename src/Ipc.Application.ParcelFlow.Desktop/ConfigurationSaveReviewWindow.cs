using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using Ipc.Presentation.Wpf;

namespace Ipc.Application.ParcelFlow.Desktop;

static class ConfigurationSaveReviewWindow
{
    static TextBlock Heading(string text, double size, double top) => new TextBlock { Text = text, FontSize = size, FontWeight = UiTypography.Emphasis, Margin = new(0, top, 0, 8), TextWrapping = TextWrapping.Wrap }.Themed(TextBlock.ForegroundProperty, "Ink");
    static TextBlock Note(string text) => new TextBlock { Text = text, FontSize = UiTypography.Body, TextWrapping = TextWrapping.Wrap, Margin = new(0, 0, 0, 8) }.Themed(TextBlock.ForegroundProperty, "Muted");
    static DataGrid ChangeTable(ConfigurationChangeItem[] changes)
    {
        var table = new DataGrid
        {
            ItemsSource = changes,
            IsReadOnly = true,
            AutoGenerateColumns = false,
            CanUserAddRows = false,
            CanUserDeleteRows = false,
            CanUserResizeRows = false,
            HeadersVisibility = DataGridHeadersVisibility.Column,
            GridLinesVisibility = DataGridGridLinesVisibility.Horizontal,
            BorderThickness = new(1),
            RowHeaderWidth = 0,
            RowHeight = double.NaN,
            MinRowHeight = 44,
            MinHeight = 80,
            FontSize = UiTypography.Body,
            SelectionMode = DataGridSelectionMode.Single
        };
        var textStyle = new Style(typeof(TextBlock)); textStyle.Setters.Add(new Setter(TextBlock.TextWrappingProperty, TextWrapping.Wrap)); textStyle.Setters.Add(new Setter(FrameworkElement.MarginProperty, new Thickness(8)));
        table.Columns.Add(new DataGridTextColumn { Header = UiText.Get("Common.Settings"), Binding = new Binding(nameof(ConfigurationChangeItem.Label)), Width = new(2, DataGridLengthUnitType.Star), ElementStyle = textStyle });
        table.Columns.Add(new DataGridTextColumn { Header = UiText.Get("Settings.ChangePage"), Binding = new Binding(nameof(ConfigurationChangeItem.Location)), Width = new(1.5, DataGridLengthUnitType.Star), ElementStyle = textStyle });
        table.Columns.Add(new DataGridTextColumn { Header = UiText.Get("Settings.ChangeBefore"), Binding = new Binding(nameof(ConfigurationChangeItem.Before)), Width = new(1.5, DataGridLengthUnitType.Star), ElementStyle = textStyle });
        table.Columns.Add(new DataGridTextColumn { Header = UiText.Get("Settings.ChangeAfter"), Binding = new Binding(nameof(ConfigurationChangeItem.After)), Width = new(1.5, DataGridLengthUnitType.Star), ElementStyle = textStyle });
        table.Columns.Add(new DataGridTextColumn { Header = UiText.Get("Settings.ChangeActivation"), Binding = new Binding(nameof(ConfigurationChangeItem.Activation)), Width = new(1.4, DataGridLengthUnitType.Star), ElementStyle = textStyle });
        var rowStyle = new Style(typeof(DataGridRow)); rowStyle.Setters.Add(new Setter(FrameworkElement.ToolTipProperty, new Binding(nameof(ConfigurationChangeItem.Label)))); rowStyle.Setters.Add(new Setter(AutomationProperties.NameProperty, new Binding(nameof(ConfigurationChangeItem.Label)))); table.RowStyle = rowStyle;
        table.SetResourceReference(DataGrid.HorizontalGridLinesBrushProperty, "Line"); table.SetResourceReference(Control.BorderBrushProperty, "Line"); table.SetResourceReference(Control.BackgroundProperty, "Surface");
        AutomationProperties.SetName(table, UiText.Get("Param.ViewChanges")); return table;
    }
    public static void ShowChanges(Window? owner, ConfigurationChangeItem[] changes, string revision)
    {
        var body = new DockPanel { Margin = new(24) }; var close = new Button { Content = UiText.Get("Settings.Back"), IsCancel = true, IsDefault = true, MinHeight = 44, HorizontalAlignment = HorizontalAlignment.Right, Padding = new(16, 8, 16, 8), Margin = new(0, 12, 0, 0) };
        var window = new Window { Owner = owner, Title = UiText.Get("Param.ViewChanges"), FontFamily = UiTypography.Interface, Content = body, FontSize = UiTypography.Body, Width = Math.Min(880, SystemParameters.WorkArea.Width - 24), Height = Math.Min(640, SystemParameters.WorkArea.Height - 24), WindowStartupLocation = WindowStartupLocation.CenterOwner }.Themed(Control.BackgroundProperty, "Surface");
        DockPanel.SetDock(close, Dock.Bottom); close.Click += (_, _) => window.Close(); body.Children.Add(close);
        var heading = new StackPanel(); heading.Children.Add(Heading(UiText.Get(changes.Length == 0 ? "Settings.NoChanges" : "Param.ViewChanges"), UiTypography.PageTitle, 0)); heading.Children.Add(Note(revision));
        DockPanel.SetDock(heading, Dock.Top); body.Children.Add(heading); body.Children.Add(ChangeTable(changes)); window.Loaded += (_, _) => close.Focus(); window.ShowDialog();
    }
}
