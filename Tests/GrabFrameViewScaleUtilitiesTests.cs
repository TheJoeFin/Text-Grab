using System.Windows;
using Text_Grab.Utilities;

namespace Tests;

public class GrabFrameViewScaleUtilitiesTests
{
    [Theory]
    [InlineData(1.0, 1, 1.25)]
    [InlineData(1.0, -1, 0.75)]
    [InlineData(0.5, -1, 0.5)]
    [InlineData(5.0, 1, 5.0)]
    public void StepScale_AdjustsAndClampsAsExpected(double currentScale, int direction, double expected)
    {
        double actual = GrabFrameViewScaleUtilities.StepScale(currentScale, direction);

        Assert.Equal(expected, actual, 3);
    }

    [Theory]
    [InlineData(320, 60, 2.0)] // limited by width
    [InlineData(100, 120, 3.0)] // limited by height
    [InlineData(80, 20, 4.0)] // limited by the maximum
    [InlineData(560, 100, 1.0)] // too little to gain
    [InlineData(1200, 40, 1.0)] // already wide
    [InlineData(40, 800, 1.0)] // already tall
    [InlineData(1, 1, 1.0)] // a click
    [InlineData(200, 3, 1.0)]
    public void GetSmallGrabScale_EnlargesOnlySmallRegions(double width, double height, double expected)
    {
        Assert.Equal(expected, GrabFrameViewScaleUtilities.GetSmallGrabScale(new Size(width, height)), 3);
    }

    [Fact]
    public void GetWindowRectAroundCapture_AtFullSizePutsContentExactlyOverCapture()
    {
        Rect actual = GrabFrameViewScaleUtilities.GetWindowRectAroundCapture(
            new Rect(500, 400, 300, 200), 1, new Thickness(3, 37, 3, 40), new Size(150, 150));

        Assert.Equal(new Rect(497, 363, 306, 277), actual);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public void GetWindowRectAroundCapture_KeepsContentCenteredOnCapture(double scale)
    {
        Rect capture = new(500, 400, 60, 20);
        Thickness edges = new(3, 37, 3, 40);

        Rect actual = GrabFrameViewScaleUtilities.GetWindowRectAroundCapture(capture, scale, edges, new Size(150, 150));

        double contentCenterX = actual.Left + edges.Left + ((actual.Width - edges.Left - edges.Right) / 2);
        double contentCenterY = actual.Top + edges.Top + ((actual.Height - edges.Top - edges.Bottom) / 2);
        Assert.Equal(530, contentCenterX, 3);
        Assert.Equal(410, contentCenterY, 3);
        Assert.True(actual.Width >= 150 && actual.Height >= 150);
    }

    [Fact]
    public void GetMinimumWindowRect_LeavesLargeWindowUnchanged()
    {
        Rect currentWindowRect = new(300, 200, 900, 700);
        Size minimumWindowSize = new(
            GrabFrameViewScaleUtilities.MinimumLoadedDocumentWindowWidth,
            GrabFrameViewScaleUtilities.MinimumLoadedDocumentWindowHeight);
        Rect workArea = new(0, 0, 1920, 1080);

        Rect actual = GrabFrameViewScaleUtilities.GetMinimumWindowRect(currentWindowRect, minimumWindowSize, workArea);

        Assert.Equal(currentWindowRect, actual);
    }

    [Fact]
    public void GetMinimumWindowRect_ExpandsAndCentersWithinWorkArea()
    {
        Rect currentWindowRect = new(500, 250, 400, 300);
        Size minimumWindowSize = new(
            GrabFrameViewScaleUtilities.MinimumLoadedDocumentWindowWidth,
            GrabFrameViewScaleUtilities.MinimumLoadedDocumentWindowHeight);
        Rect workArea = new(0, 0, 1920, 1080);

        Rect actual = GrabFrameViewScaleUtilities.GetMinimumWindowRect(currentWindowRect, minimumWindowSize, workArea);

        Assert.Equal(new Rect(300, 175, 800, 450), actual);
    }

    [Fact]
    public void GetMinimumWindowRect_ClampsExpandedWindowInsideWorkArea()
    {
        Rect currentWindowRect = new(1500, 700, 400, 300);
        Size minimumWindowSize = new(
            GrabFrameViewScaleUtilities.MinimumLoadedDocumentWindowWidth,
            GrabFrameViewScaleUtilities.MinimumLoadedDocumentWindowHeight);
        Rect workArea = new(0, 0, 1920, 1080);

        Rect actual = GrabFrameViewScaleUtilities.GetMinimumWindowRect(currentWindowRect, minimumWindowSize, workArea);

        Assert.Equal(new Rect(1120, 625, 800, 450), actual);
    }
}
