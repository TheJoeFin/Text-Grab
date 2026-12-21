using Text_Grab.Utilities;

namespace Tests;

public class ZoomPanMathTests
{
    [Theory]
    [InlineData(400, 1.0, 0, 0)]
    [InlineData(400, 2.0, -400, 0)]
    [InlineData(400, 0.5, 0, 200)]
    public void TranslationRangeKeepsContentCoveringOrInsideTheFrame(double extent, double scale, double min, double max)
    {
        (double actualMin, double actualMax) = ZoomPanMath.GetTranslationRange(extent, scale, viewport: extent, offset: 0);

        Assert.Equal(min, actualMin, 6);
        Assert.Equal(max, actualMax, 6);
    }

    [Theory]
    [InlineData(1.0, 0, 0)]        // at its place
    [InlineData(1.5, -50, 0)]      // still well inside the frame: covers its place
    [InlineData(3.0, -150, -50)]   // nearly the frame's size: also stays inside the frame
    [InlineData(4.0, -150, -150)]  // exactly fills the frame
    [InlineData(6.0, -350, -150)]  // larger: either edge reaches the frame's, never further
    public void TranslationRangeAccountsForCenteredContent(double scale, double min, double max)
    {
        (double actualMin, double actualMax) = ZoomPanMath.GetTranslationRange(100, scale, viewport: 400, offset: 150);

        Assert.Equal(min, actualMin, 6);
        Assert.Equal(max, actualMax, 6);
    }

    [Theory]
    [InlineData(-50, -100, 0, -50)]   // inside: free
    [InlineData(20, -10, 0, 0)]       // can't push in-frame content out
    [InlineData(-150, -10, 0, -100)]  // ... from either side
    [InlineData(40, 50, 0, 40)]       // already out (the mouse dragged it): may come back
    [InlineData(60, 50, 0, 50)]       // ... but not go further out
    public void ClampWithoutJumpNeverPushesFurtherOut(double value, double previous, double max, double expected)
    {
        double actual = ZoomPanMath.ClampWithoutJump(value, previous, -100, max);

        Assert.Equal(expected, actual, 6);
    }

    [Theory]
    [InlineData(1.0, 2.0, 2.0)]
    [InlineData(1.0, 0.5, 1.0)]    // never below fitting the frame
    [InlineData(8.0, 2.0, 10.0)]
    [InlineData(0.6, 0.5, 0.6)]    // zoomed out by the mouse: a pinch can't go further out ...
    [InlineData(0.6, 1.5, 0.9)]    // ... but can come back in
    [InlineData(2.0, double.NaN, 2.0)]
    public void GestureScaleStaysWithinLimits(double current, double factor, double expected)
    {
        Assert.Equal(expected, ZoomPanMath.GetGestureScale(current, factor), 6);
    }

    [Fact]
    public void ZoomTranslationKeepsTheAnchorStill()
    {
        // The content point under the anchor before zooming ...
        double translation = -30;
        double anchor = 120;
        double oldScale = 1.5;
        double contentPoint = (anchor - translation) / oldScale;

        double newScale = 3;
        double newTranslation = ZoomPanMath.GetZoomTranslation(translation, anchor, oldScale, newScale);

        // ... is still under it after.
        Assert.Equal(anchor, (contentPoint * newScale) + newTranslation, 6);
    }

    [Fact]
    public void ZoomingOutNearAnEdgeSlidesTheContentBackIntoTheFrame()
    {
        // Showing the right half at 2x; zooming out to 1.5x around the left edge would leave a gap on the right.
        double previous = -400;
        double zoomed = ZoomPanMath.GetZoomTranslation(previous, 0, 2, 1.5);
        Assert.Equal(-300, zoomed, 6);

        double clamped = ZoomPanMath.ClampZoomTranslation(
            zoomed,
            previous,
            ZoomPanMath.GetTranslationRange(400, 2, 400, 0),
            ZoomPanMath.GetTranslationRange(400, 1.5, 400, 0));

        Assert.Equal(-200, clamped, 6);
    }

    [Fact]
    public void ZoomingContentTheMouseDraggedOutDoesNotYankItBack()
    {
        double previous = 150; // dragged well past the left edge at 2x
        double zoomed = ZoomPanMath.GetZoomTranslation(previous, 200, 2, 2.5);

        double clamped = ZoomPanMath.ClampZoomTranslation(
            zoomed,
            previous,
            ZoomPanMath.GetTranslationRange(400, 2, 400, 0),
            ZoomPanMath.GetTranslationRange(400, 2.5, 400, 0));

        Assert.Equal(zoomed, clamped, 6);
    }

    [Theory]
    [InlineData(120, 1.25)]
    [InlineData(-120, 0.8)]
    [InlineData(0, 1.0)]
    [InlineData(240, 1.5625)]
    public void PinchZoomFactorIsPerNotchAndSymmetric(int delta, double expected)
    {
        Assert.Equal(expected, ZoomPanMath.GetPinchZoomFactor(delta), 6);
    }

    [Theory]
    [InlineData(120, 3, 60)]
    [InlineData(-12, 3, -6)]
    [InlineData(120, 6, 120)]
    [InlineData(120, -1, 60)] // "one screen at a time" falls back to the default lines
    public void PanDistanceFollowsTheScrollLinesSetting(int delta, int lines, double expected)
    {
        Assert.Equal(expected, ZoomPanMath.GetPanDistance(delta, lines), 6);
    }

    [Theory]
    [InlineData(120, 1)]
    [InlineData(-120, -1)]
    [InlineData(240, 1)]     // a fast spin is still one step, as it was
    [InlineData(-360, -1)]
    [InlineData(30, 0.25)]   // high-resolution ticks are a fraction of one
    [InlineData(-6, -0.05)]
    [InlineData(0, 0)]
    public void WheelStepFractionIsUnchangedForWholeNotches(int delta, double expected)
    {
        Assert.Equal(expected, ZoomPanMath.GetWheelStepFraction(delta), 6);
    }
}
