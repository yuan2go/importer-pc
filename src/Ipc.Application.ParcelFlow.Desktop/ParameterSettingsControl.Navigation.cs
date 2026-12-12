using System.Windows;
using System.Windows.Controls;
using Ipc.Application.Contracts;
using Ipc.Presentation.Wpf;

namespace Ipc.Application.ParcelFlow.Desktop;

public sealed partial class ParameterSettingsControl
{
    ObjectPage? currentPage;
    bool selectingPage, navigating;
    long navigationGeneration, editRevision;
    readonly HashSet<ObjectPage> checkedPages = [];
    ObjectPage[] OrderedPages() => (FirstConfiguration ? pages.OrderBy(p => p.Order) : BusinessDesktopCatalog.For(Model?.ApplicationId).UsesWorkstationSettingsFlow ? pages.OrderBy(p => p.TaskOrder) : pages.AsEnumerable()).Where(p => p.Available).ToArray();
    IReadOnlyList<int> FirstCategories => BusinessDesktopCatalog.For(Model?.ApplicationId).SetupCategories;
    public string CurrentPageTitle => currentPage?.Title ?? "";
    internal int? CurrentPageCategory => currentPage?.Category;
    public string PageProgress => FirstConfiguration && currentPage is not null ? UiText.Format("Param.FirstStep", Array.IndexOf(FirstCategories.ToArray(), currentPage.Category) + 1, FirstCategories.Count) : currentPage is null ? UiText.Get("Param.NoPage") : UiText.Format("Param.PageOf", Array.IndexOf(OrderedPages(), currentPage) + 1, OrderedPages().Length, UiText.Authored(currentPage.GroupTitle), currentPage.PageHeading);
    public bool IsReviewPage => currentPage?.Category == 4;
    public bool HasPreviousPage => currentPage is not null && Array.IndexOf(OrderedPages(), currentPage) > 0;
    public string? NextPageTitle
    {
        get { var ordered = OrderedPages(); var index = currentPage is null ? -1 : Array.IndexOf(ordered, currentPage); return index >= 0 && index + 1 < ordered.Length ? ordered[index + 1].Title : null; }
    }
    public bool NextPageIsReview
    {
        get { var ordered = OrderedPages(); var index = currentPage is null ? -1 : Array.IndexOf(ordered, currentPage); return index >= 0 && index + 1 < ordered.Length && ordered[index + 1].Category == 4; }
    }
    public bool IsNavigating => navigating;
    public event EventHandler? PageValidationFailed;
    void SelectPageCore(ObjectPage? page)
    {
        if (page is null || !page.Available) return;
        if (currentPage != page && validation is not null) FlushValidation();
        var priorSelecting = selectingPage; selectingPage = true;
        try { if (FirstConfiguration || categoryScope is not null && categoryScope != page.Category) { categoryScope = page.Category; directoryView?.Refresh(); } directory.SelectedItem = page; currentPage = page; RefreshStepBar(); lastPages[page.Category] = page.Title; pageHost.Content = page.Scroll; directory.ScrollIntoView(page); }
        finally { selectingPage = priorSelecting; }
        UpdateDirectoryVisibility();
        SelectedPageChanged?.Invoke(this, EventArgs.Empty);
    }
    void RefreshStepBar()
    {
        foreach (var (button, index) in firstStepBar.Children.OfType<Button>().Select((b, i) => (b, i)))
        {
            if (index >= FirstCategories.Count) { button.Visibility = Visibility.Collapsed; continue; }
            button.Visibility = Visibility.Visible;
            var category = FirstCategories[index];
            System.Windows.Automation.AutomationProperties.SetAutomationId(button, "FirstSetup.Category." + category);
            var stepLabel = BusinessDesktopCatalog.For(Model?.ApplicationId).SetupStepLabels[index];
            button.Tag = UiText.Authored(stepLabel);
            System.Windows.Automation.AutomationProperties.SetName(button, "首次配置第" + (index + 1) + "步：" + stepLabel);
            var categoryPages = OrderedPages().Where(p => p.Category == category).ToArray();
            var complete = categoryPages.Length > 0 && categoryPages.All(checkedPages.Contains);
            var current = currentPage?.Category == category;
            System.Windows.Automation.AutomationProperties.SetItemStatus(button, current ? "当前步骤" : complete ? "已检查" : "未检查");
            button.ToolTip = currentPage?.Category == category ? "当前步骤" : UiText.Get("Param.Steps");
        }
        var currentIndex = currentPage is null ? -1 : Array.IndexOf(FirstCategories.ToArray(), currentPage.Category);
        foreach (var line in firstStepBar.Children.OfType<Border>())
            line.SetResourceReference(Border.BackgroundProperty, Grid.GetColumn(line) < currentIndex * 2 ? "Accent" : "Line");
        var issues = Model?.Issues ?? [];
        remainingSteps.Text = issues.Count == 0 ? UiText.Get("Param.CheckReady") : "当前发现 " + issues.Count + " 项需要修改：\n" + string.Join("\n", issues.Take(6).Select(issue =>
        {
            locations.TryGetValue(issue.Path, out var location);
            var context = issue.Category + (location is null ? "" : " / " + location.Label.TrimEnd(' ', '*'));
            return context + "：" + IssueMessage(issue, location);
        }));
    }
    void UpdateDirectoryVisibility()
    {
        if (settingsRoot is null || directoryRail is null) return;
        var single = FirstConfiguration && currentPage is not null && OrderedPages().Count(p => p.Category == currentPage.Category) == 1;
        directoryRail.Visibility = single ? Visibility.Collapsed : Visibility.Visible;
        settingsRoot.ColumnDefinitions[0].Width = new(single ? 0 : settingsRoot.ActualWidth < 960 ? 200 : Audience == SmParameterAudience.Technical ? 268 : 240);
    }
    void RefreshAvailablePages()
    {
        // Retain edits across role changes, including the interval when the component has no business role.
        var priorSelecting = selectingPage; selectingPage = true;
        try { directoryView?.Refresh(); if (currentPage?.Available == true) directory.SelectedItem = currentPage; }
        finally { selectingPage = priorSelecting; }
        if (currentPage?.Available != true)
        {
            var destination = OrderedPages().FirstOrDefault(p => categoryScope is null || p.Category == categoryScope);
            if (destination is not null) SelectPageCore(destination);
            else { currentPage = null; pageHost.Content = null; }
        }
        RefreshSearch(); SelectedPageChanged?.Invoke(this, EventArgs.Empty);
    }
    void DirectorySelectionChanged(object sender, SelectionChangedEventArgs e)
    => UiAsyncGuard.Run(async () =>
    {
        if (selectingPage || directory.SelectedItem is not ObjectPage destination) return;
        if (currentPage is null) { SelectPageCore(destination); return; }
        selectingPage = true;
        try { directory.SelectedItem = currentPage; }
        finally { selectingPage = false; }
        await RequestPageAsync(destination);
    }, nameof(DirectorySelectionChanged));
    public void MovePrevious()
    {
        if (navigating) return;
        var ordered = OrderedPages(); var index = currentPage is null ? -1 : Array.IndexOf(ordered, currentPage);
        if (index > 0) { search.Clear(); SelectPageCore(ordered[index - 1]); }
    }
    public Task<bool> MoveNextAsync()
    {
        var ordered = OrderedPages(); var index = currentPage is null ? -1 : Array.IndexOf(ordered, currentPage);
        return index >= 0 && index + 1 < ordered.Length ? RequestPageAsync(ordered[index + 1]) : Task.FromResult(false);
    }
    async Task<bool> RequestPageAsync(ObjectPage destination)
    {
        if (validation is not null) FlushValidation();
        if (navigating || Model is not { } model) return false;
        var ordered = OrderedPages(); var start = currentPage is null ? 0 : Array.IndexOf(ordered, currentPage); var end = Array.IndexOf(ordered, destination);
        if (end < 0) return false;
        if (end <= start) { search.Clear(); SelectPageCore(destination); return true; }
        var generation = navigationGeneration;
        navigating = true; directory.IsEnabled = false; SelectedPageChanged?.Invoke(this, EventArgs.Empty);
        try
        {
            for (var index = Math.Max(0, start); index < end; index++)
            {
                var page = ordered[index]; SelectPageCore(page);
                if (page.Category == 4) continue;
                var revision = editRevision;
                var fields = locations.Where(x => ReferenceEquals(x.Value.Page, page)).Select(x => x.Key).ToHashSet(StringComparer.Ordinal);
                var valid = await model.ValidatePageAsync(fields);
                if (generation != navigationGeneration || !ReferenceEquals(model, Model)) return false;
                if (revision != editRevision) { page.Summary.Text = "输入已改变，请重新检查当前页。"; page.Summary.Visibility = Visibility.Visible; PageValidationFailed?.Invoke(this, EventArgs.Empty); return false; }
                if (fields.Contains("DisplayNameDraft") && RuntimeContext is { } runtime)
                {
                    var path = "TargetEfficiencyDraft";
                    try
                    {
                        int? target = runtime.TargetEfficiencyDraft.Length == 0 ? null : ConfigurationPolicyDraft.Integer(runtime.TargetEfficiencyDraft, "目标效率", 1, 100000);
                        path = "DisplayNameDraft";
                        Ipc.Platform.PresentationPreferences.ValidateStation(new(1, runtime.DisplayNameDraft, target));
                    }
                    catch (Exception error) when (error is InvalidOperationException or System.IO.InvalidDataException)
                    { model.ReportField("系统", path, error.Message); valid = false; }
                }
                if (valid) checkedPages.Add(page);
                if (!valid)
                {
                    PageValidationFailed?.Invoke(this, EventArgs.Empty);
                    _ = Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.ContextIdle, new Action(() => { if (generation == navigationGeneration && ReferenceEquals(currentPage, page)) FocusFirstIssue(); }));
                    return false;
                }
            }
            search.Clear(); SelectPageCore(destination); return true;
        }
        catch (Exception error)
        {
            if (generation == navigationGeneration && ReferenceEquals(model, Model))
            {
                model.Report(Ipc.Platform.DiagnosticText.Protect(error.Message));
                if (currentPage is { } page)
                {
                    page.Summary.Text = error is OperationCanceledException ? "检查已取消，输入保留。" : "当前页检查未完成，输入保留；请修正标出的字段后重试，仍失败时导出诊断记录。";
                    page.Summary.Visibility = Visibility.Visible;
                    page.Diagnostic.Text += "\n" + ChineseInterfaceText.ParameterMessage(error.Message);
                }
                PageValidationFailed?.Invoke(this, EventArgs.Empty);
            }
            return false;
        }
        finally { navigating = false; directory.IsEnabled = true; SelectedPageChanged?.Invoke(this, EventArgs.Empty); }
    }
    async Task NavigateSearchAsync(string path)
    {
        if (locations.TryGetValue(path, out var location) && location.Applicable?.Invoke() != false && await RequestPageAsync(location.Page)) NavigateTo(path);
    }
}
