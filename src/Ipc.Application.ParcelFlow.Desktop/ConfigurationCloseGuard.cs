using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using System.Windows.Automation;
using Ipc.Presentation.Wpf;
namespace Ipc.Application.ParcelFlow.Desktop;

public static class ConfigurationCloseGuard
{
    public enum UnsavedAction { KeepEditing, Discard, Save }

    public static UnsavedAction ChooseUnsavedAction(Window owner, bool canSave, bool canDiscard)
    {
        var dialog = new Window
        {
            Owner = owner, Title = UiText.Get("Param.Dirty"), SizeToContent = SizeToContent.Height,
            Width = 660, MaxWidth = SystemParameters.WorkArea.Width, ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false
        };
        UiTypography.Apply(dialog);
        dialog.SetResourceReference(Control.BackgroundProperty, "Surface");
        var root = new DockPanel();
        var actions = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
        var selected = UnsavedAction.KeepEditing;
        Button ButtonFor(string id, string resource, UnsavedAction action, bool enabled)
        {
            var button = new Button { Content = UiText.Get(resource), MinHeight = 44, IsEnabled = enabled };
            AutomationProperties.SetAutomationId(button, id);
            if (action == UnsavedAction.KeepEditing) button.IsCancel = true;
            if (action == UnsavedAction.Save) button.SetResourceReference(FrameworkElement.StyleProperty, "Primary");
            button.Click += (_, _) => { selected = action; dialog.Close(); };
            actions.Children.Add(button);
            return button;
        }
        var keep = ButtonFor("Parameters.Leave.KeepEditing", "Param.KeepEditing", UnsavedAction.KeepEditing, true);
        ButtonFor("Parameters.Leave.Discard", "Param.DiscardChanges", UnsavedAction.Discard, canDiscard);
        ButtonFor("Parameters.Leave.Save", "Param.SaveAndLeave", UnsavedAction.Save, canSave);
        var footer = new Border { Child = actions, Padding = new(18, 6, 18, 6) };
        footer.SetResourceReference(FrameworkElement.StyleProperty, "OperatorActionFooter");
        DockPanel.SetDock(footer, Dock.Bottom);
        root.Children.Add(footer);
        root.Children.Add(new TextBlock { Text = UiText.Get("Param.CloseConfirm"), TextWrapping = TextWrapping.Wrap, Margin = new(24) });
        dialog.Content = root;
        dialog.Loaded += (_, _) => keep.Focus();
        dialog.ShowDialog();
        return selected;
    }

    public static bool ConfirmExit(Window owner, string impact) => MessageBox.Show(owner, impact, "核对整站退出影响", MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) == MessageBoxResult.OK;
    public static bool HasUnsaved(ParcelViewModel vm, FrameworkElement page)
        => CommitAndFindInvalid(page) is not null || vm.HasUnsavedConfiguration || vm.HasUnsavedDisplayPreferences;
    public static FrameworkElement? CommitAndFindInvalid(DependencyObject root, bool enabledOnly = false)
    {
        FrameworkElement? first = null;
        foreach (var node in Descendants(root))
        {
            if (enabledOnly && node is UIElement { IsEnabled: false }) continue;
            if (node is TextBox text && !text.IsReadOnly) text.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
            if (node is DataGrid grid)
                if (!grid.CommitEdit(DataGridEditingUnit.Cell, true) || !grid.CommitEdit(DataGridEditingUnit.Row, true)) first ??= grid;
            if (Validation.GetHasError(node) && node is FrameworkElement field && (first is null || first is not TextBox && field is TextBox)) first = field;
        }
        return first;
    }
    static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        var seen = new HashSet<DependencyObject>(); var pending = new Stack<DependencyObject>(); pending.Push(root);
        while (pending.TryPop(out var item))
        {
            if (!seen.Add(item)) continue;
            yield return item;
            foreach (var child in LogicalTreeHelper.GetChildren(item).OfType<DependencyObject>()) pending.Push(child);
            if (item is Visual or Visual3D)
                for (var i = 0; i < VisualTreeHelper.GetChildrenCount(item); i++) pending.Push(VisualTreeHelper.GetChild(item, i));
        }
    }
    public static bool ConfirmDiscard(Window owner, int count) => MessageBox.Show(owner,
        UiText.Format("Settings.DiscardWindowChanges", count), UiText.Get("Param.Dirty"),
        MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) == MessageBoxResult.OK;
}
