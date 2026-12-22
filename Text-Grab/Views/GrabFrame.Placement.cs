using System;
using System.Windows;
using System.Windows.Media;
using Text_Grab.Utilities;

namespace Text_Grab.Views;

public partial class GrabFrame
{
    /// <summary>A region drawn at least this large on both sides (in DIPs) sizes the frame to fit it.</summary>
    private const double MinimumCaptureLengthToSizeFrame = 20;

    /// <summary>The captured screen region, in physical pixels, to open over once the window has a handle.</summary>
    private Rect? pendingCaptureRegion;

    /// <summary>Where the frame would be had it not been enlarged, and where enlarging put it.</summary>
    private (Rect Original, Rect Enlarged)? smallGrabBounds;

    /// <summary>
    /// Opens the frame over the region it was captured from, enlarged if the region is small and the
    /// setting is on. Call before <see cref="Window.Show"/>.
    /// </summary>
    /// <param name="captureRegion">The captured region in physical screen pixels.</param>
    public void OpenOverCapture(Rect captureRegion)
    {
        pendingCaptureRegion = captureRegion;

        // Start near the region so the window is created on its monitor; OnSourceInitialized is exact.
        WindowStartupLocation = WindowStartupLocation.Manual;
        DpiScale dpi = VisualTreeHelper.GetDpi(this);
        Left = captureRegion.Left / dpi.DpiScaleX;
        Top = captureRegion.Top / dpi.DpiScaleY;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        if (pendingCaptureRegion is Rect captureRegion)
        {
            pendingCaptureRegion = null;
            PlaceOverCapture(captureRegion);
        }
        else
        {
            ScreenPlacement.EnsureOnScreen(this);
        }
    }

    private void PlaceOverCapture(Rect captureRegion)
    {
        Rect current = ScreenPlacement.GetPhysicalBounds(this);
        if (current.IsEmpty)
            return;

        // Get onto the capture's monitor first, so its scale is the one used below.
        ScreenPlacement.SetPhysicalBounds(this, new Rect(captureRegion.TopLeft, current.Size));
        current = ScreenPlacement.GetPhysicalBounds(this);

        DpiScale dpi = VisualTreeHelper.GetDpi(this);
        Thickness frameEdges = GetFrameEdges(dpi);
        Size minimumSize = new(MinWidth * dpi.DpiScaleX, MinHeight * dpi.DpiScaleY);
        Size captureSize = new(captureRegion.Width / dpi.DpiScaleX, captureRegion.Height / dpi.DpiScaleY);

        double scale = DefaultSettings.GrabFrameEnlargeSmallGrabs
            ? GrabFrameViewScaleUtilities.GetSmallGrabScale(captureSize)
            : 1;

        // A click or a sliver of a region says nothing about a useful size, so keep the last used one.
        bool canSizeToCapture = captureSize.Width > MinimumCaptureLengthToSizeFrame
            && captureSize.Height > MinimumCaptureLengthToSizeFrame;
        Rect original = canSizeToCapture
            ? GrabFrameViewScaleUtilities.GetWindowRectAroundCapture(captureRegion, 1, frameEdges, minimumSize)
            : new Rect(
                captureRegion.Left - frameEdges.Left,
                captureRegion.Top - frameEdges.Top,
                current.Width,
                current.Height);

        Size minimumEnlargedSize = new(
            Math.Max(minimumSize.Width, Math.Ceiling(GrabFrameViewScaleUtilities.MinimumEnlargedWindowWidth * dpi.DpiScaleX)),
            minimumSize.Height);
        Rect target = scale > 1
            ? GrabFrameViewScaleUtilities.GetWindowRectAroundCapture(captureRegion, scale, frameEdges, minimumEnlargedSize)
            : original;

        ScreenPlacement.SetPhysicalBounds(this, target);
        ScreenPlacement.EnsureOnScreen(this);

        smallGrabBounds = scale > 1 ? (original, ScreenPlacement.GetPhysicalBounds(this)) : null;
    }

    /// <summary>
    /// Once unfrozen the frame reads the screen behind it, so an enlarged frame would cover more than
    /// was grabbed. Puts it back over the grabbed region, unless it has been moved or resized since.
    /// </summary>
    private void RestoreBoundsBeforeEnlarging()
    {
        if (smallGrabBounds is not (Rect original, Rect enlarged))
            return;

        smallGrabBounds = null;

        if (WindowState != WindowState.Normal
            || !ScreenPlacement.AreClose(ScreenPlacement.GetPhysicalBounds(this), enlarged))
        {
            return;
        }

        ScreenPlacement.SetPhysicalBounds(this, original);
        ScreenPlacement.EnsureOnScreen(this);
    }

    /// <summary>The space the title bar, bottom bar and borders take up around the content, in physical pixels.</summary>
    private Thickness GetFrameEdges(DpiScale dpi)
    {
        Size nonContentSize = GetGrabFrameNonContentSize();
        Point contentOffset = RectanglesBorder.TranslatePoint(new Point(0, 0), this);
        double left = Math.Clamp(contentOffset.X, 0, nonContentSize.Width);
        double top = Math.Clamp(contentOffset.Y, 0, nonContentSize.Height);

        return new Thickness(
            left * dpi.DpiScaleX,
            top * dpi.DpiScaleY,
            (nonContentSize.Width - left) * dpi.DpiScaleX,
            (nonContentSize.Height - top) * dpi.DpiScaleY);
    }

    private void EnsureMinimumLoadedDocumentWindowSize()
    {
        if (!isLoadedVisualDocument || WindowState != WindowState.Normal)
            return;

        Rect current = ScreenPlacement.GetPhysicalBounds(this);
        if (current.IsEmpty)
            return;

        DpiScale dpi = VisualTreeHelper.GetDpi(this);
        Rect target = GrabFrameViewScaleUtilities.GetMinimumWindowRect(
            current,
            new Size(
                GrabFrameViewScaleUtilities.MinimumLoadedDocumentWindowWidth * dpi.DpiScaleX,
                GrabFrameViewScaleUtilities.MinimumLoadedDocumentWindowHeight * dpi.DpiScaleY),
            ScreenPlacement.GetBestWorkArea(current, ScreenPlacement.GetWorkAreas()));

        if (!ScreenPlacement.AreClose(current, target))
            ScreenPlacement.SetPhysicalBounds(this, target);
    }
}
