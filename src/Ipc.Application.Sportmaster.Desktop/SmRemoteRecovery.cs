using System.Windows;
using System.Windows.Controls;
using System.Windows.Automation;
using System.Windows.Threading;
using Ipc.Application.Contracts;
using Ipc.Platform;
namespace Ipc.Application.Sportmaster.Desktop;

public sealed partial class OperationsWorkspaceControl
{

    async Task ConfirmRemotePositionRecovery(string position)
    {
        await model.RequireManagementModeAsync();
        if (!HasConfirmedGrant || model.Application is not ISmRemoteRecovery service) return;
        var originalGrant = grant;
        var snapshot = await model.Application.SnapshotAsync();
        var lane = snapshot.Positions?.SingleOrDefault(p => p.Id == position);
        if (!HasConfirmedGrant || grant != originalGrant || lane?.SupplyControl is null ||
            lane.Arrival is not { RecoveryToken: { } recoveryToken } originalArrival ||
            originalArrival.TargetOperation is null && originalArrival.MembershipReview is null)
            throw new InvalidOperationException(UiText.Get("Maintenance.ActionUnavailable"));
        var target = originalArrival.TargetOperation;
        var membership = originalArrival.MembershipReview;
        var title = membership is null ? UiText.Get(position == "left" ? "Ops.ReviewLeftTitle" : "Ops.ReviewRightTitle")
            : UiText.Get(position == "left" ? "Ops.MembershipLeft" : "Ops.MembershipRight");
        var dialog = new Window
        {
            Owner = Window.GetWindow(this), Title = title,
            Width = 620, Height = membership is null ? 420 : Math.Clamp(SystemParameters.WorkArea.Height - 16, 360, 500),
            MinWidth = 520, MinHeight = 360,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ResizeMode = ResizeMode.CanResize,
            FontFamily = FontFamily, FontSize = FontSize
        };
        dialog.SetResourceReference(BackgroundProperty, "Surface");
        dialog.SetResourceReference(ForegroundProperty, "Ink");
        var layout = new DockPanel();
        var footer = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new(0, 16, 0, 0) };
        var cancel = new Button { Content = UiText.Get("Common.Cancel"), IsCancel = true, MinHeight = 44, MinWidth = 88, Margin = new(0, 0, 12, 0) };
        var confirm = new Button { Content = UiText.Get("Ops.RecordRemoteReview"), MinHeight = 44, MinWidth = 128 };
        footer.Children.Add(cancel); footer.Children.Add(confirm); DockPanel.SetDock(footer, Dock.Bottom); layout.Children.Add(footer);
        var body = new StackPanel();
        if (membership is not null)
        {
            var heading = Text(title);
            heading.FontSize = UiTypography.Position;
            heading.FontWeight = UiTypography.Emphasis;
            body.Children.Add(heading);
            body.Children.Add(Text(UiText.Get(membership.BlocksConfiguration ? "Ops.MembershipBlocksSettings" : "Ops.MembershipBlocksEnable")));
            body.Children.Add(Text(UiText.Get(membership.PreviouslyIncluded switch
            {
                true => "Ops.MembershipIncluded", false => "Ops.MembershipExcluded", null => "Ops.MembershipUnknown"
            })));
            if (membership.BlocksConfiguration)
            {
                string Code(ParcelConfiguration? config) => config?.Wcs?.Parameters.GetValueOrDefault(position + "-bcr-code")
                    is { Length: > 0 } value ? value : "—";
                body.Children.Add(Text(UiText.Format("Ops.MembershipCodes", Code(snapshot.Configuration.Effective), Code(snapshot.Configuration.Pending))));
            }
            body.Children.Add(Text(UiText.Get("Ops.MembershipEvidence")));
        }
        else
        {
            body.Children.Add(Text(UiText.Get("Ops.RemoteReviewInstructions")));
            body.Children.Add(Text(UiText.Get("Ops.RemoteReviewEvidence")));
        }
        var evidence = new TextBox { AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 96, MaxLength = 2048, Margin = new(0, 12, 0, 0) };
        AutomationProperties.SetAutomationId(evidence, "Ops.ReviewEvidence");
        AutomationProperties.SetName(evidence, UiText.Get(membership is null ? "Ops.RemoteReviewEvidence" : "Ops.MembershipEvidence"));
        body.Children.Add(evidence);
        var feedback = Text(lane.SupplyControl.Mode == StationPositionMode.Disabled ? "" : UiText.Get("Ops.LaneStillDisabling"));
        feedback.SetResourceReference(TextBlock.ForegroundProperty, "OperatorWarning");
        AutomationProperties.SetAutomationId(feedback, "Ops.ReviewFeedback");
        DockPanel.SetDock(feedback, Dock.Bottom);
        layout.Children.Add(feedback);
        var disable = new Button { Content = UiText.Get("Ops.DisableLaneForReview"), MinHeight = 44, HorizontalAlignment = HorizontalAlignment.Left };
        AutomationProperties.SetAutomationId(disable, "Ops.DisableLaneForReview");
        body.Children.Add(disable);
        var disableCommand = new DisableSmPositionForRemoteReview(Wire.Id(), snapshot.RuntimeId, position,
            lane.SupplyControl.Revision, originalArrival.Generation, target, recoveryToken);
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        bool processing = false;
        StationPositionState currentControl = lane.SupplyControl;
        bool IsOriginal(PositionSnapshot? current, ParcelSnapshot published) => HasConfirmedGrant && grant == originalGrant &&
            published.RuntimeId == snapshot.RuntimeId &&
            current is { SupplyControl: not null, Arrival: { } arrival } && arrival.TargetOperation == target &&
            (currentControl.Mode != StationPositionMode.Disabled || current.SupplyControl.Revision == currentControl.Revision) &&
            (target is not null || arrival.MembershipReview is not null) &&
            arrival.Generation == originalArrival.Generation && arrival.RecoveryToken == recoveryToken;

