using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Ipc.Application.Contracts;

namespace Ipc.Application.ParcelFlow.Desktop;

public sealed record LogTroubleshootingPreset(int Minutes, SoftwareLogTopic Topic, string[] Levels);

public static class LogTroubleshootingPresets
{
    public static WrapPanel Create(Func<LogTroubleshootingPreset?, Task> apply)
    {
        var bar = new WrapPanel { Margin = new(0, 0, 0, 4) };
        Add("RecentErrors", new(15, SoftwareLogTopic.All, ["Error", "Warning"]));
        Add("RcsFaults", new(60, SoftwareLogTopic.RcsFaults, []));
        Add("CameraDrops", new(60, SoftwareLogTopic.CameraDrops, []));
        Add("Reset", null);
        return bar;

        void Add(string key, LogTroubleshootingPreset? preset)
        {
            var button = new Button { MinHeight = 44, Margin = new(0, 0, 8, 4) };
            button.SetResourceReference(FrameworkElement.StyleProperty, "SegmentedToggleOption");
            WorkstationLocalizationManager.Bind(button, ContentControl.ContentProperty, "Ops.LogPreset." + key);
            AutomationProperties.SetAutomationId(button, "Operations.LogPreset." + key);
            button.Click += async (_, _) => await apply(preset);
            bar.Children.Add(button);
        }
    }
}
