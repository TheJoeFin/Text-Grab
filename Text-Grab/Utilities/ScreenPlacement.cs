using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Forms;

namespace Text_Grab.Utilities;

/// <summary>
/// Keeps windows on screen. Everything here is in physical pixels: with monitors at different scales,
/// WPF's Left and Top depend on which monitor the window was last on, so they can't be compared with
/// the bounds of a screen.
/// </summary>
public static partial class ScreenPlacement
{
    private const double PixelTolerance = 0.5;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;

    /// <summary>
    /// Returns <paramref name="windowRect"/> unchanged when the work areas cover all of it, even if it
    /// spans several screens. Otherwise moves it, and shrinks it if needed, to fit the best work area.
    /// </summary>
    public static Rect GetOnScreenRect(Rect windowRect, IReadOnlyList<Rect> workAreas)
    {
        if (workAreas.Count == 0 || !windowRect.IsGood())
            return windowRect;

        double coveredArea = workAreas.Sum(workArea => GetSharedArea(windowRect, workArea));
        if (coveredArea >= (windowRect.Width * windowRect.Height) - PixelTolerance)
            return windowRect;

        return FitWithin(windowRect, GetBestWorkArea(windowRect, workAreas));
    }

    /// <summary>The work area showing most of the window, or the nearest one when none shows any of it.</summary>
    public static Rect GetBestWorkArea(Rect windowRect, IReadOnlyList<Rect> workAreas)
    {
        return workAreas
            .OrderByDescending(workArea => GetSharedArea(windowRect, workArea))
            .ThenBy(workArea => GetSquaredDistance(windowRect, workArea))
            .FirstOrDefault(Rect.Empty);
    }

    public static Rect FitWithin(Rect windowRect, Rect workArea)
    {
        if (!workArea.IsGood())
            return windowRect;

        double width = Math.Min(windowRect.Width, workArea.Width);
        double height = Math.Min(windowRect.Height, workArea.Height);
        double left = Math.Max(workArea.Left, Math.Min(windowRect.Left, workArea.Right - width));
        double top = Math.Max(workArea.Top, Math.Min(windowRect.Top, workArea.Bottom - height));

        return new Rect(left, top, width, height);
    }

    public static IReadOnlyList<Rect> GetWorkAreas() =>
        [.. Screen.AllScreens.Select(screen => new Rect(
            screen.WorkingArea.X,
            screen.WorkingArea.Y,
            screen.WorkingArea.Width,
            screen.WorkingArea.Height))];

    /// <summary>The window's bounds in physical pixels, or <see cref="Rect.Empty"/> before it has a handle.</summary>
    public static Rect GetPhysicalBounds(Window window)
    {
        nint handle = new WindowInteropHelper(window).Handle;
        if (handle == 0 || !OSInterop.GetWindowRect(handle, out OSInterop.RECT rect))
            return Rect.Empty;

        return new Rect(rect.left, rect.top, Math.Max(0, rect.width), Math.Max(0, rect.height));
    }

    public static void SetPhysicalBounds(Window window, Rect bounds)
    {
        MoveWindow(window, bounds);

        // Crossing onto a monitor with another scale makes WPF resize the window, so ask again.
        if (!AreClose(GetPhysicalBounds(window), bounds))
            MoveWindow(window, bounds);
    }

    /// <summary>
    /// Moves a normal window back onto the screens if any of it is outside them or behind the taskbar.
    /// Does nothing until the window has a handle.
    /// </summary>
    public static void EnsureOnScreen(Window window)
    {
        if (window.WindowState != WindowState.Normal)
            return;

        IReadOnlyList<Rect> workAreas = GetWorkAreas();

        // The second pass is for a move onto a monitor with another scale, which changes the pixel size.
        for (int pass = 0; pass < 2; pass++)
        {
            Rect current = GetPhysicalBounds(window);
            Rect target = GetOnScreenRect(current, workAreas);
            if (AreClose(current, target))
                return;

            MoveWindow(window, target);
        }
    }

    public static bool AreClose(Rect first, Rect second)
    {
        if (first.IsEmpty || second.IsEmpty)
            return first.IsEmpty && second.IsEmpty;

        return Math.Abs(first.Left - second.Left) <= 1
            && Math.Abs(first.Top - second.Top) <= 1
            && Math.Abs(first.Width - second.Width) <= 1
            && Math.Abs(first.Height - second.Height) <= 1;
    }

    private static void MoveWindow(Window window, Rect bounds)
    {
        nint handle = new WindowInteropHelper(window).Handle;
        if (handle == 0 || !bounds.IsGood())
            return;

        _ = SetWindowPos(
            handle,
            0,
            (int)Math.Round(bounds.Left),
            (int)Math.Round(bounds.Top),
            (int)Math.Round(bounds.Width),
            (int)Math.Round(bounds.Height),
            SwpNoZOrder | SwpNoActivate);
    }

    private static double GetSharedArea(Rect first, Rect second)
    {
        Rect shared = Rect.Intersect(first, second);
        return shared.IsEmpty ? 0 : shared.Width * shared.Height;
    }

    private static double GetSquaredDistance(Rect first, Rect second)
    {
        double x = Math.Max(0, Math.Max(second.Left - first.Right, first.Left - second.Right));
        double y = Math.Max(0, Math.Max(second.Top - first.Bottom, first.Top - second.Bottom));
        return (x * x) + (y * y);
    }

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetWindowPos(nint hWnd, nint hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);
}
