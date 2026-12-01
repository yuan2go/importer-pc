using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Threading;
using System.IO;
using Microsoft.Win32;
using Ipc.Application.Contracts;
using Ipc.Platform;
using Ipc.Presentation.Wpf;
namespace Ipc.Application.ParcelFlow.Desktop;

public enum MaintenanceTool { Bindings, Candidate, Running, Modules, Inventory, RestoreHandoff, Installation, Recovery, Backup, Display }
public partial class MaintenancePage : UserControl
{
    public string? BuildDefaultWorkstationPage
    {
        get => MainParameterEditor.BuildDefaultWorkstationPage;
        set => MainParameterEditor.BuildDefaultWorkstationPage = value;
    }

    public SmParameterAudience Audience
    {
        get => MainParameterEditor.Audience;
        set { MainParameterEditor.Audience = value; AdvancedToggle.Visibility = value == SmParameterAudience.Field ? Visibility.Collapsed : Visibility.Visible; }
    }
    async void ManagementMode_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not ParcelViewModel vm || vm.Busy || vm.Application is not IWorkstationAdministration mode) return;
        try
        {
            if (vm.RequireOwnedManagementSession) await vm.RequireManagementModeAsync();
            new ManagementModeWindow(mode) { Owner = Window.GetWindow(this) }.ShowDialog();
            await vm.RefreshManagementModeAsync();
        }
        catch (Exception error) { vm.Message = error.Message; }
    }
    CapabilityDraft? selectedReader, selectedInstance;
    bool lastCanEditForm;
    public Func<Task>? CompleteBackupAsync { get; set; }
    public Func<Task>? ManageBackupSetsAsync { get; set; }
    public event EventHandler? DisplayPreferencesRequested;
    public event EventHandler<ParameterDiagnosticTarget>? DiagnosticsRequested;
    public Func<string, FrameworkElement>? CameraPreviewFactory { get => MainParameterEditor.CameraPreviewFactory; set => MainParameterEditor.CameraPreviewFactory = value; }
    public void SetStationSettingsLayout(StackPanel? footer)
    {
        if (footer is not null) MainParameterEditor.SetStationSettingsLayout(true);
        ConfigurationFooter.Visibility = footer is null ? Visibility.Visible : Visibility.Collapsed;
        foreach (var action in new[] { DiscardChanges, ViewChanges, ReloadChanges, SaveChanges })
        {
            if (action.Parent is Panel current) current.Children.Remove(action);
            (footer ?? ConfigurationActions).Children.Add(action);
        }
    }
    public MaintenancePage()
    {
        InitializeComponent();
        MainParameterEditor.PageValidationFailed += (_, _) => { if (DataContext is ParcelViewModel vm) vm.Message = UiText.Get("Param.FixHighlighted"); };
        MainParameterEditor.MaintenanceRequested += (_, _) => ShowTechnicalTool(0);
        MainParameterEditor.BackupSetsRequested += async (_, _) => { if (ManageBackupSetsAsync is { } manage && DataContext is ParcelViewModel vm) await vm.RunAsync(manage, "完整备份保管"); };
        MainParameterEditor.BackupRequested += async (_, _) => { if (CompleteBackupAsync is { } backup && DataContext is ParcelViewModel vm) await vm.RunAsync(backup, "创建完整备份"); else ShowTechnicalTool(MaintenanceTool.Backup); };
        MainParameterEditor.DisplayPreferencesRequested += (_, _) => DisplayPreferencesRequested?.Invoke(this, EventArgs.Empty);
        MainParameterEditor.DiagnosticsRequested += (_, target) =>
        {
            if (DiagnosticsRequested is not null) DiagnosticsRequested.Invoke(this, target);
            else { ShowTechnicalTool(2); if (DataContext is ParcelViewModel vm) vm.Message = target.Label + "\n" + vm.ParameterRuntimeSummary(target); }
        };
        DataContextChanged += (_, e) =>
        {
            if (e.OldValue is ParcelViewModel previous) previous.PropertyChanged -= EditorStateChanged;
            if (e.NewValue is ParcelViewModel current) current.PropertyChanged += EditorStateChanged;
            lastCanEditForm = e.NewValue is ParcelViewModel { CanEditFormConfiguration: true };
            SelectReader(null); SelectInstance(null);
            Dispatcher.BeginInvoke(new Action(SyncSelections), DispatcherPriority.DataBind);
        };
        Loaded += (_, _) => { SyncSelections(); if (MainParameterEditor.Visibility == Visibility.Visible) ShowParameterEditor(); };
    }
    // Daily settings is a directory, not a wizard: no previous/next page actions.
    // SM uses built-in devices only, so extension, component, binding and raw-JSON tools,
    // duplicate entries and stashed drafts (edits are kept while the window is open) are hidden there.
    void AdvancedToggle_SubmenuOpened(object sender, RoutedEventArgs e)
    {
        var sm = DataContext is ParcelViewModel { DesktopProfile.UsesWorkstationSettingsFlow: true };
        TechnicalToolsMenu.Visibility = sm && Audience != SmParameterAudience.Complete ? Visibility.Collapsed : Visibility.Visible;
        LegacyImportTemplate.Visibility = LegacyExportTemplate.Visibility = sm ? Visibility.Collapsed : Visibility.Visible;
        ImportStationTemplate.Visibility = ExportStationTemplate.Visibility = sm && Audience == SmParameterAudience.Technical ? Visibility.Visible : Visibility.Collapsed;
        foreach (var item in new FrameworkElement[] { ManagementPasswordTool, CompareTool, ModulesTool, InventoryTool, InstallationTool, BindingsTool, JsonTool, AdvancedSeparator, StashDraftTool, ResumeDraftTool })
            item.Visibility = sm ? Visibility.Collapsed : Visibility.Visible;
    }
    void EditorStateChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(ParcelViewModel.CanEditFormConfiguration) || DataContext is not ParcelViewModel vm) return;
        var sourceChanged = lastCanEditForm != vm.CanEditFormConfiguration;
        lastCanEditForm = vm.CanEditFormConfiguration;
        if (sourceChanged || MainParameterEditor.Visibility == Visibility.Visible) ShowParameterEditor();
    }
    async void SaveChanges_Click(object sender, RoutedEventArgs e) => await SaveSettingsAsync(Window.GetWindow(this));

    void DiscardChanges_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not ParcelViewModel vm || !vm.CanDiscardConfiguration) return;
        var category = vm.HasUnsavedConfiguration && vm.CanEditFormConfiguration
            ? MainParameterEditor.CurrentPageCategory : null;
        var title = MainParameterEditor.CurrentPageTitle;
        vm.DiscardConfigurationEdits();
        if (category is { } group)
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
            {
                if (ReferenceEquals(DataContext, vm) && MainParameterEditor.IsVisible)
                    MainParameterEditor.ShowPage(group, title);
            }));
        }
    }

    public async Task<bool> ConfirmCloseWithEditsAsync(Window owner)
    {
        if (DataContext is not ParcelViewModel vm || !ConfigurationCloseGuard.HasUnsaved(vm, this) && !vm.HasUnconfirmedConfigurationSubmission)
            return true;
        return ConfigurationCloseGuard.ChooseUnsavedAction(owner, vm.IsManagementMode && !vm.Busy, vm.CanDiscardConfiguration) switch
        {
            ConfigurationCloseGuard.UnsavedAction.Save => await SaveSettingsAsync(owner),
            ConfigurationCloseGuard.UnsavedAction.Discard => DiscardAndCheck(),
            _ => false
        };

        bool DiscardAndCheck()
        {
            vm.DiscardConfigurationEdits();
            return !vm.HasConfigurationEdits && !vm.HasUnconfirmedConfigurationSubmission;
        }
    }

    async Task<bool> SaveSettingsAsync(Window? owner)
    {
        if (DataContext is not ParcelViewModel vm || !vm.CanReviewConfiguration) return false;
        var businessChanges = vm.HasUnsavedConfiguration;
        if (businessChanges && vm.CanEditFormConfiguration &&
            ConfigurationCloseGuard.CommitAndFindInvalid(this, enabledOnly: true) is { } invalid)
        {
            vm.Message = UiText.Get("Param.FixHighlighted");
            FocusInvalidEditor(invalid);
            return false;
        }

        await vm.RunAsync(vm.SaveEditedConfigurationAsync, UiText.Get("Param.SaveApply"));
        if (vm.CanEditFormConfiguration && vm.ParameterEditor?.Issues.Count > 0)
        {
            ShowParameterEditor();
            MainParameterEditor.ShowReview();
            MainParameterEditor.FocusFirstErrorAction();
            var summary = UiText.Format("Settings.CheckFailedReason", MainParameterEditor.FirstIssueReason);
            vm.SetConfigurationCheckSummary(summary);
            vm.Message = summary;
            return false;
        }
        if (businessChanges) await ShowSaveOutcomeAsync(owner, vm);
        else if (!vm.HasUnsavedDisplayPreferences && !vm.HasPreferenceSaveFailure)
            StationTemplateToast.Show(UiText.Get("Settings.LocalPreferencesApplied"));
        return !vm.HasConfigurationEdits && !vm.HasUnconfirmedConfigurationSubmission;
    }

    async Task ShowSaveOutcomeAsync(Window? owner, ParcelViewModel vm)
    {
        if (vm.ConfigurationSubmissionOutcome == "Effective")
            StationTemplateToast.Show(UiText.Get("Settings.BusinessSaved"));
        else if (vm.ConfigurationSubmissionOutcome == "PendingRestart" && !vm.HasUnsavedConfiguration &&
                 ConfigurationRestartPrompt.Show(owner, vm.CanRequestActivation && !vm.HasUnsavedDisplayPreferences) &&
                 vm.RequestActivationAsync is { } restart)
            await restart(true);
    }
    void FocusInvalidEditor(FrameworkElement editor)
    {
        for (DependencyObject? parent = editor; parent is not null; parent = LogicalTreeHelper.GetParent(parent) ?? (parent is System.Windows.Media.Visual ? System.Windows.Media.VisualTreeHelper.GetParent(parent) : null))
        {
            if (parent is TabItem tab && TechnicalTabs.Items.IndexOf(tab) is var index && index >= 0) ShowTechnicalTool(index);
            if (parent is Expander details) details.IsExpanded = true;
        }
        UpdateLayout(); editor.BringIntoView(); editor.Focus();
    }
    void SyncSelections()
    {
        if (!IsLoaded || DataContext is not ParcelViewModel vm) return;
        var reader = ReaderInstances.SelectedItem as ReaderConfigurationDraft;
        var instance = Instances.SelectedItem as CapabilityDraft;
        SelectReader(reader is not null && vm.ReaderDrafts.Contains(reader) ? reader.Capability : null);
        SelectInstance(instance is not null && vm.CapabilityDrafts.Contains(instance) ? instance : null);
    }
    void TechnicalTool_Click(object sender, RoutedEventArgs e)
    { if (sender is MenuItem { Tag: string index } && int.TryParse(index, out var page)) ShowTechnicalTool(page); }
    void BackToSettings_Click(object sender, RoutedEventArgs e) => ShowParameterEditor();
    void ShowParameterEditor()
    {
        if (Audience != SmParameterAudience.Field && DataContext is ParcelViewModel { AdvancedConfigurationReadOnly: false }) { ShowTechnicalTool(1); return; }
        TechnicalTabs.Visibility = Visibility.Collapsed; MainParameterEditor.Visibility = Visibility.Visible;
        BackToSettings.Visibility = Visibility.Collapsed; ToolTitle.Text = "";
    }
    public void ShowTechnicalMaintenance() => ShowTechnicalTool(0);
    public void ShowTechnicalTool(MaintenanceTool tool) => ShowTechnicalTool((int)tool);
    public void ShowTechnicalTool(int index)
    {
        if (Audience == SmParameterAudience.Field) throw new InvalidOperationException(UiText.Get("Param.AdvancedOnly"));
        if (index < 0 || index >= TechnicalTabs.Items.Count) throw new ArgumentOutOfRangeException(nameof(index));
        TechnicalTabs.SelectedIndex = index; TechnicalTabs.Visibility = Visibility.Visible; MainParameterEditor.Visibility = Visibility.Collapsed;
        BackToSettings.Visibility = index == 1 && DataContext is ParcelViewModel { AdvancedConfigurationReadOnly: false } ? Visibility.Collapsed : Visibility.Visible;
        ToolTitle.Text = ((TabItem)TechnicalTabs.Items[index]).Header?.ToString() ?? "";
    }
    public bool NavigateToParameter(string path) { ShowParameterEditor(); return MainParameterEditor.NavigateTo(path); }
    void ReviewChanges_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not ParcelViewModel vm || vm.Busy || !vm.IsManagementMode) return;
        try { ConfigurationSaveReviewWindow.ShowChanges(Window.GetWindow(this), vm.GetConfigurationChangeItems(), vm.DraftRevisionState); }
        catch (Exception error)
        {
            System.Diagnostics.Trace.TraceError("Settings preview: {0}", DiagnosticText.Protect(error.ToString()));
            vm.Message = UiText.Get("Param.InvalidChanges");
            if (vm.CanEditFormConfiguration && vm.ParameterEditor is { } model) { model.ValidateFields(); ShowParameterEditor(); MainParameterEditor.FocusFirstIssue(); }
        }
    }
    async void ImportStationTemplate_Click(object sender, RoutedEventArgs args) => await TransferStationTemplateAsync(export: false);
    async void ExportStationTemplate_Click(object sender, RoutedEventArgs args) => await TransferStationTemplateAsync(export: true);

    async Task TransferStationTemplateAsync(bool export)
    {
        if (Audience != SmParameterAudience.Technical ||
            DataContext is not ParcelViewModel { Busy: false, CanEditFormConfiguration: true } vm ||
            Window.GetWindow(this) is not { } owner) return;
        var picker = StationTemplateFiles.Select(owner, export);
        if (picker is null) return;
        try
        {
            await vm.RequireManagementModeAsync();
            if (export)
            {
                if (!vm.Fresh || vm.Snapshot is not { } snapshot) throw new InvalidOperationException();
                var bytes = StationTemplateCodec.Export(snapshot.Configuration.Effective);
                await Task.Run(() => StationTemplateFiles.Write(picker, bytes));
            }
            else
            {
                var template = await Task.Run(() => StationTemplateFiles.ReadAsync(picker));
                await vm.RequireManagementModeAsync();
                if (!ReferenceEquals(DataContext, vm) || vm.Busy || vm.ParameterEditor is not { } model) return;
                model.ApplyStationTemplate(vm.CurrentStationTemplateDraft(), template, SmParameterAudience.Technical);
                vm.NotifyConfigurationEditorState();
            }
            StationTemplateToast.Show(UiText.Get(export ? "Field.TemplateExported" : "Field.TemplateImported"));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            StationTemplateToast.Show(UiText.Get(export ? "Field.TemplateExportFailed" : "Field.TemplateImportFailed"), warning: true);
        }
    }

    async void ExportTemplate_Click(object s, RoutedEventArgs e)
    {
        if (DataContext is not ParcelViewModel vm || vm.Busy || !vm.IsManagementMode) return;
        StartupSiteTemplate template;
        try { template = vm.ExportSiteTemplate(); }
        catch (Exception error) { vm.Message = "模板尚不能导出：" + error.Message + "；当前输入保留。"; return; }
        var picker = new SaveFileDialog { FileName = "site-template.json", Filter = "设置模板|*.json" };
        if (picker.ShowDialog(Window.GetWindow(this)) != true) return;
        await vm.RunAsync(async () =>
        {
            await Task.Run(() => ExtensionStore.AtomicWriteBytes(picker.FileName, System.Text.Encoding.UTF8.GetBytes(Wire.Encode(template))));
            vm.Message = "设置模板已导出，不含编号、设备地址、密码和业务数据。";
        }, "导出设置模板");
    }
    async void ImportTemplate_Click(object s, RoutedEventArgs e)
    {
        if (DataContext is not ParcelViewModel vm || vm.Busy || !vm.IsManagementMode) return;
        var picker = new OpenFileDialog { Filter = "设置模板|*.json" };
        if (picker.ShowDialog(Window.GetWindow(this)) != true) return;
        ParcelViewModel.TemplatePreview? preview = null;
        await vm.RunAsync(async () =>
        {
            await using var file = new FileStream(picker.FileName, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, useAsync: true);
            var bytes = new byte[4 * 1024 * 1024 + 1];
            var count = await file.ReadAtLeastAsync(bytes, bytes.Length, throwOnEndOfStream: false);
            if (count == bytes.Length) throw new InvalidDataException("模板超出配额");
            using var reader = new StreamReader(new MemoryStream(bytes, 0, count, writable: false));
            preview = vm.PreviewSiteTemplate(Wire.Decode<StartupSiteTemplate>(reader.ReadToEnd()));
        }, "对比模板与当前设置");
        if (preview is null) return;
        var dialog = new Window
        {
            FontFamily = UiTypography.Interface,
            FontSize = UiTypography.Body,
            Owner = Window.GetWindow(this),
            Title = "模板会修改的内容",
            Width = Math.Min(760, SystemParameters.WorkArea.Width - 24),
            Height = Math.Min(620, SystemParameters.WorkArea.Height - 24),
            MinWidth = 440,
            MinHeight = 320,
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        }.Themed(Control.BackgroundProperty, "Surface");
        dialog.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("/Ipc.Application.ParcelFlow.Desktop;component/ParameterSettingsTheme.xaml", UriKind.Relative) });
        var body = new DockPanel { Margin = new(24) }; var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new(0, 16, 0, 0) };
        var cancel = new Button { Content = "返回设置", Margin = new(0, 0, 8, 0), IsCancel = true, IsDefault = true }; cancel.Click += (_, _) => dialog.DialogResult = false;
        var apply = new Button { Content = "应用到当前设置", Style = (Style)dialog.Resources["ParameterPrimaryAction"] }; apply.Click += (_, _) => dialog.DialogResult = true;
        actions.Children.Add(cancel); actions.Children.Add(apply); DockPanel.SetDock(actions, Dock.Bottom); body.Children.Add(actions);
        body.Children.Add(new TextBox { IsReadOnly = true, Text = preview.Description, TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        dialog.Content = body; dialog.Loaded += (_, _) => cancel.Focus();
        if (dialog.ShowDialog() != true) return;
        try { vm.ApplySiteTemplate(preview); ShowParameterEditor(); }
        catch (Exception error) { vm.Message = "模板未应用：" + error.Message + "；当前输入保留。"; }
    }
    async void Load_Click(object s, RoutedEventArgs e)
    {
        if (DataContext is not ParcelViewModel vm || vm.Busy || !vm.IsManagementMode) return;
        if (vm.HasUnconfirmedConfigurationSubmission)
        {
            await vm.RunAsync(vm.InspectLastSaveAsync, UiText.Get("Settings.ReloadConfiguration"));
            if (!vm.CanReloadAfterServiceRestart)
            {
                await ShowSaveOutcomeAsync(Window.GetWindow(this), vm);
                return;
            }
        }
        var afterRestart = vm.CanReloadAfterServiceRestart;
        if (ConfigurationCloseGuard.HasUnsaved(vm, this) && !await ConfigurationCloseGuard.ReviewUnsavedAsync(
            Window.GetWindow(this), 1, afterRestart ? null : vm.SaveIncompleteEditorAsync, UiText.Get("Settings.ReloadConfiguration"))) return;
        await vm.RunAsync(() => vm.LoadCapabilitiesAsync(afterRestart), UiText.Get("Settings.ReloadConfiguration"));
    }
    async void SaveEditor_Click(object s, RoutedEventArgs e) { if (DataContext is ParcelViewModel vm) await vm.RunAsync(vm.SaveIncompleteEditorAsync, "暂存未完成的设置"); }
    async void ContinueEditor_Click(object s, RoutedEventArgs e)
    {
        if (DataContext is not ParcelViewModel vm || vm.Busy || !vm.IsManagementMode) return;
        // Saving here would replace the very draft selected for continuation.
        if (ConfigurationCloseGuard.HasUnsaved(vm, this) && !await ConfigurationCloseGuard.ReviewUnsavedAsync(Window.GetWindow(this), 1, null, "读取暂存的设置")) return;
        await vm.RunAsync(vm.ContinueIncompleteEditorAsync, "继续编辑暂存的设置");
    }
    async void InspectRestore_Click(object s, RoutedEventArgs e) { if (DataContext is ParcelViewModel vm) await vm.RunAsync(vm.InspectRestoreAsync, "读取换机核对信息"); }
    async void ConfirmRestore_Click(object s, RoutedEventArgs e) { if (DataContext is ParcelViewModel vm) await vm.RunAsync(vm.ConfirmRestoreAsync, "确认恢复核对，保持暂停"); }
    async void ValidateFull_Click(object s, RoutedEventArgs e) { if (DataContext is ParcelViewModel vm) await vm.RunAsync(vm.ValidateAdvancedConfigurationAsync, "检查完整配置"); }

    async void ValidateStructured_Click(object s, RoutedEventArgs e) { if (DataContext is ParcelViewModel vm) await vm.RunAsync(vm.ValidateStructuredConfigurationAsync, "检查全部设置（不保存）"); }
    async void Advanced_Click(object s, RoutedEventArgs e) { if (DataContext is ParcelViewModel vm) { await vm.RunAsync(vm.SwitchToAdvancedConfigurationAsync, "显式切换高级JSON编辑"); if (!vm.AdvancedConfigurationReadOnly) ShowTechnicalTool(1); } }
    async void StructuredFromJson_Click(object s, RoutedEventArgs e) { if (DataContext is ParcelViewModel vm) { await vm.RunAsync(vm.LoadStructuredFromJsonAsync, "将当前高级JSON加载到表单"); if (vm.CanEditFormConfiguration) ShowParameterEditor(); } }
    async void AddInstance_Click(object s, RoutedEventArgs e) { if (DataContext is ParcelViewModel vm) await vm.RunAsync(vm.AddCapabilityInstanceAsync, "新增未绑定能力实例"); }
    async void RemoveInstance_Click(object s, RoutedEventArgs e) { if (DataContext is ParcelViewModel vm) await vm.RunAsync(() => vm.RemoveCapabilityInstanceAsync(Instances.SelectedItem as CapabilityDraft), "移除所选未绑定实例"); }
    async void Uninstall_Click(object s, RoutedEventArgs e) { if (DataContext is ParcelViewModel vm) await vm.RunAsync(vm.UninstallSelectedPackageAsync, "安全卸载所选精确包"); }
    async void RecoverInstall_Click(object s, RoutedEventArgs e) { if (DataContext is ParcelViewModel vm) await vm.RunAsync(vm.RecoverOriginalInstallationAsync, "恢复原安装操作"); }
    async void Manage_Click(object s, RoutedEventArgs e) { if (DataContext is ParcelViewModel vm) await vm.RunAsync(vm.ManageExtensionAsync); }
    async void Archive_Click(object s, RoutedEventArgs e) { if (DataContext is ParcelViewModel vm) await vm.RunAsync(vm.ArchiveHistoryAsync, "归档已处理完的作业"); }
    async void Identity_Click(object s, RoutedEventArgs e) { if (DataContext is ParcelViewModel vm) await vm.RunAsync(vm.AcknowledgeIdentityAsync, "确认已处理作业冲突"); }
    async void Receipts_Click(object s, RoutedEventArgs e) { if (DataContext is ParcelViewModel vm) await vm.RunAsync(vm.LoadReceiptResponsibilitiesAsync, "读取所选作业的接收记录"); }
    async void Inputs_Click(object s, RoutedEventArgs e) { if (DataContext is ParcelViewModel vm) await vm.RunAsync(vm.LoadIngressResponsibilitiesAsync, "读取未处理的扫码"); }
    async void InspectInput_Click(object s, RoutedEventArgs e) { if (DataContext is ParcelViewModel vm) await vm.RunAsync(vm.InspectIngressAsync, "记录核对结果"); }
    async void ReceiptQuery_Click(object s, RoutedEventArgs e) { if (DataContext is ParcelViewModel vm) await vm.RunAsync(vm.ReconcileReceiptAsync, "查询未返回结果的请求"); }

    async void Reconnect_Click(object s, RoutedEventArgs e) { if (DataContext is ParcelViewModel vm) await vm.RunAsync(vm.ReconnectAsync, "手动重连"); }
    async void Overload_Click(object s, RoutedEventArgs e) { if (DataContext is ParcelViewModel vm) await vm.RunAsync(() => vm.CommandAsync("AcknowledgeOverload"), "确认已检查积压的包裹"); }
    async void Backup_Click(object s, RoutedEventArgs e) { if (DataContext is ParcelViewModel vm) await vm.RunAsync(CompleteBackupAsync ?? vm.BackupAsync, "创建完整备份"); }

    async void Install_Click(object s, RoutedEventArgs e) { if (DataContext is ParcelViewModel vm) await vm.RunAsync(vm.InstallAsync, "验证签名并安装"); }
    async void Upload_Click(object s, RoutedEventArgs e) { if (DataContext is ParcelViewModel vm) await vm.RunAsync(vm.ContinueUploadAsync, "继续未尝试附加上传"); }
    async void Abandon_Click(object s, RoutedEventArgs e) { if (DataContext is ParcelViewModel vm) await vm.RunAsync(vm.AbandonAsync, "取消未发送的请求"); }
    void Reader_Changed(object sender, SelectionChangedEventArgs e) => SelectReader((ReaderInstances.SelectedItem as ReaderConfigurationDraft)?.Capability);
    void Instance_Changed(object sender, SelectionChangedEventArgs e) => SelectInstance(Instances.SelectedItem as CapabilityDraft);
    void SelectReader(CapabilityDraft? draft) => SelectDraft(ref selectedReader, draft, ReaderParameterForm);
    void SelectInstance(CapabilityDraft? draft) => SelectDraft(ref selectedInstance, draft, ParameterForm);
    void SelectDraft(ref CapabilityDraft? selected, CapabilityDraft? draft, StackPanel form)
    {
        if (ReferenceEquals(selected, draft)) return;
        if (selected is not null) selected.PropertyChanged -= ProviderChanged;
        selected = draft;
        if (selected is not null) selected.PropertyChanged += ProviderChanged;
        RenderParameters(selected, form);
    }
    void ProviderChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(CapabilityDraft.Provider)) return;
        if (ReferenceEquals(sender, selectedReader)) RenderParameters(selectedReader, ReaderParameterForm);
        if (ReferenceEquals(sender, selectedInstance)) RenderParameters(selectedInstance, ParameterForm);
    }
    void RenderParameters(CapabilityDraft? selected, StackPanel? form)
    {
        if (form is null) return;
        form.Children.Clear();
        if (selected is null) return;
        form.Children.Add(new TextBlock { Text = selected.ProviderIdentity, TextWrapping = TextWrapping.Wrap });
        var edit = new Button { Content = "前往此对象的统一参数", MinHeight = 44, HorizontalAlignment = HorizontalAlignment.Left };
        edit.Click += (_, _) => NavigateToParameter(selected.InstanceId + "/Provider");
        form.Children.Add(edit);
    }
}