        void Update(PositionSnapshot? current, ParcelSnapshot published)
        {
            if (!IsOriginal(current, published))
            {
                feedback.Text = UiText.Get("Ops.RemoteReviewChanged");
                disable.Visibility = Visibility.Collapsed;
                confirm.IsEnabled = false;
                timer.Stop();
                return;
            }
            currentControl = current!.SupplyControl!;
            var waiting = current.Arrival?.MembershipReview is { CanConfirm: false } && currentControl.Mode == StationPositionMode.Disabled;
            confirm.IsEnabled = currentControl.Mode == StationPositionMode.Disabled && !waiting;
            disable.Visibility = currentControl.Mode == StationPositionMode.Enabled &&
                currentControl.Revision == disableCommand.ExpectedControlRevision
                ? Visibility.Visible : Visibility.Collapsed;
            feedback.Text = waiting ? UiText.Get("Ops.MembershipWaiting") :
                confirm.IsEnabled ? UiText.Get(membership is null ? "Ops.ReviewLaneStopped" : "Ops.MembershipReady") :
                UiText.Get(currentControl.Mode == StationPositionMode.Disabling ? "Ops.ReviewLaneDraining" :
                    disable.Visibility == Visibility.Visible ? "Ops.DisableLaneReviewHelp" : "Ops.RemoteReviewChanged");
            if (waiting || currentControl.Mode == StationPositionMode.Disabling) timer.Start();
            else timer.Stop();
        }

