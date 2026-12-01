using System.ComponentModel;
using Ipc.Presentation.Wpf;
using System.Windows;
using System.IO;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Threading;
using System.Windows.Media;
using Ipc.Application.Contracts;
using Ipc.Application.ParcelFlow.Desktop;
using Ipc.Platform;
using Microsoft.Win32;

namespace Ipc.Application.Sportmaster.Desktop;

// Presentation over the remote Application contract. No Assembly, runtime,
// driver, HTTP sender or business repository belongs to this component.
public sealed partial class OperationsWorkspaceControl : UserControl
{
    readonly SupplyStationViewModel model;
    readonly IWorkstationAdministration authority;
    readonly Func<Task> connect, offline;
    readonly Func<bool> connected;
    readonly ContentControl page = new();
    readonly Border authorizationGuide;
    readonly TextBlock guideHeading = Text("");
    readonly MaintenancePage parameters = new()
    {
        Audience = SmParameterAudience.Technical,
        BuildDefaultWorkstationPage = Presentation.BuildDefaultWorkstationPage
    };
    readonly TextBlock status = new() { TextTrimming = TextTrimming.CharacterEllipsis };
    readonly Border statusPill = new();
    static readonly Geometry LockedIcon = (Geometry)Geometry.Parse("M 3,7 L 13,7 13,14 3,14 Z M 5,7 V 5 A 3,3 0 1 1 11,5 V 7").GetAsFrozen();
    static readonly Geometry UnlockedIcon = (Geometry)Geometry.Parse("M 3,7 L 13,7 13,14 3,14 Z M 5,7 V 5 A 3,3 0 0 1 11,4").GetAsFrozen();
    readonly TextBlock authorizationNotice = Text("");
    readonly TextBox message = new() { MaxHeight = 72, Margin = new(0, 4, 0, 4) };
    readonly TextBox technicalFailure = new() { IsReadOnly = true, TextWrapping = TextWrapping.Wrap, MaxHeight = 140, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    readonly Button enterDebug = new() { Content = UiText.Get("Ops.EnterDebug"), MinHeight = 44 };
    readonly Button leaveDebug = new() { Content = UiText.Get("Ops.LeaveDebug"), MinHeight = 44, Visibility = Visibility.Collapsed };
    readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(1) };
    string window = Wire.Id();
    readonly DockPanel device = new();
    readonly Button evidenceViewToggle = new() { Content = UiText.Get("Debug.Records"), Visibility = Visibility.Collapsed };
    readonly TextBlock deviceHeading = Text(UiText.Get("Ops.BrowseDiagnostics"));
    readonly ContentControl deviceView = new();
    readonly Button deviceViewToggle = new() { Content = UiText.Get("Ops.ConnectionDiagnostics"), MinHeight = 44 };
    readonly List<Button> actionButtons = [];
    readonly ContentControl diagnostic = new(), debugHost = new();
    StationDebugControl? debug;
    SoftwareLogControl? logs;
    FrameworkElement? maintenance;
    string? pendingBackup, latestBackupDirectory;
    Button? backupAction, resumeAction, recoverLeft, recoverRight, recoverRestore;
    Border? activeExceptions;
    readonly TextBox backupOutcome = new() { MaxHeight = 120 };
    CancellationTokenSource? diagnosticExport;
    string authorizationLabelKey = "Ops.ReadOnly";
    string authorizationDetailKey = "Ops.VerifyForActions";
    string? authorizationExpiry;
    string selected = "parameters";
    string? grant;
    bool polling, closing, workspace, acting;
    Task refresh = Task.CompletedTask;
    public event EventHandler<string>? NavigationRequested;
    public FrameworkElement AuthorizationStatus => statusPill;
    public Button AuthorizationAction { get; }
    public FrameworkElement AuthorizationDetails { get; }
    public FrameworkElement TechnicalFailure => technicalFailure;
    public event EventHandler? AuthorizationOptionsRequested;
    public event EventHandler? AuthorizationOptionsClosed;
    readonly TextBlock guideDescription = Text("");
    public FrameworkElement Feedback => message;

