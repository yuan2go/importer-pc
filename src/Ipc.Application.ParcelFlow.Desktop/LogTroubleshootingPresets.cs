using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace Ipc.Application.ParcelFlow.Desktop;

public sealed record LogTroubleshootingPreset(int Minutes, string Pattern, string[] Levels);

public static class LogTroubleshootingPresets
{
    public static WrapPanel Create(Func<LogTroubleshootingPreset?, Task> apply)
    {
        var bar = new WrapPanel { Margin = new(0, 0, 0, 4) };
        Add("RecentErrors", new(15, "", ["Error", "Warning"]));
        Add("RcsFaults", new(60, "(?:RCS|WCS).*(?:timeout|timed.?out|reject|unknown|超时|拒绝|拒收)", []));
        Add("CameraDrops", new(60, "(?:camera|hikrobot|MVID|MVS|相机).*(?:disconnect|offline|reconnect|断线|离线|重连)", []));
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
