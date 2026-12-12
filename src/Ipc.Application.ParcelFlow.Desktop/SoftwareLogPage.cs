using Ipc.Presentation.Wpf;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using Ipc.Application.Contracts;
using Microsoft.Win32;

namespace Ipc.Application.ParcelFlow.Desktop;

public sealed partial class SoftwareLogControl : UserControl
{
    readonly IWorkstationAdministration service;
    readonly TextBlock title;
    readonly TextBox from = Input(DateTimeInput.SecondNow().AddHours(-1).ToString("O")), to = Input(DateTimeInput.SecondNow().AddMinutes(1).ToString("O")), keyword = Input(""), source = Input(""), context = Input("10");
    readonly CheckBox regex = new() { Content = UiText.Get("LogQuery.Regex"), MinHeight = 44 };
    // The stored log level is independent of the display language.
    static readonly string[] LevelValues = ["", "信息", "调试", "警告", "错误", "无法解析"];
    internal static string FilterLabel(string value) => value switch
    {
        "RCS请求" => UiText.Get("LogQuery.RcsRequest"),
        "RCS结果" => UiText.Get("LogQuery.RcsResult"),
        "相机识码" => UiText.Get("LogQuery.Decode"),
        "相机通信" => UiText.Get("LogQuery.Connection"),
        "扫码与准入" => UiText.Get("LogQuery.Scan"),
        "参数" => UiText.Get("LogQuery.Settings"),
        "管理模式" => UiText.Get("LogQuery.Management"),
        "存储" => UiText.Get("LogQuery.Storage"),
        "诊断日志" => UiText.Get("LogQuery.DiagnosticsSource"),
        "信息" => UiText.Get("LogQuery.Info"),
        "调试" => UiText.Get("LogQuery.Debug"),
        "警告" => UiText.Get("LogQuery.Warning"),
        "错误" => UiText.Get("LogQuery.Error"),
        "无法解析" => UiText.Get("LogQuery.Unparsed"),
        _ => value
    };
    readonly ComboBox level = new() { ItemsSource = new[] { UiText.Get("LogQuery.All"), UiText.Get("LogQuery.Info"), UiText.Get("LogQuery.Debug"), UiText.Get("LogQuery.Warning"), UiText.Get("LogQuery.Error"), UiText.Get("LogQuery.Unparsed") }, SelectedIndex = 0, MinHeight = 44, MinWidth = 100 };
    readonly DataGrid results = new() { IsReadOnly = true, AutoGenerateColumns = false, SelectionMode = DataGridSelectionMode.Extended, EnableRowVirtualization = true, EnableColumnVirtualization = true, MinHeight = 32 };
    readonly ComboBox viewMode = new() { ItemsSource = new[] { UiText.Get("LogQuery.List"), UiText.Get("LogQuery.Terminal") }, SelectedIndex = 0, MinHeight = 44, MinWidth = 120, Margin = new(0, 0, 8, 4) };
    readonly TextBox terminal = new()
    {
        FontFamily = UiTypography.Code,
        FontSize = UiTypography.Log,
        IsReadOnly = true,
        TextWrapping = TextWrapping.NoWrap,
        Padding = new(12),
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
        Visibility = Visibility.Collapsed
    };
    readonly TextBox detail = new() { FontFamily = UiTypography.Code, FontSize = UiTypography.Log, IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.NoWrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, MinHeight = 32 };
    readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap };
    readonly StackPanel filters = new();
    readonly TextBox effectiveRange = new() { IsReadOnly = true, BorderThickness = new(0), Padding = new(0), MinHeight = 0, Background = System.Windows.Media.Brushes.Transparent, FontSize = UiTypography.Label, MaxHeight = 44, TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    readonly Expander advancedFilters;
    readonly Button searchButton, previousButton, nextButton, copyOriginalButton, contextButton, exportButton, rangeButton, cancel, locateExport;
    string? exportedFile;
    readonly Expander detailPanel, diagnostics;
    readonly TextBox diagnosticText = new() { FontFamily = UiTypography.Code, FontSize = UiTypography.Log, IsReadOnly = true, TextWrapping = TextWrapping.Wrap, BorderThickness = new(0) };
    readonly TextBlock empty = new() { Text = UiText.Get("LogQuery.Prompt"), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
    readonly LogSummaryConverter summary = new();
    CancellationTokenSource? pending, formatting;
    long detailVersion, viewVersion;
    string? selection;
    SoftwareLogQuery? query;
    SoftwareLogPreset? troubleshooting;
    readonly string[] keyEventSources;
    int offset;
    bool more, busy, compact;
    public SoftwareLogControl(IWorkstationAdministration service, string[]? keyEventSources = null)
    {
        this.service = service;
        this.keyEventSources = keyEventSources ?? [];
        Loaded += (_, _) => UiAsyncGuard.Run(async () => { if (query is null && !busy) await Run(Search); }, "SoftwareLogControl.Loaded");
        Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("/Ipc.Application.ParcelFlow.Desktop;component/QueryWorkspaceTheme.xaml", UriKind.Relative) });
        SetResourceReference(BackgroundProperty, "Surface");
        terminal.SetResourceReference(BackgroundProperty, "TerminalCanvas");
        terminal.SetResourceReference(ForegroundProperty, "VideoInk");
        empty.SetResourceReference(TextBlock.ForegroundProperty, "LogEmptyInk");
        FontFamily = UiTypography.Interface; FontSize = UiTypography.Body; FontWeight = FontWeights.Normal;
        var root = new DockPanel { Margin = new(20, 16, 20, 12) }; Content = root;
        var header = new DockPanel(); DockPanel.SetDock(header, Dock.Top); root.Children.Add(header);
        var heading = new StackPanel(); DockPanel.SetDock(heading, Dock.Top); header.Children.Add(heading);
        title = new TextBlock { Text = UiText.Get("LogQuery.Title"), Style = (Style)FindResource("QueryHeading") }; heading.Children.Add(title);
        title.ToolTip = UiText.Get("LogQuery.Help");
        var actions = new WrapPanel { Margin = new(0, 6, 0, 4) }; DockPanel.SetDock(actions, Dock.Bottom); header.Children.Add(actions);
        Button Action(string label, Func<Task> action)
        {
            var button = new Button { Content = label, Margin = new(0, 0, 8, 4), Style = (Style)FindResource("ParameterAction") };
            button.Click += (_, _) => UiAsyncGuard.Run(() => Run(action), "SoftwareLogControl.button.Click"); actions.Children.Add(button); return button;
        }
        searchButton = Action(UiText.Get("LogQuery.Search"), Search);
        searchButton.Style = (Style)FindResource("ParameterPrimaryAction");
        previousButton = Action(UiText.Get("LogQuery.Previous"), () => Load(Math.Max(0, offset - 200)));
        nextButton = Action(UiText.Get("LogQuery.Next"), () => Load(offset + 200));
        copyOriginalButton = Action(UiText.Get("LogQuery.Copy"), CopySelectedOriginals);
        actions.Children.Add(viewMode);
        System.Windows.Automation.AutomationProperties.SetName(viewMode, UiText.Get("LogQuery.View"));
        System.Windows.Automation.AutomationProperties.SetName(terminal, UiText.Get("LogQuery.TerminalHelp"));
        System.Windows.Automation.AutomationProperties.SetAutomationId(terminal, "TerminalLogView");
        viewMode.ToolTip = UiText.Get("LogQuery.ViewHelp");
        viewMode.SelectionChanged += (_, _) => { results.Visibility = viewMode.SelectedIndex == 0 ? Visibility.Visible : Visibility.Collapsed; terminal.Visibility = viewMode.SelectedIndex == 1 ? Visibility.Visible : Visibility.Collapsed; RuntimeViewChanged(); UpdateEmpty(); };
        cancel = new Button { Content = UiText.Get("LogQuery.Cancel"), Margin = new(0, 0, 0, 4) }; cancel.Click += (_, _) => pending?.Cancel(); actions.Children.Add(cancel);
        var headerScroll = new ScrollViewer { Content = filters, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled }; header.Children.Add(headerScroll);
        var search = new WrapPanel(); filters.Children.Add(search);
        FrameworkElement Field(string label, FrameworkElement element, double width)
        {
            var group = new Grid { Margin = new(0, 0, 12, 8), Width = width };
            group.ColumnDefinitions.Add(new()); group.ColumnDefinitions.Add(new());
            group.RowDefinitions.Add(new() { Height = GridLength.Auto }); group.RowDefinitions.Add(new() { Height = GridLength.Auto });
            var caption = new TextBlock { Text = label, Style = (Style)FindResource("QueryHint") };
            group.Children.Add(caption); group.Children.Add(element);
            void ArrangeField()
            {
                var shortPage = ActualHeight < 500 && element is not DateTimeInput;
                group.ColumnDefinitions[0].Width = shortPage ? GridLength.Auto : new GridLength(1, GridUnitType.Star);
                group.ColumnDefinitions[1].Width = shortPage ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
                Grid.SetRow(element, shortPage ? 0 : 1); Grid.SetColumn(element, shortPage ? 1 : 0);
                caption.Margin = shortPage ? new(0, 0, 8, 0) : new(0, 0, 0, 4);
                caption.VerticalAlignment = VerticalAlignment.Center;
            }
            SizeChanged += (_, _) => ArrangeField(); ArrangeField();
            System.Windows.Automation.AutomationProperties.SetName(element, UiText.Get("LogQuery.Log") + " " + label); return group;
        }
        search.Children.Add(Field(UiText.Get("LogQuery.Keyword"), keyword, 260)); search.Children.Add(Field(UiText.Get("LogQuery.Level"), level, 120));
        keyword.ToolTip = UiText.Get("LogQuery.KeywordHelp");
        keyword.KeyDown += (_, e) => UiAsyncGuard.Run(async () => { if (e.Key == System.Windows.Input.Key.Enter && !busy) { e.Handled = true; await Run(Search); } }, "SoftwareLogControl.keyword.KeyDown");
        DateTimeInput Calendar(TextBox value)
        {
            var input = new DateTimeInput(); input.SetBinding(DateTimeInput.TimestampProperty, new Binding(nameof(TextBox.Text)) { Source = value, Mode = BindingMode.TwoWay, UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged }); return input;
        }
        var times = new StackPanel(); var quick = new WrapPanel { Margin = new(0, 6, 0, 8) }; times.Children.Add(quick);
        foreach (var label in new[] { UiText.Get("LogQuery.Today"), UiText.Get("LogQuery.Day"), UiText.Get("LogQuery.Week") })
        {
            var button = new Button { Content = label, Margin = new(0, 0, 8, 0), Style = (Style)FindResource("ParameterQuietAction") };
            button.Click += (_, _) => { var now = DateTimeInput.SecondNow(); from.Text = (label == UiText.Get("LogQuery.Today") ? new DateTimeOffset(DateTime.Today) : now.AddDays(label == UiText.Get("LogQuery.Week") ? -7 : -1)).ToString("O"); to.Text = (label == UiText.Get("LogQuery.Today") ? new DateTimeOffset(DateTime.Today.AddDays(1)) : now).ToString("O"); };
            quick.Children.Add(button);
        }
        var fields = new WrapPanel(); times.Children.Add(fields);
        fields.Children.Add(Field(UiText.Get("LogQuery.Start"), Calendar(from), 352)); fields.Children.Add(Field(UiText.Get("LogQuery.End"), Calendar(to), 352));
        times.Children.Add(new TextBlock { Text = UiText.Get("LogQuery.TimeHelp"), Style = (Style)FindResource("QueryHint"), Margin = new(0, 0, 0, 8) });
        var timeFilters = new Expander { Header = UiText.Get("LogQuery.Range"), Content = times, IsExpanded = true, HeaderTemplate = (DataTemplate)FindResource("QueryDisclosureHeader") }; filters.Children.Add(timeFilters);
        var extra = new StackPanel(); extra.Children.Add(Field(UiText.Get("LogQuery.Source"), source, 240));
        extra.Children.Add(regex); var contextFields = new WrapPanel(); contextFields.Children.Add(Field(UiText.Get("LogQuery.Context"), context, 140)); extra.Children.Add(contextFields);
        advancedFilters = new Expander { Header = UiText.Get("LogQuery.Filters"), Content = extra };
        advancedFilters.HeaderTemplate = (DataTemplate)FindResource("QueryDisclosureHeader");
        filters.Children.Add(advancedFilters);
        DockPanel.SetDock(effectiveRange, Dock.Bottom); header.Children.Insert(header.Children.Count - 1, effectiveRange);
        System.Windows.Automation.AutomationProperties.SetName(effectiveRange, UiText.Get("LogQuery.CurrentRange"));
        var extraActions = new WrapPanel(); extra.Children.Add(extraActions);
        contextButton = Action(UiText.Get("LogQuery.ShowContext"), LoadContext); exportButton = Action(UiText.Get("LogQuery.ExportFiltered"), () => Export(false)); rangeButton = Action(UiText.Get("LogQuery.ExportRange"), () => Export(true));
        foreach (var button in new[] { contextButton, exportButton, rangeButton }) { actions.Children.Remove(button); extraActions.Children.Add(button); }
        locateExport = Action(UiText.Get("LogQuery.OpenFolder"), () =>
        {
            if (exportedFile is not null) { var start = new System.Diagnostics.ProcessStartInfo("explorer.exe") { UseShellExecute = true }; start.ArgumentList.Add("/select," + exportedFile); System.Diagnostics.Process.Start(start); }
            return Task.CompletedTask;
        });
        actions.Children.Remove(locateExport); extraActions.Children.Add(locateExport);
        var footer = new StackPanel { Margin = new(0, 6, 0, 0) }; DockPanel.SetDock(footer, Dock.Bottom); root.Children.Insert(0, footer);
        status.Style = (Style)FindResource("QueryHint"); status.MaxHeight = 48; status.TextTrimming = TextTrimming.CharacterEllipsis; status.SetBinding(ToolTipProperty, new Binding(nameof(TextBlock.Text)) { Source = status }); footer.Children.Add(status);
        System.Windows.Automation.AutomationProperties.SetLiveSetting(status, System.Windows.Automation.AutomationLiveSetting.Polite);
        diagnostics = new Expander { Header = UiText.Get("LogQuery.Diagnostics"), Content = new ScrollViewer { Content = diagnosticText, MaxHeight = 90, VerticalScrollBarVisibility = ScrollBarVisibility.Auto }, Visibility = Visibility.Collapsed }; footer.Children.Add(diagnostics);
        detailPanel = new Expander { Header = UiText.Get("LogQuery.Original"), Content = detail, Visibility = Visibility.Collapsed, Margin = new(0, 8, 0, 0) }; DockPanel.SetDock(detailPanel, Dock.Bottom); root.Children.Add(detailPanel);
        detailPanel.HeaderTemplate = (DataTemplate)FindResource("QueryDisclosureHeader");
        results.Style = (Style)FindResource("QueryResultsGrid");
        results.ToolTip = UiText.Get("LogQuery.Multi");
        var cellStyle = (Style)FindResource("QueryCellText");
        results.Columns.Add(new DataGridTextColumn { Header = UiText.Get("LogQuery.LocalTime"), Binding = new Binding("At") { Converter = new LocalTimestampConverter(), StringFormat = "yyyy-MM-dd HH:mm:ss.fff" }, Width = 238, ElementStyle = cellStyle });
        results.Columns.Add(new DataGridTextColumn { Header = UiText.Get("LogQuery.Source"), Binding = new Binding("Source") { Converter = new LogSourceConverter() }, Width = 130, ElementStyle = cellStyle });
        results.Columns.Add(new DataGridTextColumn { Header = UiText.Get("LogQuery.Level"), Binding = new Binding("Level") { Converter = new LogLevelConverter() }, Width = 118, ElementStyle = cellStyle });
        results.Columns.Add(new DataGridTextColumn { Header = UiText.Get("LogQuery.Content"), Binding = new Binding("Text") { Converter = summary }, Width = new DataGridLength(1, DataGridLengthUnitType.Star), MinWidth = 80, ElementStyle = (Style)FindResource("QueryCodeText") });
        var panel = new Grid(); panel.Children.Add(results); panel.Children.Add(terminal); panel.Children.Add(empty); root.Children.Add(panel);
        results.SizeChanged += (_, _) => UpdateEmpty();
        SizeChanged += (_, _) =>
        {
            var shortPage = ActualHeight < 500;
            if (shortPage && !compact) { detailPanel.IsExpanded = false; timeFilters.IsExpanded = false; }
            compact = shortPage; root.Margin = compact ? new(12, 8, 12, 8) : new(20, 16, 20, 12);
            results.RowHeight = 40; results.ColumnHeaderHeight = 36;
            title.FontSize = UiTypography.Group;
            UpdateDetailLayout();
            headerScroll.MaxHeight = compact ? 92 : Math.Min(156, ActualHeight * .30);
            footer.Margin = compact ? new(0) : new(0, 6, 0, 0);
            detailPanel.Margin = compact ? new(0, 4, 0, 0) : new(0, 8, 0, 0);
            detail.MaxHeight = compact ? 60 : ActualHeight * .30; status.MaxHeight = compact ? 24 : 48;
        };
        // At the minimum viewport, the selected original is the reading task.
        // Keep actions/range and a full result row; collapse only the keyword strip,
        // preserving its controls and draft. Closing context restores it immediately.
        void UpdateDetailLayout() => headerScroll.Visibility = compact && detailPanel.IsExpanded ? Visibility.Collapsed : Visibility.Visible;
        detailPanel.Expanded += (_, _) => { if (compact) advancedFilters.IsExpanded = false; UpdateDetailLayout(); };
        detailPanel.Collapsed += (_, _) => UpdateDetailLayout();
        advancedFilters.Expanded += (_, _) => { if (compact) detailPanel.IsExpanded = false; };
        results.SelectionChanged += (_, _) =>
        UiAsyncGuard.Run(async () =>
        {
            UpdateActions();
            if (SelectedEntry is { } entry) await ShowOriginal(entry);
            else ClearDetail();
        }, "SoftwareLogControl.results.SelectionChanged");
        results.MouseDoubleClick += (_, _) => UiAsyncGuard.Run(async () => { if (SelectedEntry is not null) await Run(LoadContext); }, "SoftwareLogControl.results.MouseDoubleClick");
        results.KeyDown += (_, e) => UiAsyncGuard.Run(async () => { if (e.Key == System.Windows.Input.Key.Enter && SelectedEntry is not null && !busy) { e.Handled = true; await Run(LoadContext); } }, "SoftwareLogControl.results.KeyDown");
        foreach (var box in new[] { from, to }) box.TextChanged += (_, _) =>
        {
            if (updatingRelativeRange) return;
            relativeMinutes = null; InvalidateSelection();
        };
        foreach (var box in new[] { keyword, source }) box.TextChanged += (_, _) => InvalidateSelection();
        regex.Checked += (_, _) => InvalidateSelection(); regex.Unchecked += (_, _) => InvalidateSelection(); level.SelectionChanged += (_, _) => InvalidateSelection();
        InitializeRuntimeDiagnostics(actions);
        InitializeTaskFilters(search, actions, timeFilters, extraActions);
        Unloaded += (_, _) => Revoke(); status.Text = UiText.Get("LogQuery.NotRun"); UpdateActions();
    }
    void UpdateActions()
    {
        filters.IsEnabled = !busy; advancedFilters.IsEnabled = !busy; searchButton.IsEnabled = !busy;
        effectiveRange.Text = selection is not null && query is not null
            ? UiText.Get("LogQuery.RangePrefix") + query.From.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss") + UiText.Get("LogQuery.Until") + query.ToExclusive.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss") + UiText.Get("LogQuery.Local") +
                " · " + (string.IsNullOrEmpty(query.Level) ? UiText.Get("LogQuery.AllLevels") : FilterLabel(query.Level)) + " · " + (string.IsNullOrEmpty(query.Source) ? UiText.Get("LogQuery.AllSources") : query.Source) +
                (string.IsNullOrEmpty(query.Keyword) ? "" : " · " + (query.Regex ? UiText.Get("LogQuery.Pattern") : UiText.Get("LogQuery.Text")) + query.Keyword) +
                (query.OperationId is null ? "" : UiText.Get("LogQuery.Job") + query.OperationId) + (query.KeyEvents ? UiText.Get("LogQuery.Events") : "") +
                (query.Levels.Length == 0 ? "" : UiText.Get("LogQuery.LevelPrefix") + string.Join("/", query.Levels.Select(FilterLabel))) + (query.Sources.Length == 0 ? "" : UiText.Get("LogQuery.SourcePrefix") + string.Join("/", query.Sources.Select(FilterLabel))) +
                (troubleshooting is null ? "" : " · " + UiText.Get("Ops.LogPreset." + troubleshooting.Key))
            : UiText.Get("LogQuery.Pending") + DateTimeInput.Display(from.Text, UiText.Get("LogQuery.PickStart")) + UiText.Get("LogQuery.Until") + DateTimeInput.Display(to.Text, UiText.Get("LogQuery.PickEnd")) + UiText.Get("LogQuery.Local");
        previousButton.IsEnabled = !busy && selection is not null && offset > 0; nextButton.IsEnabled = !busy && selection is not null && more;
        contextButton.IsEnabled = !busy && selection is not null && viewMode.SelectedIndex == 0 && SelectedEntry is not null;
        copyOriginalButton.Visibility = viewMode.SelectedIndex == 0 ? Visibility.Visible : Visibility.Collapsed;
        copyOriginalButton.IsEnabled = !busy && selection is not null && results.SelectedItems.Count > 0;
        exportMenu.IsEnabled = exportButton.IsEnabled = rangeButton.IsEnabled = !busy && selection is not null;
        locateExport.IsEnabled = !busy && exportedFile is not null;
        cancel.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        UpdateRuntimeDiagnosticActions();
        UpdateEmpty();
    }
    SoftwareLogEntry? SelectedEntry => results.SelectedItems.Count == 1 ? results.SelectedItem as SoftwareLogEntry : null;
    // At minimum height the status line owns the empty message; never paint it over column headers.
    void UpdateEmpty() => empty.Visibility = viewMode.SelectedIndex == 0 && results.Items.Count == 0 && results.ActualHeight >= 96 ? Visibility.Visible : Visibility.Collapsed;
    void InvalidateSelection()
    {
        StopLive(false);
        if (selection is { } original && service is ISoftwareLogSelectionLifetime lifetime) lifetime.ReleaseLogSelection(original);
        viewVersion++; pending?.Cancel(); summary.Values = new Dictionary<string, string>(); selection = null; more = false; offset = 0; results.ItemsSource = null; historyTerminalText = ""; terminal.Clear(); ClearDetail();
        status.Text = UiText.Get("LogQuery.Changed"); empty.Text = UiText.Get("LogQuery.Prompt"); UpdateActions();
    }
    void ClearDetail()
    {
        // Visibility alone does not raise Collapsed; restore compact filters as
        // well as clearing the previous record when its selection is revoked.
        detailVersion++; formatting?.Cancel();
        detailPanel.Header = UiText.Get("LogQuery.Original");
        detailPanel.IsExpanded = false;
        detail.Clear(); detailPanel.Visibility = Visibility.Collapsed;
    }
    readonly HashSet<Task> serviceOperations = [];
    bool suspended;
    async Task<T> TrackService<T>(Task<T> operation)
    {
        lock (serviceOperations) serviceOperations.Add(operation);
        try { return await operation.ConfigureAwait(false); }
        finally { lock (serviceOperations) serviceOperations.Remove(operation); }
    }
    public async Task SuspendAndDrainAsync()
    {
        suspended = true; Revoke();
        while (true)
        {
            Task[] pendingOperations;
            lock (serviceOperations)
            {
                // An already-settled service task must not keep a UI drain
                // spinning ahead of its queued bookkeeping continuation.
                serviceOperations.RemoveWhere(task => task.IsCompleted);
                pendingOperations = serviceOperations.ToArray();
            }
            if (pendingOperations.Length == 0) return;
            try { await Task.WhenAll(pendingOperations); }
            catch { /* Every operation reports its own outcome; drain still owns all remaining calls. */ }
        }
    }
    public void ResumeAfterCancelledClose()
    { suspended = false; if (IsLoaded) { diagnosticsClosed = false; diagnosticTimer.Start(); UpdateActions(); } }
    public void Revoke()
    {
        RevokeRuntimeDiagnostics();
        InvalidateSelection(); status.Text = UiText.Get("LogQuery.Retry");
        exportedFile = null; query = null; UpdateActions();
        diagnosticText.Clear(); diagnostics.IsExpanded = false; diagnostics.Visibility = Visibility.Collapsed;
    }
    static TextBox Input(string text) => new() { Text = text, MinHeight = 44, VerticalContentAlignment = VerticalAlignment.Center };
    async Task Search()
    {
        StopLive(false);
        var candidate = ReadQuery();
        if (selection is { } original && service is ISoftwareLogSelectionLifetime lifetime) lifetime.ReleaseLogSelection(original);
        query = candidate; selection = null; more = false; offset = 0;
        results.ItemsSource = null; historyTerminalText = ""; terminal.Clear(); ClearDetail(); UpdateActions();
        await Load(0);
    }
    // The operations tab supplies the page heading. Retain the same query
    // control and resource styles without spending the results area twice.
    public void UseParentHeading(IEnumerable<SoftwareLogPreset> presets)
    {
        title.Visibility = Visibility.Collapsed;
        filters.Children.Insert(0, LogTroubleshootingPresets.Create(presets, ApplyTroubleshootingPreset));
        ((DockPanel)Content).Margin = new(12, 8, 12, 8);
    }
    async Task ApplyTroubleshootingPreset(SoftwareLogPreset? preset)
    {
        if (busy || suspended) return;
        operationFilter = null;
        relativeMinutes = preset?.Minutes ?? 60;
        troubleshooting = preset;
        keyword.Clear();
        regex.IsChecked = false;
        source.Clear();
        selectedLevels.Clear();
        selectedSources.Clear();
        if (preset is not null) selectedLevels.UnionWith(preset.Levels);
        level.SelectedIndex = 0;
        keyEvents.IsChecked = preset is null;
        await Run(Search);
    }

    SoftwareLogQuery ReadQuery()
    {
        RefreshRelativeRange();
        static bool Parse(string value, out DateTimeOffset at) => DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out at) && System.Text.RegularExpressions.Regex.IsMatch(value, @"(Z|[+-]\d{2}:\d{2})$");
        if (!Parse(from.Text, out var start) || !Parse(to.Text, out var end) || start >= end) throw new InvalidOperationException(UiText.Get("LogQuery.InvalidTime"));
        return new(start, end, keyword.Text, regex.IsChecked == true, LevelValues[Math.Max(0, level.SelectedIndex)], source.Text) { Levels = selectedLevels.ToArray(), Sources = selectedSources.ToArray(), KeyEvents = keyEvents.IsChecked == true, KeyEventSources = keyEventSources, OperationId = operationFilter, AnyOf = troubleshooting?.Filters ?? [] };
    }
    int ContextSize() => int.TryParse(context.Text, out var value) && value is >= 0 and <= 200 ? value : throw new InvalidOperationException(UiText.Get("LogQuery.InvalidContext"));
    async Task Run(Func<Task> action)
    {
        if (busy || suspended) return;
        var version = viewVersion;
        var owner = new CancellationTokenSource(); pending = owner; busy = true; diagnosticText.Clear(); diagnostics.Visibility = Visibility.Collapsed; diagnostics.IsExpanded = false;
        status.Text = UiText.Get("LogQuery.Working"); empty.Text = UiText.Get("LogQuery.Loading"); UpdateActions();
        try
        {
            if (!(await TrackService(service.ManagementModeStatusAsync())).Authorized) throw new UnauthorizedAccessException(UiText.Get("LogQuery.Login"));
            pending.Token.ThrowIfCancellationRequested(); await action();
        }
        catch (OperationCanceledException) when (version != viewVersion) { }
        catch (Exception) when (version != viewVersion) { /* A revoked page cannot publish an old failure. */ }
        catch (OperationCanceledException) { status.Text = UiText.Get("LogQuery.Cancelled"); }
        catch (System.Text.RegularExpressions.RegexMatchTimeoutException) { status.Text = UiText.Get("LogQuery.RegexTimeout"); }
        catch (UnauthorizedAccessException) { Revoke(); status.Text = UiText.Get("Management.LogAccessEnded"); }
        catch (Exception error)
        {
            status.Text = error.Message == UiText.Get("LogQuery.InvalidTime") || error.Message == UiText.Get("LogQuery.InvalidContext") ? error.Message
                : UiText.Get("LogQuery.Failed");
            diagnosticText.Text = Ipc.Platform.DiagnosticText.Protect(error.ToString()); diagnostics.Visibility = Visibility.Visible;
        }
        finally { if (ReferenceEquals(pending, owner)) pending = null; owner.Dispose(); busy = false; empty.Text = selection is null ? UiText.Get("LogQuery.NoResults") : UiText.Get("LogQuery.Empty"); UpdateActions(); }
    }
    async Task Load(int requestedOffset)
    {
        var token = pending!.Token; var original = selection;
        var page = await TrackService(service.QueryLogsAsync(query ?? throw new InvalidOperationException(UiText.Get("LogQuery.SearchFirst")), original, requestedOffset, token));
        var adopted = false;
        try
        {
        var formatted = await Task.Run(() =>
        {
            var values = new Dictionary<string, string>();
            foreach (var entry in page.Entries) { token.ThrowIfCancellationRequested(); values.TryAdd(entry.Text, SoftwareLogText.Summary(entry.Text)); }
            return (Summaries: values, Terminal: SoftwareLogText.Format(page.Entries, token));
        }, token);
        if (!(await TrackService(service.ManagementModeStatusAsync())).Authorized) throw new UnauthorizedAccessException();
        token.ThrowIfCancellationRequested(); selection = page.Selection; adopted = true; offset = requestedOffset; more = page.HasMore;
        summary.Values = formatted.Summaries; results.SelectedItem = null; results.ItemsSource = page.Entries;
        terminal.Text = historyTerminalText = page.Entries.Length == 0 ? UiText.Get("LogQuery.EmptyTerminal") : formatted.Terminal; terminal.ScrollToHome(); ClearDetail();
        status.Text = UiText.Get("LogQuery.Page") + (offset / 200 + 1) + UiText.Get("LogQuery.Entries") + page.Entries.Length + (more ? UiText.Get("LogQuery.More") : UiText.Get("LogQuery.Last")) + "\n" + string.Join("\n", page.Notices.Select(QueryTime.DisplayNotice));
        }
        finally
        {
            if (!adopted && page.Selection != original && service is ISoftwareLogSelectionLifetime lifetime) lifetime.ReleaseLogSelection(page.Selection);
        }
    }
    async Task ShowOriginal(SoftwareLogEntry entry)
    {
        var version = ++detailVersion; formatting?.Cancel();
        var owner = new CancellationTokenSource(); formatting = owner; var token = owner.Token;
        detailPanel.Header = UiText.Get("LogQuery.Original");
        detail.Text = UiText.Get("LogQuery.Reading"); detailPanel.Visibility = Visibility.Visible;
        try
        {
            var authorized = (await TrackService(service.ManagementModeStatusAsync())).Authorized;
            token.ThrowIfCancellationRequested();
            if (version != detailVersion || !ReferenceEquals(SelectedEntry, entry)) return;
            if (!authorized) { Revoke(); return; }
            detail.Text = entry.Text;
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            if (version == detailVersion) detail.Text = UiText.Get("LogQuery.ReadFailed") + Ipc.Platform.DiagnosticText.Protect(error.Message);
        }
        finally { if (ReferenceEquals(formatting, owner)) formatting = null; owner.Dispose(); }
    }
    async Task LoadContext()
    {
        if (selection is null || SelectedEntry is not { } entry) return;
        formatting?.Cancel(); var version = ++detailVersion; var token = pending!.Token;
        var size = ContextSize(); var result = await TrackService(service.LogContextAsync(selection, entry.Location, size, size, token));
        var text = await Task.Run(() => SoftwareLogText.Format(result.Entries, token), token);
        if (!(await TrackService(service.ManagementModeStatusAsync())).Authorized) throw new UnauthorizedAccessException();
        token.ThrowIfCancellationRequested();
        if (version != detailVersion || !ReferenceEquals(SelectedEntry, entry)) return;
        detailPanel.Header = UiText.Get("LogQuery.Around");
        detail.Text = text; detailPanel.IsExpanded = true; status.Text = string.Join("\n", result.Notices.Select(QueryTime.DisplayNotice));
    }
    async Task CopySelectedOriginals()
    {
        var selected = results.SelectedItems.OfType<SoftwareLogEntry>().ToHashSet();
        var entries = results.Items.OfType<SoftwareLogEntry>().Where(selected.Contains).ToArray();
        if (entries.Length == 0) return;
        var token = pending!.Token;
        var text = await Task.Run(() => string.Join(Environment.NewLine, entries.Select(entry => entry.Text)), token);
        if (!(await TrackService(service.ManagementModeStatusAsync())).Authorized) throw new UnauthorizedAccessException();
        token.ThrowIfCancellationRequested();
        try { Clipboard.SetText(text); }
        catch (System.Runtime.InteropServices.ExternalException error)
        {
            status.Text = UiText.Get("LogQuery.CopyFailed");
            diagnosticText.Text = Ipc.Platform.DiagnosticText.Protect(error.ToString());
            diagnostics.Visibility = Visibility.Visible;
            return;
        }
        status.Text = UiText.Format("LogQuery.Copied", entries.Length);
    }
    static string OriginalRecord(SoftwareLogEntry entry) => SoftwareLogText.Original(entry, CancellationToken.None);
    async Task Export(bool range)
    {
        if (selection is null) throw new InvalidOperationException(UiText.Get("LogQuery.SearchFirst"));
        var picker = new SaveFileDialog { FileName = "software-logs-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".jsonl", Filter = UiText.Get("LogQuery.File") };
        if (picker.ShowDialog(Window.GetWindow(this)) != true) return;
        var originalSelection = selection;
        var token = pending!.Token; var version = viewVersion;
        if (MessageBox.Show(Window.GetWindow(this), (range ? UiText.Get("LogQuery.ConfirmAll") : UiText.Get("LogQuery.ConfirmFiltered")) + "\n" + effectiveRange.Text + UiText.Get("LogQuery.Destination") + picker.FileName, UiText.Get("LogQuery.Confirm"), MessageBoxButton.OKCancel, MessageBoxImage.Information, MessageBoxResult.Cancel) != MessageBoxResult.OK) return;
        var count = await TrackService(service.ExportLogsAsync(originalSelection, picker.FileName, range, ContextSize(), token)); token.ThrowIfCancellationRequested();
        if (!(await TrackService(service.ManagementModeStatusAsync())).Authorized) throw new UnauthorizedAccessException();
        token.ThrowIfCancellationRequested(); if (version != viewVersion) return;
        exportedFile = picker.FileName; status.Text = UiText.Get("LogQuery.Exported") + count + UiText.Get("LogQuery.Records") + exportedFile + UiText.Get("LogQuery.OpenTip");
    }
}

sealed class LogLevelConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => value is string level ? SoftwareLogControl.FilterLabel(level) : value;
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

sealed class LogSourceConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is not string source) return value;
        var label = SoftwareLogControl.FilterLabel(source);
        return label != source ? label : SoftwareLogText.SourceName(source);
    }
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}

// The table is a readable projection; original JSON and multiline values remain in detail/export.
sealed class LogSummaryConverter : IValueConverter
{
    public IReadOnlyDictionary<string, string> Values { get; set; } = new Dictionary<string, string>();
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is string text && Values.TryGetValue(text, out var summary) ? summary : UiText.Get("LogQuery.NotRead");
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}
