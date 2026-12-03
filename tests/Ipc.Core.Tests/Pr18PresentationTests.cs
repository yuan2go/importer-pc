using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Ipc.Application.Sportmaster.Desktop;
using Ipc.Presentation.Wpf;
using Microsoft.VisualStudio.TestTools.UnitTesting;

[TestClass]
public sealed class Pr18PresentationTests : CoreRegression
{
    [TestMethod]
    public Task SupplyStationViewModelReadsBuiltInHikrobotCameraIp() => RunSuite("--hikrobot-camera-address");

    [STATestMethod]
    public void ChuteCodeCellsFormatsCompactCellsWithoutTruncatingTrailingDigits()
    {
        const string chute = "LANE-NORTH-1202";
        var cells = new ChuteCodeCells { Text = chute, FontSize = UiTypography.SlotCompact, Foreground = Brushes.Black };
        var view = new Viewbox { Child = cells, Stretch = Stretch.Uniform, StretchDirection = StretchDirection.DownOnly };

        var viewport = new Size(160, 48);
        view.Measure(viewport);
        view.Arrange(new Rect(viewport));

        Assert.AreEqual(chute, cells.Text);
        Assert.IsTrue(cells.DesiredSize.Width > viewport.Width, "The full code exceeds the viewport before scaling.");
        Assert.IsTrue(cells.DesiredSize.Width < chute.Length * cells.FontSize * 0.67, "ASCII chute cells use the compact grid.");
        Assert.AreEqual(cells.DesiredSize.Width, cells.RenderSize.Width, 1, "The renderer retains its natural width.");
        var scaled = cells.TransformToAncestor(view).TransformBounds(new Rect(cells.RenderSize));
        Assert.IsTrue(scaled.Width <= viewport.Width + 1 && scaled.Height <= viewport.Height + 1, "The view fits the complete code.");
    }
}
