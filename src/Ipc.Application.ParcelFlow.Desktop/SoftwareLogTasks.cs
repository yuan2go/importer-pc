using Ipc.Presentation.Wpf;
using System.Windows;
using System.Windows.Controls;
using Ipc.Application.Contracts;
namespace Ipc.Application.ParcelFlow.Desktop;

public sealed partial class SoftwareLogControl
{
    readonly HashSet<string> selectedLevels = [], selectedSources = [];
    // Key events (errors, warnings, camera, RCS, settings, storage) are the default view; All logs shows everything.
    readonly CheckBox keyEvents = new() { Content = UiText.Get("LogQuery.KeyEvents"), MinHeight = 44, IsChecked = true };
    readonly Button exportMenu = new() { Content = UiText.Get("LogQuery.Export"), MinHeight = 44 };
    string? operationFilter;
    long operationNavigation;
    int? relativeMinutes = 60;
    bool updatingRelativeRange;
    void RefreshRelativeRange()
    {
        if (relativeMinutes is not { } minutes) return;
        var now = DateTimeInput.SecondNow();
        updatingRelativeRange = true;
        try
        {
            from.Text = (minutes == 0 ? new DateTimeOffset(DateTime.Today) : now.AddMinutes(-minutes)).ToString("O");
            to.Text = now.AddSeconds(1).ToString("O");
        }
        finally { updatingRelativeRange = false; }
    }
    public event EventHandler<string>? OperationRequested;
    public async Task ShowOperationAsync(string operation)
    {
        if (!Guid.TryParseExact(operation, "N", out _)) throw new ArgumentException(UiText.Get("LogQuery.InvalidJob"));
        var navigation = ++operationNavigation; pending?.Cancel();
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        while (busy)
        {
            if (System.Diagnostics.Stopwatch.GetElapsedTime(started) > TimeSpan.FromSeconds(5)) throw new TimeoutException(UiText.Get("LogQuery.Busy"));
            await Task.Delay(20);
            if (navigation != operationNavigation || diagnosticsClosed) throw new OperationCanceledException(UiText.Get("LogQuery.Navigation"));
        }
        relativeMinutes = null;
        operationFilter = operation; troubleshooting = null; keyword.Clear(); keyEvents.IsChecked = false;
        selectedLevels.Clear(); selectedSources.Clear(); level.SelectedIndex = 0; source.Clear();
        from.Text = DateTimeInput.SecondNow().AddDays(-7).ToString("O"); to.Text = DateTimeInput.SecondNow().AddMinutes(1).ToString("O");
        await Run(Search);
    }
    void InitializeTaskFilters(WrapPanel search, WrapPanel actions, Expander timeFilters, WrapPanel extraActions)
    {
        timeFilters.IsExpanded = false;
        if (timeFilters.Content is Panel originalTime && originalTime.Children.OfType<WrapPanel>().FirstOrDefault(p => p.Children.OfType<Button>().Any()) is { } duplicatePresets) originalTime.Children.Remove(duplicatePresets);
        if (keyword.Parent is Panel keywordParent) keywordParent.Children.Remove(keyword);
        if (level.Parent is FrameworkElement levelGroup && levelGroup.Parent is Panel levelParent)
        {
            levelParent.Children.Remove(levelGroup);
            if (advancedFilters.Content is Panel advanced) advanced.Children.Insert(0, levelGroup);
        }
        search.Children.Clear(); keyword.Width = 240; keyword.Margin = new(0, 0, 8, 4); search.Children.Add(keyword);
        if (timeFilters.Parent is Panel timeParent) timeParent.Children.Remove(timeFilters);
        if (advancedFilters.Content is Panel extra) extra.Children.Insert(0, timeFilters);
        advancedFilters.Header = UiText.Get("LogQuery.Advanced");
        search.Children.Add(keyEvents); keyEvents.Checked += (_, _) => InvalidateSelection(); keyEvents.Unchecked += (_, _) => InvalidateSelection();
        foreach (var (key, minutes) in new[] { ("Ops.Last15Minutes", 15), ("Ops.LastHour", 60), ("Common.DateToday", 0), ("Common.LastDay", 1440) })
        {
            var preset = new Button { MinHeight = 44, Margin = new(4, 0, 4, 4) };
            WorkstationLocalizationManager.Bind(preset, ContentControl.ContentProperty, key);
            preset.Click += (_, _) => { relativeMinutes = minutes; RefreshRelativeRange(); InvalidateSelection(); };
            search.Children.Add(preset);
        }
        var multi = new WrapPanel(); search.Children.Add(multi);
        void Select(string label, string[] values, HashSet<string> selected)
        {
            var button = new Button { Content = label, MinHeight = 44, Margin = new(4, 0, 4, 4) }; var menu = new ContextMenu(); button.ContextMenu = menu;
            foreach (var value in values)
            {
                var item = new MenuItem { Header = FilterLabel(value), Tag = value, IsCheckable = true, StaysOpenOnClick = true };
                item.Click += (_, _) => { if (item.IsChecked) selected.Add(value); else selected.Remove(value); button.Content = label + (selected.Count == 0 ? " · " + UiText.Get("LogQuery.All") : " · " + selected.Count); InvalidateSelection(); }; menu.Items.Add(item);
            }
            button.Click += (_, _) => { foreach (var item in menu.Items.OfType<MenuItem>()) item.IsChecked = selected.Contains((string)item.Tag); menu.PlacementTarget = button; menu.IsOpen = true; }; multi.Children.Add(button);
        }
        Select(UiText.Get("LogQuery.Levels"), ["信息", "警告", "错误", "调试", "无法解析"], selectedLevels);
        Select(UiText.Get("LogQuery.Sources"), ["RCS请求", "RCS结果", "相机识码", "相机通信", "扫码与准入", "参数", "管理模式", "存储", "诊断日志"], selectedSources);
        var all = new Button { Content = UiText.Get("LogQuery.AllLogs"), MinHeight = 44 }; all.Click += (_, _) => { operationFilter = null; troubleshooting = null; keyEvents.IsChecked = false; selectedLevels.Clear(); selectedSources.Clear(); level.SelectedIndex = 0; source.Clear(); InvalidateSelection(); }; multi.Children.Add(all);
        extraActions.Children.Remove(exportButton); extraActions.Children.Remove(rangeButton); exportButton.Visibility = rangeButton.Visibility = Visibility.Collapsed;
        var exports = new ContextMenu();
        foreach (var (label, allInRange) in new[] { (UiText.Get("LogQuery.ExportFiltered"), false), (UiText.Get("LogQuery.ExportRange"), true) })
        { var item = new MenuItem { Header = label }; item.Click += (_, _) => UiAsyncGuard.Run(() => Run(() => Export(allInRange)), "SoftwareLogControl.item.Click"); exports.Items.Add(item); }
        exportMenu.Click += (_, _) => { exports.PlacementTarget = exportMenu; exports.IsOpen = true; }; actions.Children.Add(exportMenu);
        var open = new Button { Content = UiText.Get("LogQuery.OpenJob"), MinHeight = 44, IsEnabled = false };
        open.Click += (_, _) => { if (results.SelectedItem is SoftwareLogEntry { OperationId: { } id }) OperationRequested?.Invoke(this, id); };
        results.SelectionChanged += (_, _) => open.IsEnabled = results.SelectedItem is SoftwareLogEntry { OperationId: not null } && OperationRequested is not null;
        actions.Children.Add(open);
    }
}
