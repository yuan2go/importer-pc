using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Automation.Peers;
using Ipc.Presentation.Wpf;
using System.Windows.Media;

namespace Ipc.Application.Sportmaster.Desktop;

public sealed class ChuteCodeCells : Control
{
    public static readonly DependencyProperty TextProperty = DependencyProperty.Register(
        nameof(Text), typeof(string), typeof(ChuteCodeCells),
        new FrameworkPropertyMetadata("", FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty CellWidthProperty = DependencyProperty.Register(
        nameof(CellWidth), typeof(double), typeof(ChuteCodeCells),
        new FrameworkPropertyMetadata(double.NaN, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender),
        value => value is double width && (double.IsNaN(width) || double.IsFinite(width) && width > 0));

    static ChuteCodeCells()
    {
        FontFamilyProperty.OverrideMetadata(typeof(ChuteCodeCells), new FrameworkPropertyMetadata(UiTypography.Code));
        FontWeightProperty.OverrideMetadata(typeof(ChuteCodeCells), new FrameworkPropertyMetadata(UiTypography.Emphasis));
    }

    public double CellWidth
    {
        get => (double)GetValue(CellWidthProperty);
        set => SetValue(CellWidthProperty, value);
    }

    public string Text
    {
        get => (string)GetValue(TextProperty);
        set => SetValue(TextProperty, value);
    }

    protected override Size MeasureOverride(Size constraint)
    {
        var dpi = VisualTreeHelper.GetDpi(this);
        var width = new StringInfo(Text).LengthInTextElements * PixelAlignedCellWidth(dpi);
        return new Size(Math.Min(width, constraint.Width), FontFamily.LineSpacing * FontSize);
    }

    protected override void OnRender(DrawingContext drawing)
    {
        var dpi = VisualTreeHelper.GetDpi(this);
        var cellWidth = PixelAlignedCellWidth(dpi);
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

    protected override HitTestResult HitTestCore(PointHitTestParameters parameters) => new PointHitTestResult(this, parameters.HitPoint);

    protected override AutomationPeer OnCreateAutomationPeer() => new CodePeer(this);

    double PixelAlignedCellWidth(DpiScale dpi)
    {
        var width = double.IsNaN(CellWidth) ? FontSize : CellWidth;
        return Math.Ceiling(width * dpi.DpiScaleX) / dpi.DpiScaleX;
    }

    sealed class CodePeer(ChuteCodeCells owner) : FrameworkElementAutomationPeer(owner)
    {
        protected override string GetNameCore() => owner.Text;
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Text;
    }
}
