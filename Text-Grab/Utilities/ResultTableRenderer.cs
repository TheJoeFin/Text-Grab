using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using Text_Grab.Models;

namespace Text_Grab.Utilities;

/// <summary>
/// Which corner of the table's bounding rectangle a <see cref="Thumb"/> drag handle controls.
/// </summary>
public enum TableBoundsCorner
{
    TopLeft,
    TopRight,
    BottomLeft,
    BottomRight,
}

/// <summary>
/// Tags a drawn table divider with what it divides, so a click on it can remove it.
/// </summary>
public sealed record TableDividerInfo(bool IsRow, double Position);

/// <summary>
/// Draws the visual grid lines for a <see cref="ResultTable"/> onto a WPF <see cref="Canvas"/>.
///
/// Split out of <see cref="ResultTable"/> when that class moved to Text-Grab.Core (batch 4d of
/// the Core split) - the pure clustering algorithm and table state are portable, but this
/// rendering step needs Canvas/Border/SolidColorBrush, which are not.
/// </summary>
public static class ResultTableRenderer
{
    public const string StatusChipTag = "TableStatusChip";

    private const double HandleSize = 10;

    /// <summary>How wide a divider is to the pointer: far easier to hit than the 2px line drawn.</summary>
    private const double DividerHitSize = 9;

    private const double DividerLineSize = 2;

    private static readonly Color TableColor = Color.FromArgb(255, 40, 118, 126);
    private static readonly Color DividerHoverColor = Color.FromArgb(255, 196, 43, 28);

    /// <summary>
    /// Just the table's dividers, each tagged with a <see cref="TableDividerInfo"/> and wide enough
    /// to click. Meant to sit beneath the word boxes, so a word always wins where they overlap and
    /// a divider is picked from the gap between cells.
    /// </summary>
    public static Canvas BuildTableDividers(ResultTable table)
    {
        Rect boundingRect = table.BoundingRect.AsRect();
        SolidColorBrush tableColor = new(TableColor);

        Canvas dividers = new()
        {
            Tag = "TableLines"
        };

        AddDividers(dividers, table, boundingRect, tableColor);
        return dividers;
    }

    /// <param name="statusText">Text for a small chip at the table's top-left corner (what was
    /// detected and how), or null for none. The chip is tagged <see cref="StatusChipTag"/>.</param>
    /// <param name="includeDividers">False when the dividers are drawn separately, with
    /// <see cref="BuildTableDividers"/>.</param>
    /// <param name="chipScale">How much to enlarge the chip so it reads at its normal size on
    /// screen: 1 / the canvas's on-screen scale.</param>
    public static Canvas BuildTableLines(
        ResultTable table,
        bool includeBoundsHandles = false,
        string? statusText = null,
        bool includeDividers = true,
        double chipScale = 1)
    {
        Rect boundingRect = table.BoundingRect.AsRect();

        // Draw the lines and bounds of the table
        SolidColorBrush tableColor = new(TableColor);

        Canvas tableLines = new()
        {
            Tag = "TableLines"
        };

        Border tableOutline = new()
        {
            Width = boundingRect.Width,
            Height = boundingRect.Height,
            BorderThickness = new Thickness(3),
            BorderBrush = tableColor,
            IsHitTestVisible = false,
        };
        tableLines.Children.Add(tableOutline);
        Canvas.SetTop(tableOutline, boundingRect.Y);
        Canvas.SetLeft(tableOutline, boundingRect.X);

        if (includeDividers)
            AddDividers(tableLines, table, boundingRect, tableColor);

        if (!string.IsNullOrWhiteSpace(statusText))
        {
            double scale = double.IsFinite(chipScale) && chipScale > 0 ? chipScale : 1;
            tableLines.Children.Add(BuildStatusChip(statusText, boundingRect, tableColor, scale));
        }

        if (includeBoundsHandles)
        {
            tableLines.Children.Add(BuildBoundsHandle(boundingRect.Left, boundingRect.Top, TableBoundsCorner.TopLeft, tableColor));
            tableLines.Children.Add(BuildBoundsHandle(boundingRect.Right, boundingRect.Top, TableBoundsCorner.TopRight, tableColor));
            tableLines.Children.Add(BuildBoundsHandle(boundingRect.Left, boundingRect.Bottom, TableBoundsCorner.BottomLeft, tableColor));
            tableLines.Children.Add(BuildBoundsHandle(boundingRect.Right, boundingRect.Bottom, TableBoundsCorner.BottomRight, tableColor));
        }

        return tableLines;
    }

