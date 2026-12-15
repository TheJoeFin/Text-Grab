using System;
using System.Windows;

namespace Text_Grab.Utilities;

/// <summary>
/// Turns two fingers moving on a touch screen into pan and zoom steps: the content follows the point midway
/// between the fingers, and zooms around it as they spread or pinch. Steps are incremental, so whatever else
/// moves the view mid-gesture (a frame freezing and resetting its zoom) isn't undone.
/// Pure state fed positions, so it tests without a touch screen.
/// </summary>
internal sealed class TwoFingerZoomPanTracker
{
    /// <summary>
    /// How far (DIPs) the fingers must spread or pinch before the gesture zooms, so two fingers sliding
    /// together pan without the zoom wobbling.
    /// </summary>
    public const double ZoomSlop = 12;

    // Below this the fingers are on top of each other and their spread says nothing about scale.
    private const double MinSpread = 1;

    private Point lastCentroid;
    private double startSpread;
    private double lastSpread;

    public bool IsZooming { get; private set; }

    public void Start(Point first, Point second)
    {
        lastCentroid = GetCentroid(first, second);
        startSpread = (second - first).Length;
        lastSpread = startSpread;
        IsZooming = false;
    }

    /// <summary>
    /// Feeds the fingers' current positions. Returns how far to pan, then the factor to zoom by around
    /// <paramref name="anchor"/>, the point between the fingers.
    /// </summary>
    public (Vector Pan, double Zoom) Update(Point first, Point second, out Point anchor)
    {
        anchor = GetCentroid(first, second);
        Vector pan = anchor - lastCentroid;
        lastCentroid = anchor;

        double spread = (second - first).Length;

        // Once zooming, the content catches up with the fingers from where they started spreading.
        if (!IsZooming && Math.Abs(spread - startSpread) > ZoomSlop)
            IsZooming = true;

        double zoom = 1;
        if (IsZooming && lastSpread >= MinSpread && spread >= MinSpread)
            zoom = spread / lastSpread;

        if (IsZooming)
            lastSpread = spread;

        return (pan, zoom);
    }

    private static Point GetCentroid(Point first, Point second) =>
        new((first.X + second.X) / 2, (first.Y + second.Y) / 2);
}
