using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Ipc.Application.Contracts;
using Ipc.Platform;
using Ipc.Presentation.Wpf;

namespace Ipc.Application.ParcelFlow.Desktop;

public sealed class ManagementModeWindow : Window
{
    bool closed;
    public bool Entered { get; private set; }
    public string? EnteredSessionId { get; private set; }
    public ManagementModeWindow(IWorkstationAdministration service, string? entryName = null, bool bindSession = false) : this(service.ManagementModeStatusAsync, service.ConfigureManagementPasswordAsync,
        service.EnterManagementModeAsync, service.ExitManagementModeAsync, service.ChangeManagementPasswordAsync, service.ResetManagementPasswordAsync, entryName, bindSession ? service.EnterManagementSessionAsync : null)
    { }
    public ManagementModeWindow(IManagementMode service) : this(service.ManagementModeStatusAsync, service.ConfigureManagementPasswordAsync,
        service.EnterManagementModeAsync, service.ExitManagementModeAsync, service.ChangeManagementPasswordAsync, service.ResetManagementPasswordAsync)
    { }
    ManagementModeWindow(Func<Task<ManagementModeStatus>> status, Func<string, Task> configure, Func<string, Task<bool>> enter,
        Func<Task> exit, Func<string, Task> change, Func<string, Task> reset, string? entryName = null, Func<string, Task<ManagementModeStatus?>>? scopedEnter = null)
    {
        Title = UiText.Get("Management.Mode"); Width = 520; Height = 540; MinWidth = 360; MinHeight = 320;
        StartupAppearance.Apply(this); WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var layout = new Grid { Margin = new(24, 20, 24, 20) }; layout.RowDefinitions.Add(new() { Height = new(1, GridUnitType.Star) }); layout.RowDefinitions.Add(new() { Height = GridLength.Auto }); layout.RowDefinitions.Add(new() { Height = GridLength.Auto }); Content = layout;
        var body = new StackPanel(); layout.Children.Add(new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new(0, 0, 8, 0) });
        var heading = new TextBlock { Text = UiText.Get("Management.Mode"), FontSize = UiTypography.PageTitle, FontWeight = UiTypography.Emphasis }; body.Children.Add(heading);
        var state = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new(0, 8, 0, 12) }; body.Children.Add(state);
        var passwordFields = new StackPanel(); body.Children.Add(passwordFields);
        var proof = new PasswordBox { Name = "ManagementPassword", MaxLength = 256, MinHeight = 44 };
        var proofLabel = new Label { Content = UiText.Get("Management.Password"), Target = proof, Padding = new(0), Margin = new(0, 8, 0, 0) }; passwordFields.Children.Add(proofLabel); passwordFields.Children.Add(proof);
        var confirm = new PasswordBox { Name = "ManagementPasswordConfirmation", MaxLength = 256, MinHeight = 44 };
        var confirmation = new StackPanel(); confirmation.Children.Add(new Label { Content = UiText.Get("Management.ConfirmPassword"), Target = confirm, Padding = new(0), Margin = new(0, 12, 0, 4) }); confirmation.Children.Add(confirm); passwordFields.Children.Add(confirmation);
        var rules = new TextBlock { Text = UiText.Get("Management.PasswordRules"), TextWrapping = TextWrapping.Wrap, FontSize = UiTypography.Label, Margin = new(0, 8, 0, 12) }.Themed(TextBlock.ForegroundProperty, "Muted"); passwordFields.Children.Add(rules);
        var recoveryPolicy = new Button { Name = "RecoverManagementPassword", Content = UiText.Get("Management.ForgotPassword"), MinHeight = 44, HorizontalAlignment = HorizontalAlignment.Left, Margin = new(0, 8, 0, 0) };
        recoveryPolicy.Click += (_, _) => new ManagementPasswordRecoveryWindow(reset) { Owner = this }.ShowDialog();
        body.Children.Add(recoveryPolicy);
        var changeBody = new StackPanel(); var changeTools = new Expander { Header = UiText.Get("Management.ChangePassword"), Content = changeBody, Visibility = Visibility.Collapsed, Margin = new(0, 12, 0, 0) }; body.Children.Add(changeTools);
        var next = new PasswordBox { Name = "NewManagementPassword", MaxLength = 256, MinHeight = 44 }; changeBody.Children.Add(new Label { Content = UiText.Get("Management.NewPassword"), Target = next, Padding = new(0) }); changeBody.Children.Add(next);
        var nextConfirm = new PasswordBox { Name = "NewManagementPasswordConfirmation", MaxLength = 256, MinHeight = 44 }; changeBody.Children.Add(new Label { Content = UiText.Get("Management.RepeatNewPassword"), Target = nextConfirm, Padding = new(0), Margin = new(0, 8, 0, 0) }); changeBody.Children.Add(nextConfirm);
        changeBody.Children.Add(new TextBlock { Text = rules.Text + " " + UiText.Get("Management.PasswordChangeEndsAccess"), TextWrapping = TextWrapping.Wrap, Margin = new(0, 8, 0, 12) });
        var save = new Button { Name = "ChangeManagementPassword", Content = UiText.Get("Management.ChangeAndExit"), MinHeight = 44 }; changeBody.Children.Add(save);
        var feedback = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new(0, 10, 0, 10) }; AutomationProperties.SetLiveSetting(feedback, AutomationLiveSetting.Polite);
        var feedbackHost = new ScrollViewer { Content = feedback, MaxHeight = 80, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        Grid.SetRow(feedbackHost, 1); layout.Children.Add(feedbackHost);
        var feedbackStyle = new Style(typeof(TextBlock));
        var emptyFeedback = new Trigger { Property = TextBlock.TextProperty, Value = "" };
        emptyFeedback.Setters.Add(new Setter(VisibilityProperty, Visibility.Collapsed));
        feedbackStyle.Triggers.Add(emptyFeedback); feedback.Style = feedbackStyle;
        var actions = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
        var footer = new Border { Child = actions, Margin = new(0, 8, 0, 0), Padding = new(0, 8, 0, 0) };
        footer.SetResourceReference(FrameworkElement.StyleProperty, "OperatorActionFooter");
        Grid.SetRow(footer, 2);
        layout.Children.Add(footer);
        var enterButton = new Button { Name = "EnterManagementMode", Content = UiText.Get("Management.EnterMode"), MinHeight = 44, MinWidth = 140, IsDefault = true }; actions.Children.Add(enterButton);
        StartupAppearance.Primary(enterButton); StartupAppearance.Primary(save); feedback.SetResourceReference(TextBlock.ForegroundProperty, "Danger");
        var leave = new Button { Name = "ExitManagementMode", Content = UiText.Get("Management.Exit"), MinHeight = 44, Margin = new(0, 0, 12, 0) }; actions.Children.Add(leave);
        var cancel = new Button { Content = UiText.Get("Common.Cancel"), MinHeight = 44, MinWidth = 88, Margin = new(12, 0, 0, 0), IsCancel = true }; actions.Children.Insert(0, cancel); cancel.Margin = new(0, 0, 12, 0); cancel.Click += (_, _) => Close();
        var show = new CheckBox { Content = UiText.Get("Management.ShowPassword"), Margin = new(0, 8, 0, 0) }; passwordFields.Children.Add(show);
        var revealed = new List<(PasswordBox Secret, TextBox Plain)>();
        foreach (var secret in new[] { proof, confirm, next, nextConfirm })
        {
            var parent = (Panel)secret.Parent; var index = parent.Children.IndexOf(secret); parent.Children.Remove(secret);
            var host = new Grid(); var plain = new TextBox { MaxLength = 256, Visibility = Visibility.Collapsed, MinHeight = 44 }; AutomationProperties.SetName(plain, UiText.Format("Management.ShownPassword", secret.Name switch { "ManagementPassword" => proofLabel.Content, "ManagementPasswordConfirmation" => UiText.Get("Management.ConfirmPassword"), "NewManagementPassword" => UiText.Get("Management.NewPassword"), _ => UiText.Get("Management.RepeatNewPassword") }));
            host.Children.Add(secret); host.Children.Add(plain); parent.Children.Insert(index, host); revealed.Add((secret, plain));
            plain.TextChanged += (_, _) => { if (plain.IsVisible) secret.Password = plain.Text; };
        }
        void Conceal()
        {
            foreach (var pair in revealed) { pair.Plain.Visibility = Visibility.Collapsed; pair.Secret.Visibility = Visibility.Visible; pair.Plain.Clear(); }
            show.IsChecked = false;
        }
        void ClearSecrets() { Conceal(); foreach (var pair in revealed) pair.Secret.Clear(); }
        show.Checked += (_, _) => { foreach (var pair in revealed) { pair.Plain.Text = pair.Secret.Password; pair.Secret.Visibility = Visibility.Collapsed; pair.Plain.Visibility = Visibility.Visible; } };
        show.Unchecked += (_, _) => Conceal();
        body.IsEnabled = false; enterButton.IsEnabled = false; leave.IsEnabled = false;
        bool busy = false, refreshing = false, closeAfter = false, enteredThisAction = false; double lastPreferredHeight = 0; ManagementModeStatus current = new(false, false, null);
        var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        async Task Refresh()
        {
            var previous = current; var latest = await status(); if (closed) return; current = latest;
            var grantedView = current.Authorized && entryName is null;
            if (previous.Authorized && !current.Authorized || previous.Configured != current.Configured || !current.Available) ClearSecrets();
            Title = heading.Text = !current.Available ? UiText.Get("Management.Unavailable") : grantedView ? UiText.Get("Management.Mode") : current.Configured ? entryName is null ? UiText.Get("Management.VerifyPassword") : UiText.Format("Management.EnterNamedView", entryName) : UiText.Get("Management.SetPassword");
            state.Text = current.HasUnsupportedCredentials ? UiText.Get("Management.CredentialsUnreadable") : !current.Available ? UiText.Get("Management.RepairRequired") : grantedView ? UiText.Format("Management.AuthorizedUntil", current.ExpiresAt?.ToLocalTime().ToString("HH:mm") ?? "—") : current.Configured ? UiText.Format("Management.PasswordHint", (int)LocalManagementMode.DefaultSessionLifetime.TotalMinutes) : UiText.Get("Management.KeepPassword");
            var preferredHeight = grantedView ? changeTools.IsExpanded ? 640 : 340 : current.Configured ? 400 : 540;
            if (lastPreferredHeight != preferredHeight) { Height = Math.Min(preferredHeight, MaxHeight); lastPreferredHeight = preferredHeight; }
            body.IsEnabled = true; leave.IsEnabled = current.Available;
            passwordFields.Visibility = grantedView ? Visibility.Collapsed : Visibility.Visible; passwordFields.IsEnabled = current.Available;
            confirmation.Visibility = !current.Configured ? Visibility.Visible : Visibility.Collapsed; rules.Visibility = confirmation.Visibility;
            recoveryPolicy.Visibility = current.Configured && !grantedView ? Visibility.Visible : Visibility.Collapsed;
            proofLabel.Content = UiText.Get("Management.Password");
            enterButton.Content = current.Configured ? entryName is null ? UiText.Get("Management.EnterMode") : UiText.Format("Management.EnterNamedView", entryName) : UiText.Get("Management.SetAndContinue");
            enterButton.Visibility = grantedView ? Visibility.Collapsed : Visibility.Visible; enterButton.IsEnabled = current.Available;
            leave.Visibility = grantedView ? Visibility.Visible : Visibility.Collapsed; changeTools.Visibility = leave.Visibility;
        }
        async Task Run(Func<Task> action)
        {
            if (busy) return; busy = true; enteredThisAction = false; body.IsEnabled = false; actions.IsEnabled = false;
            try { await action(); feedback.Text = ""; await Refresh(); }
            catch (Exception error) { closeAfter = false; feedback.Text = error.Message; }
            finally { ClearSecrets(); busy = false; body.IsEnabled = true; actions.IsEnabled = true; if (closeAfter) { Entered = enteredThisAction; Close(); } else if (proof.IsVisible) proof.Focus(); }
        }
        enterButton.Click += (_, _) =>
        UiAsyncGuard.Run(async () =>
        {
            var password = proof.Password; var repeated = confirm.Password;
            await Run(async () =>
            {
                var fresh = await status();
                if (!fresh.Available) throw new UnauthorizedAccessException(UiText.Get("Management.PasswordReadFailed"));
                if (!fresh.Configured && password != repeated) throw new InvalidDataException(UiText.Get("Management.PasswordMismatch"));
                if (!fresh.Configured)
                {
                    feedback.Text = UiText.Get("Management.SettingPassword");
                    await configure(password);
                }
                var granted = scopedEnter is null ? null : await scopedEnter(password);
                if (granted is { Authorized: true }) EnteredSessionId = granted.SessionId;
                if (scopedEnter is null ? !await enter(password) : granted?.Authorized != true)
                    throw new UnauthorizedAccessException(UiText.Get("Management.IncorrectPassword"));
                var confirmed = await status();
                if (!confirmed.Authorized || scopedEnter is not null && granted!.SessionId != confirmed.SessionId)
                    throw new UnauthorizedAccessException(UiText.Get("Management.GrantChanged"));
                enteredThisAction = true;
                closeAfter = true;
            });
        }, "ManagementModeWindow.enterButton.Click");
        leave.Click += (_, _) => UiAsyncGuard.Run(() => Run(async () => { await exit(); closeAfter = true; }), "ManagementModeWindow.leave.Click");
        save.Click += (_, _) => UiAsyncGuard.Run(async () => { var password = next.Password; var repeated = nextConfirm.Password; await Run(async () => { if (password != repeated) throw new InvalidDataException(UiText.Get("Management.PasswordMismatch")); await change(password); closeAfter = true; }); }, "ManagementModeWindow.save.Click");
        Loaded += (_, _) => UiAsyncGuard.Run(async () => { timer.Start(); try { await Refresh(); if (!closed) { proof.Focus(); Keyboard.Focus(proof); } } catch (Exception error) { if (!closed) { feedback.Text = error.Message; enterButton.IsEnabled = false; } } }, "ManagementModeWindow.Loaded");
        timer.Tick += (_, _) => UiAsyncGuard.Run(async () => { if (busy || refreshing) return; refreshing = true; try { await Refresh(); } catch (Exception error) { ClearSecrets(); body.IsEnabled = false; changeTools.Visibility = Visibility.Collapsed; enterButton.IsEnabled = false; leave.IsEnabled = false; feedback.Text = error.Message; } finally { refreshing = false; } }, "ManagementModeWindow.timer.Tick");
        Closing += (_, e) => e.Cancel = busy;
        Closed += (_, _) => { closed = true; ClearSecrets(); timer.Stop(); };
    }
}
