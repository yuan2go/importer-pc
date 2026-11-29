using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Ipc.Application.Sportmaster.Desktop;

public sealed class ToteChuteCode : Control
{
    public static readonly DependencyProperty TextProperty = DependencyProperty.Register(
        nameof(Text), typeof(string), typeof(ToteChuteCode),
        new FrameworkPropertyMetadata("", FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender));

    public string Text
    {
        get => (string)GetValue(TextProperty);
        set => SetValue(TextProperty, value);
    }

    protected override Size MeasureOverride(Size constraint)
    {
        var dpi = VisualTreeHelper.GetDpi(this);
        var width = new StringInfo(Text).LengthInTextElements * CellWidth(dpi);
        return new Size(Math.Min(width, constraint.Width), FontFamily.LineSpacing * FontSize);
    }

    protected override void OnRender(DrawingContext drawing)
    {
        var dpi = VisualTreeHelper.GetDpi(this);
        var cellWidth = CellWidth(dpi);
        var code = new StringInfo(Text);
        var count = Math.Min(code.LengthInTextElements, (int)Math.Floor(RenderSize.Width / cellWidth));
        var left = (RenderSize.Width - count * cellWidth) / 2;
        var typeface = new Typeface(FontFamily, FontStyle, FontWeight, FontStretch);
        for (var i = 0; i < count; i++)
        {
            var character = i == count - 1 && count < code.LengthInTextElements ? "…" : code.SubstringByTextElements(i, 1);
            var glyph = new FormattedText(character, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                typeface, FontSize, Foreground, dpi.PixelsPerDip);
            drawing.DrawText(glyph, new Point(left + (cellWidth - glyph.WidthIncludingTrailingWhitespace) / 2, 0));
            left += cellWidth;
        }
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        InvalidateMeasure();
        InvalidateVisual();
    }

    double CellWidth(DpiScale dpi) => Math.Ceiling(FontSize * dpi.DpiScaleX) / dpi.DpiScaleX;
}
