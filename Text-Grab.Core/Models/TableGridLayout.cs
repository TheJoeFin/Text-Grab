using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;

namespace Text_Grab.Models;

/// <summary>Where the rows or the columns of a detected table grid came from.</summary>
public enum TableGridSource
{
    None,

    /// <summary>Lines drawn in the document, such as a PDF table's vector cell borders.</summary>
    RulingLines,

    /// <summary>Where the text sits: white-space gutters between columns and gaps between rows.</summary>
    TextAlignment,
}

/// <summary>The detection method the user picked for a table.</summary>
public enum TableGridDetectionMode
{
    /// <summary>Use the document's drawn table lines when they form a grid, otherwise text alignment.</summary>
    Auto,

    /// <summary>Use the document's drawn table lines; falls back to text alignment when there are none.</summary>
    RulingLines,

    /// <summary>Ignore drawn lines and use text alignment only.</summary>
    TextAlignment,
}

/// <summary>
/// A straight horizontal or vertical line drawn on a page, e.g. a table border. For a horizontal
/// line <see cref="Position"/> is its Y and <see cref="Start"/>/<see cref="End"/> its X extent; for a
/// vertical line <see cref="Position"/> is its X and <see cref="Start"/>/<see cref="End"/> its Y extent.
/// </summary>
public readonly record struct TableRulingLine(bool IsHorizontal, double Position, double Start, double End)
{
    public double Length => End - Start;
}

/// <summary>
/// A table's grid: its outer bounds plus the interior row and column separator positions, in the
/// same coordinate space as the words it was detected from.
/// </summary>
public sealed class TableGridLayout
{
    public RectangleF Bounds { get; init; }

    /// <summary>Interior row separators (Y positions), ascending.</summary>
    public IReadOnlyList<double> RowSeparators { get; init; } = [];

    /// <summary>Interior column separators (X positions), ascending.</summary>
    public IReadOnlyList<double> ColumnSeparators { get; init; } = [];

    public TableGridSource RowSource { get; init; }

    public TableGridSource ColumnSource { get; init; }

    /// <summary>
    /// True when drawn table lines were asked for but none formed a grid, so text alignment was
    /// used instead.
    /// </summary>
    public bool RulingLinesUnavailable { get; init; }

    public int RowCount => RowSeparators.Count + 1;

    public int ColumnCount => ColumnSeparators.Count + 1;

    public TableGridLayout WithSeparators(IEnumerable<double> rowSeparators, IEnumerable<double> columnSeparators)
    {
        return new TableGridLayout
        {
            Bounds = Bounds,
            RowSeparators = SortInterior(rowSeparators, Bounds.Top, Bounds.Bottom),
            ColumnSeparators = SortInterior(columnSeparators, Bounds.Left, Bounds.Right),
            RowSource = RowSource,
            ColumnSource = ColumnSource,
            RulingLinesUnavailable = RulingLinesUnavailable,
        };
    }

    public TableGridLayout WithBounds(RectangleF bounds)
    {
        return new TableGridLayout
        {
            Bounds = bounds,
            RowSeparators = SortInterior(RowSeparators, bounds.Top, bounds.Bottom),
            ColumnSeparators = SortInterior(ColumnSeparators, bounds.Left, bounds.Right),
            RowSource = RowSource,
            ColumnSource = ColumnSource,
            RulingLinesUnavailable = RulingLinesUnavailable,
        };
    }

    /// <summary>
    /// The cell that holds the point, or null when the point is outside <see cref="Bounds"/>.
    /// </summary>
    public (int Row, int Column)? LocateCell(double x, double y)
    {
        if (x < Bounds.Left || x > Bounds.Right || y < Bounds.Top || y > Bounds.Bottom)
            return null;

        return (CountBefore(RowSeparators, y), CountBefore(ColumnSeparators, x));
    }

    private static int CountBefore(IReadOnlyList<double> separators, double coordinate)
    {
        int count = 0;
        foreach (double separator in separators)
        {
            if (coordinate > separator)
                count++;
        }

        return count;
    }

    private static List<double> SortInterior(IEnumerable<double> separators, double minimum, double maximum)
    {
        return [.. separators
            .Where(position => double.IsFinite(position) && position > minimum && position < maximum)
            .Distinct()
            .OrderBy(position => position)];
    }
}
