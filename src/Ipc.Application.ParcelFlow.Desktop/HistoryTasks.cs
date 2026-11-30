using Ipc.Presentation.Wpf;
using System.Windows;
using System.Windows.Controls;
using Ipc.Application.Contracts;
namespace Ipc.Application.ParcelFlow.Desktop;

public partial class HistoryPage
{
    bool taskFiltersArranged;
    void ArrangeTaskFilters()
    {
        if (taskFiltersArranged || DataContext is not ParcelViewModel { DesktopProfile.UsesCompactHistoryLayout: true }) return;
        taskFiltersArranged = true;
        RcsTaskColumn.Visibility = Visibility.Visible;
        // Reparent existing editors; each filter still has one binding and one query contract.
        foreach (var group in PrimaryHistoryFilters.Children.OfType<StackPanel>().Reverse().ToArray())
        {
            PrimaryHistoryFilters.Children.Remove(group);
            group.Children.OfType<TextBlock>().First().Visibility = Visibility.Collapsed;
            if (group.Children.OfType<TextBox>().FirstOrDefault() is { } barcode)
            {
                group.Children.Remove(barcode);
                var entry = new Grid(); entry.Children.Add(barcode);
                var hint = new TextBlock { IsHitTestVisible = false, Margin = new(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
                WorkstationLocalizationManager.Bind(hint, TextBlock.TextProperty, "History.BarcodePlaceholder");
                hint.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
                void Watermark() => hint.Visibility = barcode.Text.Length == 0 && !barcode.IsKeyboardFocused ? Visibility.Visible : Visibility.Collapsed;
                barcode.TextChanged += (_, _) => Watermark(); barcode.IsKeyboardFocusWithinChanged += (_, _) => Watermark(); Watermark();
                entry.Children.Add(hint); group.Children.Add(entry);
            }
            group.Margin = new(0, 0, 8, 4); HistoryQueryActions.Children.Insert(0, group);
        }
        AllHistoryFilters.Template = (ControlTemplate)FindResource("HistoryFilterBody");
        HistoryFilterBar.Children.Remove(HistoryQueryActions);
        HistoryFilterBar.Children.Insert(1, HistoryQueryActions);
        DockPanel.SetDock(HistoryQueryActions, Dock.Top);
        DockPanel.SetDock(HistoryPresetHost, Dock.Top);
        var toggleFilters = new Button { MinHeight = 44, Margin = new(0, 0, 8, 4) };
        toggleFilters.SetResourceReference(StyleProperty, "ParameterAction");
        toggleFilters.Click += (_, _) => AllHistoryFilters.IsExpanded = !AllHistoryFilters.IsExpanded;
        void UpdateFilterCaption(object? _, RoutedEventArgs e)
        {
            if (ReferenceEquals(e.OriginalSource, AllHistoryFilters))
                WorkstationLocalizationManager.Bind(toggleFilters, ContentControl.ContentProperty,
                    AllHistoryFilters.IsExpanded ? "History.HideFilters" : "History.ShowFilters");
        }
        WorkstationLocalizationManager.Bind(toggleFilters, ContentControl.ContentProperty, "History.ShowFilters");
        AllHistoryFilters.Expanded += UpdateFilterCaption;
        AllHistoryFilters.Collapsed += UpdateFilterCaption;
        HistoryQueryActions.Children.Insert(3, toggleFilters);
        var unknown = new Button { MinHeight = 44, Margin = new(0, 0, 8, 4) };
        WorkstationLocalizationManager.Bind(unknown, ContentControl.ContentProperty, "History.FilterUnknown");
        unknown.SetBinding(IsEnabledProperty, "CanStartOperation");
        unknown.Click += async (_, _) => { if (DataContext is ParcelViewModel vm && vm.CanStartOperation) { vm.HistoryState = nameof(ParcelState.WcsUnknown); await vm.RunAsync(() => vm.LoadHistoryAsync(), UiText.Get("History.QueryUnknown")); } };
        if (AllHistoryFilters.Content is ScrollViewer { Content: Panel more }) more.Children.Add(unknown);
    }

    void PlaceHistoryTimePresets(bool shortPage)
    {
        if (!taskFiltersArranged || HistoryFilters.Content is not Panel timeFilters) return;
        if (shortPage && ReferenceEquals(HistoryPresetHost.Content, HistoryTimePresets))
        {
            // A separate toolbar row can hide a result row at the minimum client height.
            HistoryPresetHost.Content = null;
            HistoryTimePresets.Margin = new(0, 0, 0, 8);
            timeFilters.Children.Insert(0, HistoryTimePresets);
        }
        else if (!shortPage && ReferenceEquals(HistoryTimePresets.Parent, timeFilters))
        {
            timeFilters.Children.Remove(HistoryTimePresets);
            HistoryTimePresets.Margin = new(0, 4, 0, 0);
            HistoryPresetHost.Content = HistoryTimePresets;
        }
    }
}