    public OperationsWorkspaceControl(IParcelApplication application, Func<Task> connect, Func<bool> connected, Func<Task> offline)
    {
        model = new(application) { ParameterAudience = SmParameterAudience.Technical, RequireOwnedManagementSession = true }; authority = (IWorkstationAdministration)application;
        this.connect = connect; this.connected = connected; this.offline = offline;
        DataContext = model; parameters.DataContext = model;
        var renewal = new ManagementEditRenewal(model, authority, () => IsVisible && !closing && HasConfirmedGrant);
        renewal.Observe(parameters);
        renewal.Observe(debugHost);
        model.PropertyChanged += (_, change) =>
        {
            if ((change.PropertyName is nameof(model.IsManagementMode) or nameof(model.Fresh)) && (!model.IsManagementMode || !model.Fresh)) Lock();
        };
        Resources.MergedDictionaries.Add(new() { Source = new Uri("/Ipc.Application.ParcelFlow.Desktop;component/ParameterSettingsTheme.xaml", UriKind.Relative) });
        Resources.MergedDictionaries.Add(new() { Source = new Uri("/Ipc.Application.Sportmaster.Desktop;component/OperationsWorkspaceTheme.xaml", UriKind.Relative) });
        statusPill.Child = status;
        AutomationProperties.SetAutomationId(status, "Operations.AuthorizationStatus");
        AutomationProperties.SetAutomationId(message, "Operations.ActionFeedback");
        AutomationProperties.SetAutomationId(enterDebug, "Operations.EnterDebug");
        AutomationProperties.SetAutomationId(leaveDebug, "Operations.ExitDebug");
        AutomationProperties.SetAutomationId(deviceViewToggle, "Operations.DeviceView");
        AutomationProperties.SetAutomationId(evidenceViewToggle, "Operations.DebugRecords");
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        SetAuthorizationStatus("Ops.ReadOnly", "Ops.VerifyForActions");
        AuthorizationAction = Action("Authorize", UiText.Get("Ops.VerifyPassword"), async () =>
        {
            if (HasConfirmedGrant) AuthorizationOptionsRequested?.Invoke(this, EventArgs.Empty);
            else await Authenticate();
        });
        AuthorizationAction.ContentTemplate = (DataTemplate)Resources["OperationsAuthorizationLabel"];
        AuthorizationAction.Margin = new(0);
        AuthorizationAction.MinWidth = 132;
        AuthorizationAction.Padding = new(16, 0, 16, 0);
        UpdateAuthorizationAction(authorized: false);
        var authorizePage = Action("AuthorizePage", UiText.Get("Ops.VerifyPassword"), Authenticate);
        WorkstationLocalizationManager.Bind(authorizePage, ContentControl.ContentProperty, "Ops.VerifyPassword");
        authorizePage.HorizontalAlignment = HorizontalAlignment.Left;
        authorizePage.Margin = new(0, 10, 0, 0);
        authorizePage.SetResourceReference(StyleProperty, "Primary");
        guideHeading.FontSize = UiTypography.Position;
        guideHeading.FontWeight = UiTypography.Emphasis;
        var guide = new StackPanel();
        guide.Children.Add(guideHeading);
        guide.Children.Add(guideDescription);
        guide.Children.Add(authorizePage);
        authorizationGuide = new Border { Child = guide, Padding = new(24), Margin = new(0, 20, 0, 0), MaxWidth = 560,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Top };
        authorizationGuide.SetResourceReference(StyleProperty, "WorkstationCard");
        PropertyChangedEventManager.AddHandler(UiText.Current, OnLanguageChanged, "Item[]");

        var details = new StackPanel();
        details.Children.Add(authorizationNotice);
        var actions = new WrapPanel();
        details.Children.Add(actions);
        var renew = Action("RenewAuthorization", UiText.Get("Ops.RenewAccess"), renewal.RenewAsync);
        renew.SetResourceReference(ContentControl.ContentProperty, "Ops.RenewAccess");
        actions.Children.Add(renew);
        actions.Children.Add(Action("ManagePassword", UiText.Get("Ops.ManagePassword"), async () =>
        {
            var dialog = new ManagementModeWindow(authority, bindSession: true) { Owner = Window.GetWindow(this) };
            dialog.ShowDialog();
            if (dialog.EnteredSessionId is { } entered) { grant = entered; model.OwnedManagementSession = entered; }
            await model.RefreshManagementModeAsync();
        }));
        AutomationProperties.SetAutomationId(technicalFailure, "Operations.Failure");
        AuthorizationDetails = details;

        var noticeStyle = new Style(typeof(TextBox), (Style)FindResource("OperatorCopyableNotice"));
        var emptyNotice = new Trigger { Property = TextBox.TextProperty, Value = "" };
        emptyNotice.Setters.Add(new Setter(VisibilityProperty, Visibility.Collapsed));
        noticeStyle.Triggers.Add(emptyNotice);
        message.Style = backupOutcome.Style = technicalFailure.Style = noticeStyle;
        AutomationProperties.SetLiveSetting(message, AutomationLiveSetting.Polite);
        message.SetBinding(TextBox.TextProperty, new Binding(nameof(model.Message)) { Source = model, Mode = BindingMode.OneWay });
        Content = page;
        var debugActions = new WrapPanel();
        debugActions.Children.Add(enterDebug);
        debugActions.Children.Add(leaveDebug);
        debugActions.Children.Add(deviceViewToggle);
        debugActions.Children.Add(evidenceViewToggle);
        evidenceViewToggle.Click += (_, _) => evidenceViewToggle.Content = debug?.ToggleEvidence() == true ? UiText.Get("Debug.BackToScan") : UiText.Get("Debug.Records");
        WorkstationLocalizationManager.Bind(enterDebug, ContentControl.ContentProperty, "Ops.EnterDebug");
        WorkstationLocalizationManager.Bind(leaveDebug, ContentControl.ContentProperty, "Ops.LeaveDebug");
        enterDebug.SetResourceReference(StyleProperty, "OperationsDebugAction");
        var debugBar = new DockPanel();
        DockPanel.SetDock(debugActions, Dock.Right);
        debugBar.Children.Add(debugActions);
        deviceHeading.FontSize = UiTypography.Group;
        deviceHeading.FontWeight = UiTypography.Emphasis;
        deviceHeading.VerticalAlignment = VerticalAlignment.Center;
        debugBar.Children.Add(deviceHeading);
        var debugToolbar = new Border { Child = debugBar, Padding = new(14, 2, 6, 2) };
        debugToolbar.SetResourceReference(StyleProperty, "WorkstationCard");
        DockPanel.SetDock(debugToolbar, Dock.Top);
        device.Children.Add(debugToolbar);
        deviceViewToggle.Click += (_, _) => { if (ReferenceEquals(deviceView.Content, diagnostic) && HasConfirmedGrant) ShowDebugView(); else ShowDiagnosticsView(); };
        debugHost.Content = Text(UiText.Get("Ops.DebugNotStarted"));
        device.Children.Add(deviceView); ShowDiagnosticsView();
        enterDebug.Click += async (_, _) => await Run(BeginDebug);
        leaveDebug.Click += async (_, _) => await Run(EndDebug);
        parameters.DiagnosticsRequested += (_, _) => Navigate("debug");
        model.RequestRetentionAsync = offline;
        timer.Tick += (_, _) => { if (!polling && !closing) refresh = Refresh(); };
        timer.Start(); ShowPage(selected);
    }

