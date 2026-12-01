using Ipc.Presentation.Wpf;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Ipc.Application.Contracts;
using Ipc.Application.ParcelFlow.Desktop;
using Ipc.Assembly;
using Ipc.Platform;
using Microsoft.Win32;

namespace Ipc.Desktop;

sealed class StartupRepairWindow : StartupWorkflowWindow
{
    readonly bool initialConfiguration;
    readonly UIElement[] pathFields;
    bool rendering = true;
    string? savedInput, checkedInput;
    ParameterEditorModel? parameterEditor;
    ParameterSettingsControl? parameterControl;
    bool startupSaveUncertain;
    bool lastSaveConfirmed;
    SmDisplayPreferenceDraft? observedPreferences;
    string? preservedDraftInput;
    bool SaveIsComplete => lastSaveConfirmed && !startupSaveUncertain && savedInput == Input() && draft?.DisplayPreferences?.HasChanges != true;
    bool savingCandidate;
    string? checkedCandidateHash;
    enum RepairAction { Check, ResetDefault, Start, SaveDraft, Import, PlanRestore, ReadRestore, OpenRestore, ExecuteRestore, AdoptRestore, Previous, Next, SaveAndStart, Reload, Exit }
    readonly Dictionary<RepairAction, Button> actionButtons = [];
    int selectedParameterCategory;
    bool authorityAllowed;
    readonly ManagementModeMenu managementMenu = new() { UnauthorizedLabel = "未授权" };
    readonly TextBlock saveState = new TextBlock() { Text = UiText.Get("First.NotSaved"), FontSize = UiTypography.Label, TextWrapping = TextWrapping.NoWrap, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 300, VerticalAlignment = VerticalAlignment.Center, Margin = new(12, 0, 12, 0) }.Themed(TextBlock.ForegroundProperty, "Muted");
    Button? headerImport;
    Action? refreshReview;
    internal Func<bool> ConfirmDiscardInputs { get; set; } = null!;
    IStartupMaintenance maintenance = null!;
    bool maintenanceReleased, maintenanceClosing, maintenanceReleasePending;
    StartupMaintenanceDocument? document;
    StartupConfigurationDraft? draft;
    StartupSavedDraft? savedDraft;
    TextBox? restorePlanPreview;
    StartupRecoveryPreview? recovery;
    StartupRecoveryPreview? uncertainRestore;
    StartupRecoveryPreview? restoredPreview;
    public bool RestoreAdopted { get; private set; }
    string? restoredBackup;
    readonly TextBox config, data;
    readonly TextBlock repairDetails = new() { TextWrapping = TextWrapping.Wrap, Margin = new(0, 12, 0, 0) };
    readonly string reason = "首次配置供包台";
    string backup = "", restoreRoot = "";
    public BusinessLaunch SelectedLaunch { get; private set; }
    IManagementMode ManagementMode => ParcelStartupServices.ManagementMode(SelectedLaunch);
    public bool OpenRecoveryScenario { get; set; }
    public bool RetryRequested { get; private set; }
    public bool ConfigurationSaved { get; private set; }
    public StartupRepairWindow(BusinessLaunch launch, string? failure = null, bool initialConfiguration = false) : base(initialConfiguration ? "首次配置 · 菜鸟供包台" : UiText.Get("Maintenance.RepairConfig"), applicationId: Ipc.Assembly.ParcelStartupServices.ApplicationId)
    {
        SelectedLaunch = launch;
        this.initialConfiguration = initialConfiguration;
        if (initialConfiguration) { StartupAppearance.Apply(this); Width = 1080; Height = 700; WorkflowHeading.FontSize = UiTypography.PageTitle; MinHeight = 360; WorkflowBody.Visibility = Visibility.Collapsed; FooterHost.Visibility = Visibility.Collapsed; Status.Visibility = Visibility.Collapsed; }
        ConfirmDiscardInputs = () => MessageBox.Show(this, "有未保存的输入。返回可保存为草稿；继续退出将丢弃这些输入，已保存的配置和草稿不受影响。", "有未保存的配置", MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) == MessageBoxResult.OK;
        if (!initialConfiguration)
        {
            Width = 820; Height = 570; MinHeight = 430;
            repairDetails.Text = failure ?? "";
        }
        config = initialConfiguration
            ? Folder("配置目录（包含 business.json）", launch.ConfigurationDirectory)
            : Field(UiText.Get("Maintenance.ConfigDirectory"), launch.ConfigurationDirectory, _ => { });
        data = initialConfiguration
            ? Folder("数据目录（含 Simulation/Production、站点和应用子目录）", launch.DataRoot)
            : Field(UiText.Get("Maintenance.DataDirectory"), launch.DataRoot, _ => { });
        if (!initialConfiguration) config.IsReadOnly = data.IsReadOnly = true;
        pathFields = Body.Children.Cast<UIElement>().ToArray();
        SessionActions.Children.Add(managementMenu);
        var administratorLogin = new Button { Content = UiText.Get("First.Admin"), MinHeight = 44 };
        var gateTitle = new TextBlock { FontSize = UiTypography.PageTitle, FontWeight = UiTypography.Emphasis, TextWrapping = TextWrapping.Wrap };
        var gateDescription = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new(0, 12, 0, 20), FontSize = UiTypography.Body }.Themed(TextBlock.ForegroundProperty, "Muted");
        var gateActions = new WrapPanel();
        AuthorizationGate.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("/Ipc.Application.ParcelFlow.Desktop;component/StartupAppearance.xaml", UriKind.Relative) });
        var gateExit = new Button { Content = UiText.Get("First.Exit"), MinHeight = 40, MinWidth = 88, Margin = new(12, 0, 0, 0) };
        gateExit.Click += (_, _) => { if (!Busy && MayDiscard()) Close(); };
        AuthorizationGate.Children.Add(gateTitle); AuthorizationGate.Children.Add(gateDescription); AuthorizationGate.Children.Add(gateActions); gateActions.Children.Add(gateExit);
        bool seenAuthorization = false, manuallyExited = false;
        bool gateLayout = false;
        double editorWidth = Width, editorHeight = Height;
        bool checkingAuthority = false, authorityWasBlocked = false;
        string? statusBeforeAuthorityBlock = null;
        async Task ManagementAction()
        {
            if (!administratorLogin.IsEnabled || Busy) return;
            administratorLogin.IsEnabled = false;
            managementMenu.IsEnabled = false;
            try
            {
                if ((await ManagementMode.ManagementModeStatusAsync()).Authorized) { await ManagementMode.ExitManagementModeAsync(); manuallyExited = true; }
                else new ManagementModeWindow(ManagementMode) { Owner = this }.ShowDialog();
                var grant = await ManagementMode.ManagementModeStatusAsync();
                await RefreshAuthorization();
                if (grant.Authorized && draft is null && !Busy) await Run(Read);
            }
            catch (Exception error) { Message("管理模式操作未完成：" + error.Message + " 已填写的内容保留。"); }
            finally { administratorLogin.IsEnabled = true; managementMenu.IsEnabled = true; }
        }
        administratorLogin.Click += async (_, _) => await ManagementAction();
        managementMenu.ModeActionRequested += async (_, _) => await ManagementAction();
        gateActions.Children.Insert(0, administratorLogin);
        if (!initialConfiguration)
        {
            Action(RepairAction.Check, UiText.Get("Maintenance.CheckConfig"), async () =>
            {
                await Read(true);
                if (document?.Candidate is not { } candidate) return;
                var report = await Task.Run(() => maintenance.CheckAsync(candidate));
                var failures = report.Checks.Where(check => check.Status is "FAIL" or "BLOCKED").Select(check => ChineseInterfaceText.ParameterMessage(check.Reason)).ToArray();
                repairDetails.Text = failures.Length == 0 ? UiText.Get("Maintenance.CheckPassed") : string.Join("\n", failures);
                Message("");
            });
            Action(RepairAction.ResetDefault, UiText.Get("Maintenance.ResetDefault"), async () =>
            {
                if (MessageBox.Show(this, UiText.Get("Maintenance.ResetDefaultHelp"), UiText.Get("Maintenance.ResetDefault"),
                    MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) != MessageBoxResult.OK) return;
                document = await Task.Run(() => maintenance.ResetToStartupBaselineAsync(document!.ConfigurationHash));
                Render();
                repairDetails.Text = UiText.Get("Maintenance.ResetComplete");
                Message("");
            });
            Action(RepairAction.Start, UiText.Get("Maintenance.RetryStartup"), async () =>
            {
                await ReleaseMaintenanceAsync();
                RetryRequested = true;
                CompleteDialog();
            });
        }
        if (initialConfiguration)
        {
            Action(RepairAction.SaveDraft, "保存草稿", async () =>
            {
                if (draft is null || document is null) throw new InvalidOperationException("请先读取配置");
                RequireDirectories();
                savedDraft = await Task.Run(() => maintenance.SaveDraftAsync(document.ConfigurationHash, savedDraft?.DraftHash, draft.Capture()));
                preservedDraftInput = savedInput = Input();
                Message("未完成输入已保存；下次打开可继续填写。");
                Busy = false; Close();
            });
            headerImport = Action(RepairAction.Import, UiText.Get("First.Import"), ImportConfiguration);
        }
        else
        {
            Action(RepairAction.PlanRestore, "检查恢复计划", async () =>
            {
                recovery = await RunMaintenance("检查恢复计划\n备份：" + backup + "\n目标：" + restoreRoot + "\n尚未复制或恢复文件。",
                    (progress, token) => maintenance.PlanRestoreAsync(backup, restoreRoot, progress, token), readOnly: true);
                if (restorePlanPreview is not null) restorePlanPreview.Text = recovery.Summary + "\n目标：" + recovery.Destination;
                var checkedRestore = recovery;
                SelectRestoreStage(checkedRestore);
                Message(checkedRestore.Summary);
            });
            Action(RepairAction.ReadRestore, "读取原恢复…", async () =>
            {
                var originals = await Task.Run(() => maintenance.ReadRestoreOperationsAsync());
                if (originals.Length == 0) { Message("没有已登记的原恢复操作。可选择完整备份并检查计划。"); return; }
                var dialog = new Window { Owner = this, Title = "选择原恢复", Width = 760, Height = 440, MinWidth = 560, MinHeight = 320, FontFamily = UiTypography.Interface, FontSize = UiTypography.Body, WindowStartupLocation = WindowStartupLocation.CenterOwner };
                StartupAppearance.FitToWorkArea(dialog);
                var layout = new DockPanel { Margin = new(20) };
                var footer = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, Margin = new(0, 12, 0, 0) };
                var cancel = new Button { Content = UiText.Get("Common.Cancel"), IsCancel = true, IsDefault = true, MinHeight = 44, MinWidth = 96 };
                var select = new Button { Content = "查看原结果", MinHeight = 44, Margin = new(12, 0, 0, 0) };
                var list = new ListBox { ItemsSource = originals.Select(p => p.State + " · " + p.Station + "\n备份：" + p.Backup + "\n目标：" + p.DataRoot + "\n" + p.Summary).ToArray() };
                cancel.Click += (_, _) => dialog.DialogResult = false;
                select.Click += (_, _) => { if (list.SelectedIndex >= 0) dialog.DialogResult = true; };
                select.SetResourceReference(StyleProperty, "Primary"); footer.Children.Add(cancel); footer.Children.Add(select); DockPanel.SetDock(footer, Dock.Bottom); layout.Children.Add(footer); layout.Children.Add(list); dialog.Content = layout;
                dialog.Loaded += (_, _) => cancel.Focus();
                if (dialog.ShowDialog() == true)
                {
                    var original = originals[list.SelectedIndex]; backup = original.Backup!; restoreRoot = original.DataRoot;
                    SelectRestoreStage(original); Render(false); Message(original.Summary);
                }
            });
            Action(RepairAction.ExecuteRestore, "按计划恢复到新目录…", async () =>
            {
                if (!MayDiscard()) return;
                var selected = recovery ?? throw new InvalidOperationException("先检查恢复计划。");
                try
                {
                    await RunMaintenance("恢复备份到新目录\n备份：" + backup + "\n目标：" + selected.Destination + "\n恢复完成后仍需检查配置才能生产。",
                        (progress, token) => maintenance.RestoreAsync(backup, selected.Destination, selected.BackupSha256, progress, token));
                }
                catch (InstallationOutcomeUnknownException) { uncertainRestore = selected; throw; }
                restoredPreview = selected with { State = "Isolated" }; restoredBackup = backup; recovery = null;
                Message("备份已恢复到新目录，原目录保留。尚未启动；请核对接管条件、原请求和设备后再明确启动。");
            });
            Action(RepairAction.AdoptRestore, "核对并接管原恢复…", async () =>
            {
                if (restoredPreview is null || restoredBackup is null) throw new InvalidOperationException("请先完成完整恢复，并确认新旧目录都没有正在运行的软件");
                var registration = WindowsDeploymentSetup.Registration(ParcelStartupServices.ApplicationId);
                if (!File.Exists(registration)) throw new InvalidOperationException("找不到当前安装登记，先完成本站安装后重新读取原恢复。");
                var actionSummary = restoredPreview.State == "ProjectionPending" ? "只修复原次已提交的系统入口，不重新复制或交接。完成后仍保持隔离和暂停。" :
                    UiText.Get("First.RestoreHandoffHelp");
                if (MessageBox.Show(this, actionSummary, "确认本站恢复", MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) != MessageBoxResult.OK) return;
                await Task.Run(() => maintenance.AdoptRestoreAsync(restoredBackup, restoredPreview.DataRoot, restoredPreview.BackupSha256, Wire.FileHash(registration)));
                RestoreAdopted = true;
                SelectedLaunch = SelectedLaunch with { DataRoot = restoredPreview.DataRoot };
                Message("已切换到新目录，原目录不能再启动。请重新启动软件，在维护页核对交接内容；旧作业不会自动恢复或重发。");
            });
        }
        if (initialConfiguration)
        {
            Action(RepairAction.OpenRestore, "从备份恢复", async () =>
            {
                if (!MayDiscard()) return;
                await ReleaseMaintenanceAsync();
                var restore = new StartupRepairWindow(SelectedLaunch) { Owner = this, OpenRecoveryScenario = true };
                restore.ShowDialog();
                if (restore.RestoreAdopted) { RestoreAdopted = true; SelectedLaunch = restore.SelectedLaunch; Busy = false; Close(); }
                else { maintenanceReleased = false; await Read(true); }
            });
            Action(RepairAction.Previous, UiText.Get("Common.Back"), () => { parameterControl?.MovePrevious(); return Task.CompletedTask; });
            Action(RepairAction.Next, UiText.Get("Common.Next"), async () =>
            {
                if (parameterControl is null || !await parameterControl.MoveNextAsync()) { LocateFirstIssue(); throw new InvalidOperationException("请修正当前页标出的参数后再继续；其他输入保留。"); }
                saveState.Text = SaveIsComplete ? "已保存，启动时检查" : "未保存";
                if (parameterControl.IsReviewPage) await CheckCandidate();
            });
            Action(RepairAction.SaveAndStart, UiText.Get("Setup.SaveAndEnter"), async () =>
            {
                if (!(lastSaveConfirmed && !startupSaveUncertain && document?.Candidate is { } confirmed && Wire.Encode(RequireDraft()) == Wire.Encode(confirmed))) await CheckCandidate();
                savingCandidate = true;
                await SaveCandidate();
                if (!lastSaveConfirmed || startupSaveUncertain || savedInput != Input() || Wire.Encode(RequireDraft()) != Wire.Encode(document!.Candidate))
                    throw new InvalidOperationException("尚未确认业务配置保存成功，请按提示操作。已填写的内容保留。");
                if (draft?.DisplayPreferences?.HasChanges == true)
                    throw new InvalidOperationException("业务配置已保存；本机偏好未全部保存，输入保留。请检查偏好文件与权限后重试，本次配置不会重复提交。" + draft.DisplayPreferences.SaveSummary);
                await ReleaseMaintenanceAsync();
                ConfigurationSaved = true;
                CompleteDialog();
            });
            Action(RepairAction.Reload, UiText.Get("Settings.LoadAgain"), Read);
        }
        Action(RepairAction.Exit, UiText.Get(initialConfiguration ? "First.Exit" : "Common.Close"), () => { Busy = false; Close(); return Task.CompletedTask; });
        if (initialConfiguration)
        {
            var saveDraft = actionButtons[RepairAction.SaveDraft];
            saveDraft.Content = UiText.Get("First.SaveDraft");
            saveDraft.ToolTip = UiText.Get("First.SaveDraftHelp");
            actionButtons[RepairAction.Exit].ToolTip = UiText.Get("First.ExitHelp");
            DockPanel.SetDock(saveState, Dock.Left); FooterHost.Children.Insert(0, saveState);
            System.Windows.Automation.AutomationProperties.SetAutomationId(saveState, "Startup.SaveState");
            saveState.SetBinding(ToolTipProperty, new System.Windows.Data.Binding(nameof(TextBlock.Text)) { Source = saveState });
            FooterHost.MinHeight = 64;
            Actions.VerticalAlignment = VerticalAlignment.Center;
            Actions.HorizontalAlignment = HorizontalAlignment.Right;
            Actions.Children.Remove(headerImport); headerImport!.Content = UiText.Get("First.Import"); headerImport.Margin = new(0, 0, 12, 0); SessionActions.Children.Insert(0, headerImport);
            var restoreEntry = actionButtons[RepairAction.OpenRestore];
            Actions.Children.Remove(restoreEntry); restoreEntry.Margin = new(0, 0, 12, 0); SessionActions.Children.Insert(0, restoreEntry);
            restoreEntry.Padding = new(16, 0, 16, 0);
            foreach (var kind in new[] { RepairAction.SaveDraft, RepairAction.Previous, RepairAction.Exit, RepairAction.Next, RepairAction.SaveAndStart })
            {
                var button = actionButtons[kind];
                Actions.Children.Remove(button);
                Actions.Children.Add(button);
            }
        }
        var editEvents = initialConfiguration ? (UIElement)WorkflowBody : Body;
        editEvents.AddHandler(System.Windows.Controls.Primitives.TextBoxBase.TextChangedEvent, new TextChangedEventHandler((_, e) => { if (e.OriginalSource is TextBox { IsReadOnly: false }) Changed(); }));
        editEvents.AddHandler(ComboBox.SelectionChangedEvent, new SelectionChangedEventHandler((_, e) => { if (e.OriginalSource is ComboBox) Changed(); }));
        editEvents.AddHandler(CheckBox.CheckedEvent, new RoutedEventHandler((_, _) => Changed()));
        editEvents.AddHandler(CheckBox.UncheckedEvent, new RoutedEventHandler((_, _) => Changed()));
        editEvents.AddHandler(PasswordBox.PasswordChangedEvent, new RoutedEventHandler((_, _) => Changed()));
        Closing += async (_, e) =>
        {
            if (e.Cancel || maintenanceReleased) return;
            e.Cancel = true;
            if (Busy || maintenanceClosing || !RetryRequested && !MayDiscard()) return;
            maintenanceClosing = true;
            try
            {
                await System.Windows.Threading.Dispatcher.Yield();
                await Run(ReleaseMaintenanceAsync);
                if (maintenanceReleased) Close();
            }
            finally { maintenanceClosing = false; }
        };
        var authorizationTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        async Task RefreshAuthorization()
        {
            if (RestoreAdopted)
            {
                AuthorizationGate.Visibility = Visibility.Collapsed; FooterHost.Visibility = Visibility.Visible;
                WorkflowBody.Visibility = Visibility.Visible; WorkflowBody.IsEnabled = false; SessionActions.IsEnabled = false;
                UpdateActions(); return; // Completed result/close needs no grant from the retired root.
            }
            if (checkingAuthority) return; checkingAuthority = true;
            try
            {
                var identity = await ManagementMode.ManagementModeStatusAsync(); var allowed = identity.Authorized;
                if (RestoreAdopted) return;
                authorityAllowed = allowed; if (allowed) { seenAuthorization = true; manuallyExited = false; }
                if (initialConfiguration && gateLayout == allowed)
                {
                    if (allowed) { Width = editorWidth; Height = editorHeight; }
                    else { editorWidth = Width; editorHeight = Height; Width = Math.Min(720, MaxWidth); Height = Math.Min(440, MaxHeight); }
                    gateLayout = !allowed;
                }
                managementMenu.Status = identity;
                administratorLogin.Content = allowed ? "退出管理模式" : !identity.Configured && !identity.HasUnsupportedCredentials ? "设置管理密码" : "进入管理模式…";
                administratorLogin.IsEnabled = identity.Available && !Busy;
                gateTitle.Text = !identity.Available ? "管理授权服务不可用" : !identity.Configured && !identity.HasUnsupportedCredentials ? "配置前，请先设置管理密码" : manuallyExited ? "管理模式已退出" : seenAuthorization ? "管理权限已到期，请重新验证后继续" : "配置前，请进入管理模式";
                gateDescription.Text = !identity.Available ? "请用原安装包修复软件。已填写的内容暂存在本窗口，尚未保存。" : seenAuthorization ? "已填写的内容暂存在本窗口，尚未保存。重新输入管理密码后可继续。" : "管理密码用于保护参数设置，与操作员账号和 Windows 账户无关。检查和编辑不会启动设备。";
                WorkflowBody.Visibility = allowed ? Visibility.Visible : Visibility.Collapsed;
                AuthorizationGate.Visibility = allowed ? Visibility.Collapsed : Visibility.Visible;
                FooterHost.Visibility = allowed ? Visibility.Visible : Visibility.Collapsed;
                if (initialConfiguration && headerImport is not null) headerImport.Visibility = allowed ? Visibility.Visible : Visibility.Collapsed;
                if (initialConfiguration) actionButtons[RepairAction.OpenRestore].Visibility = allowed ? Visibility.Visible : Visibility.Collapsed;
                StartupAppearance.Primary(administratorLogin);
                if (!allowed && !authorityWasBlocked) { statusBeforeAuthorityBlock = Status.Text; Message(""); }
                else if (allowed && authorityWasBlocked) Message(statusBeforeAuthorityBlock ?? "已进入管理模式，已填写的内容已恢复。");
                authorityWasBlocked = !allowed;
            }
            catch (Exception error) { if (RestoreAdopted) return; authorityAllowed = false; managementMenu.Status = new(false, false, null, Available: false); WorkflowBody.Visibility = Visibility.Collapsed; FooterHost.Visibility = Visibility.Collapsed; if (initialConfiguration && headerImport is not null) headerImport.Visibility = Visibility.Collapsed; if (initialConfiguration) actionButtons[RepairAction.OpenRestore].Visibility = Visibility.Collapsed; AuthorizationGate.Visibility = Visibility.Visible; gateTitle.Text = "管理授权状态无法读取"; gateDescription.Text = "已填写的内容暂存在本窗口。" + error.Message; }
            finally { checkingAuthority = false; }
        }
        authorizationTimer.Tick += async (_, _) => await RefreshAuthorization();
        Loaded += (_, _) => authorizationTimer.Start(); Closed += (_, _) => { authorizationTimer.Stop(); if (observedPreferences is { } preferences) preferences.PropertyChanged -= PreferencesChanged; };
        Loaded += async (_, _) => { await RefreshAuthorization(); if (authorityAllowed) await Run(Read); };
    }
    async Task ValidateBarcodeRule()
    {
        if (parameterEditor is not { } editor || !BusinessDesktopCatalog.For(editor.ApplicationId).SupportsFirstConfigurationBarcodeTest) return;
        var policy = editor.Policy.BuildBarcodePolicy();
        var result = await Task.Run(() => editor.Preview(policy, ["__format_check__"]));
        if (result.Outcome is "InvalidPattern" or "FilterTimeout")
        {
            editor.Report(result.Detail); LocateFirstIssue();
            throw new InvalidOperationException("请修正条码规则后继续。");
        }
    }
    async Task CheckCandidate()
    {
        if (startupSaveUncertain) throw new InvalidOperationException(UiText.Get("First.CheckPreviousSave"));
        parameterEditor?.ClearIssues();
        if (parameterEditor is { } editor && !await editor.PrepareCameraIdentitiesAsync())
        { LocateFirstIssue(); throw new InvalidOperationException("未能读取相机序列号，请检查标出的相机设置后重新保存。"); }
        var candidate = RequireDraft();
        await ValidateBarcodeRule();
        var report = await Task.Run(() => maintenance.CheckAsync(candidate));
        diagnosticDetails = string.Join("\n", report.Checks.Select(c => c.Layer + " · " + c.Status + " · " + c.Reason));
        checkedInput = null;
        var failures = report.Checks.Where(c => c.Status == "FAIL").ToArray();
        if (failures.Length != 0)
        {
            foreach (var check in failures)
                foreach (var reason in check.Layer == "结构与业务字段" ? check.Reason.Split("; ", StringSplitOptions.RemoveEmptyEntries) : [check.Reason])
                    parameterEditor?.ReportBackendFailure(check.Layer, reason);
            LocateFirstIssue();
            throw new InvalidOperationException(parameterControl?.FirstIssueReason ?? failures[0].Reason);
        }
        checkedInput = Input(); checkedCandidateHash = report.CandidateHash;
        if (initialConfiguration) saveState.Text = SaveIsComplete ? "已保存，启动时检查" : report.Checks.Any(c => c.Status == "BLOCKED") ? "可以保存 · 启动条件待核对" : "检查通过 · 未保存";
        Message(report.Checks.Any(c => c.Status == "BLOCKED") ? "参数检查通过。可先保存配置，启动前请处理检查中列出的问题。" : "参数检查通过，可以保存。");
        diagnosticDetails = string.Join("\n", report.Checks.Select(c => c.Layer + " · " + c.Status + " · " + c.Reason));
    }
    string diagnosticDetails = "";
    async Task SaveCandidate()
    {
        if (lastSaveConfirmed && !startupSaveUncertain && draft is not null && document?.Candidate is { } confirmed && Wire.Encode(RequireDraft()) == Wire.Encode(confirmed))
        {
            await RequireMaintenance();
            var preferences = draft.DisplayPreferences;
            preferences?.Save(); savedInput = Input();
            saveState.Text = preferences?.HasChanges == true ? "业务配置已保存；本机偏好待保存" : "已保存，启动时检查";
            Message("业务配置已保存，本次未重复提交。" + (preferences?.SaveSummary ?? "本机偏好未修改。"));
            refreshReview?.Invoke(); UpdateActions(); return;
        }
        lastSaveConfirmed = false;
        RequireChecked(); var candidate = RequireDraft(); var expected = document!.ConfigurationHash;
        if (startupSaveUncertain) throw new InvalidOperationException(UiText.Get("First.CheckPreviousSave"));
        startupSaveUncertain = true;
        try
        {
            var saved = await Task.Run(() => maintenance.RepairInitialAsync(expected, candidate, reason));
            ConfirmSaved(saved);
            Message("业务配置已保存，下次启动检查生效；" + ChineseInterfaceText.Status(saved.ConfigurationStatus) + "。设备尚未启动。" + draft?.DisplayPreferences?.SaveSummary);
        }
        catch (Exception error)
        {
            diagnosticDetails += "\n保存结果：" + Ipc.Platform.DiagnosticText.Protect(error.ToString());
            var actual = await Task.Run(maintenance.ReadAsync);
            if (actual.Candidate is not null && (actual.ConfigurationStatus == "PendingRestart" || initialConfiguration && actual.ConfigurationStatus == "Seed") && Ipc.Platform.Wire.Hash(Ipc.Platform.Wire.Encode(actual.Candidate)) == checkedCandidateHash)
            { ConfirmSaved(actual); Message("已读回确认业务配置保存成功；本次未重复提交，下次启动核验。" + draft?.DisplayPreferences?.SaveSummary); }
            else if (actual.ConfigurationHash == expected)
            {
                startupSaveUncertain = false;
                parameterEditor?.ReportBackendFailure("", error.Message);
                Message("配置未变化，未保存；已填写的内容保留：" + error.Message);
            }
            else Message(UiText.Format("First.CheckPreviousSaveStatus", ChineseInterfaceText.Status(actual.ConfigurationStatus)));
        }

    }
    void ConfirmSaved(StartupMaintenanceDocument saved)
    {
        if (saved.Candidate is null || Wire.Hash(Wire.Encode(saved.Candidate)) != checkedCandidateHash)
            throw new IOException("保存后的配置与本次检查的内容不一致，请重新读取配置后核对。");
        var preferences = draft?.DisplayPreferences;
        document = saved; draft = new(saved.Candidate, saved.Catalog) { DisplayPreferences = preferences };
        lastSaveConfirmed = true; startupSaveUncertain = false;
        preferences?.Save();
        Render(false); savedInput = Input();
        saveState.Text = preferences?.HasChanges == true ? "业务配置已保存；本机偏好待保存" : "已保存，启动时检查";
    }
    async Task ReleaseMaintenanceAsync()
    {
        if (maintenanceReleased) return;
        maintenanceReleasePending = true;
        if (maintenance is not null) await maintenance.DisposeAsync();
        maintenanceReleasePending = false;
        maintenanceReleased = true; maintenanceReleasePending = false;
    }
    async Task ImportConfiguration()
    {
        await RequireMaintenance();
        if (draft is null || document?.Candidate is null) throw new InvalidOperationException("先读取当前配置。");
        var path = FilePick(this, "导入配置文件", "配置或设置模板|*.json");
        if (path is null) return;
        if (new FileInfo(path).Length > 4 * 1024 * 1024) throw new InvalidDataException("配置文件超出4兆字节限制。");
        var replacement = StartupConfigurationFiles.Import(File.ReadAllText(path), document.Candidate, draft, document.Catalog);
        var comparison = new Window { FontFamily = UiTypography.Interface, FontSize = UiTypography.Body, Owner = this, Title = UiText.Get("First.ImportPreview"), Width = 720, Height = 560, MinWidth = 520, MinHeight = 320, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        StartupAppearance.FitToWorkArea(comparison);
        var panel = new DockPanel { Margin = new(20) };
        var footer = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, Margin = new(0, 12, 0, 0) };
        var cancel = new Button { Content = UiText.Get("Common.Cancel"), IsCancel = true, IsDefault = true, MinHeight = 44, MinWidth = 100, Margin = new(0, 0, 8, 0) };
        var apply = new Button { Content = UiText.Get("First.ApplyDraft"), MinHeight = 44 };
        cancel.Click += (_, _) => comparison.DialogResult = false;
        apply.Click += (_, _) => comparison.DialogResult = true;
        footer.Children.Add(cancel); footer.Children.Add(apply); DockPanel.SetDock(footer, Dock.Bottom); panel.Children.Add(footer);
        comparison.Loaded += (_, _) => cancel.Focus();
        panel.Children.Add(new TextBox { Text = "只导入设置，不会保存或启动；本供包台的身份和模拟/生产用途不变。\n\n" + StartupConfigurationFiles.Describe(draft, replacement), IsReadOnly = true, TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        apply.SetResourceReference(StyleProperty, "Primary"); comparison.Content = panel;
        if (comparison.ShowDialog() == true) { await RequireMaintenance(); draft = replacement; Render(false); Message("配置已导入填写区。检查后再保存配置。"); }
    }
    string Input() => config.Text + "\n" + data.Text + "\n" + reason + "\n" + (draft is null ? "" : Wire.Encode(draft.Capture()));
    Button Action(RepairAction kind, string label, Func<Task> execute)
    {
        var readOnly = kind is RepairAction.Check or RepairAction.Reload or RepairAction.PlanRestore or RepairAction.ReadRestore or RepairAction.Exit;
        var button = base.Action(label, async () =>
        {
            if (!CanExecute(kind)) throw new InvalidOperationException(UiText.Get("Maintenance.ActionUnavailable"));
            if (kind is not (RepairAction.Reload or RepairAction.Previous or RepairAction.Next or RepairAction.Exit)) await RequireMaintenance();
            await execute();
        }, readOnly);
        System.Windows.Automation.AutomationProperties.SetAutomationId(button, "Startup." + kind);
        actionButtons.Add(kind, button);
        return button;
    }
    bool CanExecute(RepairAction kind)
    {
        if (RestoreAdopted) return kind == RepairAction.Exit;
        // A failed Dispose still owns the original SDK object.
        if (maintenanceReleasePending && kind is not (RepairAction.Check or RepairAction.Reload or RepairAction.Exit or RepairAction.Start)
            && !(kind == RepairAction.SaveAndStart && SaveIsComplete)) return false;
        return kind switch
        {
            RepairAction.Check or RepairAction.Start or RepairAction.Reload or RepairAction.Exit => true,
            RepairAction.ResetDefault => document?.Candidate is not null && !UnknownOutcome,
            RepairAction.SaveAndStart => parameterControl?.IsReviewPage == true && parameterEditor?.HasValidStationCode == true && !startupSaveUncertain,
            RepairAction.PlanRestore => maintenance is not null && !string.IsNullOrWhiteSpace(backup) && !string.IsNullOrWhiteSpace(restoreRoot),
            RepairAction.ReadRestore or RepairAction.OpenRestore => maintenance is not null,
            RepairAction.ExecuteRestore => recovery is not null && !UnknownOutcome,
            RepairAction.AdoptRestore => restoredPreview?.State is "Isolated" or "HandoffPrepared" or "ProjectionPending" or "AdoptedIsolated" && restoredBackup is not null,
            _ => draft is not null && (!startupSaveUncertain || kind == RepairAction.SaveDraft)
        };
    }
    void SelectRestoreStage(StartupRecoveryPreview original)
    {
        if (original.State is "Planned" or "CopyIncomplete" or "Isolated" or "HandoffPrepared" or "ProjectionPending" or "AdoptedIsolated" or "ConfirmedPaused" or "Enabled" or "EnabledPaused")
        {
            if (uncertainRestore is { } pending && original.BackupSha256 == pending.BackupSha256 &&
                Path.GetFullPath(original.Destination) == Path.GetFullPath(pending.Destination))
            { ResolveKnownMaintenanceOutcome(); uncertainRestore = null; }
        }
        if (original.State is "Isolated" or "HandoffPrepared" or "ProjectionPending" or "AdoptedIsolated")
        { restoredPreview = original; restoredBackup = original.Backup ?? backup; recovery = null; }
        else { recovery = original.State is "Planned" or "CopyIncomplete" ? original : null; restoredPreview = null; restoredBackup = null; }
        if (original.State is "AdoptedIsolated" or "ConfirmedPaused" or "Enabled" or "EnabledPaused") { RestoreAdopted = true; SelectedLaunch = SelectedLaunch with { DataRoot = original.DataRoot }; }
        if (restorePlanPreview is not null) restorePlanPreview.Text = original.Summary + "\n目标：" + original.Destination;
    }
    void InvalidateRestorePlan()
    {
        var hadPlan = recovery is not null; recovery = null;
        restoredPreview = null; restoredBackup = null;
        if (restorePlanPreview is not null) restorePlanPreview.Text = "恢复路径尚未检查，请重新检查恢复计划。";
        if (!rendering) { if (hadPlan) Message("恢复路径已修改，原计划已撤销，请重新检查。"); UpdateActions(); }
    }
    async Task RequireMaintenance()
    {
        RequireDirectories();
        if (!(await ManagementMode.ManagementModeStatusAsync()).Authorized) throw new UnauthorizedAccessException("请先进入管理模式；已填写的内容保留。");
        if (maintenance is null) throw new InvalidOperationException("请先读取所选目录。");
    }
    bool MayDiscard() => preservedDraftInput == Input() || draft?.DisplayPreferences?.HasChanges != true && (savedInput is null || savedInput == Input()) || ConfirmDiscardInputs();
    void PreferencesChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(SmDisplayPreferenceDraft.OpeningMode) or nameof(SmDisplayPreferenceDraft.ShowPace) or nameof(SmDisplayPreferenceDraft.CueVolume)) Changed();
    }
    void Changed()
    {
        if (rendering || Busy) return;
        if (savedInput == Input()) return;
        checkedInput = null;
        saveState.Text = startupSaveUncertain ? UiText.Get("First.ConfigurationSavePending") : "未保存";
        refreshReview?.Invoke(); UpdateActions();
    }
    void RequireChecked()
    {
        if (checkedInput is null || checkedInput != Input()) throw new InvalidOperationException("检查结果尚未确认或填写内容已改变，请先检查当前配置。");
    }
    ParcelConfiguration RequireDraft()
    {
        if (draft is null || document is null) throw new InvalidOperationException("请先读取配置。配置文件损坏时，请用完整备份恢复或修复安装。");
        RequireDirectories();
        if (parameterEditor?.ValidateFields() == false) { LocateFirstIssue(); throw new InvalidOperationException("请修正标出的参数。"); }
        return draft.Build();
    }
    Action? focusAfterOperation;
    protected override void OperationCompleted()
    {
        savingCandidate = false;
        refreshReview?.Invoke(); UpdateActions();
        // Keep a partially saved first setup visible above the scrolling form;
        // a successful business CAS must not be presented as a failed check.
        if (initialConfiguration) Status.Visibility = maintenanceReleasePending || lastSaveConfirmed && draft?.DisplayPreferences?.HasChanges == true ? Visibility.Visible : Visibility.Collapsed;
        var focus = focusAfterOperation; focusAfterOperation = null;
        if (focus is not null) Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.ContextIdle, focus);
    }
    protected override void OperationFailed(Exception error)
    {
        if (!initialConfiguration) { base.OperationFailed(error); return; }
        diagnosticDetails = Ipc.Platform.DiagnosticText.Protect(diagnosticDetails + "\n" + error + "\n" + Status.Text);
        if (maintenanceReleasePending)
        {
            saveState.Text = lastSaveConfirmed ? "配置已保存；维护资源待释放" : "维护资源待释放";
            Message((startupSaveUncertain ? "上次保存结果仍未确认。" : lastSaveConfirmed ? "业务配置已保存。" : "原配置和填写内容保留。") +
                "维护服务尚未释放，原服务和窗口保留。处理原因后再次完成或关闭，将重试原服务。" + ChineseInterfaceText.ParameterMessage(error.Message));
            refreshReview?.Invoke(); return;
        }
        var firstReason = parameterControl?.FirstIssueReason ?? ChineseInterfaceText.ParameterMessage(error.Message, Ipc.Platform.DiagnosticText.Protect(error.Message));
        if (parameterControl?.IsReviewPage == true && parameterEditor?.Issues.Count == 0 && !savingCandidate && error is not UnauthorizedAccessException && !startupSaveUncertain)
            parameterEditor.ReportField("全部设置", "", error.Message, firstReason);
        saveState.Text = error is UnauthorizedAccessException ? "需要重新验证" : startupSaveUncertain ? UiText.Get("First.ConfigurationSavePending") : lastSaveConfirmed && draft?.DisplayPreferences?.HasChanges == true ? "业务配置已保存；本机偏好待保存" :
            UiText.Format(savingCandidate ? "Settings.SaveFailedReason" : "Settings.CheckFailedReason", firstReason);
        refreshReview?.Invoke();
    }
    void LocateFirstIssue()
    {
        if (initialConfiguration && parameterControl?.IsReviewPage == true) return;
        var issue = parameterEditor?.Issues.FirstOrDefault();
        if (issue is null) return;
        var control = parameterControl; var path = issue.Path; var expectedInput = Input();
        focusAfterOperation = () =>
        {
            // Run releases disabled controls before this focus continuation.
            // A newer edit must never be interrupted by this older validation.
            if (!Busy && ReferenceEquals(control, parameterControl) && expectedInput == Input()) control?.NavigateTo(path);
        };
    }
    void RequireDirectories()
    {
        if (config.Text != SelectedLaunch.ConfigurationDirectory || data.Text != SelectedLaunch.DataRoot) throw new InvalidOperationException("目录已更改，请先重新读取；草稿不能保存到其他目录");
    }
    Task Read() => Read(false);
    async Task Read(bool discardAccepted)
    {
        if (!discardAccepted && !MayDiscard()) return;
        // Do not discard the old service (or its failed SDK owner) when rereading
        // another directory. Failed cleanup leaves this window available to retry.
        if (maintenance is not null) await maintenance.DisposeAsync();
        document = null; draft = null; savedDraft = null; lastSaveConfirmed = false; maintenance = null!; checkedInput = savedInput = null;
        try
        {
            SelectedLaunch = SelectedLaunch with { ConfigurationDirectory = Path.GetFullPath(config.Text), DataRoot = Path.GetFullPath(data.Text) };
            config.Text = SelectedLaunch.ConfigurationDirectory; data.Text = SelectedLaunch.DataRoot;
            maintenance = ParcelStartupServices.Maintenance(SelectedLaunch);
            maintenanceReleased = false;
            document = await Task.Run(maintenance.ReadAsync); startupSaveUncertain = false; recovery = null; savedDraft = null;
            string? unavailableDraft = null;
            try { if (initialConfiguration && document.Candidate is not null) savedDraft = await Task.Run(maintenance.ReadDraftAsync); }
            catch (System.ComponentModel.Win32Exception error)
            {
                // A recovered machine-DPAPI draft is private, non-authoritative input.
                // Keep its bytes and CAS protection; it cannot hide the repair editor.
                unavailableDraft = "\n草稿不可用：本机无法解密该草稿（" + error.NativeErrorCode + "）。草稿文件保留不覆盖；请在当前配置上重新填写密码类参数后保存。";
            }
            Render();
            var resumed = initialConfiguration && savedDraft is { BaseChanged: false } && draft is not null && savedDraft.Editor.Values.GetValueOrDefault("editor") != "live-v2";
            if (resumed) { if (BusinessDesktopCatalog.For(document?.Candidate?.ApplicationId).UsesStationDisplayPreferences || savedDraft!.Editor.Values.ContainsKey("preference.theme")) (draft!.DisplayPreferences ??= new(document!.Candidate!.ApplicationId)).Restore(savedDraft!.Editor.Values); draft = draft!.WithRestored(savedDraft!.Editor); Render(false); preservedDraftInput = savedInput = Input(); }
            diagnosticDetails = string.Join("\n", document!.Diagnostics) + "\n" + document.Catalog.InventoryDiagnostic + unavailableDraft;
            Message(initialConfiguration
                ? document.Candidate is null ? "无法读取配置，原文件已保留。请使用启动修复处理后重新打开。"
                    : unavailableDraft is not null ? "草稿不可用：原文件已保留，请重新填写。"
                    : resumed ? "已继续上次未完成配置。" : "填写当前供包台，或从下方导入配置文件。" + (savedDraft is null ? "" : "草稿与当前配置不同，草稿已保留。请核对后填写。")
                : document.Candidate is null && !OpenRecoveryScenario ? UiText.Get("Maintenance.CheckFailed") : "");
            if (!initialConfiguration && !OpenRecoveryScenario && document.Candidate is null) repairDetails.Text = diagnosticDetails;
        }
        catch (Exception error)
        {
            diagnosticDetails = Ipc.Platform.DiagnosticText.Protect(error.ToString());
            Render(); throw;
        }
    }
    void Render(bool replaceDraft = true)
    {
        rendering = true; checkedInput = null;
        Body.Children.Clear();
        if (!initialConfiguration)
        {
            RenderOffline();
            UpdateActions();
            rendering = false;
            return;
        }
        ParameterSettingsControl? sharedEditor = null;
        var openingMode = parameterControl?.OpeningModeDraft;
        refreshReview = null; parameterEditor = null; parameterControl = null;
        if (replaceDraft) draft = document?.Candidate is { } candidate ? new(candidate, document.Catalog, initialConfiguration && !document.ExistingConfiguration) : null;
        if (draft is not null)
        {
            parameterEditor = draft.CreateParameterEditor((p, samples) => maintenance.TestBarcodeFilterAsync(p, samples), new(config.Text, data.Text));
            if (!ReferenceEquals(observedPreferences, parameterEditor.DisplayPreferences))
            {
                if (observedPreferences is { } prior) prior.PropertyChanged -= PreferencesChanged;
                observedPreferences = parameterEditor.DisplayPreferences;
                if (observedPreferences is { } current) current.PropertyChanged += PreferencesChanged;
            }
            parameterEditor.CameraSerialReader = async (ip, engine) =>
            {
                try { return await maintenance.ReadCameraSerialAsync(ip, engine); }
                catch (Exception error) { diagnosticDetails += "\n相机身份读取：" + Ipc.Platform.DiagnosticText.Protect(error.ToString()); throw; }
            };
            parameterEditor.CameraDiscoverer = async engine =>
            {
                try { return await maintenance.DiscoverCamerasAsync(engine); }
                catch (Exception error) { diagnosticDetails += "\n扫描局域网相机：" + Ipc.Platform.DiagnosticText.Protect(error.ToString()); throw; }
            };
            sharedEditor = parameterControl = new ParameterSettingsControl { FirstConfiguration = true, ExistingConfiguration = document!.ExistingConfiguration, OpeningModeDraft = openingMode, Model = parameterEditor };
        }
        if (sharedEditor is null)
        {
            WorkflowBody.Content = new TextBlock { Text = UiText.Get("First.CannotReadConfiguration"), TextWrapping = TextWrapping.Wrap };
        }
        else
        {
            var review = new StackPanel();
            var state = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new(0, 0, 0, 16) };
            var summary = new TextBox { IsReadOnly = true, TextWrapping = TextWrapping.Wrap, BorderThickness = new(0), Background = Brushes.Transparent, Padding = new(0) };
            var diagnostic = new TextBox { IsReadOnly = true, TextWrapping = TextWrapping.Wrap, BorderThickness = new(0), Background = Brushes.Transparent };
            review.Children.Add(state);
            var sections = new StackPanel(); review.Children.Add(sections);
            review.Children.Add(new Expander { Header = UiText.Get("First.ReviewChanges"), Content = summary });
            review.Children.Add(new Expander { Header = UiText.Get("First.CheckDetails"), Content = diagnostic, Margin = new(0, 16, 0, 0) });
            refreshReview = () =>
            {
                state.Text = maintenanceReleasePending ? "维护资源尚未释放；处理原因后再次完成或关闭，原服务和保存结果保留。" : startupSaveUncertain ? UiText.Get("First.CheckPreviousSave") : SaveIsComplete ? "配置已保存，完成后自动检查并启动供包台。" : lastSaveConfirmed && draft?.DisplayPreferences?.HasChanges == true ? "业务配置已保存；本机偏好尚未全部保存，请重试保存。本次不会重复提交业务配置。" : "检查填写内容并保存配置，完成后自动检查并启动。";
                diagnostic.Text = Ipc.Platform.DiagnosticText.Protect(diagnosticDetails);
                sections.Children.Clear();
                foreach (var section in StartupConfigurationFiles.ReviewSections(draft!))
                {
                    var back = new Button { Content = new TextBlock { Text = section.Title + "\n" + section.Summary, TextWrapping = TextWrapping.Wrap }, MinHeight = 44, Margin = new(0, 0, 0, 6), HorizontalContentAlignment = HorizontalAlignment.Left };
                    back.Click += (_, _) => sharedEditor.SelectCategory(section.Category); sections.Children.Add(back);
                }
                try { summary.Text = StartupConfigurationFiles.Summary(draft!, document!.Candidate!) + "\n\n本次更改\n" + StartupConfigurationFiles.Describe(new StartupConfigurationDraft(document.Candidate!, document.Catalog), draft!); }
                catch (Exception error) when (error is InvalidOperationException or ArgumentException or System.Text.Json.JsonException)
                { summary.Text = UiText.Get("First.EditRequired"); diagnostic.Text += "\n" + Ipc.Platform.DiagnosticText.Protect(error.Message); }
            };
            sharedEditor.SetReviewContent(review);
            WorkflowBody.Content = sharedEditor;
            sharedEditor.SelectedPageChanged += (_, _) =>
            {
                WorkflowBusinessName.Text = sharedEditor.PageProgress;
                WorkflowBusinessName.Visibility = Visibility.Visible;
                selectedParameterCategory = sharedEditor.SelectedCategory;
                if (sharedEditor.IsReviewPage) refreshReview?.Invoke(); UpdateActions();
            };
            sharedEditor.MaintenanceRequested += (_, _) => sharedEditor.ShowReview();
            sharedEditor.SelectCategory(selectedParameterCategory);
            refreshReview();
        }
        UpdateActions(); rendering = false;
        if (replaceDraft) savedInput = Input();
    }
    void RenderOffline()
    {
        if (!OpenRecoveryScenario)
        {
            foreach (var field in pathFields) Body.Children.Add(field);
            Body.Children.Add(repairDetails);
            return;
        }
        Title = WorkflowHeading.Text = UiText.Get("Maintenance.RestoreBackup");
        Note(UiText.Get("Maintenance.RestoreBackupHelp"));
        var backupBox = Field(UiText.Get("Maintenance.RestoreBackupFile"), backup, v => { backup = v; InvalidateRestorePlan(); });
        System.Windows.Automation.AutomationProperties.SetAutomationId(backupBox, "Startup.RestoreBackup");
        var choose = new Button { Content = UiText.Get("Maintenance.SelectBackup"), MinHeight = 44, HorizontalAlignment = HorizontalAlignment.Left };
        choose.Click += (_, _) => { var selected = FilePick(this, UiText.Get("Maintenance.SelectBackup"), "SQLite (*.db;*.sqlite;*.backup)|*.db;*.sqlite;*.backup"); if (selected is not null) backupBox.Text = selected; }; Body.Children.Add(choose);
        var destination = Folder(UiText.Get("Maintenance.RestoreDestination"), restoreRoot);
        System.Windows.Automation.AutomationProperties.SetAutomationId(destination, "Startup.RestoreDestination");
        destination.TextChanged += (_, _) => { restoreRoot = destination.Text; InvalidateRestorePlan(); };
        restorePlanPreview = new TextBox
        {
            IsReadOnly = true,
            TextWrapping = TextWrapping.Wrap,
            MinHeight = 80,
            Text = (recovery ?? restoredPreview) is { } prior ? prior.Summary + "\n目标：" + prior.Destination : UiText.Get("Maintenance.RestoreChoosePaths")
        };
        Body.Children.Add(restorePlanPreview);
    }

    void UpdateActions()
    {
        foreach (var (kind, button) in actionButtons)
        {
            var visible = initialConfiguration ? draft is null ? kind is RepairAction.Reload or RepairAction.Exit or RepairAction.OpenRestore : kind switch
            {
                RepairAction.Import or RepairAction.SaveDraft or RepairAction.Exit or RepairAction.OpenRestore => true,
                RepairAction.Previous => parameterControl?.HasPreviousPage == true,
                RepairAction.Next => parameterControl?.NextPageTitle is not null && !startupSaveUncertain,
                RepairAction.SaveAndStart => parameterControl?.IsReviewPage == true && !startupSaveUncertain,
                RepairAction.Reload => startupSaveUncertain,
                _ => false
            } : OpenRecoveryScenario ? kind switch
            {
                RepairAction.Exit or RepairAction.PlanRestore or RepairAction.ReadRestore => true,
                RepairAction.ExecuteRestore => recovery is not null,
                RepairAction.AdoptRestore => restoredPreview is not null,
                _ => false
            } : kind is RepairAction.Check or RepairAction.ResetDefault or RepairAction.Start or RepairAction.Exit;
            if (kind is RepairAction.ReadRestore or RepairAction.OpenRestore && !ProductDeploymentCatalog.Require(ParcelStartupServices.ApplicationId).RequiresRestoreHandoff) visible = false;
            if (initialConfiguration && kind == RepairAction.OpenRestore && !authorityAllowed) visible = false;
            button.Visibility = (RestoreAdopted ? kind == RepairAction.Exit : visible) ? Visibility.Visible : Visibility.Collapsed;
            button.IsEnabled = CanExecute(kind);
            button.IsDefault = false;
            if (kind == RepairAction.Next) button.Content = initialConfiguration && parameterControl?.NextPageIsReview != true
                ? parameterControl?.NextPageTitle switch
                {
                    "左右相机" => UiText.Format("Setup.GoToNext", UiText.Get("Setup.FirstCameras")),
                    "条码筛选" => UiText.Format("Setup.GoToNext", UiText.Get("Setup.FirstRules")),
                    { } title => UiText.Format("Setup.GoToNext", UiText.Authored(title)),
                    _ => UiText.Get("Common.Next")
                }
                : UiText.Get("Setup.CheckSettings");
            if (kind == RepairAction.AdoptRestore) button.Content = UiText.Get(restoredPreview?.State == "ProjectionPending" ? "Setup.RepairRestore" : "Setup.ReviewRestore");
            button.IsCancel = kind == RepairAction.Exit;
        }
        var primary = RestoreAdopted ? RepairAction.Exit : initialConfiguration ? draft is null ? RepairAction.Reload : parameterControl?.IsReviewPage == true ? RepairAction.SaveAndStart : RepairAction.Next
            : OpenRecoveryScenario ? restoredPreview is not null ? RepairAction.AdoptRestore : recovery is not null ? RepairAction.ExecuteRestore : RepairAction.PlanRestore : RepairAction.Check;
        foreach (var (kind, button) in actionButtons)
        {
            if (button.Visibility != Visibility.Visible) continue;
            button.ClearValue(StyleProperty); button.ClearValue(Button.BackgroundProperty); button.ClearValue(Button.ForegroundProperty); button.ClearValue(Button.BorderBrushProperty);
            if (kind == primary) { button.SetResourceReference(StyleProperty, initialConfiguration ? "StartupPrimary" : "Primary"); button.IsDefault = kind is not (RepairAction.ExecuteRestore or RepairAction.AdoptRestore); }
        }
    }
}
