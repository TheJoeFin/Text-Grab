using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using System.Windows.Threading;
using Text_Grab.Controls;
using Text_Grab.Utilities;

namespace Text_Grab.Views;

/// <summary>
/// Trackpad and touch screen navigation of the Grab Frame's content.
/// <list type="bullet">
/// <item>Trackpad: a two-finger slide pans zoomed content and a pinch zooms it. Precision touchpads send both
/// as wheel messages that Windows labels as the mouse's, so they are told apart from a mouse wheel by the
/// touchpad's fingers being down on the window (Windows 11 24H2 and later; before that, trackpad gestures
/// follow the scroll wheel setting).</item>
/// <item>Touch screen: two fingers pan and pinch. One finger keeps doing what the mouse does (drag to select
/// words, tap a word), so when a second finger lands, whatever the first one started is undone.</item>
/// </list>
/// The mouse wheel is untouched: it still does what the scroll wheel setting says.
/// </summary>
public partial class GrabFrame
{
    private const int WmMouseWheel = 0x020A;
    private const int WmMouseHWheel = 0x020E;
    private const int MkControl = 0x0008;
    private const int WmPointerUpdate = 0x0245;
    private const int WmPointerDown = 0x0246;
    private const int WmPointerUp = 0x0247;
    private const int WmPointerLeave = 0x024A;
    private const int WmPointerCaptureChanged = 0x024C;
    private const uint PtTouchpad = 5;

    // INPUT_MESSAGE_DEVICE_TYPE
    private const int ImdtUnavailable = 0x00;
    private const int ImdtMouse = 0x02;
    private const int ImdtTouchpad = 0x10;

    private HwndSource? gestureWindowSource;
    private bool isGestureInputAttached;
    private bool isTouchpadCapableWindow;
    /// <summary>
    /// Windows labels a touchpad's wheel messages as the mouse's. A window registered as touchpad capable also
    /// gets the touchpad's fingers as pointers (down, moving, up; never a one-finger cursor move), so wheel
    /// messages that come while they are down are the touchpad's. This tracks them.
    /// </summary>
    private readonly TouchpadWheelRouting touchpadWheelRouting = new();

    /// <summary>
    /// The message time of a trackpad wheel tick that landed outside the content, so the window's wheel
    /// handler leaves it to the controls there instead of resizing or zooming the frame by a whole step.
    /// </summary>
    private int? touchpadWheelTimeOutsideContent;

    // Touches that went down on the content, and where they are now (in MainZoomBorder coordinates).
    private readonly Dictionary<TouchDevice, Point> contentTouches = [];
    private readonly TwoFingerZoomPanTracker twoFingerTracker = new();
    private TouchDevice? firstNavigationTouch;
    private TouchDevice? secondNavigationTouch;

    /// <summary>Two fingers are panning and pinching right now.</summary>
    private bool isTouchNavigating;

    /// <summary>One or both of those fingers moved and the view hasn't followed yet.</summary>
    private bool isTouchNavigationMovePending;

    /// <summary>
    /// A finger went down to place a table divider, which happens when it lifts: until then a second finger can
    /// still turn it into a pinch.
    /// </summary>
    private bool isTouchPlacementPending;

    /// <summary>
    /// From a second finger landing until the touch is over: the first finger's input, which WPF also sends
    /// as mouse input, belongs to the pinch and must not select words, even after the pinch ends.
    /// </summary>
    private bool isTouchNavigationSession;

    private TouchSelectionSnapshot? touchSelectionSnapshot;

    private sealed record TouchSelectionSnapshot(
        HashSet<WordBorder> SelectedWordBorders,
        HashSet<PdfTextLineOverlay> SelectedPdfTextLines,
        bool IsSearchSelectionOverridden,
        IInputElement? FocusedElement);

    [StructLayout(LayoutKind.Sequential)]
    private struct InputMessageSource
    {
        public int DeviceType;
        public int OriginId;
    }

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetCurrentInputMessageSource(out InputMessageSource inputMessageSource);

    [LibraryImport("user32.dll")]
    private static partial int GetMessageTime();

    // Windows 11 24H2 and later.
    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool RegisterTouchpadCapableWindow(IntPtr hwnd, [MarshalAs(UnmanagedType.Bool)] bool enable);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetPointerType(uint pointerId, out uint pointerType);

