using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Automation;
using Ipc.Presentation.Wpf;

namespace Ipc.Application.ParcelFlow.Desktop;

public sealed partial class ParameterSettingsControl
{
    public static readonly DependencyProperty RuntimeContextProperty = DependencyProperty.Register(nameof(RuntimeContext), typeof(ParcelViewModel), typeof(ParameterSettingsControl), new PropertyMetadata(null, RuntimeContextChanged));
    public ParcelViewModel? RuntimeContext { get => (ParcelViewModel?)GetValue(RuntimeContextProperty); set => SetValue(RuntimeContextProperty, value); }
    public event EventHandler<ParameterDiagnosticTarget>? DiagnosticsRequested;
    readonly List<Action> runtimeUpdates = [];
    static void RuntimeContextChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var view = (ParameterSettingsControl)d;
        if (e.OldValue is ParcelViewModel old) PropertyChangedEventManager.RemoveHandler(old, view.RuntimeChanged, "");
        if (e.NewValue is ParcelViewModel next) PropertyChangedEventManager.AddHandler(next, view.RuntimeChanged, "");
        view.RefreshRuntime();
    }
    void RuntimeChanged(object? sender, PropertyChangedEventArgs e)
    { if (e.PropertyName is nameof(ParcelViewModel.Snapshot) or nameof(ParcelViewModel.Fresh)) RefreshRuntime(); }
    void RefreshRuntime() { foreach (var update in runtimeUpdates) update(); }
    void RuntimeSummary(ObjectPage page, CapabilityDraft draft)
    {
        if (FirstConfiguration || Audience == Ipc.Application.Contracts.SmParameterAudience.Field) return;
        var target = new ParameterDiagnosticTarget(draft.InstanceId, draft.Kind == "observation" ? draft.Target : null, page.Title);
        var row = new DockPanel();
        var diagnostic = new Button { MinHeight = 44, VerticalAlignment = VerticalAlignment.Top, Margin = new(16, 0, 0, 0) };
        diagnostic.Click += (_, _) => DiagnosticsRequested?.Invoke(this, target);
        DockPanel.SetDock(diagnostic, Dock.Right); row.Children.Add(diagnostic);
        var summary = Text(""); summary.FontWeight = UiTypography.Emphasis; summary.Margin = new(0, 0, 0, 6);
        AutomationProperties.SetAutomationId(summary, draft.InstanceId + "/RuntimeSummary");
        var address = new TextBox { IsReadOnly = true, TextWrapping = TextWrapping.Wrap, BorderThickness = new(0), Background = System.Windows.Media.Brushes.Transparent, MinHeight = 0, Padding = new(0), FontSize = UiTypography.Label };
        var notice = Text(""); notice.FontSize = UiTypography.Label; notice.Margin = new(0, 8, 0, 0);
        var main = new StackPanel(); main.Children.Add(summary); main.Children.Add(address); main.Children.Add(notice); row.Children.Add(main);
        void Update()
        {
            var state = RuntimeContext?.ParameterConnection(target) ?? new ParameterConnectionPresentation(
                UiText.Get("Runtime.WaitToStart"), "", "", UiText.Get("Runtime.CheckAfterStart"), "neutral");
            summary.Text = state.Status;
            summary.SetResourceReference(TextBlock.ForegroundProperty, state.Tone switch { "ready" => "Success", "warning" => "Warning", _ => "Muted" });
            address.Text = state.Address.Length == 0 ? "" : UiText.Format("Runtime.Address", state.Address);
            address.Visibility = state.Address.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            notice.Text = state.Notice; notice.Visibility = state.Notice.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            notice.SetResourceReference(TextBlock.ForegroundProperty, state.Tone == "warning" ? "Warning" : "Muted");
            diagnostic.IsEnabled = RuntimeContext is not null && DiagnosticsRequested is not null;
            diagnostic.Content = UiText.Get("Runtime.ConnectionDiagnostics");
            AutomationProperties.SetName(diagnostic, UiText.Format("Runtime.DiagnosticName", target.Label));
            AutomationProperties.SetName(address, UiText.Get("Runtime.AddressLabel"));
            diagnostic.ToolTip = UiText.Get(diagnostic.IsEnabled ? "Runtime.DiagnosticTooltip" : "Runtime.CheckAfterStart");
            ToolTipService.SetShowOnDisabled(diagnostic, true);
        }
        EventHandler<PropertyChangedEventArgs> localize = (_, _) => Update();
        PropertyChangedEventManager.AddHandler(UiText.Current, localize, "Item[]");
        unsubscribe.Add(() => PropertyChangedEventManager.RemoveHandler(UiText.Current, localize, "Item[]"));
        runtimeUpdates.Add(Update); Update(); var status = Card(row); status.Margin = new(0, 8, 0, 4); page.Body.Children.Add(status);
    }
}
