using System.Windows.Automation;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using Ipc.Application.Contracts;
using Ipc.Application.ParcelFlow.Desktop;

namespace Ipc.Application.Sportmaster.Desktop;

public partial class SupplyStationWindow
{
    TabControl? positionHistory;
    ParcelRoundHistoryControl? roundHistory;
    void RefreshRoundHistoryLanguage() => roundHistory?.RefreshLanguage();

    FrameworkElement PositionHistory()
    {
        if (positionHistory is not null) return positionHistory;
        positionHistory = new TabControl { DataContext = ViewModel, Padding = new Thickness(0), Margin = new(0, 6, 0, 0) };
        positionHistory.SetResourceReference(ItemsControl.ItemContainerStyleProperty, "SegmentedTab");
        var panel = new DockPanel();
        var actions = new StackPanel { Orientation = Orientation.Horizontal };
        var refresh = new Button { MinHeight = 44, Margin = new Thickness(0, 0, 8, 4) };
        var earlier = new Button { MinHeight = 44, Margin = new Thickness(0, 0, 0, 4) };
        WorkstationLocalizationManager.Bind(refresh, ContentControl.ContentProperty, "HistoryRounds.Recent");
        WorkstationLocalizationManager.Bind(earlier, ContentControl.ContentProperty, "History.More");
        refresh.Click += (_, _) => UiAsyncGuard.Run(() => ViewModel.RunAsync(() => ViewModel.LoadSupplyHistoryAsync(), UiText.Get("HistoryRounds.ReadSupply")), "SupplyStationWindow.refresh.Click");
        earlier.Click += (_, _) => UiAsyncGuard.Run(() => ViewModel.RunAsync(() => ViewModel.LoadSupplyHistoryAsync(true), UiText.Get("HistoryRounds.ReadEarlierSupply")), "SupplyStationWindow.earlier.Click");
        actions.Children.Add(refresh); actions.Children.Add(earlier); DockPanel.SetDock(actions, Dock.Top); panel.Children.Add(actions);
        var table = new DataGrid { IsReadOnly = true, AutoGenerateColumns = false, CanUserAddRows = false, RowHeight = 44 };
        foreach (var (key, path, minWidth) in new[] { ("Common.Time", "Time", 160), ("HistoryRounds.Position", "Position", 100),
            ("HistoryRounds.Action", "Action", 110), ("HistoryRounds.Actor", "Actor", 120), ("HistoryRounds.TaskAtChange", "Task", 145) })
            table.Columns.Add(ParcelRoundHistoryControl.HistoryColumn(key, path, minWidth));
        table.SetBinding(ItemsControl.ItemsSourceProperty, new Binding(nameof(ViewModel.SupplyHistory))); panel.Children.Add(table);
        var jobs = new TabItem { Content = history };
        var rounds = new TabItem { Content = roundHistory = new ParcelRoundHistoryControl(ViewModel) };
        var supply = new TabItem { Content = panel };
        WorkstationLocalizationManager.Bind(jobs, HeaderedContentControl.HeaderProperty, "HistoryRounds.Jobs");
        WorkstationLocalizationManager.Bind(rounds, HeaderedContentControl.HeaderProperty, "HistoryRounds.Rounds");
        WorkstationLocalizationManager.Bind(rounds, ToolTipProperty, "HistoryRounds.RoundsHelp");
        WorkstationLocalizationManager.Bind(supply, HeaderedContentControl.HeaderProperty, "HistoryRounds.Supply");
        AutomationProperties.SetAutomationId(rounds, "PositionHistory.ParcelRounds");
        positionHistory.Items.Add(jobs);
        positionHistory.Items.Add(rounds);
        positionHistory.Items.Add(supply);
        positionHistory.SelectionChanged += (sender, args) =>
        UiAsyncGuard.Run(async () =>
        {
            if (ReferenceEquals(args.Source, sender) && ReferenceEquals(positionHistory.SelectedItem, supply))
                await ViewModel.RunAsync(() => ViewModel.LoadSupplyHistoryAsync(), UiText.Get("HistoryRounds.ReadSupply"));
        }, "SupplyStationWindow.positionHistory.SelectionChanged");
        positionHistory.SelectedIndex = 0;
        return positionHistory;
    }
}
