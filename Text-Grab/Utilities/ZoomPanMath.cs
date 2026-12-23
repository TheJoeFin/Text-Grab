using System;

namespace Text_Grab.Utilities;

/// <summary>
/// The arithmetic behind trackpad and touch navigation of zoomed Grab Frame content: zooming around a point,
/// keeping the content in the frame while panning, and turning wheel deltas into distances and zoom factors.
/// Pure, so it tests without a window or an input device.
/// </summary>
/// <remarks>
/// The content is the zoom border's child, with a scale then a translation applied from its top-left corner, so
/// along one axis it covers [offset + translation, offset + translation + extent * scale], where offset is where
/// layout put it: 0 when it fills the border, more when it is smaller and centered.
/// </remarks>
internal static class ZoomPanMath
{
    /// <summary>One notch of a standard mouse wheel.</summary>
    public const int WheelDelta = 120;

    /// <summary>Pinches don't shrink the content below fitting the frame; there is nothing to see down there.</summary>
    public const double MinGestureScale = 1.0;

    public const double MaxGestureScale = 10.0;

    /// <summary>How much a trackpad pinch worth one wheel notch zooms by.</summary>
    public const double PinchZoomPerNotch = 1.25;

    /// <summary>How far a trackpad slide pans for each line a wheel notch would scroll.</summary>
    public const double PanDipsPerScrollLine = 20;

    private const int DefaultWheelScrollLines = 3;

    /// <summary>
    /// The translations along one axis that keep content larger than the frame covering it, and smaller
    /// content inside it, over the place layout gave it.
    /// </summary>
    /// <param name="extent">The content's unscaled size.</param>
    /// <param name="viewport">The frame's size.</param>
    /// <param name="offset">Where layout put the content in the frame: past 0 when it is smaller and centered.</param>
    public static (double Min, double Max) GetTranslationRange(double extent, double scale, double viewport, double offset)
    {
        if (!double.IsFinite(extent) || extent <= 0
            || !double.IsFinite(scale) || scale <= 0
            || !double.IsFinite(viewport) || !double.IsFinite(offset)
            || scale == 1)
        {
            return (0, 0);
        }

        double scaledExtent = extent * scale;

        // The translations that line the content's edges up with the frame's.
        double toStart = -offset;
        double toEnd = viewport - offset - scaledExtent;
        if (scaledExtent >= viewport)
            return (toEnd, toStart);

        double spare = extent - scaledExtent;
        if (spare > 0)
            return (0, spare);

        // Bigger than its place but smaller than the frame: keep covering the place, without leaving the frame.
        double min = Math.Max(spare, toStart);
        return (min, Math.Max(min, Math.Min(0, toEnd)));
    }

    /// <summary>
    /// Clamps <paramref name="value"/> to [<paramref name="min"/>, <paramref name="max"/>], except that a
    /// <paramref name="previous"/> value already outside the range may stay where it is: content the mouse
    /// dragged out of the frame is never yanked back, but a gesture can't push it further out.
    /// </summary>
    public static double ClampWithoutJump(double value, double previous, double min, double max) =>
        Math.Clamp(value, Math.Min(min, previous), Math.Max(max, previous));

    /// <summary>The scale after zooming by <paramref name="factor"/>, kept within the gesture limits.</summary>
    public static double GetGestureScale(double currentScale, double factor)
    {
        if (!double.IsFinite(factor) || factor <= 0)
            return currentScale;

        return ClampWithoutJump(currentScale * factor, currentScale, MinGestureScale, MaxGestureScale);
    }

    /// <summary>The translation that keeps the content under <paramref name="anchor"/> still while the scale changes.</summary>
    public static double GetZoomTranslation(double translation, double anchor, double oldScale, double newScale) =>
        anchor - ((anchor - translation) * (newScale / oldScale));

    /// <summary>
    /// The translation after zooming, kept in the frame. Content that was in the frame stays in it (zooming
    /// out near an edge slides it back rather than showing the empty frame); content the mouse had already
    /// dragged out may stay out.
    /// </summary>
    public static double ClampZoomTranslation(
        double translation,
        double previousTranslation,
        (double Min, double Max) previousRange,
        (double Min, double Max) range)
    {
        const double tolerance = 0.5;
        bool wasInFrame = previousTranslation >= previousRange.Min - tolerance
            && previousTranslation <= previousRange.Max + tolerance;

        return wasInFrame
            ? Math.Clamp(translation, range.Min, range.Max)
            : ClampWithoutJump(translation, previousTranslation, range.Min, range.Max);
    }

    /// <summary>The zoom factor for a trackpad pinch, which Windows reports as Ctrl + wheel.</summary>
    public static double GetPinchZoomFactor(int wheelDelta) =>
        Math.Pow(PinchZoomPerNotch, (double)wheelDelta / WheelDelta);

    /// <summary>
    /// How far a trackpad slide pans, in DIPs, honoring the system's lines-per-notch setting. Positive for a
    /// wheel scrolled up (or right), which moves the content down (or left), like any scrolled page.
    /// </summary>
    public static double GetPanDistance(int wheelDelta, int wheelScrollLines)
    {
        // WheelScrollLines is -1 when Windows is set to scroll a screen at a time.
        int lines = wheelScrollLines > 0 ? wheelScrollLines : DefaultWheelScrollLines;
        return (double)wheelDelta / WheelDelta * lines * PanDipsPerScrollLine;
    }

    /// <summary>
    /// The part of one wheel step a wheel event is worth, signed: a whole notch or more is one full step as it
    /// always was, while the small ticks of a high-resolution wheel or a touchpad are a fraction of one, so a
    /// stream of them doesn't fire a full step each.
    /// </summary>
    public static double GetWheelStepFraction(int wheelDelta) =>
        Math.Sign(wheelDelta) * Math.Min(1.0, Math.Abs((double)wheelDelta) / WheelDelta);
}
