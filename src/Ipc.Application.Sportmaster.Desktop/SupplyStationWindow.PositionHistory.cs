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
    DataGrid? roundHistoryRows;
    void RefreshRoundHistoryLanguage()
    {
        if (roundHistoryRows?.ItemsSource is not RoundRow[] rows) return;
        var selected = (roundHistoryRows.SelectedItem as RoundRow)?.Identity;
        var localized = rows.Select(row => row with { }).ToArray();
        roundHistoryRows.ItemsSource = localized;
        roundHistoryRows.SelectedItem = localized.FirstOrDefault(row => row.Identity == selected);
    }
    static DataGridTextColumn HistoryColumn(string key, string path, double minWidth, Style? elementStyle = null)
    {
        var column = new DataGridTextColumn { Binding = new Binding(path), Width = new(1, DataGridLengthUnitType.Star), MinWidth = minWidth };
        if (elementStyle is not null) column.ElementStyle = elementStyle;
        WorkstationLocalizationManager.Bind(column, DataGridColumn.HeaderProperty, key);
        return column;
    }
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
        refresh.Click += async (_, _) => await ViewModel.RunAsync(() => ViewModel.LoadSupplyHistoryAsync(), UiText.Get("HistoryRounds.ReadSupply"));
        earlier.Click += async (_, _) => await ViewModel.RunAsync(() => ViewModel.LoadSupplyHistoryAsync(true), UiText.Get("HistoryRounds.ReadEarlierSupply"));
        actions.Children.Add(refresh); actions.Children.Add(earlier); DockPanel.SetDock(actions, Dock.Top); panel.Children.Add(actions);
        var table = new DataGrid { IsReadOnly = true, AutoGenerateColumns = false, CanUserAddRows = false, RowHeight = 44 };
        foreach (var (key, path, minWidth) in new[] { ("Common.Time", "Time", 160), ("HistoryRounds.Position", "Position", 100),
            ("HistoryRounds.Action", "Action", 110), ("HistoryRounds.Actor", "Actor", 120), ("HistoryRounds.TaskAtChange", "Task", 145) })
            table.Columns.Add(HistoryColumn(key, path, minWidth));
        table.SetBinding(ItemsControl.ItemsSourceProperty, new Binding(nameof(ViewModel.SupplyHistory))); panel.Children.Add(table);
        var jobs = new TabItem { Content = history };
        var rounds = new TabItem { Content = RoundHistory() };
        var supply = new TabItem { Content = panel };
        WorkstationLocalizationManager.Bind(jobs, HeaderedContentControl.HeaderProperty, "HistoryRounds.Jobs");
        WorkstationLocalizationManager.Bind(rounds, HeaderedContentControl.HeaderProperty, "HistoryRounds.Rounds");
        WorkstationLocalizationManager.Bind(rounds, ToolTipProperty, "HistoryRounds.RoundsHelp");
        WorkstationLocalizationManager.Bind(supply, HeaderedContentControl.HeaderProperty, "HistoryRounds.Supply");
        AutomationProperties.SetAutomationId(rounds, "PositionHistory.ParcelRounds");
        positionHistory.Items.Add(jobs);
        positionHistory.Items.Add(rounds);
        positionHistory.Items.Add(supply);
        positionHistory.SelectionChanged += async (sender, args) =>
        {
            if (ReferenceEquals(args.Source, sender) && ReferenceEquals(positionHistory.SelectedItem, supply))
                await ViewModel.RunAsync(() => ViewModel.LoadSupplyHistoryAsync(), UiText.Get("HistoryRounds.ReadSupply"));
        };
        positionHistory.SelectedIndex = 0;
        return positionHistory;
    }
    sealed record RoundRow(SmParcelRound Round)
    {
        public string Time => Round.StartedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
        public string Position => UiText.Get(Round.PositionId == "left" ? "HistoryRounds.Left" : "HistoryRounds.Right");
        public string Barcode => Round.SelectedCode ?? (Round.FormalCodes.Length == 0 ? UiText.Get("HistoryRounds.NoBarcode") : string.Join(";", Round.FormalCodes));
        public string Identity => Round.Id;
        public string Request => Round.ProtocolRequestId?.ToString() ?? Round.RequestId ?? UiText.Get("HistoryRounds.NotSubmitted");
        public string Result => UiText.Get(Round.RcsOutcome switch
        {
            "Accepted" => "HistoryState.SlotResolved",
            "Rejected" => "HistoryState.WcsRejected",
            "Unknown" or "Conflict" => "HistoryState.WcsUnknown",
            "Dispatching" => "HistoryState.ResolvingWcs",
            "Prepared" => "HistoryRounds.Prepared",
            _ => "HistoryRounds.NotSubmitted"
        });
        public string Read => UiText.Get("HistoryRounds." + (Round.ReadOutcome switch
        {
            "ReadWindowExpired" => Round.OperationId is null ? "ExpiredNotSubmitted" : "ExpiredSubmitted",
            "MultipleCodes" => "AmbiguousCodes",
            "InvalidCode" => "NoMatchingCode",
            "AmbiguousCodes" or "NoMatchingCode" or "ExcludedCodes" or "NoCode" or "IncompleteCandidates" or
                "FilterTimeout" or "InvalidPattern" or "JoinedCodeTooLong" or "ExecutionCapacityBlocked" => Round.ReadOutcome,
            "Selected" or "StrictSingleCode" or "JoinedCodes" => "ReadSuccess",
            _ => "ReadUnavailable"
        }));
        public string End => UiText.Get("HistoryRounds." + (Round.EndReason switch
        {
            "TrustedRemoval" or "OperatorConfirmedRemoval" or "SuccessDisplayElapsed" => Round.EndReason,
            "InterruptedOnRestart" => "InterruptedNotResent",
            _ => Round.EndedAt is null ? "Ongoing" : "Ended"
        }));
    }
    FrameworkElement RoundHistory()
    {
        var panel = new DockPanel { Margin = new(12, 10, 12, 12) }; var controls = new WrapPanel();
        panel.Resources.MergedDictionaries.Add(new() { Source = new Uri("/Ipc.Application.ParcelFlow.Desktop;component/QueryWorkspaceTheme.xaml", UriKind.Relative) });
        var side = new ComboBox { SelectedValuePath = nameof(FrameworkElement.Tag), MinWidth = 150, MinHeight = 44 };
        AddChoice(side, "", "History.AllPositions");
        AddChoice(side, "left", "HistoryRounds.Left");
        AddChoice(side, "right", "HistoryRounds.Right");
        side.SelectedIndex = 0;
        WorkstationLocalizationManager.Bind(side, AutomationProperties.NameProperty, "HistoryRounds.Position");
        var from = new DatePicker { SelectedDate = DateTime.Today, MinHeight = 44, MinWidth = 140 };
        var to = new DatePicker { SelectedDate = DateTime.Today, MinHeight = 44, MinWidth = 140 };
        from.SetResourceReference(StyleProperty, "QueryDatePicker");
        to.SetResourceReference(StyleProperty, "QueryDatePicker");
        var search = new TextBox { MinWidth = 250, MinHeight = 44 };
        WorkstationLocalizationManager.Bind(search, ToolTipProperty, "HistoryRounds.SearchHelp");
        WorkstationLocalizationManager.Bind(search, AutomationProperties.NameProperty, "HistoryRounds.SearchField");
        var reason = new ComboBox { MinWidth = 205, MinHeight = 44, SelectedValuePath = nameof(FrameworkElement.Tag) };
        AddChoice(reason, "", "HistoryRounds.AllResults");
        AddChoice(reason, "Accepted", "HistoryState.SlotResolved");
        AddChoice(reason, "Rejected", "HistoryState.WcsRejected");
        AddChoice(reason, "Unknown", "HistoryState.WcsUnknown");
        AddChoice(reason, "Dispatching", "HistoryState.ResolvingWcs");
        foreach (var token in new[] { "TrustedRemoval", "OperatorConfirmedRemoval", "SuccessDisplayElapsed", "InterruptedOnRestart",
            "ReadWindowExpired", "AmbiguousCodes", "NoMatchingCode", "ExcludedCodes", "NoCode", "IncompleteCandidates",
            "FilterTimeout", "InvalidPattern", "JoinedCodeTooLong", "ExecutionCapacityBlocked" })
            AddChoice(reason, token, "HistoryRounds." + token);
        reason.SelectedIndex = 0;
        WorkstationLocalizationManager.Bind(reason, AutomationProperties.NameProperty, "HistoryRounds.ReasonField");
        reason.SelectionChanged += (_, _) => search.IsEnabled = reason.SelectedValue is not string { Length: > 0 };
        WorkstationLocalizationManager.Bind(from, AutomationProperties.NameProperty, "HistoryRounds.From");
        WorkstationLocalizationManager.Bind(to, AutomationProperties.NameProperty, "HistoryRounds.To");
        var load = new Button { MinHeight = 44 }.Themed(StyleProperty, "Primary");
        var picture = new Button { MinHeight = 44, IsEnabled = false };
        WorkstationLocalizationManager.Bind(load, ContentControl.ContentProperty, "HistoryRounds.Query");
        WorkstationLocalizationManager.Bind(picture, ContentControl.ContentProperty, "HistoryRounds.Picture");
        var placeholder = new TextBlock { Margin = new(10, 0, 0, 0), IsHitTestVisible = false }
            .Themed(TextBlock.ForegroundProperty, "Muted");
        WorkstationLocalizationManager.Bind(placeholder, TextBlock.TextProperty, "HistoryRounds.SearchPlaceholder");
        var searchField = new Grid();
        search.Margin = new(0);
        searchField.Children.Add(search);
        searchField.Children.Add(placeholder);
        search.TextChanged += (_, _) => placeholder.Visibility = search.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        foreach (var control in new FrameworkElement[] { side, from, to, searchField, reason, load, picture }) { control.Margin = new Thickness(0, 0, 8, 8); controls.Children.Add(control); }
        DockPanel.SetDock(controls, Dock.Top); panel.Children.Add(controls);
        var table = roundHistoryRows = new DataGrid { IsReadOnly = true, AutoGenerateColumns = false, CanUserAddRows = false, RowHeight = 44 };
        var cell = (Style)panel.FindResource("QueryCellText");
        foreach (var (key, path, minWidth) in new[] { ("HistoryRounds.StartedAt", "Time", 160), ("HistoryRounds.Position", "Position", 95),
            ("HistoryRounds.Barcode", "Barcode", 145), ("HistoryRounds.Read", "Read", 160), ("HistoryRounds.Result", "Result", 115),
            ("HistoryRounds.EndReason", "End", 160), ("HistoryRounds.Cycle", "Identity", 100), ("HistoryRounds.Request", "Request", 120) })
            table.Columns.Add(HistoryColumn(key, path, minWidth, cell));
        table.SelectionChanged += (_, _) => picture.IsEnabled = table.SelectedItem is RoundRow { Round.OriginalFrame.State: "Saved" };
        picture.Click += (_, _) => { if (table.SelectedItem is RoundRow selected) ParcelPictureWindow.Open(this, ViewModel, new(RoundId: selected.Round.Id), selected.Barcode); };
        panel.Children.Add(table);
        AutomationProperties.SetAutomationId(load, "PositionHistory.QueryRounds");
        load.Click += async (_, _) =>
        {
            load.IsEnabled = false;
            try
            {
                var input = search.Text.Trim();
                var term = reason.SelectedValue as string;
                if (string.IsNullOrEmpty(term) && input.Length > 0)
                    term = reason.Items.OfType<ComboBoxItem>().FirstOrDefault(item =>
                        item.Tag is string { Length: > 0 } && string.Equals(item.Content as string, input, StringComparison.CurrentCultureIgnoreCase))?.Tag as string ?? input;
                // Freeze control values on their owner thread before the service call.
                var position = side.SelectedValue as string;
                DateTimeOffset? startedFrom = from.SelectedDate is { } first ? new DateTimeOffset(first) : null;
                DateTimeOffset? startedTo = to.SelectedDate is { } last ? new DateTimeOffset(last.AddDays(1)) : null;
                var result = await ViewModel.ServiceAsync(() => ViewModel.Application.RoundHistoryAsync(string.IsNullOrEmpty(position) ? null : position, 100, string.IsNullOrEmpty(term) ? null : term, startedFrom, startedTo));
                table.ItemsSource = result.Items.Select(r => new RoundRow(r)).ToArray();
            }
            catch (Exception) { ViewModel.Message = UiText.Get("HistoryRounds.LoadFailure"); }
            finally { load.IsEnabled = true; }
        };
        return panel;
    }

    static void AddChoice(ComboBox combo, string value, string key)
    {
        var item = new ComboBoxItem { Tag = value };
        WorkstationLocalizationManager.Bind(item, ContentControl.ContentProperty, key);
        combo.Items.Add(item);
    }
}