    static TextBlock Text(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap, Margin = new(0,4,0,4) };
    bool HasConfirmedGrant => grant is not null && connected() && model.IsManagementMode &&
        model.ManagementStatus.SessionId == grant;

    void OnLanguageChanged(object? sender, PropertyChangedEventArgs e)
    {
        AuthorizationAction.Content = UiText.Get(HasConfirmedGrant ? "Ops.Permissions" : "Ops.VerifyPassword");
        RenderAuthorizationText();
        model.RefreshLanguage();
        if (ReferenceEquals(deviceView.Content, debugHost))
        {
            deviceHeading.Text = UiText.Get(workspace ? "Ops.ScanDiagnostics" : "Ops.CameraCalibration");
            deviceViewToggle.Content = UiText.Get("Ops.ConnectionDiagnostics");
            evidenceViewToggle.Content = UiText.Get(debug?.IsEvidenceVisible == true ? "Debug.BackToScan" : "Debug.Records");
            debug?.RefreshLanguage();
        }
        else if (ReferenceEquals(deviceView.Content, diagnostic))
        {
            deviceHeading.Text = UiText.Get("Ops.BrowseDiagnostics");
            deviceViewToggle.Content = UiText.Get(workspace ? "Ops.BackToDiagnostics" : "Ops.OpenCameraView");
        }
        if (ReferenceEquals(page.Content, authorizationGuide)) ShowAuthorizationGuide();
    }

    void UpdateAuthorizationAction(bool authorized)
    {
        AuthorizationAction.Content = UiText.Get(authorized ? "Ops.Permissions" : "Ops.VerifyPassword");
        AuthorizationAction.Tag = authorized ? UnlockedIcon : LockedIcon;
        if (authorized) AuthorizationAction.ClearValue(StyleProperty);
        else
        {
            AuthorizationAction.SetResourceReference(StyleProperty, "Primary");
            AuthorizationOptionsClosed?.Invoke(this, EventArgs.Empty);
        }
    }

    void RenderAuthorizationText()
    {
        status.Text = authorizationExpiry is { } expiry
            ? UiText.Format(authorizationLabelKey, expiry)
            : UiText.Get(authorizationLabelKey);
        authorizationNotice.Text = UiText.Get(authorizationDetailKey);
        if (authorizationExpiry is not null && model.ManagementStatus.ExpiresAt is { } end)
        {
            var minutes = Math.Max(0, (int)Math.Ceiling((end - DateTimeOffset.UtcNow).TotalMinutes));
            authorizationNotice.Text = UiText.Format("Management.MinutesLeft", minutes) + "\n" + authorizationNotice.Text;
        }
        statusPill.ToolTip = authorizationNotice.Text;
    }

