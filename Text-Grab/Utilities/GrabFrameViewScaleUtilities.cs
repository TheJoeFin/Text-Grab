using System;
using System.Windows;
using Text_Grab;

namespace Text_Grab.Utilities;

public static class GrabFrameViewScaleUtilities
{
    public const double MaximumLoadedDocumentScale = 5.0;
    public const double MinimumLoadedDocumentScale = 0.5;
    public const double MinimumLoadedDocumentWindowHeight = 450;
    public const double MinimumLoadedDocumentWindowWidth = 800;
    public const double ScaleStep = 0.25;

    public const double ComfortableGrabHeight = 360;
    public const double ComfortableGrabWidth = 640;
    public const double MaximumSmallGrabScale = 4.0;
    /// <summary>Narrower than this, the frame starts hiding its bottom bar controls.</summary>
    public const double MinimumEnlargedWindowWidth = 480;
    /// <summary>Anything shorter than this on a side is a click, not a drawn region.</summary>
    public const double MinimumEnlargeableGrabLength = 6;
    /// <summary>A smaller gain than this isn't worth moving the frame off what was captured.</summary>
    public const double MinimumSmallGrabScale = 1.25;

    public static double CoerceScale(double scale)
    {
        if (!double.IsFinite(scale))
            return 1.0;

        return Math.Clamp(scale, MinimumLoadedDocumentScale, MaximumLoadedDocumentScale);
    }

    public static Rect GetMinimumWindowRect(Rect currentWindowRect, Size minimumWindowSize, Rect workArea)
    {
        if (!currentWindowRect.IsGood())
            return currentWindowRect;

        double targetWidth = Math.Max(currentWindowRect.Width, minimumWindowSize.Width);
        double targetHeight = Math.Max(currentWindowRect.Height, minimumWindowSize.Height);

        double centerX = currentWindowRect.Left + (currentWindowRect.Width / 2.0);
        double centerY = currentWindowRect.Top + (currentWindowRect.Height / 2.0);

        Rect desiredRect = new(
            centerX - (targetWidth / 2.0),
            centerY - (targetHeight / 2.0),
            targetWidth,
            targetHeight);

        return ScreenPlacement.FitWithin(desiredRect, workArea);
    }

    /// <summary>
    /// How much to enlarge a capture (sized in DIPs) so it is comfortable to read and edit: up to
    /// <see cref="MaximumSmallGrabScale"/>, within the comfortable size. Returns 1 for a capture that is
    /// already big enough, or too small to be more than a click.
    /// </summary>
    public static double GetSmallGrabScale(Size captureSize)
    {
        if (captureSize.IsEmpty
            || captureSize.Width < MinimumEnlargeableGrabLength
            || captureSize.Height < MinimumEnlargeableGrabLength)
        {
            return 1;
        }

        double scale = Math.Min(
            ComfortableGrabWidth / captureSize.Width,
            ComfortableGrabHeight / captureSize.Height);

        return scale < MinimumSmallGrabScale ? 1 : Math.Min(scale, MaximumSmallGrabScale);
    }

    /// <summary>
    /// The window bounds that keep the content area centered on <paramref name="captureRect"/> with the
    /// capture shown at <paramref name="scale"/>. All values must be in the same units.
    /// </summary>
    /// <param name="frameEdges">The space the window's own controls take up on each side of the content.</param>
    public static Rect GetWindowRectAroundCapture(Rect captureRect, double scale, Thickness frameEdges, Size minimumWindowSize)
    {
        double edgesWidth = frameEdges.Left + frameEdges.Right;
        double edgesHeight = frameEdges.Top + frameEdges.Bottom;
        double width = Math.Max((captureRect.Width * scale) + edgesWidth, minimumWindowSize.Width);
        double height = Math.Max((captureRect.Height * scale) + edgesHeight, minimumWindowSize.Height);

        double centerX = captureRect.Left + (captureRect.Width / 2.0);
        double centerY = captureRect.Top + (captureRect.Height / 2.0);

        return new Rect(
            centerX - ((width - edgesWidth) / 2.0) - frameEdges.Left,
            centerY - ((height - edgesHeight) / 2.0) - frameEdges.Top,
            width,
            height);
    }

    public static double StepScale(double currentScale, int direction)
    {
        double coercedScale = CoerceScale(currentScale);
        int normalizedDirection = direction switch
        {
            < 0 => -1,
            > 0 => 1,
            _ => 0
        };

        if (normalizedDirection == 0)
            return coercedScale;

        return CoerceScale(coercedScale + (normalizedDirection * ScaleStep));
    }
}
