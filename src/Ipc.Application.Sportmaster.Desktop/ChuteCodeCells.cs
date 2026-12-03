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
        var cells = FormatCells(Text);
        return new Size(Math.Min(cells.Sum(cell => cell.Width), constraint.Width), FontFamily.LineSpacing * FontSize);
    }

    protected override void OnRender(DrawingContext drawing)
    {
        var cells = FormatCells(Text);
        var width = cells.Sum(cell => cell.Width);
        if (width > RenderSize.Width + 0.001)
        {
            // An explicit width constraint can still require an ellipsis.
            var suffix = FormatCells("…")[0];
            width = suffix.Width;
            var count = 0;
            while (count < cells.Length && width + cells[count].Width <= RenderSize.Width + 0.001)
            {
                width += cells[count].Width;
                count++;
            }
            cells = width <= RenderSize.Width + 0.001 ? [.. cells.Take(count), suffix] : [];
        }

        var left = (RenderSize.Width - width) / 2;
        foreach (var cell in cells)
        {
            var glyphWidth = cell.Glyph.WidthIncludingTrailingWhitespace;
            var center = left + cell.Width / 2;
            var fitWidth = double.IsNaN(CellWidth) && glyphWidth > cell.Width;
            if (fitWidth) drawing.PushTransform(new ScaleTransform(cell.Width / glyphWidth, 1, center, 0));
            drawing.DrawText(cell.Glyph, new Point(center - glyphWidth / 2, 0));
            if (fitWidth) drawing.Pop();
            left += cell.Width;
        }
    }

    (FormattedText Glyph, double Width)[] FormatCells(string text)
    {
        var dpi = VisualTreeHelper.GetDpi(this);
        var typeface = new Typeface(FontFamily, FontStyle, FontWeight, FontStretch);
        var code = new StringInfo(text);
        var cells = new (FormattedText Glyph, double Width)[code.LengthInTextElements];
        for (var i = 0; i < cells.Length; i++)
        {
            var character = code.SubstringByTextElements(i, 1);
            var glyph = new FormattedText(character, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                typeface, FontSize, Foreground, dpi.PixelsPerDip);
            var width = MinCellWidth(character, glyph.WidthIncludingTrailingWhitespace);
            cells[i] = (glyph, Math.Ceiling(width * dpi.DpiScaleX) / dpi.DpiScaleX);
        }
        return cells;
    }

    double MinCellWidth(string character, double glyphWidth)
    {
        if (!double.IsNaN(CellWidth)) return CellWidth;
        var compact = FontSize * 0.64;
        var asciiCode = character.Length == 1 && (char.IsAsciiLetterOrDigit(character[0]) || character[0] == '-');
        return asciiCode || character == "…" ? compact : Math.Max(compact, glyphWidth);
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        InvalidateMeasure();
        InvalidateVisual();
    }

    protected override HitTestResult HitTestCore(PointHitTestParameters parameters) => new PointHitTestResult(this, parameters.HitPoint);

    protected override AutomationPeer OnCreateAutomationPeer() => new CodePeer(this);

    sealed class CodePeer(ChuteCodeCells owner) : FrameworkElementAutomationPeer(owner)
    {
        protected override string GetNameCore() => owner.Text;
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Text;
    }
}