    void SetAuthorizationStatus(string labelKey, string detailKey, string tone = "Muted", string? expiry = null)
    {
        authorizationLabelKey = labelKey;
        authorizationDetailKey = detailKey;
        authorizationExpiry = expiry;
        RenderAuthorizationText();
        statusPill.SetResourceReference(StyleProperty, tone switch
        {
            "Success" => "StatusPillSuccess",
            "Warning" => "StatusPillWarning",
            _ => "StatusPillNeutral"
        });
    }
    void Navigate(string target) { if (NavigationRequested is { } navigate) navigate(this, target); else ShowPage(target); }
    Button Action(string id, string label, Func<Task> action)
    {
        var button = new Button { Content = label, MinHeight = 44, Margin = new(0,0,8,4) };
        AutomationProperties.SetAutomationId(button, "Operations." + id);
        actionButtons.Add(button);
        button.Click += async (_, _) => await Run(action); return button;
    }
    async Task Run(Func<Task> action, Func<Exception, string>? failureMessage = null)
    {
        if (acting || closing) { model.Message = UiText.Get("Ops.ActionBusy"); return; }
        acting = true;
        foreach (var button in actionButtons) button.IsEnabled = false;
        enterDebug.IsEnabled = leaveDebug.IsEnabled = false;
        try { await action(); }
        catch (Exception error)
        {
            technicalFailure.Text = DiagnosticText.Protect(error.ToString());
            System.Diagnostics.Trace.TraceError("Operations UI action: {0}", technicalFailure.Text);
            model.Message = failureMessage?.Invoke(error) ?? ChineseInterfaceText.ParameterMessage(error.Message, UiText.Get("Ops.ActionFailed"));
        }
        finally
        {
            acting = false;
            foreach (var button in actionButtons) button.IsEnabled = !closing;
            UpdateMaintenanceState();
            enterDebug.IsEnabled = !closing && !workspace && model.Fresh && model.IsManagementMode;
            leaveDebug.IsEnabled = !closing && workspace;
        }
    }
    async Task Authenticate()
    {
        closing = false; timer.Start();
        await connect();
        var password = new ManagementModeWindow(authority, UiText.Get("Ops.WorkspaceName"), bindSession: true) { Owner = Window.GetWindow(this) };
        password.ShowDialog();
        if (password.EnteredSessionId is { } entered) { grant = entered; model.OwnedManagementSession = entered; }
        if (!password.Entered) return;
        await model.RefreshManagementModeAsync();
        if (model.ManagementStatus.SessionId != grant || !model.IsManagementMode) throw new UnauthorizedAccessException(UiText.Get("Ops.AccessUnconfirmed"));
        await model.RefreshDisplayAsync();
        await model.EnsureMaintenanceLoadedAsync();
        await Refresh();
        model.Message = "";
        ShowPage(selected);
    }
    async Task Refresh()
    {
        polling = true;
        try
        {
            if (!connected())
            {
                if (grant is null)
                    SetAuthorizationStatus("Ops.ReadOnly", "Ops.VerifyForActions");
                else
                    SetAuthorizationStatus("Ops.LostControl", "Ops.CheckControl", "Warning");
                Lock(); return;
            }
            await model.RefreshManagementModeAsync();
            if (!HasConfirmedGrant)
            {
                SetAuthorizationStatus("Ops.AuthorizationPending", "Ops.EndedAuthorization", "Warning");
                Lock();
                return;
            }
            await model.RefreshDisplayAsync();
            var actualOwner = await ((IManagementWorkspace)model.Application).ReadManagementWorkspaceOwnerAsync(CancellationToken.None);
            if (workspace && actualOwner != window)
            {
                workspace = false; debug?.Revoke(); debug?.ObserveReleasedWorkspace();
                debugHost.Content = Text(UiText.Get("Ops.DebugReleased"));
            }
            else if (!workspace && actualOwner == window) { workspace = true; ShowDebugView(); }
            UpdateAuthorizationAction(HasConfirmedGrant);
            if (workspace)
                SetAuthorizationStatus("Ops.DebugPaused", "Ops.ConfirmDebugEnd", "Warning");
            else
            {
                var expiry = model.ManagementStatus.ExpiresAt?.ToLocalTime().ToString("HH:mm");
                var expiring = model.ManagementStatus.ExpiresAt - DateTimeOffset.UtcNow < TimeSpan.FromMinutes(5);
                SetAuthorizationStatus(expiry is null ? "Ops.Authorized" : "Ops.GrantExpires",
                    expiring ? "Management.ExpirySoon" : "Ops.ViewEdit", expiring ? "Warning" : "Success", expiry);
            }
            if (ReferenceEquals(page.Content, authorizationGuide)) ShowPage(selected);
            parameters.IsEnabled = model.Fresh;
            if (logs is not null) logs.IsEnabled = model.Fresh;
            diagnostic.IsEnabled = model.Fresh;
            if (diagnostic.Content is OperationsDeviceDiagnostics devices) devices.DebugActive = workspace;
            enterDebug.IsEnabled = !acting && !workspace && model.Fresh;
            leaveDebug.IsEnabled = !acting && workspace;
        }
        catch (Exception error)
        {
            SetAuthorizationStatus("Ops.GrantReview", "Ops.ReadStatusFailure", "Warning");
            technicalFailure.Text = DiagnosticText.Protect(error.ToString());
            Lock();
        }
        finally { polling = false; UpdateMaintenanceState(); }
    }
    void Lock()
    {
        UpdateAuthorizationAction(authorized: false);
        parameters.IsEnabled = false; diagnostic.IsEnabled = false;
        enterDebug.IsEnabled = false;
        logs?.Revoke(); debug?.Revoke();
        if (logs is not null) logs.IsEnabled = false;
    }
    void ShowAuthorizationGuide()
    {
        guideHeading.Text = selected == "debug" ? UiText.Get("Ops.UnlockDebug") : UiText.Get("Ops.UnlockParams");
        guideDescription.Text = selected == "debug"
            ? UiText.Get("Ops.UnlockDebugHelp")
            : UiText.Get("Ops.UnlockParamsHelp");
        page.Content = authorizationGuide;
    }
    public void ShowPage(string target)
    {
        selected = target;
        if (target is ("debug" or "parameters") && !workspace && (!model.IsManagementMode || !connected()))
        {
            ShowAuthorizationGuide();
            return;
        }
        page.Content = target switch
        {
            "parameters" => parameters,
            "debug" => device,
            "logs" => logs ??= CreateLogs(),
            "maintenance" => maintenance ??= Maintenance(),
            _ => throw new ArgumentOutOfRangeException(nameof(target))
        };
        if (target == "debug" && diagnostic.Content is null)
            diagnostic.Content = new OperationsDeviceDiagnostics(model, OpenDiagnosticSettings,
                position => { if (HasConfirmedGrant) { ShowDebugView(); debug?.SelectPosition(position); } else model.Message = UiText.Get("Ops.UnlockFirst"); });
        parameters.IsEnabled = model.IsManagementMode && model.Fresh;
        diagnostic.IsEnabled = model.IsManagementMode && model.Fresh;
        if (diagnostic.Content is OperationsDeviceDiagnostics devices) devices.DebugActive = workspace;
        if (target == "logs" && model.IsManagementMode && model.Fresh) logs?.ResumeAfterCancelledClose();
        enterDebug.IsEnabled = !acting && model.IsManagementMode && model.Fresh && !workspace;
        leaveDebug.IsEnabled = !acting && workspace;
    }
    Task OpenDiagnosticSettings(string? reader, string field) => Run(async () =>
    {
        var originalGrant = grant;
        await model.EnsureMaintenanceLoadedAsync();
        if (closing || !diagnostic.IsVisible) return;
        if (!connected() || !model.Fresh) throw new IOException(UiText.Get("Ops.CheckConnectionRetry"));
        if (!model.IsManagementMode || model.ManagementStatus.SessionId != originalGrant)
            throw new UnauthorizedAccessException(UiText.Get("Ops.AccessChanged"));

        var path = field;
        if (field != "HistoryDays")
        {
            var instance = reader is null
                ? model.Snapshot?.Configuration.Effective.Wcs?.InstanceId ?? model.CapabilityDrafts.FirstOrDefault(ParameterOwnership.IsRcs)?.InstanceId
                : model.ReaderDrafts.SingleOrDefault(r => r.Original.DeviceId == reader)?.Capability.InstanceId;
            path = instance + "/" + field;
        }
        try
        {
            Navigate("parameters");
            parameters.UpdateLayout();
            if (!parameters.NavigateToParameter(path))
                throw new InvalidOperationException(UiText.Get("Ops.NoMatchingSetting"));
        }
        catch
        {
            Navigate("debug");
            throw;
        }
        model.Message = field == "HistoryDays" ? UiText.Get("Ops.DataSettingsOpen") :
            UiText.Get("Ops.AdvancedOpen");
    }, error =>
    {
        if (!connected() || !model.ManagementStatus.Available)
        {
            return UiText.Get("Ops.ParamsDisconnected");
        }
        if (error is UnauthorizedAccessException)
        {
            return UiText.Get("Ops.ParamsExpired");
        }
        var reason = ChineseInterfaceText.ParameterMessage(error.Message, UiText.Get("Ops.SeeEnvironment"));
        return UiText.Get("Ops.ParamsFailed") + " " + reason;
    });