        async Task RefreshReview(bool requestDisable)
        {
            if (processing) return;
            processing = true;
            disable.IsEnabled = false;
            try
            {
                await model.RequireManagementModeAsync();
                if (!HasConfirmedGrant || grant != originalGrant) throw new UnauthorizedAccessException(UiText.Get("Ops.AccessUnconfirmed"));
                var receipt = requestDisable
                    ? await service.DisablePositionForRemoteReviewAsync(disableCommand, CancellationToken.None)
                    : null;
                if (!dialog.IsVisible) return;
                var published = await model.Application.SnapshotAsync();
                Update(published.Positions?.SingleOrDefault(p => p.Id == position), published);
                if (receipt?.Status == "Conflict")
                {
                    disable.Visibility = Visibility.Collapsed;
                    feedback.Text = UiText.Get("Ops.RemoteReviewChanged");
                }
                else if (receipt is { Status: not "Accepted" })
                    feedback.Text = DiagnosticText.Protect(receipt.Reason);
            }
            catch (Exception error)
            {
                if (dialog.IsVisible) feedback.Text = DiagnosticText.Protect(error.Message);
                confirm.IsEnabled = false;
            }
            finally { processing = false; disable.IsEnabled = true; }
        }
        disable.Click += (_, _) => UiAsyncGuard.Run(() => RefreshReview(requestDisable: true), "OperationsWorkspaceControl.disable.Click");
        timer.Tick += (_, _) => UiAsyncGuard.Run(() => RefreshReview(requestDisable: false), "OperationsWorkspaceControl.timer.Tick");
        dialog.Closed += (_, _) => timer.Stop();
        Update(lane, snapshot);
        layout.Children.Add(new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        var panel = new Border { Child = layout, Padding = new(20) };
        panel.SetResourceReference(StyleProperty, "WorkstationCard");
        dialog.Content = panel;
        ConfirmSmRemoteRecovery? command = null;
        confirm.Click += (_, _) =>
        UiAsyncGuard.Run(async () =>
        {
            if (processing) return;
            if (string.IsNullOrWhiteSpace(evidence.Text))
            {
                feedback.Text = UiText.Get("Ops.RemoteReviewEvidenceRequired");
                evidence.Focus();
                return;
            }

            processing = true;
            confirm.IsEnabled = false;
            try
            {
                await model.RequireManagementModeAsync();
                var latest = await model.Application.SnapshotAsync();
                var current = latest.Positions?.SingleOrDefault(p => p.Id == position);
                if (!IsOriginal(current, latest) || current?.Arrival is not { } arrival)
                    Update(current, latest);
                else if (current.SupplyControl is not { Mode: StationPositionMode.Disabled } control ||
                    arrival.MembershipReview is { CanConfirm: false })
                    Update(current, latest);
                else if (dialog.IsVisible)
                {
                    command = new(Wire.Id(), latest.RuntimeId, position, arrival.Generation, evidence.Text.Replace("\r", " ").Replace("\n", " ").Trim())
                    {
                        ExpectedControlRevision = control.Revision,
                        ExpectedTargetOperation = target,
                        ExpectedRecoveryToken = arrival.RecoveryToken
                    };
                    dialog.DialogResult = true;
                }
            }
            catch (Exception error)
            {
                feedback.Text = DiagnosticText.Protect(error.Message);
                // A retry re-reads both authorization and the exact review identity.
                confirm.IsEnabled = HasConfirmedGrant && grant == originalGrant;
            }
            finally { processing = false; }
        }, "OperationsWorkspaceControl.confirm.Click");
        dialog.Loaded += (_, _) => cancel.Focus();
        if (dialog.ShowDialog() != true || command is null) return;
        if (!HasConfirmedGrant || grant != originalGrant) throw new UnauthorizedAccessException(UiText.Get("Ops.AccessUnconfirmed"));
        var receipt = await service.ConfirmRemoteRecoveryAsync(command, CancellationToken.None);
        await model.RefreshAsync();
        model.Message = receipt.Status != "Accepted" ? DiagnosticText.Protect(receipt.Reason) :
            UiText.Get(membership?.BlocksConfiguration == true ? "Ops.MembershipRecorded" : "Ops.ReviewCompleteEnableLocally");
    }
}
