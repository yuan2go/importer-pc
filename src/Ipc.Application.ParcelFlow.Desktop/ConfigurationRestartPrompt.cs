using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Ipc.Presentation.Wpf;

namespace Ipc.Application.ParcelFlow.Desktop;

static class ConfigurationRestartPrompt
{
    public static bool Show(Window? owner, bool canRestart)
    {
        var dialog = new Window
        {
            Owner = owner,
            SizeToContent = SizeToContent.Height,
            Width = Math.Min(600, SystemParameters.WorkArea.Width - 24),
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false,
            WindowStartupLocation = owner is null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner
        };
        UiTypography.Apply(dialog);
        dialog.SetResourceReference(Window.TitleProperty, "Settings.RestartTitle");
        dialog.SetResourceReference(Control.BackgroundProperty, "Surface");
        AutomationProperties.SetAutomationId(dialog, "Settings.RestartPrompt");
        var text = new TextBlock { Margin = new(24), TextWrapping = TextWrapping.Wrap };
        text.SetResourceReference(TextBlock.TextProperty, "Settings.RestartRequired");
        text.SetResourceReference(TextBlock.ForegroundProperty, "Ink");
        var later = new Button { IsCancel = true, MinHeight = 44, Margin = new(0, 0, 8, 0), IsDefault = !canRestart };
        later.SetResourceReference(ContentControl.ContentProperty, "Settings.RestartLater");
        AutomationProperties.SetAutomationId(later, "Settings.RestartLater");
        later.Click += (_, _) => dialog.DialogResult = false;
        var restart = new Button { IsEnabled = canRestart, MinHeight = 44, IsDefault = canRestart };
        restart.SetResourceReference(ContentControl.ContentProperty, "Settings.RestartNow");
        restart.SetResourceReference(FrameworkElement.StyleProperty, "Primary");
        AutomationProperties.SetAutomationId(restart, "Settings.RestartNow");
        restart.Click += (_, _) => dialog.DialogResult = true;
        var actions = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
        actions.Children.Add(later); actions.Children.Add(restart);
        var footer = new Border { Child = actions, Padding = new(16, 8, 16, 8) };
        footer.SetResourceReference(FrameworkElement.StyleProperty, "OperatorActionFooter");
        var body = new StackPanel();
        body.SetResourceReference(Panel.BackgroundProperty, "Surface");
        body.Children.Add(text); body.Children.Add(footer);
        dialog.Content = body;
        return dialog.ShowDialog() == true;
    }
}
