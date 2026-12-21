using System.Collections.Generic;

namespace Text_Grab.Utilities;

/// <summary>Where a wheel message came from.</summary>
public enum WheelInputSource
{
    /// <summary>Windows didn't say (injected or system-generated input, or the call failed).</summary>
    Unknown,
    /// <summary>
    /// A mouse, or so Windows says: it labels a precision touchpad's gestures as mouse wheel messages too.
    /// </summary>
    Mouse,
    /// <summary>A touchpad's fingers were down on the window when the wheel message came.</summary>
    Touchpad,
    Other,
}

/// <summary>What the Grab Frame does with one wheel message.</summary>
public enum GrabFrameWheelAction
{
    /// <summary>A mouse wheel: the existing handlers do what the scroll wheel setting says.</summary>
    MouseWheel,
    /// <summary>A trackpad pinch, which Windows sends as Ctrl + wheel in whole notches: zoom around the pointer.</summary>
    PinchZoom,
    /// <summary>A trackpad slide up or down: pan the zoomed content.</summary>
    PanVertical,
    /// <summary>A trackpad slide sideways, or a mouse wheel tilted: pan the zoomed content.</summary>
    PanHorizontal,
}

/// <summary>
/// Tells trackpad gestures from a mouse wheel. A precision touchpad turns a two-finger slide into a stream of
/// small wheel messages (sideways ones as horizontal wheel messages) and a pinch into Ctrl + wheel messages, so
/// without this every tick of a slide would resize or zoom the frame by a wheel step. Windows labels all of them
/// as coming from the mouse; the window learns they are the touchpad's from its fingers being down (see
/// GrabFrame.Gestures.cs). A wheel message alone can't tell: a high-resolution mouse wheel also sends parts of a
/// notch, so the size of the delta is never used to guess.
/// </summary>
internal sealed class TouchpadWheelRouting
{
    /// <summary>
    /// A trackpad slide ends with a tail of momentum messages, which Windows may not label as the touchpad's.
    /// Any wheel message this soon after the gesture's last one belongs to it, up to
    /// <see cref="MomentumMilliseconds"/>.
    /// </summary>
    public const int GestureGapMilliseconds = 300;

    /// <summary>
    /// Fingers on the touchpad report a pointer update before every wheel message they cause. Tracked fingers
    /// silent this long are forgotten, in case one went up without this window hearing it (a system gesture
    /// taking over, say): a stale finger would otherwise turn every later mouse wheel into a pan.
    /// </summary>
    public const int ContactSilenceMilliseconds = 500;

    /// <summary>
    /// How long after the last message known to be the touchpad's its momentum can go on. A mouse wheel turned
    /// right after a slide is taken for momentum, so without a limit scrolling on would keep panning.
    /// </summary>
    public const int MomentumMilliseconds = 1500;

    // The last message taken as part of the gesture, and the last one known to be the touchpad's.
    private long lastGestureTime;
    private long lastTouchpadTime;
    private bool hasTouchpadTime;

    private readonly HashSet<uint> touchpadContacts = [];
    private long lastContactTime;

    /// <summary>A touchpad finger went down on the window.</summary>
    public void TouchpadContactDown(uint pointerId, long time)
    {
        touchpadContacts.Add(pointerId);
        lastContactTime = time;
    }

    /// <summary>A pointer moved; it counts only if it is one of the touchpad's fingers.</summary>
    public void PointerUpdated(uint pointerId, long time)
    {
        if (touchpadContacts.Contains(pointerId))
            lastContactTime = time;
    }

    /// <summary>A pointer went up, left the window or lost its capture.</summary>
    public void PointerGone(uint pointerId) => touchpadContacts.Remove(pointerId);

    /// <summary>Whether a touchpad finger is down on the window and still reporting at <paramref name="time"/>.</summary>
    public bool HasTouchpadContact(long time)
    {
        if (touchpadContacts.Count == 0)
            return false;

        if (time - lastContactTime is >= 0 and <= ContactSilenceMilliseconds)
            return true;

        touchpadContacts.Clear();
        return false;
    }

    public void ClearContacts() => touchpadContacts.Clear();

    /// <summary>
    /// Whether a wheel message from <paramref name="source"/> at <paramref name="time"/> (milliseconds, any
    /// steady clock) is part of a trackpad gesture.
    /// </summary>
    public bool IsTouchpad(WheelInputSource source, long time)
    {
        if (source == WheelInputSource.Touchpad)
        {
            lastGestureTime = time;
            lastTouchpadTime = time;
            hasTouchpadTime = true;
            return true;
        }

        bool isMomentum = hasTouchpadTime
            && time - lastGestureTime is >= 0 and <= GestureGapMilliseconds
            && time - lastTouchpadTime <= MomentumMilliseconds;

        if (isMomentum)
            lastGestureTime = time;
        else
            hasTouchpadTime = false;

        return isMomentum;
    }

    public static GrabFrameWheelAction Classify(bool isTouchpad, bool isHorizontal, bool isCtrlDown)
    {
        // Only trackpads and tilting mouse wheels scroll sideways, and the Grab Frame had no use for it before.
        if (isHorizontal)
            return GrabFrameWheelAction.PanHorizontal;

        if (!isTouchpad)
            return GrabFrameWheelAction.MouseWheel;

        return isCtrlDown ? GrabFrameWheelAction.PinchZoom : GrabFrameWheelAction.PanVertical;
    }
}
