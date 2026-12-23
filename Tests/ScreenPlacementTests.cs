using System.Windows;
using Text_Grab.Utilities;

namespace Tests;

public class ScreenPlacementTests
{
    // A 4K screen at 200% with its taskbar, and a 1080p screen at 100% to the left of it and lower down.
    private static readonly Rect Primary = new(0, 0, 3840, 2064);
    private static readonly Rect Secondary = new(-1920, 600, 1920, 1040);
    private static readonly Rect[] WorkAreas = [Primary, Secondary];

    [Theory]
    [InlineData(100, 100, 800, 600)]
    [InlineData(-1900, 700, 800, 600)]
    [InlineData(-400, 700, 800, 600)] // spans both screens, all of it visible
    [InlineData(0, 0, 3840, 2064)]
    public void GetOnScreenRect_LeavesVisibleWindowAlone(double left, double top, double width, double height)
    {
        Rect window = new(left, top, width, height);

        Assert.Equal(window, ScreenPlacement.GetOnScreenRect(window, WorkAreas));
    }

    [Theory]
    [InlineData(100, -40, 100, 0)] // title bar above the screen
    [InlineData(3700, 100, 3040, 100)] // off the right edge
    [InlineData(100, 2000, 100, 1464)] // behind the taskbar and below
    [InlineData(9000, 9000, 3040, 1464)] // on a screen that is gone
    [InlineData(-2600, 700, -1920, 700)] // off the left edge of the second screen
    [InlineData(-1000, 300, -1000, 600)] // in the gap above the second screen
    public void GetOnScreenRect_MovesWindowFullyOntoBestScreen(double left, double top, double expectedLeft, double expectedTop)
    {
        Rect actual = ScreenPlacement.GetOnScreenRect(new Rect(left, top, 800, 600), WorkAreas);

        Assert.Equal(new Rect(expectedLeft, expectedTop, 800, 600), actual);
    }

    [Fact]
    public void GetOnScreenRect_ShrinksWindowLargerThanScreen()
    {
        Rect actual = ScreenPlacement.GetOnScreenRect(new Rect(-1800, 650, 1700, 1500), WorkAreas);

        Assert.Equal(new Rect(-1800, 600, 1700, 1040), actual);
    }

    [Fact]
    public void GetOnScreenRect_WithoutScreensLeavesWindowAlone()
    {
        Rect window = new(9000, 9000, 800, 600);

        Assert.Equal(window, ScreenPlacement.GetOnScreenRect(window, []));
    }

    [WpfTheory]
    [InlineData(-300, -200)]
    [InlineData(100000, 100000)]
    [InlineData(-100000, 50)]
    public void EnsureOnScreen_BringsRealWindowOntoAScreenBeforeItShows(double left, double top)
    {
        Window window = new()
        {
            ShowInTaskbar = false,
            ShowActivated = false,
            WindowStyle = WindowStyle.None,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = left,
            Top = top,
            Width = 320,
            Height = 240,
        };
        window.SourceInitialized += (_, _) => ScreenPlacement.EnsureOnScreen(window);

        try
        {
            window.Show();

            Rect bounds = ScreenPlacement.GetPhysicalBounds(window);
            Assert.Contains(ScreenPlacement.GetWorkAreas(), workArea => workArea.Contains(bounds));
            Assert.Equal(320, window.Width, 1.0);
            Assert.Equal(240, window.Height, 1.0);
        }
        finally
        {
            window.Close();
        }
    }
}
