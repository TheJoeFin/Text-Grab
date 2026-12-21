using Text_Grab.Utilities;

namespace Tests;

public class TouchpadWheelRoutingTests
{
    [Theory]
    [InlineData(false, false, false, GrabFrameWheelAction.MouseWheel)]
    [InlineData(false, false, true, GrabFrameWheelAction.MouseWheel)]   // Ctrl + a mouse wheel, whole notches or not: unchanged
    [InlineData(true, false, false, GrabFrameWheelAction.PanVertical)]
    [InlineData(true, false, true, GrabFrameWheelAction.PinchZoom)]     // touchpad pinches come as Ctrl + wheel
    [InlineData(true, true, false, GrabFrameWheelAction.PanHorizontal)]
    [InlineData(false, true, false, GrabFrameWheelAction.PanHorizontal)] // a tilted mouse wheel
    [InlineData(true, true, true, GrabFrameWheelAction.PanHorizontal)]
    public void ClassifiesWheelMessages(bool isTouchpad, bool isHorizontal, bool isCtrlDown, GrabFrameWheelAction expected)
    {
        Assert.Equal(expected, TouchpadWheelRouting.Classify(isTouchpad, isHorizontal, isCtrlDown));
    }

    [Fact]
    public void MouseWheelIsNeverATouchpad()
    {
        TouchpadWheelRouting routing = new();

        Assert.False(routing.IsTouchpad(WheelInputSource.Mouse, 1000));
        Assert.False(routing.IsTouchpad(WheelInputSource.Unknown, 1010));
        Assert.False(routing.IsTouchpad(WheelInputSource.Other, 1020));
    }

    [Fact]
    public void MomentumAfterATouchpadSlideStaysPartOfIt()
    {
        TouchpadWheelRouting routing = new();

        Assert.True(routing.IsTouchpad(WheelInputSource.Touchpad, 1000));

        // The tail after the fingers lift, which Windows labels as the mouse's, while it keeps coming ...
        Assert.True(routing.IsTouchpad(WheelInputSource.Unknown, 1100));
        Assert.True(routing.IsTouchpad(WheelInputSource.Mouse, 1100 + TouchpadWheelRouting.GestureGapMilliseconds));
        Assert.True(routing.IsTouchpad(WheelInputSource.Mouse, 1400 + TouchpadWheelRouting.GestureGapMilliseconds));

        // ... until it pauses: then the mouse wheel is the mouse again.
        Assert.False(routing.IsTouchpad(WheelInputSource.Mouse, 1401 + (2 * TouchpadWheelRouting.GestureGapMilliseconds)));
    }

    [Fact]
    public void AMouseWheelTurnedRightAfterASlideDoesNotPanForever()
    {
        TouchpadWheelRouting routing = new();
        Assert.True(routing.IsTouchpad(WheelInputSource.Touchpad, 1000));

        long limit = 1000 + TouchpadWheelRouting.MomentumMilliseconds;
        for (long time = 1100; time <= limit; time += 100)
            Assert.True(routing.IsTouchpad(WheelInputSource.Mouse, time));

        // No pause between the ticks, but nothing more from the touchpad either: it is the mouse, and stays it.
        for (long time = limit + 100; time <= limit + 1000; time += 100)
            Assert.False(routing.IsTouchpad(WheelInputSource.Mouse, time));

        Assert.True(routing.IsTouchpad(WheelInputSource.Touchpad, limit + 1100));
    }

    [Fact]
    public void TouchpadFingersCountWhileTheyAreDown()
    {
        TouchpadWheelRouting routing = new();
        Assert.False(routing.HasTouchpadContact(1000));

        routing.TouchpadContactDown(7, 1000);
        routing.TouchpadContactDown(8, 1000);
        routing.PointerUpdated(7, 1020);
        Assert.True(routing.HasTouchpadContact(1030));

        routing.PointerGone(7);
        Assert.True(routing.HasTouchpadContact(1040));

        routing.PointerGone(8);
        Assert.False(routing.HasTouchpadContact(1050));
    }

    [Fact]
    public void AFingerThatStillMovesStaysDown()
    {
        TouchpadWheelRouting routing = new();
        routing.TouchpadContactDown(7, 1000);

        for (long time = 1000; time <= 5000; time += 250)
        {
            routing.PointerUpdated(7, time);
            Assert.True(routing.HasTouchpadContact(time + 20));
        }
    }

    [Fact]
    public void AFingerWhoseUpWasMissedIsForgotten()
    {
        TouchpadWheelRouting routing = new();
        routing.TouchpadContactDown(7, 1000);

        // No up ever comes. Once it has been silent long enough the mouse wheel is the mouse again, and a finger
        // that is not the touchpad's (another pointer moving) doesn't keep it alive.
        routing.PointerUpdated(99, 1000 + TouchpadWheelRouting.ContactSilenceMilliseconds);
        Assert.False(routing.HasTouchpadContact(1001 + TouchpadWheelRouting.ContactSilenceMilliseconds));

        // ... and stays forgotten, even if a late update for it turns up.
        routing.PointerUpdated(7, 1600);
        Assert.False(routing.HasTouchpadContact(1610));
    }

    [Fact]
    public void AClockGoingBackwardsDoesNotExtendTheGesture()
    {
        TouchpadWheelRouting routing = new();
        Assert.True(routing.IsTouchpad(WheelInputSource.Touchpad, 5000));

        Assert.False(routing.IsTouchpad(WheelInputSource.Mouse, 4000));
    }
}
