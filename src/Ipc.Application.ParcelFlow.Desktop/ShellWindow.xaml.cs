using Ipc.Presentation.Wpf;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
namespace Ipc.Application.ParcelFlow.Desktop;

public partial class ShellWindow : Window
{
    static readonly DependencyPropertyKey SelectedWorkspacePropertyKey = DependencyProperty.RegisterReadOnly(nameof(SelectedWorkspace), typeof(string), typeof(ShellWindow), new PropertyMetadata("work"));
    public static readonly DependencyProperty SelectedWorkspaceProperty = SelectedWorkspacePropertyKey.DependencyProperty;
    public string SelectedWorkspace => (string)GetValue(SelectedWorkspaceProperty);
    (UserControl Page, string Workspace)? restrictedReturn;
    public static readonly DependencyProperty ShowWorkspaceFeedbackProperty = DependencyProperty.Register(nameof(ShowWorkspaceFeedback), typeof(bool), typeof(ShellWindow), new PropertyMetadata(false));
    public bool ShowWorkspaceFeedback { get => (bool)GetValue(ShowWorkspaceFeedbackProperty); private set => SetValue(ShowWorkspaceFeedbackProperty, value); }
    void SelectWorkspace(UserControl content, string workspace)
    {
        if (workspace is "maintenance" or "logs" && !vm.IsManagementMode) { content = work; workspace = "work"; }
        if (SelectedWorkspace != workspace) ShowWorkspaceFeedback = false;
        vm.SetFeedbackContext(workspace);
        PageHost.Content = content; SetValue(SelectedWorkspacePropertyKey, workspace);
    }
    void CloseRestrictedWorkspace()
    {
        if (vm.IsManagementMode && restrictedReturn is { } previous) { restrictedReturn = null; SelectWorkspace(previous.Page, previous.Workspace); }
        if (vm.IsManagementMode || !ReferenceEquals(PageHost.Content, maintenance) && PageHost.Content is not SoftwareLogControl) return;
        restrictedReturn = ((UserControl)PageHost.Content, SelectedWorkspace);
        (PageHost.Content as SoftwareLogControl)?.Revoke(); SelectWorkspace(work, "work");
    }
    readonly ParcelViewModel vm;
    readonly Func<ParcelViewModel> newViewModel;
    readonly Func<UserControl> workstation;
    readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    readonly UserControl work;
    readonly HistoryPage history = new();
    readonly MaintenancePage maintenance = new();
    readonly ShellWindow root;
    readonly HashSet<ShellWindow> windows;
    Task pendingRefresh = Task.CompletedTask, pendingViewportPause = Task.CompletedTask;
    bool compact, closing, closeReady, closed, pendingMaintenanceLoad;
    long closeGeneration;
    public Func<Task>? StopOwnerAsync { get; set; }
    public Func<Task>? ReopenOwnerAsync { get; set; }
    public Func<string, bool>? ConfirmOwnerExit { get; set; }
    bool activationRequested, activationConfirmed;
    async Task RequestActivation(bool confirmed = false)
    {
        try { if (root.ReopenOwnerAsync is null) throw new InvalidOperationException("无法从这里重新打开，请稍后从桌面图标重新打开软件。"); await vm.CheckActivationAsync(); root.activationRequested = true; root.activationConfirmed = confirmed; root.Close(); }
        catch (Exception error) { vm.Message = "尚未进入配置生效流程：" + error.Message; }
    }
    public ShellWindow(ParcelViewModel vm, Func<ParcelViewModel> newViewModel, Func<UserControl> workstation, string? view = null, string? layout = null, ShellWindow? owner = null)
    {
        InitializeComponent(); ProductBrand.Apply(this); UiTypography.Apply(this); this.vm = vm; this.newViewModel = newViewModel; this.workstation = workstation; DataContext = vm; work = workstation();
        WindowOpeningPreference.Attach(this, vm.PresentationId, message => vm.Message = message);
        maintenance.DataContext = vm; history.DataContext = vm; work.DataContext = vm;
        maintenance.DisplayPreferencesRequested += (_, _) => Layout_Click(this, new RoutedEventArgs());
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ParcelViewModel.Feedback)) ShowWorkspaceFeedback = true;
            if (e.PropertyName == nameof(ParcelViewModel.IsManagementMode)) CloseRestrictedWorkspace();
            if (e.PropertyName == nameof(ParcelViewModel.Busy) && !vm.Busy && pendingMaintenanceLoad)
                Dispatcher.BeginInvoke(new Action(() => UiAsyncGuard.Run(() => LoadRequestedMaintenanceAsync(), "ShellWindow.Dispatcher")));
        };
        root = owner?.root ?? this; windows = owner?.windows ?? []; windows.Add(this);
        vm.RequestActivationAsync = RequestActivation;
        if (owner is not null) Owner = owner;
        var initialPage = view?.EndsWith("-history", StringComparison.Ordinal) == true ? "history" : view?.EndsWith("-maintenance", StringComparison.Ordinal) == true ? "maintenance" : "work";
        if (initialPage == "maintenance" && !vm.IsManagementMode) initialPage = "work";
        SelectWorkspace(initialPage == "history" ? history : initialPage == "maintenance" ? maintenance : work, initialPage);
        try { compact = layout is null ? Ipc.Platform.PresentationPreferences.Read(vm.PresentationId, "classic") ?? false : layout == "compact"; }
        catch (Exception error) when (error is System.IO.IOException or System.Text.Json.JsonException or UnauthorizedAccessException) { vm.Message = UiText.Get("Settings.LayoutReadFailed") + " " + error.GetType().Name; }
        ApplyLayout();
        ClientArea.SizeChanged += (_, _) => UpdateViewport();
        timer.Tick += (_, _) => { vm.RefreshFreshness(); if (!closing && !closed && pendingRefresh.IsCompleted) pendingRefresh = RefreshAsync(); };
        Loaded += (_, _) =>
        UiAsyncGuard.Run(async () =>
        {
            if (ActualWidth > SystemParameters.WorkArea.Width || ActualHeight > SystemParameters.WorkArea.Height) WindowState = WindowState.Maximized;
            pendingRefresh = RefreshAsync(); await pendingRefresh;
            if (closing || closed) return;
            UpdateViewport(); timer.Start();
            if (initialPage == "history") await vm.RunAsync(() => vm.LoadHistoryAsync(), "读取作业记录");
            if (initialPage == "maintenance") { pendingMaintenanceLoad = true; await LoadRequestedMaintenanceAsync(); }
        }, "ShellWindow.Loaded");
        Closed += (_, _) => { closed = true; timer.Stop(); windows.Remove(this); }; Closing += ClosingOwner;
        var progress = new DispatcherProgressMonitor(vm.Application, Dispatcher); Closed += (_, _) => progress.Dispose();
    }
    async Task RefreshAsync()
    { try { await vm.RefreshAsync(); CloseRestrictedWorkspace(); } catch (Exception) { /* Snapshot reader retains and marks its original failure. */ } }
    void UpdateViewport()
    {
        if (closing || closed || ClientArea.ActualWidth <= 0 || ClientArea.ActualHeight <= 0) return;
        ApplyLayout(); if (vm.SetViewport(ClientArea.ActualWidth, ClientArea.ActualHeight)) QueueViewportPause();
    }
    void QueueViewportPause() { if (!closing && !closed && pendingViewportPause.IsCompleted) pendingViewportPause = vm.PauseAsync("窗口空间不足，自动暂停供包"); }
    void Maximize_Click(object s, RoutedEventArgs e) => WindowState = WindowState.Maximized;
    void ViewportPause_Click(object s, RoutedEventArgs e) => QueueViewportPause();
    void ViewportAcknowledge_Click(object s, RoutedEventArgs e) => vm.AcknowledgeViewport();
    void DismissGlobalFeedback_Click(object sender, RoutedEventArgs e) => vm.DismissGlobalOperationFeedback();
    void Workstation_Click(object s, RoutedEventArgs e) => SelectWorkspace(work, "work");
    void ManagementMode_Click(object s, RoutedEventArgs e) => UiAsyncGuard.Run(async () =>
    { if (vm.Application is not Ipc.Application.Contracts.IWorkstationAdministration mode) return; try { await vm.RefreshManagementModeAsync(); if (vm.IsManagementMode) await mode.ExitManagementModeAsync(); else new ManagementModeWindow(mode) { Owner = this }.ShowDialog(); await vm.RefreshManagementModeAsync(); if (vm.IsManagementMode && restrictedReturn is { } previous) { restrictedReturn = null; SelectWorkspace(previous.Page, previous.Workspace); } } catch (Exception error) { vm.Message = error.Message; } }, _ => vm.Message = UiText.Get("Ops.ActionFailed"));
    void Logs_Click(object s, RoutedEventArgs e) { if (vm.IsManagementMode && vm.Application is Ipc.Application.Contracts.IWorkstationAdministration admin) SelectWorkspace(new SoftwareLogControl(admin), "logs"); }
    void History_Click(object s, RoutedEventArgs e) => UiAsyncGuard.Run(async () =>
    { SelectWorkspace(history, "history"); await vm.RunAsync(() => vm.LoadHistoryAsync(), "作业记录"); }, _ => vm.Message = UiText.Get("Ops.ActionFailed"));
    void Maintenance_Click(object s, RoutedEventArgs e)
    => UiAsyncGuard.Run(async () =>
    { if (!vm.IsManagementMode) { vm.Message = "请先进入管理模式。"; return; } SelectWorkspace(maintenance, "maintenance"); pendingMaintenanceLoad = !vm.HasLoadedConfiguration; await LoadRequestedMaintenanceAsync(); }, _ => vm.Message = UiText.Get("Ops.ActionFailed"));
    async Task LoadRequestedMaintenanceAsync()
    {
        if (!pendingMaintenanceLoad) return;
        if (closing || closed || !ReferenceEquals(PageHost.Content, maintenance)) { pendingMaintenanceLoad = false; return; }
        if (vm.Busy) return;
        pendingMaintenanceLoad = false;
        await vm.RunAsync(vm.EnsureMaintenanceLoadedAsync, "读取维护配置");
    }
    void Layout_Click(object s, RoutedEventArgs e)
    {
        compact = !compact; ApplyLayout();
        try { Ipc.Platform.PresentationPreferences.Save(vm.PresentationId, "classic", compact); }
        catch (Exception error) when (error is System.IO.IOException or System.Text.Json.JsonException or UnauthorizedAccessException) { vm.Message = UiText.Get("Settings.LayoutSaveFailed") + " " + error.GetType().Name; }
    }
    void ApplyLayout() { vm.IsCompact = compact || ClientArea.ActualWidth < 1280 || ClientArea.ActualHeight < 680; FontSize = UiTypography.Body; }
    void Pause_Click(object s, RoutedEventArgs e) => UiAsyncGuard.Run(() => vm.PauseAsync(), _ => vm.Message = UiText.Get("Ops.ActionFailed"));
    void Resume_Click(object s, RoutedEventArgs e) => UiAsyncGuard.Run(async () =>
    { if (vm.CanResumeInViewport) await vm.RunAsync(() => vm.CommandAsync("Resume"), "恢复供包"); }, _ => vm.Message = UiText.Get("Ops.ActionFailed"));
    void Reconcile_Click(object s, RoutedEventArgs e) => UiAsyncGuard.Run(async () =>
    { if (vm.CanUseWorkspace) await vm.RunAsync(vm.ReconcileAsync, "查询作业结果"); }, _ => vm.Message = UiText.Get("Ops.ActionFailed"));
    void Login_Click(object s, RoutedEventArgs e) => UiAsyncGuard.Run(async () =>
    { var proof = LoginProof.Password; LoginProof.Clear(); await vm.RunAsync(() => vm.LoginAsync(proof), "验证身份"); }, _ => vm.Message = UiText.Get("Ops.ActionFailed"));
    void Logout_Click(object s, RoutedEventArgs e) => UiAsyncGuard.Run(() => vm.RunAsync(vm.LogoutAsync, "登出"), _ => vm.Message = UiText.Get("Ops.ActionFailed"));
    void Continue_Click(object s, RoutedEventArgs e) => UiAsyncGuard.Run(async () =>
    { if (vm.CanUseWorkspace) await vm.RunAsync(vm.ContinueAsync, "继续处理"); }, _ => vm.Message = UiText.Get("Ops.ActionFailed"));
    public Func<int, bool>? ConfirmDiscardDrafts { get; set; }
    void ClosingOwner(object? sender, CancelEventArgs e)
    => UiAsyncGuard.Run(async () =>
    {
        if (closeReady || closed) return;
        e.Cancel = true; if (closing) return; closing = true;
        var generation = ++closeGeneration;
        var affected = StopOwnerAsync is null ? new[] { this } : windows.ToArray();
        foreach (var window in affected) { if (window != this) window.closeGeneration++; window.closing = true; window.timer.Stop(); window.IsEnabled = false; }
        try
        {
            // Close cannot re-enter a native WPF Closing event even when every drain task is already complete.
            await System.Windows.Threading.Dispatcher.Yield();
            await Task.WhenAll(affected.Select(x => (x.PageHost.Content as SoftwareLogControl)?.SuspendAndDrainAsync() ?? Task.CompletedTask)).WaitAsync(TimeSpan.FromSeconds(5));
            await Task.WhenAll(affected.SelectMany(x => new[] { x.pendingRefresh, x.pendingViewportPause, x.vm.DrainAsync() })).WaitAsync(TimeSpan.FromSeconds(5));
            // A root close owns the entire group, including an auxiliary close already draining.
            if (generation != closeGeneration || this != root && root.closing) return;
            if (StopOwnerAsync is not null && !activationConfirmed &&
                !(ConfirmOwnerExit?.Invoke(vm.ExitImpact(activationRequested)) ?? ConfigurationCloseGuard.ConfirmExit(this, vm.ExitImpact(activationRequested)))) { RestoreAfterClose(); return; }
            var dirtyWindows = affected.Where(x => !x.closed && windows.Contains(x) && ConfigurationCloseGuard.HasUnsaved(x.vm, x.maintenance)).ToArray(); var dirty = dirtyWindows.Length;
            if (dirty != 0 && !(ConfirmDiscardDrafts?.Invoke(dirty) ?? ConfigurationCloseGuard.ConfirmDiscard(this, dirty)))
            {
                vm.Message = "已取消退出，当前输入已保留。";
                RestoreAfterClose(); return;
            }
            if (activationRequested) await vm.RequireManagementModeAsync();
            if (StopOwnerAsync is not null) await StopOwnerAsync();
            if (activationRequested && ReopenOwnerAsync is not null) await ReopenOwnerAsync();
            closeReady = true;
            foreach (var child in affected.Where(x => x != this && !x.closed && windows.Contains(x))) { child.closeReady = true; child.Close(); }
            Close();
        }
        catch (Exception error)
        {
            vm.Message = "停止未完成，仍持有资源：" + error.Message;
            if (generation != closeGeneration || this != root && root.closing) return;
            RestoreAfterClose();
        }
        void RestoreAfterClose()
        {
            activationRequested = activationConfirmed = false;
            closing = false;
            foreach (var window in affected.Where(x => !x.closed && windows.Contains(x)))
            { window.closing = false; window.IsEnabled = true; (window.PageHost.Content as SoftwareLogControl)?.ResumeAfterCancelledClose(); window.timer.Start(); }
        }
    }, _ => vm.Message = UiText.Get("Ops.ActionFailed"));
}
