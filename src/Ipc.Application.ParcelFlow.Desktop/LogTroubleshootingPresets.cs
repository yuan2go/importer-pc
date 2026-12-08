using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Ipc.Application.Contracts;

namespace Ipc.Application.ParcelFlow.Desktop;

public static class LogTroubleshootingPresets
{
    public static WrapPanel Create(IEnumerable<SoftwareLogPreset> presets, Func<SoftwareLogPreset?, Task> apply)
    {
        var bar = new WrapPanel { Margin = new(0, 0, 0, 4) };
        foreach (var preset in presets) Add(preset.Key, preset);
        Add("Reset", null);
        return bar;

        void Add(string key, SoftwareLogPreset? preset)
        {
            var button = new Button { MinHeight = 44, Margin = new(0, 0, 8, 4) };
            button.SetResourceReference(FrameworkElement.StyleProperty, "SegmentedToggleOption");
            WorkstationLocalizationManager.Bind(button, ContentControl.ContentProperty, "Ops.LogPreset." + key);
            AutomationProperties.SetAutomationId(button, "Operations.LogPreset." + key);
            button.Click += (_, _) => UiAsyncGuard.Run(() => apply(preset), "LogTroubleshootingPresets.button.Click");
            bar.Children.Add(button);
        }
    }
}