    async Task BeginDebug()
    {
        await model.RequireManagementModeAsync();
        if (MessageBox.Show(Window.GetWindow(this), UiText.Get("Ops.DebugPauseConfirm"), UiText.Get("Ops.ConfirmDebugTitle"),
            MessageBoxButton.OKCancel, MessageBoxImage.Information, MessageBoxResult.Cancel) != MessageBoxResult.OK) return;
        window = Wire.Id();
        var receipt = await ((IManagementWorkspace)model.Application).SetManagementWorkspaceAsync(window, true, CancellationToken.None);
        if (receipt.Status is not ("Paused" or "PausedWithCameraWarning" or "Opened")) throw new InvalidOperationException(receipt.Reason);
        workspace = true;
        ShowDebugView(); await Refresh();
    }
    void ShowDebugView()
    {
        debug ??= new StationDebugControl(model, _ => { Navigate("parameters"); return Task.CompletedTask; }, ShowOperation);
        debug.SetStationDebug(workspace);
        debugHost.Content = debug;
        deviceView.Content = debugHost;
        deviceViewToggle.Content = UiText.Get("Ops.ConnectionDiagnostics");
        evidenceViewToggle.Visibility = workspace ? Visibility.Visible : Visibility.Collapsed;
        deviceHeading.Text = workspace ? UiText.Get("Ops.ScanDiagnostics") : UiText.Get("Ops.CameraCalibration");
        enterDebug.Visibility = workspace ? Visibility.Collapsed : Visibility.Visible;
        leaveDebug.Visibility = workspace ? Visibility.Visible : Visibility.Collapsed;
    }
    void ShowDiagnosticsView()
    {
        deviceView.Content = diagnostic;
        evidenceViewToggle.Visibility = Visibility.Collapsed;
        deviceViewToggle.Content = workspace ? UiText.Get("Ops.BackToDiagnostics") : UiText.Get("Ops.OpenCameraView");
        deviceHeading.Text = UiText.Get("Ops.BrowseDiagnostics");
        enterDebug.Visibility = workspace ? Visibility.Collapsed : Visibility.Visible;
        leaveDebug.Visibility = workspace ? Visibility.Visible : Visibility.Collapsed;
    }
    async Task EndDebug()
    {
        if (debug is not null) await debug.QuiesceAsync();
        var receipt = await ((IManagementWorkspace)model.Application).SetManagementWorkspaceAsync(window, false, CancellationToken.None);
        if (receipt.Status != "Restored") throw new InvalidOperationException(receipt.Reason);
        workspace = false; debug?.ConfirmWorkspaceClosed(receipt); debugHost.Content = Text(UiText.Get("Ops.DebugEnded")); ShowDiagnosticsView();
        await Refresh();
    }
    FrameworkElement Maintenance()
    {
        var body = new StackPanel { Margin = new(24, 8, 24, 16) };

        Button MaintenanceAction(string id, string key, Func<Task> run)
        {
            var button = Action(id, "", run);
            WorkstationLocalizationManager.Bind(button, ContentControl.ContentProperty, key);
            return button;
        }

        Border Card(Panel parent, string id, StackPanel content, bool danger = false)
        {
            var card = new Border { Child = content, Padding = new(16, 10, 16, 10), Margin = new(0, 0, 8, 8) };
            card.SetResourceReference(StyleProperty, danger ? "OperationsDangerCard" : "WorkstationCard");
            AutomationProperties.SetAutomationId(card, id);
            parent.Children.Add(card);
            return card;
        }

        TextBlock Copy(StackPanel content, string key, bool heading = false)
        {
            var text = Text("");
            WorkstationLocalizationManager.Bind(text, TextBlock.TextProperty, key);
            if (heading) { text.FontSize = UiTypography.Position; text.FontWeight = UiTypography.Emphasis; }
            content.Children.Add(text);
            return text;
        }

        var exceptions = new StackPanel();
        activeExceptions = Card(body, "Operations.Maintenance.ActiveExceptions", exceptions, danger: true);
        AutomationProperties.SetLiveSetting(activeExceptions, AutomationLiveSetting.Polite);
        Copy(exceptions, "Ops.ActiveExceptions", heading: true);
        var links = new WrapPanel { Margin = new(0, 6, 0, 0) };
        exceptions.Children.Add(links);
        recoverLeft = MaintenanceAction("Maintenance.RecoverLeft", "Ops.RecoverLeft", () => ConfirmRemotePositionRecovery("left"));
        recoverRight = MaintenanceAction("Maintenance.RecoverRight", "Ops.RecoverRight", () => ConfirmRemotePositionRecovery("right"));
        recoverRestore = MaintenanceAction("Maintenance.ConfirmRestore", "Ops.ConfirmRestoreHandoff", ConfirmRestoreHandoff);
        links.Children.Add(recoverLeft); links.Children.Add(recoverRight); links.Children.Add(recoverRestore);

        var routine = new UniformGrid { Columns = 3 };
        routine.SizeChanged += (_, args) => routine.Columns = args.NewSize.Width < 760 ? 1 : 3;
        body.Children.Add(routine);
        var diagnostics = new StackPanel();
        Card(routine, "Operations.Maintenance.Diagnostics", diagnostics);
        Copy(diagnostics, "Ops.ExportDiagnostics", heading: true);
        Copy(diagnostics, "Ops.ExportHelp");
        var cancelExport = new Button { MinHeight = 44, Visibility = Visibility.Collapsed, HorizontalAlignment = HorizontalAlignment.Left };
        WorkstationLocalizationManager.Bind(cancelExport, ContentControl.ContentProperty, "History.CancelExport");
        AutomationProperties.SetAutomationId(cancelExport, "Operations.CancelDiagnosticExport");
        cancelExport.Click += (_, _) => { diagnosticExport?.Cancel(); cancelExport.IsEnabled = false; model.Message = UiText.Get("Ops.CancelExporting"); };
        diagnostics.Children.Add(MaintenanceAction("ExportDiagnostics", "Ops.ExportDiagnostics", async () =>
        {
            await model.RequireManagementModeAsync();
            var picker = new SaveFileDialog { Filter = UiText.Get("Ops.DiagnosticsFile") + "|*.zip", FileName = "station-diagnostics-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".zip" };
            if (picker.ShowDialog(Window.GetWindow(this)) != true) return;
            using var cancellation = new CancellationTokenSource(); diagnosticExport = cancellation;
            cancelExport.IsEnabled = true; cancelExport.Visibility = Visibility.Visible;
            model.Message = UiText.Get("Ops.Exporting");
            try
            {
                var result = await model.ServiceAsync(() => ((IDiagnosticPackageApplication)model.Application).ExportDiagnosticPackageReportAsync(picker.FileName, cancellation.Token));
                model.Message = result.Status + " · " + result.Path + "\n" + string.Join("\n", result.Notices);
            }
            finally { diagnosticExport = null; cancelExport.Visibility = Visibility.Collapsed; }
        }));
        diagnostics.Children.Add(cancelExport);

        var backup = new StackPanel();
        Card(routine, "Operations.Maintenance.Backups", backup);
        Copy(backup, "Ops.BackupAndRestore", heading: true);
        Copy(backup, "Ops.BackupAndRestoreHelp");
        backupAction = MaintenanceAction("CreateBackup", pendingBackup is null ? "Ops.BackupNow" : "Ops.ViewBackupResult", Backup);
        AutomationProperties.SetAutomationId(backupAction, "CompleteBackup.Operations");
        var backupButtons = new WrapPanel();
        backupButtons.Children.Add(backupAction);
        backupButtons.Children.Add(MaintenanceAction("ManageBackups", "Ops.ManageBackups", BackupSets));
        backupButtons.Children.Add(MaintenanceAction("ChooseBackupDirectory", "Ops.ChooseBackupDirectory", ChooseBackupDirectory));
        backup.Children.Add(backupButtons);
        backupOutcome.Visibility = Visibility.Collapsed;
        backupOutcome.TextChanged += (_, _) => backupOutcome.Visibility = string.IsNullOrWhiteSpace(backupOutcome.Text) ? Visibility.Collapsed : Visibility.Visible;
        backup.Children.Add(backupOutcome);

        var supply = new StackPanel();
        Card(routine, "Operations.Maintenance.Supply", supply);
        Copy(supply, "Ops.ResumeSupplyAction", heading: true);
        Copy(supply, "Ops.ResumeSupplyHelp");
        resumeAction = MaintenanceAction("ResumeSupply", "Ops.ResumeSupplyAction", async () =>
        {
            await model.RequireManagementModeAsync();
            await model.CommandAsync("Resume");
            await model.RefreshAsync();
        });
        supply.Children.Add(resumeAction);

        var danger = new StackPanel();
        Card(body, "DangerZoneCard", danger, danger: true);
        Copy(danger, "Ops.OfflineMaintenanceGroup", heading: true).SetResourceReference(TextBlock.ForegroundProperty, "OperatorDanger");
        var offlineNotice = new TextBox { IsTabStop = true, TextWrapping = TextWrapping.Wrap, Margin = new(4, 0, 4, 4) };
        WorkstationLocalizationManager.Bind(offlineNotice, TextBox.TextProperty, "Ops.OfflineMaintenanceNotice");
        offlineNotice.SetResourceReference(StyleProperty, "ReadonlyValue");
        offlineNotice.SetResourceReference(TextBlock.ForegroundProperty, "OperatorDanger");
        danger.Children.Add(offlineNotice);
        var openOffline = MaintenanceAction("Maintenance.Offline", "Ops.OpenOfflineAction", offline);
        openOffline.HorizontalAlignment = HorizontalAlignment.Left;
        openOffline.ClearValue(MinHeightProperty);
        openOffline.ClearValue(MarginProperty);
        WorkstationLocalizationManager.Bind(openOffline, TagProperty, "Ops.OfflineMaintenanceScope");
        WorkstationLocalizationManager.Bind(openOffline, AutomationProperties.HelpTextProperty, "Ops.OfflineMaintenanceScope");
        openOffline.SetResourceReference(StyleProperty, "OperationsOfflineAction");
        danger.Children.Add(openOffline);
        UpdateMaintenanceState();
        return new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    }

    void UpdateMaintenanceState()
    {
        if (activeExceptions is null) return;
        var snapshot = model.Fresh && HasConfirmedGrant ? model.Snapshot : null;
        bool NeedsRemoteReview(string position)
        {
            var lane = snapshot?.Positions?.FirstOrDefault(item => item.Id == position);
            if (lane?.Arrival is not { TargetOperation: { } id } arrival || snapshot is null) return false;
            return snapshot.Operations.FirstOrDefault(item => item.Id == id) is { } operation
                ? operation.State == ParcelState.WcsUnknown
                : arrival.RecoveryReason is not null;
        }
        var left = NeedsRemoteReview("left");
        var right = NeedsRemoteReview("right");
        var restore = snapshot?.BlockingReasons.Any(reason => reason.StartsWith("RestoreHandoffRequired", StringComparison.Ordinal)) == true;
        recoverLeft!.Visibility = left ? Visibility.Visible : Visibility.Collapsed;
        recoverRight!.Visibility = right ? Visibility.Visible : Visibility.Collapsed;
        recoverRestore!.Visibility = restore ? Visibility.Visible : Visibility.Collapsed;
        activeExceptions.Visibility = left || right || restore ? Visibility.Visible : Visibility.Collapsed;
        resumeAction!.IsEnabled = !acting && !closing && snapshot?.Paused == true;
    }

    string BackupDirectory()
    {
        var configuration = model.Snapshot?.Configuration.Effective ?? throw new InvalidOperationException(UiText.Get("Ops.BackupNotStarted"));
        return latestBackupDirectory ?? configuration.BackupSchedule?.Directory ?? ConfigurationPolicyDraft.DefaultBackupDirectory(configuration.ApplicationId);
    }

    async Task ChooseBackupDirectory()
    {
        await model.RequireManagementModeAsync();
        if (pendingBackup is not null) { await InspectPendingBackup(); return; }
        var picker = new OpenFolderDialog { Title = UiText.Get("Ops.ChooseBackupDirectory") };
        if (Directory.Exists(BackupDirectory())) picker.InitialDirectory = BackupDirectory();
        if (picker.ShowDialog(Window.GetWindow(this)) != true) return;
        InstallationIdentity.RequireExternalFilePath(picker.FolderName);
        latestBackupDirectory = picker.FolderName;
        backupOutcome.Text = UiText.Get("Ops.BackupTarget") + latestBackupDirectory;
    }

    async Task Backup()
    {
        await model.RequireManagementModeAsync();
        if (pendingBackup is not null) { await InspectPendingBackup(); return; }
        var folder = BackupDirectory();
        var destination = Path.Combine(folder, "station-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + Wire.Id()[..8] + ".db");
        InstallationIdentity.RequireExternalFilePath(destination);
        if (!model.Fresh || model.Snapshot is not { } initial) throw new InvalidOperationException(UiText.Get("Ops.BackupNotStarted"));
        if (!initial.Paused)
        {
            model.Message = UiText.Get("Ops.BackupPausing");
            await model.PauseAsync(UiText.Get("Ops.BackupPausing"));
        }
        var drain = System.Diagnostics.Stopwatch.StartNew();
        do
        {
            await model.RefreshAsync();
            if (model.Fresh && model.Snapshot is { Paused: true } snapshot && snapshot.RuntimeId == initial.RuntimeId &&
                snapshot.Capacity is not { ExecutingRequests: > 0 } and not { ManagedExecutions: > 0 }) break;
            if (drain.Elapsed >= TimeSpan.FromSeconds(8)) throw new InvalidOperationException(UiText.Get("Ops.BackupNotStarted"));
            await Task.Delay(150);
        } while (true);

        pendingBackup = destination; latestBackupDirectory = folder;
        var action = backupAction!;
        WorkstationLocalizationManager.Bind(action, ContentControl.ContentProperty, "Ops.ViewBackupResult");
        backupOutcome.Text = UiText.Get("Ops.BackupTarget") + destination + "\n" + UiText.Get("Ops.BackupWaiting");
        try
        {
            var receipt = await model.ServiceAsync(() => model.Application.BackupAsync(destination));
            model.Message = receipt.Status + " · " + receipt.Reason;
            backupOutcome.Text = UiText.Get("Ops.BackupTarget") + destination + "\n" + model.Message;
            if (receipt.Status is "BackupCreated" or "Rejected")
            {
                pendingBackup = null;
                WorkstationLocalizationManager.Bind(action, ContentControl.ContentProperty, "Ops.BackupNow");
            }
        }
        catch (MaintenanceNotStartedException error)
        {
            backupOutcome.Text = UiText.Get("Ops.BackupTarget") + destination + "\n" + UiText.Get("Ops.BackupNotSubmitted") + DiagnosticText.Protect(error.Message);
            pendingBackup = null; WorkstationLocalizationManager.Bind(action, ContentControl.ContentProperty, "Ops.BackupNow"); throw;
        }
        catch
        {
            backupOutcome.Text = UiText.Get("Ops.BackupTarget") + destination + "\n" + UiText.Get("Ops.BackupUnconfirmed");
            throw;
        }
    }
    async Task InspectPendingBackup()
    {
        var path = pendingBackup!;
        var sets = await ((ICompleteBackupSetMaintenance)model.Application).ListBackupsAsync(Path.GetDirectoryName(path)!, CancellationToken.None);
        var original = sets.SingleOrDefault(item => Path.GetFullPath(item.Path).Equals(Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase));
        backupOutcome.Text = UiText.Get("Ops.BackupTarget") + path + "\n" + (original is null ? UiText.Get("Ops.BackupNoEvidence") : original.StatusText + " · " + original.Summary);
        if (original is { Status: "Verified", Identity: not null })
        {
            backupOutcome.Text += "\n" + UiText.Get("Ops.BackupIdentity") + original.Identity;
            // A complete set currently at the path is useful evidence, but a
            // path alone cannot identify a lost original operation receipt.
            backupOutcome.Text += "\n" + UiText.Get("Ops.BackupCompleteUnconfirmed");
            model.Message = UiText.Get("Ops.BackupSetVerified");
        }
        else model.Message = UiText.Get("Ops.BackupSetNotVerified");
    }
    async Task BackupSets()
    {
        await model.RequireManagementModeAsync();
        var directory = BackupDirectory();
        new Ipc.Desktop.BackupSetsWindow((ICompleteBackupSetMaintenance)model.Application, directory) { Owner = Window.GetWindow(this) }.ShowDialog();
    }
    SoftwareLogControl CreateLogs()
    {
        var control = new SoftwareLogControl(authority); control.UseParentHeading();
        control.OperationRequested += async (_, id) => await Run(() => ShowOperation(id));
        return control;
    }
    async Task ShowOperation(string id)
    {
        await model.RequireManagementModeAsync();
        model.Selected = await model.Application.OperationAsync(id);
        if (model.Selected is null) throw new InvalidOperationException(UiText.Get("Ops.TaskDetailsUnavailable"));
        var dialog = new Window { Title = UiText.Get("Ops.TaskDetails") + id, Owner = Window.GetWindow(this), Width = 1000, Height = 700,
            WindowStartupLocation = WindowStartupLocation.CenterOwner };
        dialog.SetResourceReference(BackgroundProperty, "Surface");
        UiTypography.Apply(dialog);
        var body = new DockPanel(); var footer = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new(16) };
        var close = new Button { Content = UiText.Get("Common.Close"), MinHeight = 44, IsCancel = true };
        AutomationProperties.SetAutomationId(close, "Operations.CloseTaskDetails");
        close.Click += (_, _) => dialog.Close();
        footer.Children.Add(close);
        DockPanel.SetDock(footer, Dock.Bottom); body.Children.Add(footer);
        body.Children.Add(new TextBox { Text = model.Details, IsReadOnly = true, TextWrapping = TextWrapping.Wrap, AcceptsReturn = true,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Margin = new(16), BorderThickness = new(0) });
        dialog.Content = body; dialog.ShowDialog();
    }
    public async Task CloseAsync(bool activeHandoff = false)
    {
        if (closing) return;
        if (acting && !activeHandoff) throw new InvalidOperationException(UiText.Get("Ops.ActionStillRunning"));
        if (!await parameters.ConfirmCloseWithEditsAsync(Window.GetWindow(this)))
            throw new OperationCanceledException(UiText.Get("Ops.EditsRetained"));
        closing = true; timer.Stop();
        try
        {
            await refresh;
            if (workspace)
            {
                if (connected()) await EndDebug();
                else
                {
                    if (debug is not null) await debug.QuiesceAsync();
                    // The workstation owns the SDK and lease cleanup. Closing
                    // this disconnected view must not fabricate a release receipt
                    // or prevent the operator releasing the tool's program files.
                    System.Diagnostics.Trace.TraceWarning("Operations view closed after connection loss; original debug scope {0} remains owned/reconciled by workstation.", window);
                }
            }
            if (logs is not null) await logs.SuspendAndDrainAsync();
            await model.DrainAsync();
            if (grant is not null && connected()) await authority.ExitManagementModeAsync(grant);
        }
        catch { ResumeAfterFailedHandoff(); throw; }
    }
    public void ResumeAfterFailedHandoff()
    {
        closing = false;
        logs?.ResumeAfterCancelledClose(); timer.Start();
        if (!acting) foreach (var button in actionButtons) button.IsEnabled = true;
    }
}
