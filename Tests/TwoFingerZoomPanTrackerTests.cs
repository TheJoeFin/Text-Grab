using System.Windows;
using Text_Grab.Utilities;

namespace Tests;

public class TwoFingerZoomPanTrackerTests
{
    [Fact]
    public void TwoFingersSlidingTogetherPanWithoutZooming()
    {
        TwoFingerZoomPanTracker tracker = new();
        tracker.Start(new Point(100, 100), new Point(200, 100));

        (Vector pan, double zoom) = tracker.Update(new Point(130, 140), new Point(230, 140), out Point anchor);

        Assert.Equal(new Vector(30, 40), pan);
        Assert.Equal(1, zoom);
        Assert.Equal(new Point(180, 140), anchor);
        Assert.False(tracker.IsZooming);
    }

    [Fact]
    public void SpreadWithinTheSlopDoesNotWobbleTheZoom()
    {
        TwoFingerZoomPanTracker tracker = new();
        tracker.Start(new Point(100, 100), new Point(200, 100));

        (_, double zoom) = tracker.Update(
            new Point(100 - (TwoFingerZoomPanTracker.ZoomSlop / 2), 100),
            new Point(200 + (TwoFingerZoomPanTracker.ZoomSlop / 2), 100),
            out _);

        Assert.Equal(1, zoom);
        Assert.False(tracker.IsZooming);
    }

    [Fact]
    public void SpreadingPastTheSlopZoomsByTheWholeSpreadThenIncrementally()
    {
        TwoFingerZoomPanTracker tracker = new();
        tracker.Start(new Point(100, 100), new Point(200, 100));

        // 100 -> 150 apart: catches up with the fingers from where they started.
        (Vector pan, double zoom) = tracker.Update(new Point(75, 100), new Point(225, 100), out Point anchor);
        Assert.True(tracker.IsZooming);
        Assert.Equal(1.5, zoom, 6);
        Assert.Equal(default, pan);
        Assert.Equal(new Point(150, 100), anchor);

        // 150 -> 300 apart: doubles from there, not from the start.
        (_, zoom) = tracker.Update(new Point(0, 100), new Point(300, 100), out _);
        Assert.Equal(2, zoom, 6);

        // Once zooming, small changes count too.
        (_, zoom) = tracker.Update(new Point(1, 100), new Point(299, 100), out _);
        Assert.Equal(298.0 / 300, zoom, 6);
    }

    [Fact]
    public void PinchingZoomsOut()
    {
        TwoFingerZoomPanTracker tracker = new();
        tracker.Start(new Point(0, 0), new Point(0, 200));

        (_, double zoom) = tracker.Update(new Point(0, 50), new Point(0, 150), out Point anchor);

        Assert.Equal(0.5, zoom, 6);
        Assert.Equal(new Point(0, 100), anchor);
    }

    [Fact]
    public void FingersOnTopOfEachOtherDoNotDivideByNothing()
    {
        TwoFingerZoomPanTracker tracker = new();
        tracker.Start(new Point(100, 100), new Point(100, 100));

        (_, double zoom) = tracker.Update(new Point(100, 100), new Point(100, 100.5), out _);
        Assert.Equal(1, zoom);

        (_, zoom) = tracker.Update(new Point(50, 100), new Point(150, 100), out _);
        Assert.True(double.IsFinite(zoom));
        Assert.Equal(1, zoom);
    }
}
