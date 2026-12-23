using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Text;
using Text_Grab.Models;

namespace Text_Grab.Utilities;

/// <summary>
/// Where each positioned item landed in a <see cref="TableGridLayout"/>: the cell holding its
/// center, or above / below the grid when its center is outside the grid's bounds.
/// </summary>
public sealed class TableCellAssignment<T>
{
    public Dictionary<(int Row, int Column), List<T>> Cells { get; } = [];

    public List<T> Above { get; } = [];

    public List<T> Below { get; } = [];
}

/// <summary>
/// Builds a table's cells and its tab-separated text from a <see cref="TableGridLayout"/> and the
/// positioned text that sits on it.
/// </summary>
public static class TableTextBuilder
{
    public static TableCellAssignment<T> AssignToCells<T>(
        TableGridLayout layout,
        IEnumerable<T> items,
        Func<T, RectangleF> getRect)
    {
        TableCellAssignment<T> assignment = new();
        float middleY = layout.Bounds.Top + (layout.Bounds.Height / 2f);

        foreach (T item in items)
        {
            RectangleF rect = getRect(item);
            float centerX = rect.Left + (rect.Width / 2f);
            float centerY = rect.Top + (rect.Height / 2f);

            if (layout.LocateCell(centerX, centerY) is (int row, int column))
            {
                if (!assignment.Cells.TryGetValue((row, column), out List<T>? cellItems))
                {
                    cellItems = [];
                    assignment.Cells[(row, column)] = cellItems;
                }

                cellItems.Add(item);
                continue;
            }

            if (centerY < middleY)
                assignment.Above.Add(item);
            else
                assignment.Below.Add(item);
        }

        return assignment;
    }

    /// <summary>
    /// The table's rows of cell text. Text above or below the grid becomes rows of its own, one
    /// per line, in the first column, so nothing on the page is lost.
    /// </summary>
    public static List<List<string>> BuildRows(
        TableGridLayout layout,
        IEnumerable<(RectangleF Rect, string Text)> pieces,
        bool isSpaceJoining,
        bool skipEmptyRows)
    {
        TableCellAssignment<(RectangleF Rect, string Text)> assignment = AssignTextToCells(layout, pieces);

        int columnCount = layout.ColumnCount;
        List<List<string>> rows = [];

        AddOutsideRows(rows, assignment.Above, columnCount, isSpaceJoining);
        rows.AddRange(BuildGridRows(layout, assignment, isSpaceJoining));
        AddOutsideRows(rows, assignment.Below, columnCount, isSpaceJoining);

        if (skipEmptyRows)
            rows.RemoveAll(row => row.All(string.IsNullOrWhiteSpace));

        return rows;
    }

    /// <summary>
    /// The cell text of every row of the grid, in order, one cell per column: row <c>i</c> is the
    /// grid's row <c>i</c>, empty rows included. Text outside the grid is left out.
    /// </summary>
    public static List<List<string>> BuildGridRows(
        TableGridLayout layout,
        IEnumerable<(RectangleF Rect, string Text)> pieces,
        bool isSpaceJoining) =>
        BuildGridRows(layout, AssignTextToCells(layout, pieces), isSpaceJoining);

    private static TableCellAssignment<(RectangleF Rect, string Text)> AssignTextToCells(
        TableGridLayout layout,
        IEnumerable<(RectangleF Rect, string Text)> pieces) =>
        AssignToCells(layout, pieces.Where(piece => !string.IsNullOrWhiteSpace(piece.Text)), piece => piece.Rect);

    private static List<List<string>> BuildGridRows(
        TableGridLayout layout,
        TableCellAssignment<(RectangleF Rect, string Text)> assignment,
        bool isSpaceJoining)
    {
        List<List<string>> rows = [];
        for (int row = 0; row < layout.RowCount; row++)
        {
            List<string> cells = [];
            for (int column = 0; column < layout.ColumnCount; column++)
            {
                cells.Add(assignment.Cells.TryGetValue((row, column), out List<(RectangleF Rect, string Text)>? cellPieces)
                    ? TableCellTextBuilder.BuildCellText(cellPieces, isSpaceJoining)
                    : string.Empty);
            }

            rows.Add(cells);
        }

        return rows;
    }

    /// <summary>
    /// Tab-separated text for the rows. A cell holding a line break or a tab is wrapped in double
    /// quotes (with its own quotes doubled), the form spreadsheets read back as one cell.
    /// </summary>
    public static string ToTabSeparatedText(IEnumerable<IReadOnlyList<string>> rows, string? newLine = null)
    {
        string rowSeparator = newLine ?? Environment.NewLine;
        StringBuilder builder = new();
        bool isFirstRow = true;

        foreach (IReadOnlyList<string> row in rows)
        {
            if (!isFirstRow)
                builder.Append(rowSeparator);

            isFirstRow = false;
            for (int column = 0; column < row.Count; column++)
            {
                if (column > 0)
                    builder.Append('\t');

                builder.Append(QuoteCellIfNeeded(row[column] ?? string.Empty));
            }
        }

        return builder.ToString();
    }

    /// <summary>
    /// The cell as one tab-separated field: wrapped in double quotes (its own quotes doubled) when
    /// it holds a tab or line break, or starts with a quote that a reader would otherwise take as
    /// a wrapper; otherwise as it is.
    /// </summary>
    public static string QuoteCellIfNeeded(string cell)
    {
        if (cell.IndexOfAny(['\t', '\r', '\n']) < 0 && !cell.StartsWith('"'))
            return cell;

        return $"\"{cell.Replace("\"", "\"\"")}\"";
    }

    /// <summary>
    /// Quotes the fields of one already tab-joined line that need it (see
    /// <see cref="QuoteCellIfNeeded"/>), leaving every other field as it is.
    /// </summary>
    public static string QuoteFieldsIfNeeded(string tabSeparatedLine) =>
        string.Join('\t', tabSeparatedLine.Split('\t').Select(QuoteCellIfNeeded));

    /// <summary>
    /// The text of several grabbed pages as one. With <paramref name="arePagesTables"/> each page
    /// is tab-separated rows, kept whole: a row's trailing tabs are its empty last cells and a
    /// page's trailing blank rows are rows of the table. Every row then ends with a line break, so
    /// a last row that is blank still reads back as a row. Otherwise the space around the pages'
    /// ends is trimmed. Pages without text are left out.
    /// </summary>
    public static string JoinPages(IEnumerable<string> pageTexts, bool arePagesTables, bool insertBlankLineBetweenPages)
    {
        StringBuilder builder = new();
        foreach (string pageText in pageTexts)
        {
            if (string.IsNullOrWhiteSpace(pageText))
                continue;

            if (builder.Length > 0 && insertBlankLineBetweenPages)
                builder.AppendLine();

            builder.AppendLine(arePagesTables ? pageText : pageText.TrimEnd());
        }

        return arePagesTables ? builder.ToString() : builder.ToString().TrimEnd();
    }

    private static void AddOutsideRows(
        List<List<string>> rows,
        List<(RectangleF Rect, string Text)> pieces,
        int columnCount,
        bool isSpaceJoining)
    {
        foreach (string lineText in TableCellTextBuilder.BuildLineTexts(pieces, isSpaceJoining))
        {
            List<string> cells = [lineText];
            while (cells.Count < columnCount)
                cells.Add(string.Empty);

            rows.Add(cells);
        }
    }
}