    private void AttachGestureInput()
    {
        if (isGestureInputAttached)
            return;

        isGestureInputAttached = true;

        if (PresentationSource.FromVisual(this) is HwndSource source)
        {
            gestureWindowSource = source;
            source.AddHook(GestureWindowMessageHook);
            source.AddHook(MoveWindowMessageHook);
            isTouchpadCapableWindow = TrySetTouchpadCapable(source.Handle, true);
        }

        PreviewTouchDown += Window_PreviewTouchDown;
        PreviewTouchMove += Window_PreviewTouchMove;
        PreviewTouchUp += Window_PreviewTouchUp;
        MainZoomBorder.LostTouchCapture += MainZoomBorder_LostTouchCapture;
        PreviewMouseDown += Window_PreviewMouseButtonDuringTouchNavigation;
        PreviewMouseUp += Window_PreviewMouseButtonDuringTouchNavigation;
        PreviewMouseMove += Window_PreviewMouseMoveDuringTouchNavigation;
        PreviewStylusSystemGesture += Window_PreviewStylusSystemGestureDuringTouchNavigation;
    }

    private void DetachGestureInput()
    {
        if (!isGestureInputAttached)
            return;

        isGestureInputAttached = false;
        if (gestureWindowSource is HwndSource source)
        {
            source.RemoveHook(GestureWindowMessageHook);
            source.RemoveHook(MoveWindowMessageHook);
            if (isTouchpadCapableWindow && !source.IsDisposed)
                TrySetTouchpadCapable(source.Handle, false);
        }

        gestureWindowSource = null;
        isTouchpadCapableWindow = false;
        touchpadWheelRouting.ClearContacts();

        EndTouchNavigation();
        contentTouches.Clear();
        touchSelectionSnapshot = null;
        isTouchNavigationSession = false;

        PreviewTouchDown -= Window_PreviewTouchDown;
        PreviewTouchMove -= Window_PreviewTouchMove;
        PreviewTouchUp -= Window_PreviewTouchUp;
        MainZoomBorder.LostTouchCapture -= MainZoomBorder_LostTouchCapture;
        PreviewMouseDown -= Window_PreviewMouseButtonDuringTouchNavigation;
        PreviewMouseUp -= Window_PreviewMouseButtonDuringTouchNavigation;
        PreviewMouseMove -= Window_PreviewMouseMoveDuringTouchNavigation;
        PreviewStylusSystemGesture -= Window_PreviewStylusSystemGestureDuringTouchNavigation;
    }

    /// <summary>Zooms the content around a point, freezing a live frame first since only a still image can zoom.</summary>
    private void ZoomContentByGesture(Point anchorInZoomBorder, double factor)
    {
        // As the Zoom scroll setting does. Freezing resets the view, so it has to come before the zoom.
        if (factor > 1 && !IsFreezeMode)
            FreezeGrabFrame();

        MainZoomBorder.ZoomAt(anchorInZoomBorder, factor);

        // Space pans zoomed content with the mouse; a focused button would take the Space press instead.
        if (MainZoomBorder.CanPan)
            MoveKeyboardFocusFromButtonBase();
    }

    #region Trackpad

    /// <summary>
    /// Asks Windows to tell this window when the touchpad's fingers go down and up on it. Its gestures still come
    /// as the same wheel messages, so nothing else changes. Returns false on Windows before 11 24H2, which lacks it.
    /// </summary>
    private static bool TrySetTouchpadCapable(IntPtr hwnd, bool enable)
    {
        try
        {
            return RegisterTouchpadCapableWindow(hwnd, enable);
        }
        catch (EntryPointNotFoundException)
        {
            return false;
        }
    }

    private void TrackTouchpadPointer(int msg, IntPtr wParam)
    {
        uint pointerId = (uint)(wParam.ToInt64() & 0xFFFF);
        long now = Environment.TickCount64;

        switch (msg)
        {
            case WmPointerDown:
                if (GetPointerType(pointerId, out uint pointerType) && pointerType == PtTouchpad)
                    touchpadWheelRouting.TouchpadContactDown(pointerId, now);
                break;
            case WmPointerUpdate:
                touchpadWheelRouting.PointerUpdated(pointerId, now);
                break;
            default:
                // Up, or gone from this window some other way: either way its wheel messages are over.
                touchpadWheelRouting.PointerGone(pointerId);
                break;
        }
    }

