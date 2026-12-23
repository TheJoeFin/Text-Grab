using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Text_Grab.Controls;

namespace Tests;

public class ZoomBorderGestureTests
{
    private static (ZoomBorder ZoomBorder, Border Content) CreateZoomBorder()
    {
        Border content = new();
        ZoomBorder zoomBorder = new() { Width = 400, Height = 300, Child = content };
        zoomBorder.Measure(new Size(400, 300));
        zoomBorder.Arrange(new Rect(0, 0, 400, 300));
        return (zoomBorder, content);
    }

    private static TranslateTransform GetTranslate(Border content) =>
        ((TransformGroup)content.RenderTransform).Children.OfType<TranslateTransform>().Single();

    [WpfFact]
    public void PinchZoomsAroundTheFingersAndAllowsPanning()
    {
        (ZoomBorder zoomBorder, Border content) = CreateZoomBorder();

        zoomBorder.ZoomAt(new Point(100, 75), 2);

        Assert.Equal(2, zoomBorder.GetScale(), 6);
        TranslateTransform translate = GetTranslate(content);
        Assert.Equal(-100, translate.X, 6);
        Assert.Equal(-75, translate.Y, 6);
        Assert.True(zoomBorder.CanPan);
    }

    [WpfFact]
    public void CenteredContentNeverLeavesAGapOnceItFillsTheFrame()
    {
        Border content = new() { Width = 100, Height = 100, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        ZoomBorder zoomBorder = new() { Width = 400, Height = 300, Child = content };
        zoomBorder.Measure(new Size(400, 300));
        zoomBorder.Arrange(new Rect(0, 0, 400, 300));

        // Around a spot off its middle, so keeping that spot still would leave a gap on the left.
        zoomBorder.ZoomAt(new Point(160, 110), 4);
        AssertCovers();

        zoomBorder.PanBy(new Vector(1000, 1000));
        AssertCovers();

        zoomBorder.ZoomAt(new Point(200, 150), 1.5);
        zoomBorder.PanBy(new Vector(-5000, 5000));
        AssertCovers();
        Assert.Equal(400, content.TranslatePoint(new Point(100, 0), zoomBorder).X, 6);
        Assert.Equal(0, content.TranslatePoint(new Point(0, 0), zoomBorder).Y, 6);

        void AssertCovers()
        {
            Point topLeft = content.TranslatePoint(new Point(0, 0), zoomBorder);
            Point bottomRight = content.TranslatePoint(new Point(100, 100), zoomBorder);
            Assert.True(topLeft.X <= 1e-6 && topLeft.Y <= 1e-6, $"Gap at the top left: {topLeft}");
            Assert.True(bottomRight.X >= 400 - 1e-6 && bottomRight.Y >= 300 - 1e-6, $"Gap at the bottom right: {bottomRight}");
        }
    }

    [WpfTheory]
    [InlineData(1.1, 180, 160)]
    [InlineData(1.25, 180, 160)]
    [InlineData(1.5, 200, 150)]  // larger: any spot but the middle meets the frame's edges on the way
    [InlineData(2, 200, 150)]
    public void PinchKeepsTheSpotUnderTheFingersWhenTheContentIsCentered(double factor, double anchorX, double anchorY)
    {
        // An opened image of another shape than the frame: the content is smaller than the border and centered,
        // so it doesn't start at the border's corner.
        Border content = new() { Width = 100, Height = 100, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        ZoomBorder zoomBorder = new() { Width = 400, Height = 300, Child = content };
        zoomBorder.Measure(new Size(400, 300));
        zoomBorder.Arrange(new Rect(0, 0, 400, 300));
        Point anchor = new(anchorX, anchorY);
        Point underFingers = zoomBorder.TranslatePoint(anchor, content);

        // Several small steps, as a real pinch arrives.
        for (int i = 0; i < 3; i++)
            zoomBorder.ZoomAt(anchor, factor);

        Assert.Equal(Math.Pow(factor, 3), zoomBorder.GetScale(), 6);
        Point after = content.TranslatePoint(underFingers, zoomBorder);
        Assert.Equal(anchor.X, after.X, 6);
        Assert.Equal(anchor.Y, after.Y, 6);
    }

    [WpfFact]
    public void PanningStopsAtTheEdgesOfTheContent()
    {
        (ZoomBorder zoomBorder, Border content) = CreateZoomBorder();
        zoomBorder.ZoomAt(new Point(200, 150), 2);

        Assert.True(zoomBorder.PanBy(new Vector(500, 0)));
        Assert.Equal(0, GetTranslate(content).X, 6);

        Assert.True(zoomBorder.PanBy(new Vector(-5000, -5000)));
        Assert.Equal(-400, GetTranslate(content).X, 6);
        Assert.Equal(-300, GetTranslate(content).Y, 6);

        // Already at the corner: nothing moves.
        Assert.False(zoomBorder.PanBy(new Vector(-10, -10)));
    }

    [WpfFact]
    public void PanningUnzoomedContentDoesNothing()
    {
        (ZoomBorder zoomBorder, Border content) = CreateZoomBorder();

        Assert.False(zoomBorder.PanBy(new Vector(40, -40)));
        Assert.Equal(0, GetTranslate(content).X);
        Assert.Equal(0, GetTranslate(content).Y);
    }

    [WpfFact]
    public void PinchingAllTheWayOutIsAResetView()
    {
        (ZoomBorder zoomBorder, Border content) = CreateZoomBorder();
        zoomBorder.ZoomAt(new Point(350, 20), 3);
        zoomBorder.PanBy(new Vector(-37, 12));

        zoomBorder.ZoomAt(new Point(10, 280), 0.1);

        Assert.Equal(1, zoomBorder.GetScale());
        Assert.Equal(0, GetTranslate(content).X, 6);
        Assert.Equal(0, GetTranslate(content).Y, 6);
        Assert.False(zoomBorder.CanPan);
    }

    [WpfFact]
    public void GestureZoomIgnoresTheMouseWheelZoomSetting()
    {
        (ZoomBorder zoomBorder, _) = CreateZoomBorder();
        zoomBorder.CanZoom = false;

        zoomBorder.ZoomAt(new Point(200, 150), 1.5);

        Assert.Equal(1.5, zoomBorder.GetScale(), 6);
    }

    [WpfTheory]
    [InlineData(120, 1.2)]
    [InlineData(-120, 0.8)]
    [InlineData(360, 1.2)]  // one step per event, however fast the spin, as before
    [InlineData(60, 1.1)]   // half a notch from a high-resolution wheel: half a step
    public void MouseWheelStillZoomsInFixedSteps(int delta, double expectedScale)
    {
        (ZoomBorder zoomBorder, _) = CreateZoomBorder();

        zoomBorder.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice, 0, delta)
        {
            RoutedEvent = UIElement.MouseWheelEvent
        });

        Assert.Equal(expectedScale, zoomBorder.GetScale(), 6);
    }
}
