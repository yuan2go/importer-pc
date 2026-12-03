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
        if (model.Application is not ISmRemoteRecovery service) return;
        var snapshot = await model.Application.SnapshotAsync();
        var lane = snapshot.Positions?.SingleOrDefault(p => p.Id == position);
        if (lane?.SupplyControl is null || lane.Arrival?.TargetOperation is not { } target)
            throw new InvalidOperationException(UiText.Get("Maintenance.ActionUnavailable"));
        var title = UiText.Get(position == "left" ? "Ops.ReviewLeftTitle" : "Ops.ReviewRightTitle");
        var dialog = new Window
        {
            Owner = Window.GetWindow(this), Title = title,
            Width = 620, Height = 420, MinWidth = 520, MinHeight = 360,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ResizeMode = ResizeMode.CanResize,
            FontFamily = FontFamily, FontSize = FontSize
        };
        var layout = new DockPanel { Margin = new(24) };
        var footer = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new(0, 16, 0, 0) };
        var cancel = new Button { Content = UiText.Get("Common.Cancel"), IsCancel = true, MinHeight = 44, MinWidth = 88, Margin = new(0, 0, 12, 0) };
        var confirm = new Button { Content = UiText.Get("Ops.RecordRemoteReview"), MinHeight = 44, MinWidth = 128 };
        footer.Children.Add(cancel); footer.Children.Add(confirm); DockPanel.SetDock(footer, Dock.Bottom); layout.Children.Add(footer);
        var body = new StackPanel();
        body.Children.Add(Text(UiText.Get("Ops.RemoteReviewInstructions")));
        body.Children.Add(Text(UiText.Get("Ops.RemoteReviewEvidence")));
        var evidence = new TextBox { AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 96, MaxLength = 2048, Margin = new(0, 12, 0, 0) };
        body.Children.Add(evidence);
        var feedback = Text(lane.SupplyControl.Mode == StationPositionMode.Disabled ? "" : UiText.Get("Ops.LaneStillDisabling"));
        feedback.SetResourceReference(TextBlock.ForegroundProperty, "OperatorWarning");
        body.Children.Add(feedback);
        var disable = new Button { Content = UiText.Get("Ops.DisableLaneForReview"), MinHeight = 44, HorizontalAlignment = HorizontalAlignment.Left };
        AutomationProperties.SetAutomationId(disable, "Ops.DisableLaneForReview");
        body.Children.Add(disable);
        var positionControl = model.Application as IStationPositionControl;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        bool processing = false;
        StationPositionState currentControl = lane.SupplyControl;
        bool original = true;

        bool IsOriginal(PositionSnapshot? current, ParcelSnapshot published) => published.RuntimeId == snapshot.RuntimeId &&
            current is { SupplyControl: not null } && current.Arrival?.TargetOperation == target;

        void Update(PositionSnapshot? current, ParcelSnapshot published)
        {
            original = IsOriginal(current, published);
            if (!original)
            {
                feedback.Text = UiText.Get("Ops.RemoteReviewChanged");
                disable.Visibility = Visibility.Collapsed;
                confirm.IsEnabled = false;
                timer.Stop();
                return;
            }
            currentControl = current!.SupplyControl!;
            confirm.IsEnabled = currentControl.Mode == StationPositionMode.Disabled;
            disable.Visibility = currentControl.Mode == StationPositionMode.Enabled && positionControl is not null
                ? Visibility.Visible : Visibility.Collapsed;
            feedback.Text = confirm.IsEnabled ? UiText.Get("Ops.ReviewLaneStopped") :
                UiText.Get(currentControl.Mode == StationPositionMode.Disabling ? "Ops.ReviewLaneDraining" :
                    positionControl is null ? "Ops.LaneStillDisabling" : "Ops.DisableLaneReviewHelp");
            if (currentControl.Mode == StationPositionMode.Disabling) timer.Start();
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
                var published = await model.Application.SnapshotAsync();
                if (!dialog.IsVisible) return;
                var current = published.Positions?.SingleOrDefault(p => p.Id == position);
                Update(current, published);
                if (!requestDisable || !IsOriginal(current, published) ||
                    currentControl.Mode != StationPositionMode.Enabled || positionControl is null) return;
                var receipt = await positionControl.SetPositionEnabledAsync(new(Wire.Id(), published.RuntimeId, position,
                    currentControl.Revision, Enabled: false), CancellationToken.None);
                if (!dialog.IsVisible) return;
                published = await model.Application.SnapshotAsync();
                Update(published.Positions?.SingleOrDefault(p => p.Id == position), published);
                if (receipt.Status != "Accepted") feedback.Text = DiagnosticText.Protect(receipt.Reason);
            }
            catch (Exception error)
            {
                if (dialog.IsVisible) feedback.Text = DiagnosticText.Protect(error.Message);
                confirm.IsEnabled = false;
            }
            finally { processing = false; disable.IsEnabled = true; }
        }
        disable.Click += async (_, _) => await RefreshReview(requestDisable: true);
        timer.Tick += async (_, _) => await RefreshReview(requestDisable: false);
        dialog.Closed += (_, _) => timer.Stop();
        Update(lane, snapshot);
        layout.Children.Add(new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        dialog.Content = layout;
        ConfirmSmRemoteRecovery? command = null;
        confirm.Click += async (_, _) =>
        {
            if (processing) return;
            if (string.IsNullOrWhiteSpace(evidence.Text))
            {
                feedback.Text = UiText.Get("Ops.RemoteReviewEvidenceRequired");
                evidence.Focus();
                return;
            }

            confirm.IsEnabled = false;
            try
            {
                await model.RequireManagementModeAsync();
                var latest = await model.Application.SnapshotAsync();
                var current = latest.Positions?.SingleOrDefault(p => p.Id == position);
                if (!IsOriginal(current, latest) || current?.Arrival is not { } arrival)
                    Update(current, latest);
                else if (current.SupplyControl is not { Mode: StationPositionMode.Disabled } control)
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
            catch (Exception error) { feedback.Text = DiagnosticText.Protect(error.Message); }
            finally { if (dialog.IsVisible) confirm.IsEnabled = original && currentControl.Mode == StationPositionMode.Disabled; }
        };
        dialog.Loaded += (_, _) => cancel.Focus();
        if (dialog.ShowDialog() != true || command is null) return;
        var receipt = await service.ConfirmRemoteRecoveryAsync(command, CancellationToken.None);
        model.Message = receipt.Status == "Accepted" ? UiText.Get("Ops.ReviewCompleteEnableLocally") : DiagnosticText.Protect(receipt.Reason);
        await model.RefreshAsync();
    }
}
