using Ipc.Presentation.Wpf;
using System.IO;
using Ipc.Platform;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace Ipc.Application.ParcelFlow.Desktop;

public sealed class ManagementPasswordRecoveryWindow : Window
{
    public ManagementPasswordRecoveryWindow(Func<string, Task> reset)
    {
        Title = UiText.Get("Management.ResetPassword"); Width = 520; Height = 500; MinWidth = 360; MinHeight = 320;
        StartupAppearance.Apply(this); WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var layout = new Grid { Margin = new(24, 20, 24, 20) };
        layout.RowDefinitions.Add(new() { Height = new(1, GridUnitType.Star) });
        layout.RowDefinitions.Add(new() { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new() { Height = GridLength.Auto }); Content = layout;
        var body = new StackPanel(); layout.Children.Add(new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        body.Children.Add(new TextBlock { Text = UiText.Get("Management.ResetPassword"), FontSize = UiTypography.PageTitle, FontWeight = UiTypography.Emphasis });
        body.Children.Add(new TextBlock { Text = UiText.Get("Management.ResetRequiresWindows"), TextWrapping = TextWrapping.Wrap, Margin = new(0, 8, 0, 12) });
        PasswordBox Field(string name, string label)
        {
            var input = new PasswordBox { Name = name, MaxLength = 256, MinHeight = 44 };
            body.Children.Add(new Label { Content = label, Target = input, Padding = new(0), Margin = new(0, 8, 0, 4) }); body.Children.Add(input);
            AutomationProperties.SetName(input, label); return input;
        }
        var next = Field("RecoveryNewPassword", UiText.Get("Management.NewPassword"));
        var confirmation = Field("RecoveryConfirmation", UiText.Get("Management.RepeatNewPassword"));
        body.Children.Add(new TextBlock { Text = UiText.Get("Management.PasswordRules") + " " + UiText.Get("Management.ResetEndsAccess"), FontSize = UiTypography.Label, TextWrapping = TextWrapping.Wrap, Margin = new(0, 8, 0, 0) });
        var feedback = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new(0, 8, 0, 8) }.Themed(TextBlock.ForegroundProperty, "Danger");
        AutomationProperties.SetLiveSetting(feedback, AutomationLiveSetting.Polite); Grid.SetRow(feedback, 1); layout.Children.Add(feedback);
        var actions = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right }; Grid.SetRow(actions, 2); layout.Children.Add(actions);
        var cancel = new Button { Content = UiText.Get("Common.Cancel"), IsCancel = true, MinHeight = 44, MinWidth = 88, Margin = new(0, 0, 12, 0) };
        var submit = new Button { Name = "ResetManagementPassword", Content = UiText.Get("Management.ResetPassword"), MinHeight = 44, MinWidth = 140, IsDefault = true };
        StartupAppearance.Primary(submit); actions.Children.Add(cancel); actions.Children.Add(submit);
        bool busy = false;
        foreach (var input in new[] { next, confirmation }) input.PasswordChanged += (_, _) => { if (!busy) feedback.Text = ""; };
        void Clear() { next.Clear(); confirmation.Clear(); }
        cancel.Click += (_, _) => Close();
        submit.Click += (_, _) =>
        UiAsyncGuard.Run(async () =>
        {
            if (busy) return; busy = true; body.IsEnabled = actions.IsEnabled = false;
            var replacement = next.Password; var repeated = confirmation.Password;
            try
            {
                if (replacement != repeated) throw new InvalidDataException(UiText.Get("Management.PasswordMismatch"));
                if (replacement.Length is < 5 or > 256 || replacement.Any(char.IsControl)) throw new InvalidDataException(UiText.Get("Management.PasswordLengthAndCharacters"));
                feedback.Text = UiText.Get("Management.WaitingForElevation");
                await reset(replacement); DialogResult = true;
            }
            catch (Exception error) { feedback.Text = ChineseInterfaceText.Message(error.Message); }
            finally { Clear(); busy = false; body.IsEnabled = actions.IsEnabled = true; next.Focus(); }
        }, "ManagementPasswordRecoveryWindow.submit.Click");
        Loaded += (_, _) => { next.Focus(); Keyboard.Focus(next); };
        Closing += (_, e) => e.Cancel = busy && DialogResult != true;
        Closed += (_, _) => Clear();
    }
}
