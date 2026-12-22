using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using Text_Grab.Utilities;

namespace Text_Grab.Views;

/// <summary>
/// When the frame freezes by itself, and whether dragging it makes it live again. The Freeze button, edits, zoom,
/// image adjustments and translation freeze the frame whatever these settings say, since they need a still image.
/// </summary>
public partial class GrabFrame
{
    private const int WmMoving = 0x0216;
    private const int WmEnterSizeMove = 0x0231;
    private const int WmExitSizeMove = 0x0232;

    /// <summary>How far, in physical pixels, a drag has to take the window before it counts as a move.</summary>
    private const int MinimumMoveToUnfreeze = 4;

    /// <summary>True once the first capture is done, so "when the frame loads" freezes only once.</summary>
    private bool hasCompletedFirstCapture;

    /// <summary>The window's bounds when the current title bar drag began; null when it isn't being dragged.</summary>
    private Rect? boundsBeforeMove;

    [StructLayout(LayoutKind.Sequential)]
    private struct MovingRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    /// <summary>Read from the settings each time, so a change on the Settings page reaches open frames.</summary>
    private static GrabFrameFreezeBehavior FreezeBehavior => ParseFreezeBehavior(DefaultSettings.GrabFrameFreezeBehavior);

    internal static GrabFrameFreezeBehavior ParseFreezeBehavior(string? value) =>
        Enum.TryParse(value, out GrabFrameFreezeBehavior behavior) && Enum.IsDefined(behavior)
            ? behavior
            : GrabFrameFreezeBehavior.FocusLost;

    internal static bool ShouldFreezeOnFocusLost(GrabFrameFreezeBehavior behavior, bool isAutoOcr, bool isFrozen) =>
        behavior == GrabFrameFreezeBehavior.FocusLost && isAutoOcr && !isFrozen;

    internal static bool ShouldFreezeOnFirstCapture(GrabFrameFreezeBehavior behavior, bool hasCompletedFirstCapture, bool isFrozen) =>
        behavior == GrabFrameFreezeBehavior.FrameLoaded && !hasCompletedFirstCapture && !isFrozen;

    /// <summary>With automatic OCR off, running it by hand freezes the frame unless it is never to freeze by itself.</summary>
    internal static bool ShouldFreezeOnManualOcr(GrabFrameFreezeBehavior behavior, bool isAutoOcr) =>
        behavior != GrabFrameFreezeBehavior.Never && !isAutoOcr;

    internal static bool HasMovedEnoughToUnfreeze(Point before, Point after) =>
        Math.Abs(after.X - before.X) >= MinimumMoveToUnfreeze
        || Math.Abs(after.Y - before.Y) >= MinimumMoveToUnfreeze;

    /// <summary>What dragging the frame does to a freeze.</summary>
    internal static FrozenMoveAction GetFrozenMoveAction(
        bool isUnfreezeOnMoveEnabled,
        bool isFrozen,
        bool isLiveScreenFreeze,
        bool hasEdits)
    {
        if (!isUnfreezeOnMoveEnabled || !isFrozen || !isLiveScreenFreeze)
            return FrozenMoveAction.None;

        return hasEdits ? FrozenMoveAction.KeepFrozenForEdits : FrozenMoveAction.Unfreeze;
    }

    internal enum FrozenMoveAction
    {
        None,
        Unfreeze,
        KeepFrozenForEdits,
    }

    /// <summary>The frozen image came from the screen behind the frame, rather than from a file, a PDF or a template.</summary>
    private bool IsLiveScreenFreeze => !hasLoadedImageSource
        && !isStaticImageSource
        && !IsPdfDocumentLoaded
        && _editingTemplate is null
        && TemplateSavePanel.Visibility != Visibility.Visible;

    /// <summary>
    /// Watches for the user dragging the window. WM_MOVING comes only from that, and not from resizing, minimizing,
    /// maximizing or the app placing the window, all of which also raise LocationChanged.
    /// </summary>
    private IntPtr MoveWindowMessageHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        switch (msg)
        {
            case WmEnterSizeMove:
                boundsBeforeMove = ScreenPlacement.GetPhysicalBounds(this);
                break;
            case WmExitSizeMove:
                boundsBeforeMove = null;
                break;
            case WmMoving when boundsBeforeMove is Rect before:
                MovingRect moving = Marshal.PtrToStructure<MovingRect>(lParam);
                if (HasMovedEnoughToUnfreeze(before.TopLeft, new Point(moving.Left, moving.Top)))
                {
                    // Decided once per drag.
                    boundsBeforeMove = null;
                    OnFrameDragged();
                }
                break;
        }

        return IntPtr.Zero;
    }

    private void OnFrameDragged()
    {
        FrozenMoveAction action = GetFrozenMoveAction(
            DefaultSettings.GrabFrameUnfreezeOnMove,
            IsFreezeMode,
            IsLiveScreenFreeze,
            hasUnsavedWordEdits || tableEditState.HasSeparatorEdits);

        switch (action)
        {
            case FrozenMoveAction.Unfreeze:
                // It is being put somewhere else, so it must not jump back over the region it was opened on.
                smallGrabBounds = null;

                // Not the unfreeze that compares images: that hides the window for a moment, and the
                // content behind it is changing anyway.
                UnfreezeGrabFrame();
                break;
            case FrozenMoveAction.KeepFrozenForEdits:
                ShowFrameMessage("Still frozen to keep your edits. Unfreeze to read the screen again.");
                break;
        }
    }

    /// <summary>
    /// The linked Edit Text Window is where the user is working. Text the frame reads replaces the selection
    /// there, so a live frame waits rather than overwrite what is being typed or selected.
    /// </summary>
    private bool IsLinkedEditTextWindowActive =>
        destinationTextBox is not null
        && AlwaysUpdateEtwCheckBox.IsChecked is true
        && GetWindow(destinationTextBox) is { IsActive: true };

    private void FreezeBehaviorMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: string tag })
            return;

        DefaultSettings.GrabFrameFreezeBehavior = ParseFreezeBehavior(tag).ToString();
        DefaultSettings.Save();
        SetFreezeBehaviorMenuItems();
    }

    private void UnfreezeOnMoveMenuItem_Click(object sender, RoutedEventArgs e)
    {
        DefaultSettings.GrabFrameUnfreezeOnMove = UnfreezeOnMoveMenuItem.IsChecked;
        DefaultSettings.Save();
    }

    private void SetFreezeBehaviorMenuItems()
    {
        GrabFrameFreezeBehavior behavior = FreezeBehavior;
        FreezeNeverMenuItem.IsChecked = behavior == GrabFrameFreezeBehavior.Never;
        FreezeFocusLostMenuItem.IsChecked = behavior == GrabFrameFreezeBehavior.FocusLost;
        FreezeFrameLoadedMenuItem.IsChecked = behavior == GrabFrameFreezeBehavior.FrameLoaded;
        UnfreezeOnMoveMenuItem.IsChecked = DefaultSettings.GrabFrameUnfreezeOnMove;
    }
}