    private IntPtr GestureWindowMessageHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg is WmPointerDown or WmPointerUpdate or WmPointerUp or WmPointerLeave or WmPointerCaptureChanged)
        {
            // Only watched, never handled: Windows still turns the touchpad's gestures into wheel messages.
            if (isTouchpadCapableWindow)
                TrackTouchpadPointer(msg, wParam);

            return IntPtr.Zero;
        }

        if (handled || msg is not (WmMouseWheel or WmMouseHWheel))
            return IntPtr.Zero;

        long wParamValue = wParam.ToInt64();
        int delta = unchecked((short)((wParamValue >> 16) & 0xFFFF));
        bool isCtrlDown = (wParamValue & MkControl) != 0;
        bool isHorizontal = msg == WmMouseHWheel;

        long now = Environment.TickCount64;
        WheelInputSource source = touchpadWheelRouting.HasTouchpadContact(now) ? WheelInputSource.Touchpad : GetWheelInputSource();
        bool isTouchpad = touchpadWheelRouting.IsTouchpad(source, now);
        GrabFrameWheelAction action = TouchpadWheelRouting.Classify(isTouchpad, isHorizontal, isCtrlDown);

        Debug.WriteLine(
            $"Grab Frame wheel: {(isHorizontal ? "horizontal" : "vertical")} {delta}, ctrl {isCtrlDown}, source {source} -> {action}");

        if (action == GrabFrameWheelAction.MouseWheel || delta == 0)
            return IntPtr.Zero;

        long lParamValue = lParam.ToInt64();
        Point screenPoint = new(
            unchecked((short)(lParamValue & 0xFFFF)),
            unchecked((short)((lParamValue >> 16) & 0xFFFF)));

        if (!TryGetContentPoint(screenPoint, out Point pointInZoomBorder))
        {
            // Over the title bar, menu or bottom bar: anything that scrolls there still gets it.
            if (isTouchpad)
                touchpadWheelTimeOutsideContent = GetMessageTime();

            return IntPtr.Zero;
        }

        // Handled here, so WPF never raises it: neither the scroll wheel setting nor the zoom border's
        // step zoom sees trackpad gestures over the content.
        handled = true;
        double panDistance = ZoomPanMath.GetPanDistance(delta, SystemParameters.WheelScrollLines);

        switch (action)
        {
            case GrabFrameWheelAction.PinchZoom:
                ZoomContentByGesture(pointInZoomBorder, ZoomPanMath.GetPinchZoomFactor(delta));
                break;
            case GrabFrameWheelAction.PanVertical:
                MainZoomBorder.PanBy(new Vector(0, panDistance));
                break;
            case GrabFrameWheelAction.PanHorizontal:
                MainZoomBorder.PanBy(new Vector(-panDistance, 0));
                break;
        }

        return IntPtr.Zero;
    }

    /// <summary>
    /// True for a trackpad wheel tick the message hook saw land outside the content; the window's wheel
    /// handler leaves those alone.
    /// </summary>
    private bool IsTouchpadWheelOutsideContent(MouseWheelEventArgs e)
    {
        if (touchpadWheelTimeOutsideContent != e.Timestamp)
            return false;

        touchpadWheelTimeOutsideContent = null;
        return true;
    }

    private static WheelInputSource GetWheelInputSource()
    {
        // Valid while the window procedure handles the wheel message, which is when the hook runs.
        if (!GetCurrentInputMessageSource(out InputMessageSource source))
            return WheelInputSource.Unknown;

        return source.DeviceType switch
        {
            ImdtUnavailable => WheelInputSource.Unknown,
            ImdtMouse => WheelInputSource.Mouse,
            ImdtTouchpad => WheelInputSource.Touchpad,
            _ => WheelInputSource.Other,
        };
    }

    private bool TryGetContentPoint(Point screenPoint, out Point pointInZoomBorder)
    {
        pointInZoomBorder = default;
        if (!MainZoomBorder.IsVisible || PresentationSource.FromVisual(MainZoomBorder) is null)
            return false;

        try
        {
            pointInZoomBorder = MainZoomBorder.PointFromScreen(screenPoint);
        }
        catch (InvalidOperationException)
        {
            return false;
        }

        return new Rect(MainZoomBorder.RenderSize).Contains(pointInZoomBorder);
    }

    #endregion Trackpad

    #region Touch screen

    private void Window_PreviewTouchDown(object? sender, TouchEventArgs e)
    {
        // A contact whose up went missing (lifted outside the window) no longer counts.
        foreach (TouchDevice lifted in contentTouches.Keys.Where(device => !device.IsActive).ToList())
            contentTouches.Remove(lifted);

        if (contentTouches.Count == 0)
        {
            // Whatever came before has lifted.
            isTouchNavigationSession = false;
            touchSelectionSnapshot = null;
        }

        if (!IsOverContent(e.OriginalSource))
            return;

        if (contentTouches.Count == 0)
        {
            // The first finger on the content goes on to act as the mouse does, so remember the selection it
            // may change: if a second finger turns this into a pinch, the selection goes back.
            touchSelectionSnapshot = CaptureTouchSelectionSnapshot();
        }

        contentTouches[e.TouchDevice] = e.GetTouchPoint(MainZoomBorder).Position;

        if (isTouchNavigating)
        {
            // A third finger on a pinch: it joins nothing.
            e.Handled = true;
            return;
        }

        if (contentTouches.Count >= 2)
        {
            // A second finger, or one put back down on a pinch whose other finger never lifted.
            BeginTouchNavigation();
            e.Handled = true;
            return;
        }

        if (isTouchNavigationSession)
            e.Handled = true;
    }

    private void Window_PreviewTouchMove(object? sender, TouchEventArgs e)
    {
        if (!contentTouches.ContainsKey(e.TouchDevice))
            return;

        contentTouches[e.TouchDevice] = e.GetTouchPoint(MainZoomBorder).Position;

        // A lone finger acts as the mouse.
        if (!isTouchNavigationSession)
            return;

        // Also keeps WPF from sending the first finger's move to the canvas as a mouse move.
        e.Handled = true;

        if (!isTouchNavigating
            || firstNavigationTouch is null
            || secondNavigationTouch is null
            || (e.TouchDevice != firstNavigationTouch && e.TouchDevice != secondNavigationTouch))
        {
            return;
        }

        // Each finger's move is an event of its own. One finger's new position with the other's old one looks
        // like a pinch, so wait until the moves that arrived together are all in: they come at Input priority.
        if (isTouchNavigationMovePending)
            return;

        isTouchNavigationMovePending = true;
        _ = Dispatcher.BeginInvoke(ApplyPendingTouchNavigationMove, DispatcherPriority.Background);
    }

    /// <summary>Pans and zooms to where the two fingers are now, if they moved since the last time.</summary>
    private void ApplyPendingTouchNavigationMove()
    {
        if (!isTouchNavigationMovePending)
            return;

        isTouchNavigationMovePending = false;

        if (!isTouchNavigating
            || firstNavigationTouch is null
            || secondNavigationTouch is null
            || !contentTouches.TryGetValue(firstNavigationTouch, out Point firstPosition)
            || !contentTouches.TryGetValue(secondNavigationTouch, out Point secondPosition))
        {
            return;
        }

        (Vector pan, double zoom) = twoFingerTracker.Update(firstPosition, secondPosition, out Point anchor);

        if (pan != default)
            MainZoomBorder.PanBy(pan);

        if (zoom != 1)
            ZoomContentByGesture(anchor, zoom);
    }

    private void Window_PreviewTouchUp(object? sender, TouchEventArgs e)
    {
        // While both fingers' positions are still known.
        ApplyPendingTouchNavigationMove();

        if (!contentTouches.Remove(e.TouchDevice))
            return;

        if (e.TouchDevice == firstNavigationTouch || e.TouchDevice == secondNavigationTouch)
            EndTouchNavigation();

        if (contentTouches.Count == 0)
            touchSelectionSnapshot = null;

        // Not handled: the first finger's mouse-up has to reach WPF's mouse, or it would think the button is
        // still down. The window's preview mouse handler keeps it away from the canvas.
    }

    private void MainZoomBorder_LostTouchCapture(object? sender, TouchEventArgs e)
    {
        // Taken away mid-pinch (the window lost activation): the pinch ends, the view stays where it got to.
        if (e.TouchDevice == firstNavigationTouch || e.TouchDevice == secondNavigationTouch)
            EndTouchNavigation();
    }

    private void BeginTouchNavigation()
    {
        // The finger that has been down longest, and the one that just landed.
        (TouchDevice first, Point firstPosition) = contentTouches.First();
        (TouchDevice second, Point secondPosition) = contentTouches.Last();

        isTouchNavigationMovePending = false;
        isTouchNavigating = true;
        isTouchNavigationSession = true;
        firstNavigationTouch = first;
        secondNavigationTouch = second;

        CancelPointerGestureForTouchNavigation();

        // Both fingers keep reporting here even when they slide off the content.
        first.Capture(MainZoomBorder);
        second.Capture(MainZoomBorder);

        twoFingerTracker.Start(firstPosition, secondPosition);
    }

    private void EndTouchNavigation()
    {
        if (!isTouchNavigating)
            return;

        ApplyPendingTouchNavigationMove();

        // Cleared first, so the LostTouchCapture that releasing raises is ignored.
        isTouchNavigating = false;
        TouchDevice? first = firstNavigationTouch;
        TouchDevice? second = secondNavigationTouch;
        firstNavigationTouch = null;
        secondNavigationTouch = null;

        if (first?.Captured == MainZoomBorder)
            first.Capture(null);

        if (second?.Captured == MainZoomBorder)
            second.Capture(null);
    }

    /// <summary>
    /// Undoes what the first finger started as a mouse before the second finger landed: a selection
    /// rectangle and the words it selected, a word it toggled, a word border it began moving, a table
    /// divider it pressed.
    /// </summary>
    private void CancelPointerGestureForTouchNavigation()
    {
        isSelecting = false;
        isMiddleDown = false;
        pendingTableDividerClick = null;
        isTouchPlacementPending = false;
        ClearTablePlacementPreview();
        CursorClipper.UnClipCursor();

        try { RectanglesCanvas.Children.Remove(selectBorder); } catch (Exception) { }

        foreach ((WordBorder wordBorder, Rect original) in movingWordBordersDictionary)
        {
            wordBorder.Left = original.X;
            wordBorder.Top = original.Y;
            wordBorder.Width = original.Width;
            wordBorder.Height = original.Height;
        }

        movingWordBordersDictionary.Clear();
        resizingSide = Side.None;

        if (Mouse.Captured is not null)
            Mouse.Capture(null);

        // A first finger on a word's text focused its edit box, as a click does. Two fingers navigate rather than
        // edit, so take focus back out: otherwise typing after a pinch would change that word.
        if (Keyboard.FocusedElement is TextBox focusedBox
            && !ReferenceEquals(focusedBox, touchSelectionSnapshot?.FocusedElement)
            && IsOverContent(focusedBox))
        {
            focusedBox.SelectionLength = 0;
            RectanglesCanvas.Focus();
        }

        RestoreTouchSelectionSnapshot();
    }

    private TouchSelectionSnapshot CaptureTouchSelectionSnapshot() => new(
        [.. wordBorders.Where(wordBorder => wordBorder.IsSelected)],
        [.. pdfTextLineOverlays.Where(pdfTextLine => pdfTextLine.IsSelected)],
        isSearchSelectionOverridden,
        Keyboard.FocusedElement);

    private void RestoreTouchSelectionSnapshot()
    {
        if (touchSelectionSnapshot is not TouchSelectionSnapshot snapshot)
            return;

        bool changed = false;

        foreach (WordBorder wordBorder in wordBorders)
        {
            bool wasSelected = snapshot.SelectedWordBorders.Contains(wordBorder);
            if (wordBorder.IsSelected == wasSelected)
                continue;

            if (wasSelected)
                wordBorder.Select();
            else
                wordBorder.Deselect();

            changed = true;
        }

        foreach (PdfTextLineOverlay pdfTextLine in pdfTextLineOverlays)
        {
            bool wasSelected = snapshot.SelectedPdfTextLines.Contains(pdfTextLine);
            if (pdfTextLine.IsSelected == wasSelected)
                continue;

            if (wasSelected)
                pdfTextLine.Select();
            else
                pdfTextLine.Deselect();

            changed = true;
        }

        isSearchSelectionOverridden = snapshot.IsSearchSelectionOverridden;

        if (changed)
            UpdateFrameText();
    }

    private bool IsOverContent(object? originalSource) =>
        originalSource is DependencyObject element
        && (ReferenceEquals(element, MainZoomBorder)
            || (element is Visual or Visual3D && MainZoomBorder.IsAncestorOf(element)));

    private static bool IsFromTouch(MouseEventArgs e) =>
        e.StylusDevice?.TabletDevice?.Type == TabletDeviceType.Touch;

    private void Window_PreviewMouseButtonDuringTouchNavigation(object sender, MouseButtonEventArgs e)
    {
        if (!isTouchNavigationSession || !IsFromTouch(e))
            return;

        // A new touch after the pinch's fingers have all lifted (WPF can send its mouse-down late): its own.
        if (e.ButtonState == MouseButtonState.Pressed && contentTouches.Count == 0 && !isTouchNavigating)
        {
            isTouchNavigationSession = false;
            return;
        }

        e.Handled = true;

        // The first finger's mouse-up, after every finger lifted: the touch is over.
        if (e.ButtonState == MouseButtonState.Released && contentTouches.Count == 0)
            isTouchNavigationSession = false;
    }

    private void Window_PreviewMouseMoveDuringTouchNavigation(object sender, MouseEventArgs e)
    {
        if (isTouchNavigationSession && IsFromTouch(e))
            e.Handled = true;
    }

    private void Window_PreviewStylusSystemGestureDuringTouchNavigation(object sender, StylusSystemGestureEventArgs e)
    {
        // Two fingers held still would otherwise read as a press-and-hold right click.
        if (isTouchNavigationSession && e.StylusDevice.TabletDevice.Type == TabletDeviceType.Touch)
            e.Handled = true;
    }

    #endregion Touch screen
}
