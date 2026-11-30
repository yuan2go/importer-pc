using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using Ipc.Application.Contracts;
namespace Ipc.Application.ParcelFlow.Desktop;

public sealed partial class ParameterSettingsControl
{
    Ipc.Platform.PresentationPreferences.WindowOpeningMode? openingModeDraft;
    public Ipc.Platform.PresentationPreferences.WindowOpeningMode? OpeningModeDraft
    {
        get => Model?.DesktopProfile.UsesStationDisplayPreferences == true ? Model.DisplayPreferences?.OpeningMode ?? openingModeDraft : openingModeDraft;
        set { openingModeDraft = value; if (value is { } mode && Model?.DesktopProfile.UsesStationDisplayPreferences == true && Model.DisplayPreferences is { } preferences) preferences.OpeningMode = mode; }
    }
    public PreferenceSaveItem[] SaveDisplayPreferences() => Model?.DisplayPreferences?.Save() ?? [];
    void BuildSystem(ParameterEditorModel m)
    {
        var station = Page(0, "供包台标识", "填写 RCS 分配的仓、生产线和供包台编号。");
        var form = Form(station);
        foreach (var rcs in m.Components.Where(ParameterOwnership.IsRcs))
            foreach (var p in rcs.Parameters.Where(p => p.Field.Key is "zone-id" or "project-id")) Parameter(form, station, rcs, p);
        Input(form, "供包台编码 *", m.Policy, "StationCode", "StationCode", station, UiText.Get("Param.StationCodeHint"));
        var data = Page(0, "数据与记录", ""); form = Form(data);
        Input(form, "运行记录归档阈值", m.Policy, "ResidentHistory", "ResidentHistory", data, "默认 200 条，范围 1～10000。超过阈值时归档已处理记录，归档后仍可查询。");
        Input(form, "磁盘预留", m.Policy, "MinimumFreeMiB", "MinimumFreeMiB", data, m.DesktopProfile.ShowsCompactDiskReserveHint ? "新站默认512 MiB，1～1048576 MiB；低于此值拒绝新件并保留原责任。备份、原图及诊断仍分别核对实际所需空间，512 MiB不是长期容量配额。" : "剩余空间低于此值时暂停接收新包裹，1～1048576 MiB。");
        Input(form, "日志最长保留时间", m.Policy, "DiagnosticLogDays", "DiagnosticLogDays", data, "默认7天，1～3650天；容量轮替可能更早删除日志，不保证至少保留7天。留空只按容量轮替，不删除业务库、原请求或回执。");
        Input(form, "已结记录清理期限", m.Policy, "HistoryDays", "HistoryDays", data, "默认7天，7～30天。仅在手动清理或已启用自动清理且通过完整备份/责任围栏后，清理安全的已结详情；未结责任及永久防重保留，留空不按天清理。");
        data.Body.Children.Add(Text("保留天数保存并重启后生效。只有明确启用自动清理并满足空闲、备份和责任保护条件时，才会后台清理。"));
        if (m.DesktopProfile.UsesScanAndBarcodePolicy)
        {
            var cleanup = new CheckBox { MinHeight = 44 };
            WorkstationLocalizationManager.Bind(cleanup, ContentControl.ContentProperty, "Param.EnableCleanup");
            cleanup.SetBinding(CheckBox.IsCheckedProperty, new Binding(nameof(m.Policy.AutomaticHistoryCleanup)) { Source = m.Policy, Mode = BindingMode.TwoWay });
            Field(Form(data), "自动清理", cleanup, "默认关闭。启用后仍需空闲、完整备份及原请求责任检查；开关的保存草稿和当前执行状态分别显示。", "AutomaticHistoryCleanup", data);
            var schedule = AdvancedForm(data, "自动清理计划与执行预算");
            Choice(schedule, "清理时区", m.Policy, "CleanupTimeZoneId", TimeZoneInfo.GetSystemTimeZones().Select(z => z.Id).ToArray(), "CleanupTimeZoneId", data, "只用于安排每日清理，不改变业务时间或当前班次。");
            Input(schedule, "清理时刻", m.Policy, "CleanupHour", "CleanupHour", data, "默认3时，0～23时；当前时区下每日检查，条件不满足不强制清理。");
            Input(schedule, "清理前备份份数上限", m.Policy, "CleanupMaximumBackupSets", "CleanupMaximumBackupSets", data, "默认7份，1～100份。到达上限停止新增清理备份及本次清理；不会删除旧备份，独立于计划备份目录。");
            if (RuntimeContext is { } cleanupContext)
            {
                var actual = Text("");
                actual.SetBinding(TextBlock.TextProperty, new Binding(nameof(ParcelViewModel.AutomaticCleanupStatusText)) { Source = cleanupContext });
                data.Body.Children.Add(actual);
            }
            else data.Body.Children.Add(Text("当前未启动；这里修改的是待保存的计划，不表示已执行自动清理。"));
        }
        if (Audience == SmParameterAudience.Complete && RuntimeContext is { } retentionContext)
        {
            var maintain = new Button { MinHeight = 44, HorizontalAlignment = HorizontalAlignment.Left };
            WorkstationLocalizationManager.Bind(maintain, ContentControl.ContentProperty, "Param.StopForCleanup");
            maintain.Click += async (_, _) => { if (retentionContext.RequestRetentionAsync is { } request) await request(); else retentionContext.Message = "请先退出工作站，再从运维工具的维护中心清理到期记录。"; };
            data.Body.Children.Add(maintain);
        }
        data.Body.Children.Add(Text("存储位置", true));
        Readonly(data, "配置目录", m.Locations?.ConfigurationDirectory ?? "未取得配置目录。");
        Readonly(data, "数据目录", m.Locations?.DataDirectory ?? "未取得数据目录。");
        var backup = Page(0, "自动备份", "只在暂停供包、处于管理模式且没有进行中的请求时执行。");
        if (RuntimeContext is { } backupContext)
        {
            var actual = new TextBox { IsReadOnly = true, TextWrapping = TextWrapping.Wrap, BorderThickness = new(0), Background = System.Windows.Media.Brushes.Transparent, MaxHeight = 220, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
            actual.SetBinding(TextBox.TextProperty, new Binding(nameof(ParcelViewModel.BackupStatusText)) { Source = backupContext, Mode = BindingMode.OneWay });
            backup.Body.Children.Add(actual);
        }
        var enabled = new CheckBox { MinHeight = 38 };
        WorkstationLocalizationManager.Bind(enabled, ContentControl.ContentProperty, "Param.EnableBackup");
        enabled.SetBinding(CheckBox.IsCheckedProperty, new Binding("BackupEnabled") { Source = m.Policy, Mode = BindingMode.TwoWay });
        Field(Form(backup), "备份计划", enabled, null, "BackupEnabled", backup);
        form = Form(backup); form.SetBinding(IsEnabledProperty, new Binding("BackupEnabled") { Source = m.Policy });
        Input(form, "备份目录", m.Policy, "BackupDirectory", "BackupDirectory", backup, "填写完整的文件夹路径。");
        form = Form(backup); form.SetBinding(IsEnabledProperty, new Binding("BackupEnabled") { Source = m.Policy });
        Input(form, "备份间隔", m.Policy, "BackupIntervalMinutes", "BackupIntervalMinutes", backup, "15～10080");
        Input(form, "计划备份份数上限", m.Policy, "BackupMaximumSets", "BackupMaximumSets", backup, "默认10份，1～1000份。达到上限停止新增并报告原因，不滚动删除旧备份。");
        if (Audience == SmParameterAudience.Complete && BackupRequested is not null)
        {
            backup.Body.Children.Add(Text("手动备份", true));
            backup.Body.Children.Add(Text("立即创建一份完整备份，保存到你选择的位置。"));
            var open = new Button { MinHeight = 44, HorizontalAlignment = HorizontalAlignment.Left };
            WorkstationLocalizationManager.Bind(open, ContentControl.ContentProperty, "Ops.CreateBackup");
            if (RuntimeContext is { } backupOwner) open.SetBinding(IsEnabledProperty, new Binding(nameof(ParcelViewModel.CanStartOperation)) { Source = backupOwner });
            AutomationProperties.SetAutomationId(open, "CompleteBackup.Settings");
            open.Click += (_, _) => BackupRequested?.Invoke(this, EventArgs.Empty); backup.Body.Children.Add(open);
        }
        if (Audience == SmParameterAudience.Complete && m.DesktopProfile.SupportsBackupSetsDialog && BackupSetsRequested is not null)
        {
            var manage = new Button { MinHeight = 44, HorizontalAlignment = HorizontalAlignment.Left };
            WorkstationLocalizationManager.Bind(manage, ContentControl.ContentProperty, "Param.BackupCustodyAction");
            AutomationProperties.SetAutomationId(manage, "BackupSet.Settings");
            manage.Click += (_, _) => BackupSetsRequested?.Invoke(this, EventArgs.Empty); backup.Body.Children.Add(manage);
        }
        backup.Body.Children.Add(Text("完整备份包括数据库文件和同名恢复文件夹，恢复时两者都需要；关闭自动备份不会删除已有备份。"));
        var display = Page(0, "显示偏好", m.DesktopProfile.UsesStationDisplayPreferences ? "设置本机窗口的打开方式和布局。" : "仅影响本机显示。");
        var appearance = Form(display);
        if (m.DesktopProfile.UsesStationDisplayPreferences)
        {
            var preferences = m.DisplayPreferences ??= RuntimeContext?.SmPreferences ?? new(m.ApplicationId);
            var pace = new CheckBox { MinHeight = 44, IsEnabled = preferences.CanEdit("ShowPace") };
            var paceLabel = new TextBlock { TextWrapping = TextWrapping.Wrap };
            WorkstationLocalizationManager.Bind(paceLabel, TextBlock.TextProperty, "Settings.PaceToggle");
            pace.Content = paceLabel;
            pace.SetBinding(CheckBox.IsCheckedProperty, new Binding(nameof(preferences.ShowPace)) { Source = preferences, Mode = BindingMode.TwoWay });
            Field(appearance, "效率显示", pace, "仅影响当前Windows用户；使用底部“保存设置”，与窗口方式和提示音一同保存。", "ShowPace", display);
            if (FirstConfiguration && preferences.ReadFailure("ShowPace").Length > 0) display.Body.Children.Add(Text(preferences.ReadFailure("ShowPace")));
        }
        if (!m.DesktopProfile.UsesStationDisplayPreferences && RuntimeContext is { } runtime)
        {
            form = Form(display);
            var name = Input(form, "站点显示名称", runtime, "DisplayNameDraft", "DisplayNameDraft", display, "选填，最多64字。");
            var target = Input(form, "目标效率", runtime, "TargetEfficiencyDraft", "TargetEfficiencyDraft", display, "选填，1～100000。");
            var apply = new Button { Content = "应用本机显示", HorizontalAlignment = HorizontalAlignment.Left, MinHeight = 44 };
            apply.Click += (_, _) => { if (!runtime.ApplyStationDisplay()) { if (runtime.DisplayPreferenceStatus.Contains("目标效率", StringComparison.Ordinal)) target.Focus(); else name.Focus(); } };
            display.Body.Children.Add(apply);
            var feedback = Text(""); feedback.SetBinding(TextBlock.TextProperty, new Binding("DisplayPreferenceStatus") { Source = runtime });
            AutomationProperties.SetLiveSetting(feedback, AutomationLiveSetting.Polite); display.Body.Children.Add(feedback);
        }
        if (!m.DesktopProfile.UsesStationDisplayPreferences) display.Body.Children.Add(Text("窗口布局", true));
        var opening = new ComboBox { ItemsSource = new[] { new WindowModeChoice(Ipc.Platform.PresentationPreferences.WindowOpeningMode.Window, "窗口"), new WindowModeChoice(Ipc.Platform.PresentationPreferences.WindowOpeningMode.FullScreen, "最大化（全屏）") }, ItemTemplate = (DataTemplate)Resources["WindowModeTemplate"], SelectedValuePath = "Mode", MinHeight = 40 };
        var modeStatus = Text("");
        AutomationProperties.SetLiveSetting(modeStatus, AutomationLiveSetting.Polite);
        bool modeReadable = true;
        try
        {
            if (RuntimeContext is { } context)
            {
                context.LoadWindowPreference(m.ApplicationId);
                opening.SetBinding(ComboBox.SelectedValueProperty, new Binding(nameof(context.WindowModeDraft)) { Source = context, Mode = BindingMode.TwoWay, UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged });
                modeStatus.SetBinding(TextBlock.TextProperty, new Binding(nameof(context.WindowPreferenceStatus)) { Source = context });
            }
            else if (m.DesktopProfile.UsesStationDisplayPreferences)
            {
                var preferences = m.DisplayPreferences ??= new(m.ApplicationId);
                if (openingModeDraft is { } selected) preferences.OpeningMode = selected;
                opening.SetBinding(ComboBox.SelectedValueProperty, new Binding(nameof(preferences.OpeningMode)) { Source = preferences, Mode = BindingMode.TwoWay });
                modeReadable = preferences.CanEdit("WindowOpeningMode");
                modeStatus.Text = preferences.ReadFailure("WindowOpeningMode");
            }
            else
            {
                opening.SelectedValue = OpeningModeDraft ?? Ipc.Platform.PresentationPreferences.ReadWindowMode(m.ApplicationId);
                opening.SelectionChanged += (_, _) => { if (opening.SelectedValue is Ipc.Platform.PresentationPreferences.WindowOpeningMode selected) OpeningModeDraft = selected; };
            }
        }
        catch (Exception error) when (error is System.IO.IOException or System.IO.InvalidDataException or UnauthorizedAccessException or System.Text.Json.JsonException)
        { modeReadable = false; modeStatus.Text = ChineseInterfaceText.ParameterMessage(error.Message, "窗口设置未能读取，原文件保留；请检查本机设置文件与访问权限。"); }
        if (m.DesktopProfile.UsesStationDisplayPreferences && m.DisplayPreferences is { } local) modeReadable = local.CanEdit("WindowOpeningMode");
        opening.IsEnabled = modeReadable;
        Field(m.DesktopProfile.UsesFullScreenOpeningPreference ? appearance : Form(display), "默认打开方式", opening, m.DesktopProfile.UsesFullScreenOpeningPreference ? "保存后立即生效，并记住下次打开方式。最大化（全屏）时隐藏标题栏并铺满屏幕；可最小化到任务栏，恢复后仍保持全屏；Esc 和 F11 不退出全屏。" : "保存后立即生效，并记住下次打开方式。按 F11 临时切换，按 Esc 返回窗口。", "WindowOpeningMode", display);
        var saveMode = new Button { Content = "保存打开方式", HorizontalAlignment = HorizontalAlignment.Left, MinHeight = 44, IsEnabled = modeReadable };
        saveMode.Click += (_, _) =>
        {
            try
            {
                if (opening.SelectedValue is not Ipc.Platform.PresentationPreferences.WindowOpeningMode mode) throw new InvalidOperationException("请选择默认打开方式。");
                Ipc.Platform.PresentationPreferences.SaveWindowMode(m.ApplicationId, mode); modeStatus.Text = "已保存，下次打开作业窗口生效。";
            }
            catch (Exception error) when (error is System.IO.IOException or System.IO.InvalidDataException or UnauthorizedAccessException or InvalidOperationException or System.Text.Json.JsonException)
            { modeStatus.Text = ChineseInterfaceText.ParameterMessage(error.Message, "打开方式未保存；请检查本机设置文件与访问权限后重试。"); }
        };
        if (RuntimeContext is null && !m.DesktopProfile.UsesStationDisplayPreferences) display.Body.Children.Add(saveMode);
        if (FirstConfiguration || !m.DesktopProfile.UsesStationDisplayPreferences) display.Body.Children.Add(modeStatus);
        if (m.DesktopProfile.UsesStationDisplayPreferences) AudioPreferences(display, appearance, m.DisplayPreferences!);
        if (Audience != SmParameterAudience.Technical && m.DesktopProfile.SupportsThemePreference)
        {
            var preferences = m.DisplayPreferences ??= RuntimeContext?.SmPreferences ?? new(m.ApplicationId);
            ThemePreference(display, appearance, m.DesktopProfile, preferences);
            LanguagePreference(display, appearance, preferences);
        }
        var layoutStatus = Text("小窗口会自动使用紧凑布局。");
        if (RuntimeContext is { } layoutContext) layoutStatus.SetBinding(TextBlock.TextProperty, new Binding(nameof(ParcelViewModel.LayoutDescription)) { Source = layoutContext });
        display.Body.Children.Add(layoutStatus);
        if (DisplayPreferencesRequested is not null)
        {
            var change = new Button { Content = "切换标准 / 紧凑布局", HorizontalAlignment = HorizontalAlignment.Left };
            change.Click += (_, _) => DisplayPreferencesRequested?.Invoke(this, EventArgs.Empty); display.Body.Children.Add(change);
        }
        else display.Body.Children.Add(Text("完成首次配置后，可在作业窗口调整本机布局。"));
    }
    sealed record WindowModeChoice(Ipc.Platform.PresentationPreferences.WindowOpeningMode Mode, string Label);
    void SessionLifetime(Panel form, ObjectPage page, ParameterEditorModel m)
    {
        const string path = "SessionLifetimeMs";
        var input = Input(form, "会话时长", m.Policy, path, path, page,
            "仅用于操作员登录。");
        input.ToolTip = "100～86400000 毫秒";
        AutomationProperties.SetHelpText(input, "操作员登录后多久需要重新登录，100–86400000 毫秒，与管理模式无关。");
        var field = locations[path].Row!;
        bool Applicable() => m.HasOperatorLogin || m.Issues.Any(i => i.Path == path);
        locations[path] = locations[path] with { Applicable = Applicable };
        void Refresh() { field.Visibility = Applicable() ? Visibility.Visible : Visibility.Collapsed; RefreshSearch(); }
        PropertyChangedEventHandler changed = (_, _) => Refresh();
        if (m.OperatorLoginRole is { } role)
        {
            role.PropertyChanged += changed; unsubscribe.Add(() => role.PropertyChanged -= changed);
        }
        else foreach (var draft in m.Components.Where(c => c.Role == "operator-login"))
        {
            draft.PropertyChanged += changed; unsubscribe.Add(() => draft.PropertyChanged -= changed);
        }
        EventHandler validated = (_, _) => Refresh();
        m.ValidationChanged += validated; unsubscribe.Add(() => m.ValidationChanged -= validated);
        Refresh();
    }
    // Translate the visible choice only; role binding and the original instance identity remain intact.
    sealed class OperatorLoginChoiceText(ParameterEditorModel model) : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture)
            => value is CapabilityChoice { Capability: { } capability } ? model.ComponentName(capability) : "不要求操作员登录";
        public object ConvertBack(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture) => Binding.DoNothing;
    }
    public string? BuildDefaultWorkstationPage { get; set; }

    void BuildBusiness(ParameterEditorModel m)
    {
        if (!FirstConfiguration && Audience == SmParameterAudience.Technical && m.DesktopProfile.SupportedWorkstationPages.Count > 1)
        {
            var appearance = Page(1, UiText.Get("Page.Setting"), "");
            var pages = m.DesktopProfile.SupportedWorkstationPages;
            var defaultId = BusinessDesktopCatalog.ResolveWorkstationPage(m.ApplicationId, null, null, BuildDefaultWorkstationPage);
            var defaultKey = pages.Single(choice => choice.Id == defaultId).TitleKey;
            var selector = new ComboBox { SelectedValuePath = "Id", DisplayMemberPath = "Text", MinHeight = 44 };
            void LocalizeChoices()
            {
                var current = m.Policy.WorkstationPage ?? "";
                selector.ItemsSource = new[] { new { Id = "", Text = UiText.Format("Page.FollowPackage", UiText.Get(defaultKey)) } }
                    .Concat(pages.Select(choice => new { choice.Id, Text = UiText.Get(choice.TitleKey) + " (" + choice.Id + ")" })).ToArray();
                selector.SelectedValue = current;
            }
            LocalizeChoices();
            EventHandler<PropertyChangedEventArgs> localize = (_, _) => LocalizeChoices();
            PropertyChangedEventManager.AddHandler(UiText.Current, localize, "Item[]");
            unsubscribe.Add(() => PropertyChangedEventManager.RemoveHandler(UiText.Current, localize, "Item[]"));
            selector.SelectionChanged += (_, _) =>
            {
                if (selector.SelectedValue is string id) m.Policy.WorkstationPage = id.Length == 0 ? null : id;
            };
            Field(Form(appearance), UiText.Get("Page.Setting"), selector, UiText.Get("Page.Help"), nameof(m.Policy.WorkstationPage), appearance);
            selector.ClearValue(HeightProperty);
            AutomationProperties.SetAutomationId(selector, "Technical.WorkstationPage");
        }
        if (m.DesktopProfile.UsesLegacyWeightAndQueueFields)
        {
            var login = Page(1, "作业登录", "操作员登录用于记录作业人员，与管理密码无关。");
            if (m.OperatorLoginRole is { } role)
            {
                var caption = new FrameworkElementFactory(typeof(TextBlock));
                caption.SetBinding(TextBlock.TextProperty, new Binding { Converter = new OperatorLoginChoiceText(m) });
                caption.SetBinding(ToolTipProperty, new Binding("Label"));
                var selection = new ComboBox { ItemsSource = role.Choices, ItemTemplate = new DataTemplate { VisualTree = caption }, MinHeight = 38 };
                selection.SetBinding(ComboBox.SelectedItemProperty, new Binding("Selection") { Source = role, Mode = BindingMode.TwoWay });
                Field(Form(login), "操作员登录服务", selection, "不选择登录服务时，无需登录即可作业。", "OperatorLogin", login);
            }
            else if (m.Components.SingleOrDefault(c => c.Role == "operator-login") is { } optionalLogin)
            {
                var enable = new CheckBox { Content = "要求操作员登录", MinHeight = 38 };
                enable.SetBinding(CheckBox.IsCheckedProperty, new Binding("Bound") { Source = optionalLogin, Mode = BindingMode.TwoWay });
                Field(Form(login), "作业登录要求", enable, "启用前需要先安装并配置操作员登录服务。", "OperatorLogin", login);
            }
            SessionLifetime(Form(login), login, m);
        }
        var page = Page(1, m.DesktopProfile.UsesScanAndBarcodePolicy ? "条码筛选" : "业务策略", m.DesktopProfile.UsesScanAndBarcodePolicy ? "设置哪些条码有效，以及一次读到多个条码时如何处理。左右相机共用。" : "编辑当前业务策略。"); var form = Form(page);
        if (m.DesktopProfile.UsesScanAndBarcodePolicy) Input(form, "自动识读期限", m.Policy, "ReadTimeoutMs", "ReadTimeoutMs", page,
            "默认1000毫秒，100～60000，作为快速识读目标。帧与候选变化不重置；同件连续在位可靠时降频续读，否则原位PDA补录或取下。与RCS超时无关。");
        if (m.DesktopProfile.UsesStationDisplayPreferences)
        {
            Input(form, "匹配规则（可选）", m.Policy, "BarcodePattern", "BarcodePattern", page, "条码需完整匹配此规则（正则表达式）；留空则不筛选。", true);
            Input(form, "排除规则（可选）", m.Policy, "BarcodeExclusionPattern", "BarcodeExclusionPattern", page, "整串正则匹配要忽略的小车底码，不按二维码码制排除。只看到排除码时正式候选为空，不能证明空盘或上件；留空不排除。可用下方样例核对。", true);
            var reject = new CheckBox { MinHeight = 38 };
            WorkstationLocalizationManager.Bind(reject, ContentControl.ContentProperty, "Param.MultipleCodes");
            reject.SetBinding(CheckBox.IsCheckedProperty, new Binding("RejectMultipleCodes") { Source = m.Policy, Mode = BindingMode.TwoWay });
            Field(form, "多码处理", reject, "默认开启：筛选后仍有多个有效条码时不发送。可调整标签，同件连续在位可靠时继续识读，也可原位PDA补录或取下。关闭后按读取顺序拼接有效条码，作为一份请求发给 RCS。", "RejectMultipleCodes", page);
            Input(form, "多条码分隔符", m.Policy, "MultiCodeSeparator", "MultiCodeSeparator", page, "1–16 个字符。拼接后最长 512 字符，超出则不发送。");
            // The separator only matters when several codes are joined; it is shown, searched and
            // navigated to only then. Its value is kept either way.
            if (locations.TryGetValue("MultiCodeSeparator", out var separator) && separator.Row is { } separatorRow)
            {
                locations["MultiCodeSeparator"] = separator with { Applicable = () => !m.Policy.RejectMultipleCodes };
                void SyncSeparator() => separatorRow.Visibility = m.Policy.RejectMultipleCodes ? Visibility.Collapsed : Visibility.Visible;
                SyncSeparator();
                PropertyChangedEventHandler separatorChanged = (_, e) => { if (e.PropertyName == "RejectMultipleCodes") SyncSeparator(); };
                m.Policy.PropertyChanged += separatorChanged; unsubscribe.Add(() => m.Policy.PropertyChanged -= separatorChanged);
            }
            var timing = Text(""); timing.SetResourceReference(TextBlock.ForegroundProperty, "Warning");
            void TimingRisk()
            {
                var risky = int.TryParse(m.Policy.ReadTimeoutMs, out var limit) ? m.Readers.Where(r => !r.ConfigureLater &&
                    int.TryParse(r.Parameters.FirstOrDefault(p => p.Field.Key == "motion.still-ms")?.Value, out var still) && still >= limit).Select(r => r.Role == "left" ? "左相机" : "右相机").ToArray() : [];
                timing.Text = risky.Length == 0 ? "" : string.Join("、", risky) + "的放稳时间不小于自动识读期限，可能来不及自动提交。请核对相机高级设置；快速识读包含放稳、筛选及持久接纳；超时仅在同件连续在位可靠时降频续读。";
                timing.Visibility = risky.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            }
            PropertyChangedEventHandler timingChanged = (_, _) => TimingRisk();
            m.Policy.PropertyChanged += timingChanged; unsubscribe.Add(() => m.Policy.PropertyChanged -= timingChanged);
            foreach (var parameter in m.Readers.SelectMany(r => r.Parameters).Where(p => p.Field.Key == "motion.still-ms"))
            { parameter.PropertyChanged += timingChanged; unsubscribe.Add(() => parameter.PropertyChanged -= timingChanged); }
            TimingRisk(); page.Body.Children.Add(timing);
            Preview(page, m);
        }
        else
        {
            Choice(form, "重量来源", m.Policy, "WeightSource", Enum.GetValues<WeightSource>(), "WeightSource", page);
            Choice(form, "重量单位", m.Policy, "Unit", Enum.GetValues<WeightUnit>(), "Unit", page);
            foreach (var f in new[] { ("重量精度（0～6）", "Precision"), ("配置重量", "ConfiguredWeight"), ("测量新鲜度（毫秒）", "MaximumAgeMs"), ("本件等待期限（毫秒）", "WaitTimeoutMs") }) Input(form, f.Item1, m.Policy, f.Item2, f.Item2, page);
            Choice(form, "重量有效性时机", m.Policy, "Validity", Enum.GetValues<WeightValidity>(), "Validity", page);
            var range = new CheckBox { Content = "限制包裹重量范围", MinHeight = 38 };
            range.SetBinding(CheckBox.IsCheckedProperty, new Binding("WeightRangeEnabled") { Source = m.Policy, Mode = BindingMode.TwoWay });
            Field(form, "重量范围", range, "范围单位与重量策略一致。越界、不稳定或超时均不生成默认有效重量。", "WeightRangeEnabled", page);
            var bounds = Form(page); bounds.SetBinding(IsEnabledProperty, new Binding("WeightRangeEnabled") { Source = m.Policy });
            Input(bounds, "包裹重量下限", m.Policy, "MinimumWeight", "MinimumWeight", page, "包含边界；至少为0，精度与重量策略一致。");
            Input(bounds, "包裹重量上限", m.Policy, "MaximumWeight", "MaximumWeight", page, "包含边界；不小于下限且大于0，最大100000。");
            if (m.Components.Any(x => x.Kind == "camera"))
            {
                Choice(form, "图像上传时机", m.Policy, "UploadStrategy", Enum.GetValues<UploadStrategy>(), "UploadStrategy", page);
                foreach (var f in new[] { ("单件图像最大字节", "ImageBytes"), ("图像缓存总字节", "TotalBytes"), ("图像待处理件数", "MaximumPending") }) Input(form, f.Item1, m.Policy, f.Item2, f.Item2, page);
            }
        }
        if (m.DesktopProfile.UsesLegacyWeightAndQueueFields)
        {
            var budget = Page(1, "接收与等待限制", "一般保持默认值。出现积压或超时，应先检查相机和 RCS 连接。"); form = Form(budget);
            Input(form, "扫码消息缓冲上限", m.Policy, "QueueCapacity", "QueueCapacity", budget, "等待处理的扫码最多可排队多少条，1–4096。排满后新扫码会被拒收。");
            Input(form, "外部服务等待时间", m.Policy, "TimeoutMs", "TimeoutMs", budget, "调用外部系统时最多等待多久，100–30000 毫秒。超时后结果未确认，系统不会自动重发。");
            Input(form, "待处理作业上限", m.Policy, "MaximumOperations", "MaximumOperations", budget, "未处理完的作业最多保留多少个，1–100000。达到上限后暂停接收新包裹。");
        }
    }
    void Preview(ObjectPage page, ParameterEditorModel m)
    {
        var body = new StackPanel();
        page.Body.Children.Add(new Expander { Header = "测试条码", Content = body, Margin = new(0, 12, 0, 0) });
        body.Children.Add(Text("每行一个条码，模拟一次读到这些条码。测试不会发给 RCS。"));
        var sample = new TextBox { AcceptsReturn = true, MinHeight = 96, MaxLength = 65536, TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled };
        AutomationProperties.SetName(sample, "条码筛选样例"); body.Children.Add(sample);
        var diagnostic = new TextBox { IsReadOnly = true, TextWrapping = TextWrapping.Wrap, BorderThickness = new(0), Background = System.Windows.Media.Brushes.Transparent };
        var result = Text("尚未测试"); var test = new Button { Content = "测试规则", MinHeight = 44, HorizontalAlignment = HorizontalAlignment.Left, Margin = new(0, 8, 0, 4) };
        bool tested = false;
        void Invalidate() { diagnostic.Clear(); if (tested) result.Text = "输入已改变，原测试结果已过期；请重新测试。"; }
        sample.TextChanged += (_, _) => Invalidate();
        PropertyChangedEventHandler handler = (_, e) => { if (e.PropertyName is "BarcodePattern" or "BarcodeExclusionPattern" or "RejectMultipleCodes" or "MultiCodeSeparator") Invalidate(); };
        m.Policy.PropertyChanged += handler; unsubscribe.Add(() => m.Policy.PropertyChanged -= handler);
        test.Click += async (_, _) =>
        {
            var policy = m.Policy.BuildBarcodePolicy(); var raw = sample.Text; test.IsEnabled = false; diagnostic.Clear(); result.Text = "正在测试…"; tested = true;
            try
            {
                var reply = await Task.Run(() => m.Preview(policy, raw.Replace("\r", "").Split('\n')));
                result.Text = m.Policy.BuildBarcodePolicy() != policy || sample.Text != raw ? "输入已改变，本次测试结果已过期；请重新测试。" :
                    ChineseInterfaceText.Status(reply.Outcome) + "\n选中码：" + (reply.SelectedCode ?? "无") + " · 有效条码：" + reply.Matches;
                if (m.Policy.BuildBarcodePolicy() == policy && sample.Text == raw)
                    diagnostic.Text = ChineseInterfaceText.ParameterMessage(reply.Detail) + string.Concat((reply.Candidates ?? []).Select(c => "\n第" + (c.Index + 1) + "项：" + ChineseInterfaceText.ParameterMessage(c.Reason)));
            }
            catch (Exception ex) { result.Text = ChineseInterfaceText.ParameterMessage(ex.Message, "测试未完成，输入保留；请检查条码筛选规则后重试。"); }
            finally { test.IsEnabled = true; }
        };
        body.Children.Add(test); body.Children.Add(result); body.Children.Add(new Expander { Header = "测试详情", Content = diagnostic });
    }
}