    private static void AddDividers(Canvas canvas, ResultTable table, Rect boundingRect, SolidColorBrush tableColor)
    {
        foreach (double columnLine in table.ColumnLines)
        {
            Border divider = BuildDivider(new TableDividerInfo(IsRow: false, columnLine), boundingRect.Height, tableColor);
            canvas.Children.Add(divider);
            Canvas.SetTop(divider, boundingRect.Y);
            Canvas.SetLeft(divider, columnLine + (DividerLineSize / 2) - (DividerHitSize / 2));
        }

        foreach (double rowLine in table.RowLines)
        {
            Border divider = BuildDivider(new TableDividerInfo(IsRow: true, rowLine), boundingRect.Width, tableColor);
            canvas.Children.Add(divider);
            Canvas.SetTop(divider, rowLine + (DividerLineSize / 2) - (DividerHitSize / 2));
            Canvas.SetLeft(divider, boundingRect.X);
        }
    }

    /// <summary>
    /// A divider: a transparent strip, wide enough to click, around the thin visible line. It
    /// turns red under the pointer to show a click will remove it.
    /// </summary>
    private static Border BuildDivider(TableDividerInfo info, double length, SolidColorBrush lineBrush)
    {
        Border line = new()
        {
            Background = lineBrush,
            IsHitTestVisible = false,
            HorizontalAlignment = info.IsRow ? HorizontalAlignment.Stretch : HorizontalAlignment.Center,
            VerticalAlignment = info.IsRow ? VerticalAlignment.Center : VerticalAlignment.Stretch,
        };

        if (info.IsRow)
            line.Height = DividerLineSize;
        else
            line.Width = DividerLineSize;

        Border hitArea = new()
        {
            Background = Brushes.Transparent,
            Child = line,
            Cursor = Cursors.Hand,
            Tag = info,
            ToolTip = info.IsRow ? "Click to remove this row divider" : "Click to remove this column divider",
        };

        if (info.IsRow)
        {
            hitArea.Width = length;
            hitArea.Height = DividerHitSize;
        }
        else
        {
            hitArea.Width = DividerHitSize;
            hitArea.Height = length;
        }

        SolidColorBrush hoverBrush = new(DividerHoverColor);
        hitArea.MouseEnter += (_, _) =>
        {
            line.Background = hoverBrush;
            if (info.IsRow)
                line.Height = DividerLineSize + 1;
            else
                line.Width = DividerLineSize + 1;
        };
        hitArea.MouseLeave += (_, _) =>
        {
            line.Background = lineBrush;
            if (info.IsRow)
                line.Height = DividerLineSize;
            else
                line.Width = DividerLineSize;
        };

        AutomationProperties.SetName(hitArea, info.IsRow ? "Table row divider" : "Table column divider");
        return hitArea;
    }

    private static Border BuildStatusChip(string statusText, Rect boundingRect, SolidColorBrush background, double scale)
    {
        double chipHeight = 22 * scale;

        Border chip = new()
        {
            Tag = StatusChipTag,
            Background = background,
            CornerRadius = new CornerRadius(4 * scale),
            Padding = new Thickness(8 * scale, 0, 8 * scale, 0),
            Height = chipHeight,
            Cursor = Cursors.Hand,
            ToolTip = "Table options: how the grid was found, dividers, merging",
            Child = new TextBlock
            {
                Text = $"{statusText}  ▾",
                Foreground = Brushes.White,
                FontSize = 12 * scale,
                VerticalAlignment = VerticalAlignment.Center,
            },
        };

        AutomationProperties.SetName(chip, $"Table: {statusText}");
        AutomationProperties.SetAutomationId(chip, "GrabFrame.TableStatusChip");

        // Sit just above the table; inside its top edge when there is no room above.
        double top = boundingRect.Top - chipHeight - (3 * scale);
        Canvas.SetTop(chip, top >= 0 ? top : boundingRect.Top + (4 * scale));
        Canvas.SetLeft(chip, boundingRect.Left);
        return chip;
    }

    private static Thumb BuildBoundsHandle(double centerX, double centerY, TableBoundsCorner corner, Brush fillBrush)
    {
        Thumb handle = new()
        {
            Width = HandleSize,
            Height = HandleSize,
            Tag = corner,
            Cursor = corner is TableBoundsCorner.TopLeft or TableBoundsCorner.BottomRight
                ? Cursors.SizeNWSE
                : Cursors.SizeNESW,
            Template = BuildHandleTemplate(fillBrush)
        };

        Canvas.SetLeft(handle, centerX - (HandleSize / 2));
        Canvas.SetTop(handle, centerY - (HandleSize / 2));

        return handle;
    }

    private static ControlTemplate BuildHandleTemplate(Brush fillBrush)
    {
        FrameworkElementFactory borderFactory = new(typeof(Border));
        borderFactory.SetValue(Border.BackgroundProperty, fillBrush);
        borderFactory.SetValue(Border.BorderBrushProperty, Brushes.White);
        borderFactory.SetValue(Border.BorderThicknessProperty, new Thickness(1.5));
        borderFactory.SetValue(Border.CornerRadiusProperty, new CornerRadius(2));

        return new ControlTemplate(typeof(Thumb))
        {
            VisualTree = borderFactory
        };
    }
}
