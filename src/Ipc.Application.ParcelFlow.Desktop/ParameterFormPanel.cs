using System.Windows;
using System.Windows.Controls;

namespace Ipc.Application.ParcelFlow.Desktop;

// Rows share the tallest visible field, including its validation feedback.
public sealed class ParameterFormPanel : Panel
{
    internal FrameworkElement? SectionHeader { get; set; }
    public bool TwoColumns { get; init; }
    int Columns => TwoColumns ? 2 : 1;
    protected override Size MeasureOverride(Size available)
    {
        var children = InternalChildren.Cast<UIElement>().Where(child => child.Visibility != Visibility.Collapsed).ToArray();
        var columns = Columns; var width = double.IsFinite(available.Width) ? available.Width : 640; double height = 0;
        for (var i = 0; i < children.Length; i += columns)
        {
            double row = 0;
            for (var j = i; j < Math.Min(i + columns, children.Length); j++) { children[j].Measure(new(width / columns, double.PositiveInfinity)); row = Math.Max(row, children[j].DesiredSize.Height); }
            height += row;
        }
        return new(width, height);
    }
    protected override Size ArrangeOverride(Size final)
    {
        var children = InternalChildren.Cast<UIElement>().Where(child => child.Visibility != Visibility.Collapsed).ToArray();
        var columns = Columns; double y = 0;
        for (var i = 0; i < children.Length; i += columns)
        {
            var count = Math.Min(columns, children.Length - i); double height = 0;
            for (var j = 0; j < count; j++) height = Math.Max(height, children[i + j].DesiredSize.Height);
            for (var j = 0; j < count; j++) children[i + j].Arrange(new Rect(j * final.Width / columns, y, final.Width / columns, height));
            y += height;
        }
        return final;
    }
}
