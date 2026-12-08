using System.IO;
using Ipc.Presentation.Wpf;
using System.ComponentModel;
using System.Windows;
using Ipc.Application.Contracts;
using Ipc.Application.ParcelFlow.Desktop;
using Ipc.Platform;

namespace Ipc.Application.Sportmaster.Desktop;

// Owns a view and a temporary grant only. The station keeps its one complete
// draft/page so invalid text and unconfirmed save identities survive this window.
public partial class StationSettingsWindow : Window
{
    readonly SupplyStationViewModel model;
    readonly MaintenancePage editor;
    readonly IWorkstationAdministration authority;
    readonly ManagementEditRenewal renewal;
    sealed record DisplayField(string Label, string Value, string AutomationId);
    string? session, cameraCodePosition;
    bool authenticating, editReady, closing, closeReady;
    public StationSettingsWindow(SupplyStationViewModel model, MaintenancePage editor)
    {
        InitializeComponent(); UiTypography.Apply(this);
        SetResourceReference(TitleProperty, InstallationIdentity.IsTest ? "Window.SettingsTest" : "Settings.StationTitle");
        this.model = model; this.editor = editor; authority = (IWorkstationAdministration)model.Application;
        renewal = new(model, authority, () => IsVisible && !closing && OwnsEditGrant);
        renewal.Observe(StationEditor);
        renewal.Observe(LeftCameraEditor);
        renewal.Observe(RightCameraEditor);
        renewal.Observe(EditActions);
        PreferenceLanguage.ItemsSource = WorkstationLocalizationManager.Languages;
        PreferenceWindowed.Tag = PresentationPreferences.WindowOpeningMode.Window;
        PreferenceFullScreen.Tag = PresentationPreferences.WindowOpeningMode.FullScreen;
        DataContext = model;
        editor.SetStationSettingsLayout(EditActions, EffectiveSettingsCards, FieldErrors, StationEditor,
            LeftCameraEditor, RightCameraEditor, BusinessToastHost);
        InitializeLocalPreferences();
        Width = Math.Min(Width, SystemParameters.WorkArea.Width); Height = Math.Min(Height, SystemParameters.WorkArea.Height);
        model.PropertyChanged += Changed;
        Loaded += (_, _) => UpdateState();
        Closing += ClosingSettings;
        Closed += (_, _) =>
        {
            model.PropertyChanged -= Changed;
            editor.SetStationSettingsLayout(null);
            if (model.OwnedManagementSession == session) model.OwnedManagementSession = null;
        };
    }
    void Changed(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is null or nameof(model.Snapshot) or nameof(model.IsManagementMode) or nameof(model.ManagementStatus) or nameof(model.Fresh))
            UpdateState();
    }
    static string OperationsExecutable => Path.Combine(AppContext.BaseDirectory, InstallationIdentity.DesktopExecutable);

    void OpenOperations_Click(object sender, RoutedEventArgs e)
    {
        if (!OwnsEditGrant) return;
        var executable = OperationsExecutable;
        if (!File.Exists(executable))
        {
            model.Message = UiText.Get("Settings.OperationsUnavailable");
            UpdateState();
            return;
        }
        try
        {
            OrdinaryRuntimeProcess.LaunchForCurrentUser(executable, [InstallationIdentity.OperationsArgument], AppContext.BaseDirectory);
            model.Message = "";
        }
        catch (Exception error) when (error is IOException or Win32Exception or UnauthorizedAccessException)
        {
            model.Message = UiText.Format("Settings.OperationsLaunchFailed", error.Message);
        }
    }

    bool OwnsEditGrant => editReady && session is not null && model.IsManagementMode && model.ManagementStatus.SessionId == session;

    void UpdateState()
    {
        var granted = OwnsEditGrant;
        StationEditor.Visibility = LeftCameraEditor.Visibility = RightCameraEditor.Visibility = FieldErrors.Visibility =
            granted ? Visibility.Visible : Visibility.Collapsed;
        StationFields.Visibility = LeftCameraFields.Visibility = RightCameraFields.Visibility =
            granted ? Visibility.Collapsed : Visibility.Visible;
        EditSettings.Visibility = granted ? Visibility.Collapsed : Visibility.Visible;
        RenewAuthorization.Visibility = granted ? Visibility.Visible : Visibility.Collapsed;
        OpenOperations.Visibility = granted && File.Exists(OperationsExecutable) ? Visibility.Visible : Visibility.Collapsed;
        EditActions.Visibility = SettingsDraft.Visibility = granted ? Visibility.Visible : Visibility.Collapsed;
        ReturnToWorkstation.Content = granted ? UiText.Get("Settings.DisplayWork") : UiText.Get("Settings.ReturnWork");
        ReturnToWorkstation.ToolTip = granted ? UiText.Get("Settings.HideDraft") : UiText.Get("Settings.HideAndReturn");
        CloseSettings.Content = granted ? UiText.Get("Settings.CloseEdit") : UiText.Get("Common.Close");
        CloseSettings.ToolTip = granted ? UiText.Get("Settings.CloseEndGrant") : UiText.Get("Settings.CloseWindow");
        AuthorizationText.Text = granted ? UiText.Format("Settings.GrantUntil", model.ManagementStatus.ExpiresAt?.ToLocalTime().ToString("HH:mm")) :
            session is null ? UiText.Get("Settings.BusinessReadOnly") : UiText.Get("Ops.AuthorizationPending");
        AuthorizationText.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty,
            granted && model.ManagementStatus.ExpiresAt - DateTimeOffset.UtcNow < TimeSpan.FromMinutes(5) ? "OperatorWarning" : "Muted");
        EffectiveSettingsCards.Visibility = model.Fresh && model.Snapshot is not null ? Visibility.Visible : Visibility.Collapsed;
        if (!model.Fresh || model.Snapshot is not { } snapshot)
        {
            ReadOnlySettings.Text = UiText.Get("Settings.AwaitEffective");
            return;
        }

        var configuration = snapshot.Configuration.Effective;
        var rcs = configuration.Wcs;
        var host = rcs is not null && Uri.TryCreate(rcs.Target, UriKind.Absolute, out var uri)
            ? new UriBuilder(uri.Scheme, uri.Host, uri.Port).Uri.GetLeftPart(UriPartial.Authority) : UiText.Get("Common.ConfigurePending");
        var revision = snapshot.Configuration.Revision.ToString();
        ReadOnlySettings.Text = snapshot.HasPendingConfiguration == true
            ? UiText.Format("Settings.PendingRevision", revision)
            : UiText.Format("Settings.EffectiveRevision", revision);
        UpdateFields(StationFields,
        [
            new("本站", configuration.StationId, "StationSettings.StationId"),
            new("供包台编号", string.IsNullOrWhiteSpace(configuration.StationCode) ? UiText.Get("Common.ConfigurePending") : configuration.StationCode, "StationSettings.StationCode"),
            new("RCS 主机", host, "StationSettings.RcsHost"),
            new("仓 ID", rcs?.Parameters.GetValueOrDefault("zone-id") ?? UiText.Get("Settings.NotSavedSeparately"), "StationSettings.Zone"),
            new("生产线 ID", rcs?.Parameters.GetValueOrDefault("project-id") ?? UiText.Get("Settings.NotSavedSeparately"), "StationSettings.Project")
        ]);
        UpdateFields(LeftCameraFields, CameraFields("left"));
        UpdateFields(RightCameraFields, CameraFields("right"));

        DisplayField[] CameraFields(string position)
        {
            var topology = configuration.Topology;
            var lane = topology?.Positions.SingleOrDefault(p => p.Id == position);
            var reader = lane is null ? null : topology!.Readers.Single(r => r.DeviceId == lane.ReaderDeviceId);
            var prefix = "StationSettings.Camera." + position;
            return
            [
                new("IP", reader?.Parameters?.GetValueOrDefault("device.ip") is { Length: > 0 } ip ? ip : UiText.Get("Common.NotConfigured"), prefix + ".Ip"),
                new("物理序列号", reader?.Parameters?.GetValueOrDefault("device.serial") is { Length: > 0 } serial ? serial : UiText.Get("Common.NotConfigured"), prefix + ".Serial"),
                new("RCS 相机编码", rcs?.Parameters.GetValueOrDefault(position + "-bcr-code") is { Length: > 0 } code ? code : UiText.Get("Settings.LaneDisabled"), prefix + ".Code")
            ];
        }
    }
    static void UpdateFields(System.Windows.Controls.ItemsControl target, DisplayField[] fields)
    {
        fields = fields.Select(field => field with { Label = UiText.Authored(field.Label) }).ToArray();
        if (target.ItemsSource is not DisplayField[] current || !current.SequenceEqual(fields))
            target.ItemsSource = fields;
    }
    void InitializeLocalPreferences()
    {
        var draft = model.SmPreferences;
        foreach (var (field, path) in new (FrameworkElement, string)[]
        {
            (PreferenceLanguage, nameof(draft.Language)), (PreferenceTheme, nameof(draft.ThemeId)),
            (PreferenceWindowMode, "WindowOpeningMode"), (PreferencePace, nameof(draft.ShowPace)),
            (PreferenceVolume, nameof(draft.CueVolume)), (MutePreference, nameof(draft.CueVolume)),
            (PreferenceAutoStart, nameof(draft.AutoStart))
        })
        {
            if (draft.CanEdit(path)) continue;
            field.IsEnabled = false;
            field.ToolTip = draft.ReadFailure(path);
            System.Windows.Controls.ToolTipService.SetShowOnDisabled(field, true);
        }
    }

    void MutePreference_Click(object sender, RoutedEventArgs e) => model.SmPreferences.CueVolume = 0;

    void ApplyPreferences_Click(object sender, RoutedEventArgs e)
    => UiAsyncGuard.Run(async () =>
    {
        if (model.Busy || !model.SmPreferences.HasChanges) return;
        await model.RunAsync(model.SaveSmPreferencesAsync, UiText.Get("Settings.ApplyPreferences"));
        if (!model.SmPreferences.HasChanges && !model.HasPreferenceSaveFailure)
            ToastHost.Show(UiText.Get("Settings.LocalPreferencesApplied"));
    }, ReportUnhandledAction);
    void Renew_Click(object sender, RoutedEventArgs e) =>
        UiAsyncGuard.Run(() => model.RunAsync(renewal.RenewAsync, UiText.Get("Ops.RenewAccess")), ReportUnhandledAction);

    void Edit_Click(object sender, RoutedEventArgs e)
    => UiAsyncGuard.Run(async () =>
    {
        if (authenticating || closing) return;
        authenticating = true; EditSettings.IsEnabled = false;
        try
        {
            var password = new ManagementModeWindow(authority, UiText.Get("Settings.Edit"), bindSession: true) { Owner = this };
            password.ShowDialog();
            // A grant may exist even when its follow-up observation failed and
            // the password window was canceled. Retain its identity for exit.
            if (password.EnteredSessionId is { Length: > 0 } grantedId) { session = grantedId; model.OwnedManagementSession = grantedId; }
            if (!password.Entered) return;
            await model.RefreshManagementModeAsync();
            if (!model.IsManagementMode || password.EnteredSessionId is not { Length: > 0 } id || model.ManagementStatus.SessionId != id)
                throw new UnauthorizedAccessException(UiText.Get("Settings.GrantRecheck"));
            session = id;
            await model.RunAsync(model.EnsureMaintenanceLoadedAsync, UiText.Get("Settings.LoadDraft"));
            if (!model.HasLoadedConfiguration) throw new InvalidOperationException(UiText.Get("Settings.LoadFailed"));
            editReady = true; UpdateState();
            FocusCameraCode();
        }
        catch (Exception error) { model.Message = ChineseInterfaceText.ParameterMessage(error.Message, UiText.Get("Settings.EditNotOpened")); }
        finally { authenticating = false; EditSettings.IsEnabled = true; }
    }, ReportUnhandledAction);
    void ClosingSettings(object? sender, CancelEventArgs e)
    => UiAsyncGuard.Run(async () =>
    {
        if (closeReady) return;
        e.Cancel = true; if (closing || authenticating) return;
        closing = true; IsEnabled = false;
        try
        {
            await System.Windows.Threading.Dispatcher.Yield();
            await CloseAfterDrainAsync();
        }
        catch (Exception error) { model.Message = UiText.Get("Settings.CloseIncomplete") + ChineseInterfaceText.ParameterMessage(error.Message, UiText.Get("Settings.CloseRetry")); }
        finally { closing = false; IsEnabled = true; }
    }, ReportUnhandledAction);
    internal async Task CloseForOwnerStopAsync()
    {
        if (closing || authenticating) throw new InvalidOperationException(UiText.Get("Settings.CloseWait"));
        closing = true; IsEnabled = false;
        try
        {
            await CloseAfterDrainAsync();
            if (!closeReady) throw new OperationCanceledException(UiText.Get("Ops.EditsRetained"));
        }
        finally { closing = false; IsEnabled = true; }
    }
    async Task CloseAfterDrainAsync()
    {
        var dialogOwner = IsVisible ? this : Owner ?? this;
        if (!await editor.ConfirmCloseWithEditsAsync(dialogOwner)) return;
        await model.DrainAsync().WaitAsync(TimeSpan.FromSeconds(5));
        if (session is not null) await model.ServiceAsync(() => authority.ExitManagementModeAsync(session));
        await model.RefreshManagementModeAsync();
        closeReady = true; Close();
    }
    internal void ShowCameraCode(string position)
    {
        cameraCodePosition = position;
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, new Action(FocusCameraCode));
    }
    void FocusCameraCode()
    {
        if (cameraCodePosition is not { } position || !IsVisible || closing || closeReady) return;
        if (!OwnsEditGrant || !model.Fresh || !model.CanEditFormConfiguration)
        {
            EditSettings.Focus();
            return;
        }
        var rcs = model.ParameterEditor?.Components.SingleOrDefault(ParameterOwnership.IsRcs);
        if (rcs is not null && editor.NavigateToParameter(rcs.InstanceId + "/" + position + "-bcr-code"))
            cameraCodePosition = null;
    }
    void FaultGuide_Click(object sender, RoutedEventArgs e) => FaultQuickReferenceWindow.Open(this);

    void Close_Click(object sender, RoutedEventArgs e) => Close();
    void Return_Click(object sender, RoutedEventArgs e) => (Owner as SupplyStationWindow)?.ReturnToWorkstation();

    void ReportUnhandledAction(Exception error)
    {
        if (IsLoaded) model.Message = UiText.Get("Ops.ActionFailed");
    }
}
