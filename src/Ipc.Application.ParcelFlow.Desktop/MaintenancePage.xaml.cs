using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using System.IO;
using Ipc.Application.Contracts;
using Ipc.Platform;
using Ipc.Presentation.Wpf;
namespace Ipc.Application.ParcelFlow.Desktop;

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
        set { MainParameterEditor.Audience = value; AdvancedToggle.Visibility = value == SmParameterAudience.Technical ? Visibility.Visible : Visibility.Collapsed; }
    }
    public event EventHandler? DisplayPreferencesRequested;
    public event EventHandler<ParameterDiagnosticTarget>? DiagnosticsRequested;
    public Func<string, FrameworkElement>? CameraPreviewFactory { get => MainParameterEditor.CameraPreviewFactory; set => MainParameterEditor.CameraPreviewFactory = value; }
    FrameworkElement? stationForms;

    public void SetStationSettingsLayout(StackPanel? footer, FrameworkElement? forms = null,
        StackPanel? summary = null, StackPanel? station = null, StackPanel? left = null, StackPanel? right = null,
        ContentControl? toast = null)
    {
        stationForms = forms;
        MainParameterEditor.SetInlineStation(summary, station, left, right);
        ConfigurationFooter.Visibility = footer is null ? Visibility.Visible : Visibility.Collapsed;
        foreach (var action in new[] { DiscardChanges, ViewChanges, ReloadChanges, SaveChanges })
        {
            if (action.Parent is Panel current) current.Children.Remove(action);
            (footer ?? ConfigurationActions).Children.Add(action);
        }
        if (StationTemplateToast.Parent is Panel parent) parent.Children.Remove(StationTemplateToast);
        else if (StationTemplateToast.Parent is ContentControl previous) previous.Content = null;
        if (toast is null) MaintenanceScope.Children.Add(StationTemplateToast);
        else toast.Content = StationTemplateToast;
    }
    public MaintenancePage()
    {
        InitializeComponent();
        AdvancedToggle.Visibility = Visibility.Collapsed;
        MainParameterEditor.PageValidationFailed += (_, _) => { if (DataContext is ParcelViewModel vm) vm.Message = UiText.Get("Param.FixHighlighted"); };
        MainParameterEditor.DisplayPreferencesRequested += (_, _) => DisplayPreferencesRequested?.Invoke(this, EventArgs.Empty);
        MainParameterEditor.DiagnosticsRequested += (_, target) =>
        {
            if (DiagnosticsRequested is not null) DiagnosticsRequested.Invoke(this, target);
            else if (DataContext is ParcelViewModel vm) vm.Message = target.Label + "\n" + vm.ParameterRuntimeSummary(target);
        };
    }
    void SaveChanges_Click(object sender, RoutedEventArgs e) => UiAsyncGuard.Run(() => SaveSettingsAsync(Window.GetWindow((DependencyObject)sender)), ReportUnhandledAction);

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
        if (DataContext is not ParcelViewModel vm || !ConfigurationCloseGuard.HasUnsaved(vm, stationForms ?? this) && !vm.HasUnconfirmedConfigurationSubmission)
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
            ConfigurationCloseGuard.CommitAndFindInvalid(stationForms ?? this, enabledOnly: true) is { } invalid)
        {
            vm.Message = UiText.Get("Param.FixHighlighted");
            FocusInvalidEditor(invalid);
            return false;
        }

        await vm.RunAsync(vm.SaveEditedConfigurationAsync, UiText.Get("Param.SaveApply"));
        if (vm.CanEditFormConfiguration && vm.ParameterEditor?.Issues.Count > 0)
        {
            MainParameterEditor.ShowReview();
            MainParameterEditor.FocusFirstErrorAction();
            var summary = UiText.Format("Settings.CheckFailedReason", MainParameterEditor.FirstIssueReason);
            vm.SetConfigurationCheckSummary(summary);
            vm.Message = summary;
            return false;
        }
        if (businessChanges) await ShowSaveOutcomeAsync(owner, vm);
        else if (!vm.HasUnsavedDisplayPreferences && !vm.HasPreferenceSaveFailure && !vm.HasUnconfirmedConfigurationSubmission)
        {
            if (stationForms is not null) vm.Message = "";
            StationTemplateToast.Show(UiText.Get("Settings.LocalPreferencesApplied"));
        }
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
            if (parent is Expander details) details.IsExpanded = true;
        }
        (stationForms ?? this).UpdateLayout(); editor.BringIntoView(); editor.Focus();
    }
    public bool NavigateToParameter(string path) => MainParameterEditor.NavigateTo(path);

    void ReviewChanges_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not ParcelViewModel vm || vm.Busy || !vm.IsManagementMode) return;
        try { ConfigurationSaveReviewWindow.ShowChanges(Window.GetWindow((DependencyObject)sender), vm.GetConfigurationChangeItems(), vm.DraftRevisionState); }
        catch (Exception error)
        {
            System.Diagnostics.Trace.TraceError("Settings preview: {0}", DiagnosticText.Protect(error.ToString()));
            vm.Message = UiText.Get("Param.InvalidChanges");
            if (vm.CanEditFormConfiguration && vm.ParameterEditor is { } model) { model.ValidateFields(); MainParameterEditor.FocusFirstIssue(); }
        }
    }
    void ImportStationTemplate_Click(object sender, RoutedEventArgs args) => UiAsyncGuard.Run(() => TransferStationTemplateAsync(export: false), ReportUnhandledAction);
    void ExportStationTemplate_Click(object sender, RoutedEventArgs args) => UiAsyncGuard.Run(() => TransferStationTemplateAsync(export: true), ReportUnhandledAction);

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

    void Load_Click(object s, RoutedEventArgs e)
    => UiAsyncGuard.Run(async () =>
    {
        if (DataContext is not ParcelViewModel vm || vm.Busy || !vm.IsManagementMode) return;
        if (vm.HasUnconfirmedConfigurationSubmission)
        {
            await vm.RunAsync(vm.InspectLastSaveAsync, UiText.Get("Settings.ReloadConfiguration"));
            if (!vm.CanReloadAfterServiceRestart)
            {
                await ShowSaveOutcomeAsync(Window.GetWindow((DependencyObject)s), vm);
                return;
            }
        }
        var afterRestart = vm.CanReloadAfterServiceRestart;
        if (ConfigurationCloseGuard.HasUnsaved(vm, stationForms ?? this) && !ConfigurationCloseGuard.ConfirmDiscard(Window.GetWindow((DependencyObject)s), 1)) return;
        await vm.RunAsync(() => vm.LoadCapabilitiesAsync(afterRestart), UiText.Get("Settings.ReloadConfiguration"));
    }, ReportUnhandledAction);
    void Reconnect_Click(object sender, RoutedEventArgs e)
    => UiAsyncGuard.Run(async () =>
    {
        if (DataContext is ParcelViewModel vm) await vm.RunAsync(vm.ReconnectAsync, UiText.Get("Settings.ReconnectAll"));
    }, ReportUnhandledAction);

    void ReportUnhandledAction(Exception error)
    {
        if (IsLoaded && DataContext is ParcelViewModel vm) vm.Message = UiText.Get("Ops.ActionFailed");
    }
}
