using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;

namespace Text_Grab.Models;

public enum EtwEditorMode
{
    Text,
    Markdown,
    Spreadsheet,
    Code
}

public enum EtwStructuredTextFormat
{
    PlainText,
    DelimitedText,
    Csv,
    Tsv,
    Xml
}

/// <param name="IsAutoFit">Wrapped by <see cref="EditTextTableDocument.AutoFitColumns"/>, which works its own
/// wraps out again each time, rather than by the user, whose wraps stay.</param>
public sealed record EditTextTableWrappedCell(int RowIndex, int ColumnIndex, bool IsAutoFit = false);

public sealed class EditTextTableDocument
{
    public const int DefaultMinimumRowCount = 25;
    public const int DefaultMinimumColumnCount = 8;

    /// <summary>How wide a column with no width of its own is shown. No column is shown narrower.</summary>
    public const double DefaultColumnWidth = 120;

    public EtwStructuredTextFormat Format { get; set; } = EtwStructuredTextFormat.PlainText;

    public string NewLineSequence { get; set; } = Environment.NewLine;

    public string Delimiter { get; set; } = "\t";

    public string XmlRootElementName { get; set; } = "rows";

    public string? XmlContainerElementName { get; set; }

    public string XmlRowElementName { get; set; } = "row";

    public List<string> ColumnNames { get; set; } = [];

    public List<List<string>> Rows { get; set; } = [];

    public int RowCount { get; set; }

    public int ColumnCount { get; set; }

    public int MinimumRowCount { get; set; } = DefaultMinimumRowCount;

    public int MinimumColumnCount { get; set; } = DefaultMinimumColumnCount;

    public List<double?> ColumnWidths { get; set; } = [];

    /// <summary>
    /// The width <see cref="AutoFitColumns"/> last gave each column (null for none), to tell those
    /// from widths the user set. Parallel to <see cref="ColumnWidths"/>, so a column takes it along
    /// when it moves, and undo puts it back.
    /// </summary>
    public List<double?> AutoFitColumnWidths { get; set; } = [];

    public List<double?> RowHeights { get; set; } = [];

    public List<EditTextTableWrappedCell> WrappedCells { get; set; } = [];

    /// <summary>
    /// True when the table carries view formatting that its text form does not hold: wrapped cells,
    /// column widths or row heights. Leaving the spreadsheet would lose it.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool HasViewFormatting
        => WrappedCells.Count > 0 || ColumnWidths.Any(width => width.HasValue) || RowHeights.Any(height => height.HasValue);

    public static EditTextTableDocument CreateFromText(
        string? text,
        int minimumRowCount = DefaultMinimumRowCount,
        int minimumColumnCount = DefaultMinimumColumnCount)
    {
        string safeText = text ?? string.Empty;
        string newlineSequence = DetectNewLineSequence(safeText);

        EditTextTableDocument document =
            TryCreateDelimitedDocument(safeText, '\t', EtwStructuredTextFormat.Tsv, newlineSequence, minimumRowCount, minimumColumnCount)
            ?? TryCreateDelimitedDocument(safeText, ',', EtwStructuredTextFormat.Csv, newlineSequence, minimumRowCount, minimumColumnCount)
            ?? TryCreateXmlDocument(safeText, newlineSequence, minimumRowCount, minimumColumnCount)
            ?? TryCreateHeuristicDelimitedDocument(safeText, newlineSequence, minimumRowCount, minimumColumnCount)
            ?? CreatePlainTextDocument(safeText, newlineSequence, minimumRowCount, minimumColumnCount);

        document.EnsureMinimumSize();
        return document;
    }

    /// <summary>
    /// The document for text known to be a tab-separated table, such as a table grab. Unlike
    /// <see cref="CreateFromText"/> it doesn't have to look like one: a table of one column keeps
    /// its cells whole, quoted ones with line breaks included.
    /// </summary>
    public static EditTextTableDocument CreateFromTabSeparatedText(
        string? text,
        int minimumRowCount = DefaultMinimumRowCount,
        int minimumColumnCount = DefaultMinimumColumnCount)
    {
        string safeText = text ?? string.Empty;
        List<List<string>> rows = safeText.Length == 0 ? [] : ParseDelimitedText(safeText, '\t');
        return CreateTabSeparatedDocument(safeText, rows, minimumRowCount, minimumColumnCount);
    }

    /// <summary>
    /// The document for lines of text among which a one-column table may have been written, such as
    /// a table grab in a text editor. Only quotes the table's writer would have put there are read:
    /// those around a value that needs them (<see cref="NeedsQuotes"/>). A line that is simply in
    /// quotes ("No way.") keeps them. Returns null when there are none to read, so the text is no
    /// different from plain lines.
    /// </summary>
    public static EditTextTableDocument? TryCreateFromTextWithQuotedCells(
        string? text,
        int minimumRowCount = DefaultMinimumRowCount,
        int minimumColumnCount = DefaultMinimumColumnCount)
    {
        if (string.IsNullOrEmpty(text))
            return null;

        bool hasQuotedCells = false;
        List<List<string>> rows = ParseDelimitedText(text, '\t', value =>
        {
            bool isWrittenAsCell = NeedsQuotes(value, '\t');
            hasQuotedCells |= isWrittenAsCell;
            return isWrittenAsCell;
        });

        return hasQuotedCells
            ? CreateTabSeparatedDocument(text, rows, minimumRowCount, minimumColumnCount)
            : null;
    }

    private static EditTextTableDocument CreateTabSeparatedDocument(
        string safeText,
        List<List<string>> rows,
        int minimumRowCount,
        int minimumColumnCount)
    {
        TrimParserAddedTerminalRow(safeText, rows);
        int columnCount = rows.Count == 0 ? 1 : rows.Max(row => row.Count);

        EditTextTableDocument document = new()
        {
            Format = EtwStructuredTextFormat.Tsv,
            Delimiter = "\t",
            NewLineSequence = DetectNewLineSequence(safeText),
            ColumnNames = BuildGenericColumnNames(columnCount),
            Rows = rows,
            RowCount = rows.Count,
            ColumnCount = columnCount,
            MinimumRowCount = minimumRowCount,
            MinimumColumnCount = minimumColumnCount,
        };

        document.EnsureMinimumSize();
        return document;
    }

    public static EditTextTableDocument? TryDeserialize(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;

        try
        {
            EditTextTableDocument? document = JsonSerializer.Deserialize<EditTextTableDocument>(json);
            if (document is null)
                return null;

            document.EnsureMinimumSize();
            return document;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public string SerializeToJson()
    {
        return JsonSerializer.Serialize(this);
    }

    /// <summary>
    /// Splits tab/newline delimited text (e.g. clipboard or OCR table output) into a grid of
    /// cell values, one string array per row. Trims the trailing empty row artifact produced by
    /// a final newline.
    /// <para>
    /// A field that starts with a double quote is read the way spreadsheets write it: up to the
    /// closing quote, so it can hold tabs and line breaks, with "" standing for one quote. A quote
    /// anywhere else is ordinary text.
    /// </para>
    /// </summary>
    /// <param name="readQuotedFields">False for text that isn't a table, such as grabbed prose, where
    /// a leading quote is always ordinary text.</param>
    public static List<string[]> ParseTabSeparatedRows(string? text, bool readQuotedFields = true)
    {
        if (string.IsNullOrEmpty(text))
            return [];

        List<string[]> rows = [];
        List<string> currentRow = [];
        StringBuilder currentField = new();
        int index = 0;

        while (index <= text.Length)
        {
            bool isFieldStart = readQuotedFields && currentField.Length == 0;
            if (isFieldStart && index < text.Length && text[index] == '"'
                && TryReadQuotedField(text, index, '\t', out string quotedValue, out int nextIndex))
            {
                currentField.Append(quotedValue);
                index = nextIndex;
                continue;
            }

            if (index == text.Length)
            {
                currentRow.Add(currentField.ToString().TrimEnd('\r'));
                rows.Add([.. currentRow]);
                break;
            }

            char character = text[index];
            if (character == '\t')
            {
                currentRow.Add(currentField.ToString());
                currentField.Clear();
            }
            else if (character == '\n')
            {
                currentRow.Add(currentField.ToString().TrimEnd('\r'));
                currentField.Clear();
                rows.Add([.. currentRow]);
                currentRow = [];
            }
            else
            {
                currentField.Append(character);
            }

            index++;
        }

        while (rows.Count > 1 && rows[^1].Length == 1 && rows[^1][0].Length == 0)
            rows.RemoveAt(rows.Count - 1);

        return rows;
    }

    /// <summary>
    /// Reads a quoted field starting at the opening quote at <paramref name="start"/>. Succeeds
    /// only when the closing quote is followed by <paramref name="delimiter"/>, a line break or the
    /// end of the text, so a field that merely starts with a quote mark ("Hi" she said) is left as
    /// plain text. With <paramref name="allowTrailingSpace"/> there may be spaces after the closing
    /// quote; <paramref name="nextIndex"/> is then the first of them.
    /// </summary>
    private static bool TryReadQuotedField(
        string text,
        int start,
        char delimiter,
        out string value,
        out int nextIndex,
        bool allowTrailingSpace = false)
    {
        StringBuilder builder = new();
        int index = start + 1;

        while (index < text.Length)
        {
            char character = text[index];
            if (character != '"')
            {
                builder.Append(character);
                index++;
                continue;
            }

            if (index + 1 < text.Length && text[index + 1] == '"')
            {
                builder.Append('"');
                index += 2;
                continue;
            }

            int afterQuote = index + 1;
            int fieldEnd = afterQuote;
            while (allowTrailingSpace && fieldEnd < text.Length && text[fieldEnd] == ' ')
                fieldEnd++;

            bool endsField = fieldEnd == text.Length
                || text[fieldEnd] == delimiter
                || text[fieldEnd] is '\n' or '\r';

            if (!endsField)
                break;

            value = builder.ToString();
            nextIndex = afterQuote;
            return true;
        }

        value = string.Empty;
        nextIndex = start;
        return false;
    }

    /// <summary>
    /// True when a parsed grid (see <see cref="ParseTabSeparatedRows"/>) amounts to a single
    /// value with no row or column structure.
    /// </summary>
    public static bool IsSingleCellGrid(IReadOnlyList<string[]> rows)
    {
        return rows.Count <= 1 && rows.All(row => row.Length <= 1);
    }

    /// <summary>
    /// The first row index, scanning from the end of <see cref="Rows"/>, that has no non-empty
    /// cells in it or below it — i.e. where new rows can be appended without overwriting data.
    /// </summary>
    public int GetFirstFullyEmptyRowIndex()
    {
        for (int rowIndex = Rows.Count - 1; rowIndex >= 0; rowIndex--)
        {
            if (Rows[rowIndex].Any(cell => !string.IsNullOrEmpty(cell)))
                return rowIndex + 1;
        }

        return 0;
    }

    /// <summary>Writes <paramref name="gridRows"/> with its first cell at the given one, growing the document to fit.</summary>
    public void WriteGrid(IReadOnlyList<string[]> gridRows, int startRow, int startColumn)
    {
        ArgumentNullException.ThrowIfNull(gridRows);
        if (gridRows.Count == 0)
            return;

        int requiredRows = startRow + gridRows.Count;
        int requiredColumns = startColumn + gridRows.Max(row => row.Length);
        RowCount = Math.Max(RowCount, requiredRows);
        ColumnCount = Math.Max(ColumnCount, requiredColumns);
        MinimumRowCount = Math.Max(MinimumRowCount, requiredRows);
        MinimumColumnCount = Math.Max(MinimumColumnCount, requiredColumns);
        EnsureMinimumSize();

        for (int row = 0; row < gridRows.Count; row++)
        {
            for (int column = 0; column < gridRows[row].Length; column++)
                Rows[startRow + row][startColumn + column] = gridRows[row][column];
        }

        // One column of plain text has no way to write a cell with several lines; a table does.
        if (Format == EtwStructuredTextFormat.PlainText
            && gridRows.Any(row => row.Any(cell => cell.IndexOfAny(['\r', '\n']) >= 0)))
        {
            Format = EtwStructuredTextFormat.Tsv;
        }
    }

    public string SerializeToText()
    {
        EnsureMinimumSize();

        return Format switch
        {
            EtwStructuredTextFormat.Xml => SerializeToXml(),
            EtwStructuredTextFormat.Csv => SerializeDelimitedText(','),
            EtwStructuredTextFormat.Tsv => SerializeDelimitedText('\t'),
            EtwStructuredTextFormat.DelimitedText => SerializeDelimitedText(GetDelimiterCharacter()),
            _ => SerializePlainText(),
        };
    }

    public void InsertRow(int rowIndex)
    {
        EnsureMinimumSize();

        int insertIndex = Math.Clamp(rowIndex, 0, RowCount);
        WrappedCells = [.. WrappedCells
            .Select(cell => cell.RowIndex >= insertIndex
                ? cell with { RowIndex = cell.RowIndex + 1 }
                : cell)];
        Rows.Insert(insertIndex, Enumerable.Repeat(string.Empty, ColumnNames.Count).ToList());
        RowHeights.Insert(insertIndex, null);
        RowCount++;
        MinimumRowCount = Math.Max(MinimumRowCount, RowCount);
    }

    public void InsertColumn(int columnIndex, string? columnName = null)
    {
        EnsureMinimumSize();

        int insertIndex = Math.Clamp(columnIndex, 0, ColumnCount);
        string nameToInsert = EnsureUniqueColumnName(columnName ?? GetDefaultColumnName(insertIndex), ColumnNames);

        WrappedCells = [.. WrappedCells
            .Select(cell => cell.ColumnIndex >= insertIndex
                ? cell with { ColumnIndex = cell.ColumnIndex + 1 }
                : cell)];
        ColumnNames.Insert(insertIndex, nameToInsert);
        ColumnWidths.Insert(insertIndex, null);
        AutoFitColumnWidths.Insert(insertIndex, null);
        foreach (List<string> row in Rows)
            row.Insert(insertIndex, string.Empty);

        ColumnCount++;
        MinimumColumnCount = Math.Max(MinimumColumnCount, ColumnCount);
    }

    public void DeleteRow(int rowIndex)
    {
        EnsureMinimumSize();

        if (rowIndex < 0 || rowIndex >= RowCount)
            return;

        WrappedCells = [.. WrappedCells
            .Where(cell => cell.RowIndex != rowIndex)
            .Select(cell => cell.RowIndex > rowIndex
                ? cell with { RowIndex = cell.RowIndex - 1 }
                : cell)];
        Rows.RemoveAt(rowIndex);
        if (rowIndex < RowHeights.Count)
            RowHeights.RemoveAt(rowIndex);
        RowCount = Math.Max(1, RowCount - 1);
    }

    public void DeleteColumn(int columnIndex)
    {
        EnsureMinimumSize();

        if (columnIndex < 0 || columnIndex >= ColumnCount)
            return;

        WrappedCells = [.. WrappedCells
            .Where(cell => cell.ColumnIndex != columnIndex)
            .Select(cell => cell.ColumnIndex > columnIndex
                ? cell with { ColumnIndex = cell.ColumnIndex - 1 }
                : cell)];
        ColumnNames.RemoveAt(columnIndex);
        if (columnIndex < ColumnWidths.Count)
            ColumnWidths.RemoveAt(columnIndex);
        if (columnIndex < AutoFitColumnWidths.Count)
            AutoFitColumnWidths.RemoveAt(columnIndex);
        foreach (List<string> row in Rows)
        {
            if (columnIndex < row.Count)
                row.RemoveAt(columnIndex);
        }

        ColumnCount = Math.Max(1, ColumnCount - 1);
    }

    public void MoveRow(int fromIndex, int toIndex)
    {
        EnsureMinimumSize();

        if (fromIndex < 0 || fromIndex >= RowCount || toIndex < 0 || toIndex >= RowCount || fromIndex == toIndex)
            return;

        WrappedCells = [.. WrappedCells
            .Select(cell => cell with { RowIndex = TranslateMovedIndex(cell.RowIndex, fromIndex, toIndex) })];
        List<string> row = Rows[fromIndex];
        Rows.RemoveAt(fromIndex);
        Rows.Insert(toIndex, row);
        MoveListItem(RowHeights, fromIndex, toIndex);
    }

    public void MoveColumn(int fromIndex, int toIndex)
    {
        EnsureMinimumSize();

        if (fromIndex < 0 || fromIndex >= ColumnCount || toIndex < 0 || toIndex >= ColumnCount || fromIndex == toIndex)
            return;

        WrappedCells = [.. WrappedCells
            .Select(cell => cell with { ColumnIndex = TranslateMovedIndex(cell.ColumnIndex, fromIndex, toIndex) })];
        string columnName = ColumnNames[fromIndex];
        ColumnNames.RemoveAt(fromIndex);
        ColumnNames.Insert(toIndex, columnName);
        MoveListItem(ColumnWidths, fromIndex, toIndex);
        MoveListItem(AutoFitColumnWidths, fromIndex, toIndex);

        foreach (List<string> row in Rows)
        {
            string value = row[fromIndex];
            row.RemoveAt(fromIndex);
            row.Insert(toIndex, value);
        }
    }

    public void Transpose()
    {
        EnsureMinimumSize();

        int sourceRowCount = Math.Max(1, RowCount);
        int sourceColumnCount = Math.Max(1, ColumnCount);
        int originalMinimumRowCount = MinimumRowCount;
        int originalMinimumColumnCount = MinimumColumnCount;

        List<List<string>> transposedRows = [];
        for (int columnIndex = 0; columnIndex < sourceColumnCount; columnIndex++)
        {
            List<string> transposedRow = [];
            for (int rowIndex = 0; rowIndex < sourceRowCount; rowIndex++)
            {
                string value = rowIndex < Rows.Count && columnIndex < Rows[rowIndex].Count
                    ? Rows[rowIndex][columnIndex] ?? string.Empty
                    : string.Empty;
                transposedRow.Add(value);
            }

            transposedRows.Add(transposedRow);
        }

        Rows = transposedRows;
        RowCount = sourceColumnCount;
        ColumnCount = sourceRowCount;
        MinimumRowCount = Math.Max(1, originalMinimumColumnCount);
        MinimumColumnCount = Math.Max(1, originalMinimumRowCount);
        ColumnNames = BuildGenericColumnNames(Math.Max(1, ColumnCount));
        ColumnWidths = [];
        AutoFitColumnWidths = [];
        RowHeights = [];
        WrappedCells = [.. WrappedCells
            .Select(cell => cell with { RowIndex = cell.ColumnIndex, ColumnIndex = cell.RowIndex })];
        EnsureMinimumSize();
    }

    public void EnsureMinimumSize()
    {
        if (MinimumRowCount < 1)
            MinimumRowCount = DefaultMinimumRowCount;

        if (MinimumColumnCount < 1)
            MinimumColumnCount = DefaultMinimumColumnCount;

        int maxRowWidth = Rows.Count == 0 ? 0 : Rows.Max(row => row.Count);

        if (ColumnCount < 0)
            ColumnCount = 0;

        if (RowCount < 0)
            RowCount = 0;

        if (ColumnCount == 0)
            ColumnCount = InferLogicalColumnCount();

        if (RowCount == 0 && Rows.Any(row => row.Any(value => !string.IsNullOrEmpty(value))))
            RowCount = Rows.Count;

        int requiredColumns = Math.Max(Math.Max(ColumnCount, maxRowWidth), MinimumColumnCount);

        while (ColumnNames.Count < requiredColumns)
            ColumnNames.Add(EnsureUniqueColumnName(GetDefaultColumnName(ColumnNames.Count), ColumnNames));

        while (ColumnWidths.Count < requiredColumns)
            ColumnWidths.Add(null);

        while (ColumnWidths.Count > requiredColumns)
            ColumnWidths.RemoveAt(ColumnWidths.Count - 1);

        while (AutoFitColumnWidths.Count < requiredColumns)
            AutoFitColumnWidths.Add(null);

        while (AutoFitColumnWidths.Count > requiredColumns)
            AutoFitColumnWidths.RemoveAt(AutoFitColumnWidths.Count - 1);

        foreach (List<string> row in Rows)
            while (row.Count < requiredColumns)
                row.Add(string.Empty);

        int requiredRows = Math.Max(RowCount, MinimumRowCount);
        while (Rows.Count < requiredRows)
            Rows.Add(Enumerable.Repeat(string.Empty, requiredColumns).ToList());

        while (RowHeights.Count < requiredRows)
            RowHeights.Add(null);

        while (RowHeights.Count > requiredRows)
            RowHeights.RemoveAt(RowHeights.Count - 1);

        NormalizeWrappedCells();
    }

    public void ApplyViewMetricsFrom(EditTextTableDocument source)
    {
        ArgumentNullException.ThrowIfNull(source);

        EnsureMinimumSize();
        source.EnsureMinimumSize();

        for (int columnIndex = 0; columnIndex < Math.Min(ColumnWidths.Count, source.ColumnWidths.Count); columnIndex++)
        {
            ColumnWidths[columnIndex] = source.ColumnWidths[columnIndex];
            AutoFitColumnWidths[columnIndex] = source.AutoFitColumnWidths[columnIndex];
        }

        for (int rowIndex = 0; rowIndex < Math.Min(RowHeights.Count, source.RowHeights.Count); rowIndex++)
            RowHeights[rowIndex] = source.RowHeights[rowIndex];

        WrappedCells = [.. source.WrappedCells];
        NormalizeWrappedCells();
    }

    /// <summary>
    /// Whether <paramref name="other"/> looks the same: column widths, row heights and wrapped cells. An
    /// open window gives every column a width, so no width and the default one are the same.
    /// </summary>
    public bool HasSameViewFormatting(EditTextTableDocument other)
    {
        ArgumentNullException.ThrowIfNull(other);

        return WrappedCells.ToHashSet().SetEquals(other.WrappedCells)
            && Enumerable.Range(0, Math.Max(ColumnWidths.Count, other.ColumnWidths.Count))
                .All(column => ShownWidth(ColumnWidths, column) == ShownWidth(other.ColumnWidths, column))
            && Enumerable.Range(0, Math.Max(RowHeights.Count, other.RowHeights.Count))
                .All(row => RowHeights.ElementAtOrDefault(row) == other.RowHeights.ElementAtOrDefault(row));

        static double ShownWidth(List<double?> widths, int column) =>
            Math.Max(DefaultColumnWidth, widths.ElementAtOrDefault(column) ?? DefaultColumnWidth);
    }

    public void SetColumnWidth(int columnIndex, double? width)
    {
        EnsureMinimumSize();
        if (columnIndex < 0 || columnIndex >= ColumnWidths.Count)
            return;

        ColumnWidths[columnIndex] = NormalizeViewMetric(width);
    }

    public void SetRowHeight(int rowIndex, double? height)
    {
        EnsureMinimumSize();
        if (rowIndex < 0 || rowIndex >= RowHeights.Count)
            return;

        RowHeights[rowIndex] = NormalizeViewMetric(height);
    }

    public bool IsCellWrapped(int rowIndex, int columnIndex)
    {
        EnsureMinimumSize();
        return WrappedCells.Any(cell => cell.RowIndex == rowIndex && cell.ColumnIndex == columnIndex);
    }

    public void SetCellWrap(int rowIndex, int columnIndex, bool shouldWrap)
    {
        EnsureMinimumSize();

        if (rowIndex < 0
            || rowIndex >= Rows.Count
            || columnIndex < 0
            || columnIndex >= ColumnNames.Count)
        {
            return;
        }

        // Either way this takes the place of a wrap from auto-fitting.
        WrappedCells.RemoveAll(cell => cell.RowIndex == rowIndex && cell.ColumnIndex == columnIndex);
        if (shouldWrap)
            WrappedCells.Add(new EditTextTableWrappedCell(rowIndex, columnIndex));

        NormalizeWrappedCells();
    }

    /// <summary>
    /// The columns with a width of their own: neither <paramref name="defaultWidth"/> nor the one
    /// <see cref="AutoFitColumns"/> gave them.
    /// </summary>
    public HashSet<int> GetManuallySizedColumns(double defaultWidth)
    {
        EnsureMinimumSize();

        const double tolerance = 1;
        HashSet<int> columns = [];
        for (int columnIndex = 0; columnIndex < ColumnWidths.Count; columnIndex++)
        {
            if (ColumnWidths[columnIndex] is not double width || Math.Abs(width - defaultWidth) <= tolerance)
                continue;

            if (AutoFitColumnWidths[columnIndex] is double autoFitWidth && Math.Abs(width - autoFitWidth) <= tolerance)
                continue;

            columns.Add(columnIndex);
        }

        return columns;
    }

    /// <summary>
    /// Sizes each column with text to its widest line (plus <paramref name="cellPadding"/>), between
    /// <paramref name="minimumWidth"/> and <paramref name="maximumWidth"/>, and wraps the cells that
    /// hold a line break or are still wider than their column, so their rows grow to show all of
    /// the text. Columns in <paramref name="columnsToKeep"/> keep their width, and their cells wrap
    /// to it; empty columns keep theirs too. Cells an earlier call wrapped that no longer need it
    /// are unwrapped; ones the user wrapped stay wrapped. Returns the columns it sized.
    /// </summary>
    public List<int> AutoFitColumns(
        Func<string, double> measureTextWidth,
        double minimumWidth,
        double maximumWidth,
        double cellPadding,
        IReadOnlyCollection<int>? columnsToKeep = null)
    {
        ArgumentNullException.ThrowIfNull(measureTextWidth);
        EnsureMinimumSize();

        List<int> fittedColumns = [];
        int rowLimit = Math.Min(RowCount, Rows.Count);

        // The cells may hold other text by now: those that still need to wrap are added again below.
        WrappedCells.RemoveAll(cell => cell.IsAutoFit);

        for (int columnIndex = 0; columnIndex < ColumnCount && columnIndex < ColumnWidths.Count; columnIndex++)
        {
            double[] lineWidths = new double[rowLimit];
            double widestLine = 0;
            for (int rowIndex = 0; rowIndex < rowLimit; rowIndex++)
            {
                string cell = columnIndex < Rows[rowIndex].Count ? Rows[rowIndex][columnIndex] ?? string.Empty : string.Empty;
                if (cell.Length == 0)
                    continue;

                lineWidths[rowIndex] = MeasureWidestLine(cell, measureTextWidth);
                widestLine = Math.Max(widestLine, lineWidths[rowIndex]);
            }

            if (widestLine <= 0)
                continue;

            double width;
            if (columnsToKeep?.Contains(columnIndex) is true)
            {
                width = ColumnWidths[columnIndex] ?? minimumWidth;
            }
            else
            {
                width = Math.Clamp(widestLine + cellPadding, minimumWidth, Math.Max(minimumWidth, maximumWidth));
                ColumnWidths[columnIndex] = width;
                AutoFitColumnWidths[columnIndex] = width;
                fittedColumns.Add(columnIndex);
            }

            for (int rowIndex = 0; rowIndex < rowLimit; rowIndex++)
            {
                string cell = columnIndex < Rows[rowIndex].Count ? Rows[rowIndex][columnIndex] ?? string.Empty : string.Empty;
                bool needsWrap = cell.Contains('\n') || cell.Contains('\r') || lineWidths[rowIndex] + cellPadding > width + 0.5;
                if (!needsWrap)
                    continue;

                // Added in bulk: SetCellWrap tidies the whole list for each cell.
                WrappedCells.Add(new EditTextTableWrappedCell(rowIndex, columnIndex, IsAutoFit: true));
                if (rowIndex < RowHeights.Count)
                    RowHeights[rowIndex] = null;
            }
        }

        NormalizeWrappedCells();
        return fittedColumns;
    }

    private static double MeasureWidestLine(string cell, Func<string, double> measureTextWidth)
    {
        double widest = 0;
        foreach (string line in cell.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n', '\r'))
        {
            if (line.Length > 0)
                widest = Math.Max(widest, measureTextWidth(line));
        }

        return widest;
    }

    private string SerializePlainText()
    {
        if (ColumnCount <= 1)
            return string.Join(NewLineSequence, Rows.Take(RowCount).Select(row => row.FirstOrDefault() ?? string.Empty));

        return SerializeDelimitedText(GetDelimiterCharacter());
    }

    private static void MoveListItem<T>(List<T> items, int fromIndex, int toIndex)
    {
        if (fromIndex < 0 || fromIndex >= items.Count || toIndex < 0 || toIndex >= items.Count || fromIndex == toIndex)
            return;

        T item = items[fromIndex];
        items.RemoveAt(fromIndex);
        items.Insert(toIndex, item);
    }

    private static int TranslateMovedIndex(int currentIndex, int fromIndex, int toIndex)
    {
        if (currentIndex == fromIndex)
            return toIndex;

        if (fromIndex < toIndex && currentIndex > fromIndex && currentIndex <= toIndex)
            return currentIndex - 1;

        if (toIndex < fromIndex && currentIndex >= toIndex && currentIndex < fromIndex)
            return currentIndex + 1;

        return currentIndex;
    }

    private static double? NormalizeViewMetric(double? value)
    {
        if (!value.HasValue || double.IsNaN(value.Value) || double.IsInfinity(value.Value) || value.Value <= 0)
            return null;

        return value.Value;
    }

    private void NormalizeWrappedCells()
    {
        int maxRowCount = Rows.Count;
        int maxColumnCount = ColumnNames.Count;

        WrappedCells = [.. WrappedCells
            .Where(cell => cell.RowIndex >= 0
                && cell.RowIndex < maxRowCount
                && cell.ColumnIndex >= 0
                && cell.ColumnIndex < maxColumnCount)
            .OrderBy(cell => cell.RowIndex)
            .ThenBy(cell => cell.ColumnIndex)
            .ThenBy(cell => cell.IsAutoFit)
            // The first of each cell's: the user's own wrap, if there is one.
            .DistinctBy(cell => (cell.RowIndex, cell.ColumnIndex))];
    }

    private string SerializeDelimitedText(char delimiter)
    {
        StringBuilder builder = new();

        for (int rowIndex = 0; rowIndex < RowCount; rowIndex++)
        {
            if (rowIndex > 0)
                builder.Append(NewLineSequence);

            List<string> row = Rows[rowIndex];
            for (int columnIndex = 0; columnIndex < ColumnCount; columnIndex++)
            {
                if (columnIndex > 0)
                    builder.Append(delimiter);

                string cellValue = columnIndex < row.Count ? row[columnIndex] ?? string.Empty : string.Empty;
                builder.Append(EscapeDelimitedValue(cellValue, delimiter));
            }
        }

        return builder.ToString();
    }

    private string SerializeToXml()
    {
        XElement root = new(CreateXmlName(XmlRootElementName, "rows", 0));
        XContainer rowContainer = root;

        if (!string.IsNullOrWhiteSpace(XmlContainerElementName))
        {
            XElement container = new(CreateXmlName(XmlContainerElementName, "items", 0));
            root.Add(container);
            rowContainer = container;
        }

        for (int rowIndex = 0; rowIndex < RowCount; rowIndex++)
        {
            XElement rowElement = new(CreateXmlName(XmlRowElementName, "row", rowIndex));
            List<string> row = Rows[rowIndex];

            for (int columnIndex = 0; columnIndex < ColumnCount; columnIndex++)
            {
                string columnName = ColumnNames[columnIndex];
                string value = columnIndex < row.Count ? row[columnIndex] ?? string.Empty : string.Empty;

                if (columnName.StartsWith('@'))
                {
                    rowElement.SetAttributeValue(CreateXmlName(columnName[1..], "attribute", columnIndex), value);
                    continue;
                }

                rowElement.Add(new XElement(CreateXmlName(columnName, "column", columnIndex), value));
            }

            rowContainer.Add(rowElement);
        }

        XDocument document = new(root);
        return NormalizeLineEndings(document.ToString(), NewLineSequence);
    }

    private char GetDelimiterCharacter()
    {
        return string.IsNullOrEmpty(Delimiter) ? '\t' : Delimiter[0];
    }

    private static EditTextTableDocument? TryCreateDelimitedDocument(
        string text,
        char delimiter,
        EtwStructuredTextFormat format,
        string newlineSequence,
        int minimumRowCount,
        int minimumColumnCount)
    {
        List<List<string>> rows = ParseDelimitedText(text, delimiter);
        // A tab is a deliberate column separator, so tolerate ragged rows (e.g. a header with
        // one extra or truncated column). Commas show up in ordinary prose, so stay strict there.
        bool isStructured = delimiter == '\t'
            ? LooksStructured(rows) || LooksLikeRaggedTable(rows)
            : LooksStructured(rows);
        if (!isStructured)
            return null;

        TrimParserAddedTerminalRow(text, rows);

        return new EditTextTableDocument
        {
            Format = format,
            Delimiter = delimiter.ToString(),
            NewLineSequence = newlineSequence,
            ColumnNames = BuildGenericColumnNames(rows.Max(row => row.Count)),
            Rows = rows,
            RowCount = rows.Count,
            ColumnCount = rows.Max(row => row.Count),
            MinimumRowCount = minimumRowCount,
            MinimumColumnCount = minimumColumnCount,
        };
    }

    private static EditTextTableDocument? TryCreateHeuristicDelimitedDocument(
        string text,
        string newlineSequence,
        int minimumRowCount,
        int minimumColumnCount)
    {
        char[] heuristicDelimiters = ['|', ';', ':'];

        foreach (char delimiter in heuristicDelimiters)
        {
            List<List<string>> rows = ParseDelimitedText(text, delimiter);
            if (!LooksStructured(rows))
                continue;

            TrimParserAddedTerminalRow(text, rows);

            return new EditTextTableDocument
            {
                Format = EtwStructuredTextFormat.DelimitedText,
                Delimiter = delimiter.ToString(),
                NewLineSequence = newlineSequence,
                ColumnNames = BuildGenericColumnNames(rows.Max(row => row.Count)),
                Rows = rows,
                RowCount = rows.Count,
                ColumnCount = rows.Max(row => row.Count),
                MinimumRowCount = minimumRowCount,
                MinimumColumnCount = minimumColumnCount,
            };
        }

        return null;
    }

    private static EditTextTableDocument? TryCreateXmlDocument(
        string text,
        string newlineSequence,
        int minimumRowCount,
        int minimumColumnCount)
    {
        if (string.IsNullOrWhiteSpace(text) || !text.TrimStart().StartsWith('<'))
            return null;

        try
        {
            XDocument xDocument = XDocument.Parse(text, LoadOptions.None);
            XElement? root = xDocument.Root;
            if (root is null)
                return null;

            XElement? rowParent = null;
            List<XElement>? rowElements = null;

            foreach (XElement candidateParent in root.DescendantsAndSelf())
            {
                IGrouping<string, XElement>? repeatedGroup = candidateParent.Elements()
                    .GroupBy(element => element.Name.LocalName)
                    .OrderByDescending(group => group.Count())
                    .FirstOrDefault(group => group.Count() > 1);

                if (repeatedGroup is null)
                    continue;

                if (rowElements is null || repeatedGroup.Count() > rowElements.Count)
                {
                    rowParent = candidateParent;
                    rowElements = repeatedGroup.ToList();
                }
            }

            if (rowParent is null || rowElements is null || rowElements.Count == 0)
                return null;

            List<string> columnNames = [];
            foreach (XElement rowElement in rowElements)
            {
                foreach (XAttribute attribute in rowElement.Attributes())
                    AddUnique(columnNames, $"@{attribute.Name.LocalName}");

                foreach (XElement child in rowElement.Elements())
                    AddUnique(columnNames, child.Name.LocalName);
            }

            if (columnNames.Count == 0)
                columnNames.Add("Value");

            List<List<string>> rows = [];
            foreach (XElement rowElement in rowElements)
            {
                List<string> row = [];
                foreach (string columnName in columnNames)
                {
                    if (columnName.StartsWith('@'))
                    {
                        row.Add(rowElement.Attribute(columnName[1..])?.Value ?? string.Empty);
                        continue;
                    }

                    row.Add(rowElement.Element(columnName)?.Value ?? string.Empty);
                }

                rows.Add(row);
            }

            string? containerElementName = rowParent == root ? null : rowParent.Name.LocalName;

            return new EditTextTableDocument
            {
                Format = EtwStructuredTextFormat.Xml,
                NewLineSequence = newlineSequence,
                XmlRootElementName = root.Name.LocalName,
                XmlContainerElementName = containerElementName,
                XmlRowElementName = rowElements[0].Name.LocalName,
                ColumnNames = columnNames,
                Rows = rows,
                RowCount = rows.Count,
                ColumnCount = columnNames.Count,
                MinimumRowCount = minimumRowCount,
                MinimumColumnCount = minimumColumnCount,
            };
        }
        catch (XmlException)
        {
            return null;
        }
    }

    private static EditTextTableDocument CreatePlainTextDocument(
        string text,
        string newlineSequence,
        int minimumRowCount,
        int minimumColumnCount)
    {
        List<List<string>> rows = SplitPlainTextRows(text);

        return new EditTextTableDocument
        {
            Format = EtwStructuredTextFormat.PlainText,
            NewLineSequence = newlineSequence,
            Delimiter = "\t",
            ColumnNames = ["Column A"],
            Rows = rows,
            RowCount = rows.Count,
            ColumnCount = 1,
            MinimumRowCount = minimumRowCount,
            MinimumColumnCount = minimumColumnCount,
        };
    }

    private static List<List<string>> SplitPlainTextRows(string text)
    {
        if (string.IsNullOrEmpty(text))
            return [];

        string normalized = NormalizeLineEndings(text, "\n");
        string[] lines = normalized.Split('\n', StringSplitOptions.None);
        return lines.Select(line => new List<string> { line }).ToList();
    }

    /// <summary>
    /// Splits delimited text into rows of fields. A field that starts with a double quote and
    /// closes with one right before a delimiter, a line break or the end is read as one value, so
    /// it can hold delimiters and line breaks, with "" standing for one quote. Any other quote is
    /// ordinary text, so a stray one (5" screws) cannot swallow the rest of the table.
    /// Hand-written lists often have spaces around the quotes (1, "Smith, John" , 30): those are
    /// allowed and kept in the value. Tab-separated text is written by programs, this one included,
    /// which quote only from the very start of a field, so there a space makes the quotes text.
    /// </summary>
    /// <param name="isQuotedValue">Whether to read a quoted field as the value given; if not, its
    /// quotes are ordinary text. Null reads them all.</param>
    private static List<List<string>> ParseDelimitedText(string text, char delimiter, Func<string, bool>? isQuotedValue = null)
    {
        bool allowSpaceAroundQuotes = delimiter != '\t';
        List<List<string>> rows = [];
        List<string> currentRow = [];
        StringBuilder currentField = new();

        for (int index = 0; index < text.Length; index++)
        {
            char character = text[index];

            if (character == '"'
                && IsAtFieldStart()
                && TryReadQuotedField(text, index, delimiter, out string quotedValue, out int nextIndex, allowSpaceAroundQuotes)
                && isQuotedValue?.Invoke(quotedValue) is not false)
            {
                currentField.Append(quotedValue);
                index = nextIndex - 1;
                continue;
            }

            if (character == delimiter)
            {
                currentRow.Add(currentField.ToString());
                currentField.Clear();
                continue;
            }

            if (character is '\r' or '\n')
            {
                currentRow.Add(currentField.ToString());
                currentField.Clear();
                rows.Add(currentRow);
                currentRow = [];

                if (character == '\r' && index + 1 < text.Length && text[index + 1] == '\n')
                    index++;

                continue;
            }

            currentField.Append(character);
        }

        currentRow.Add(currentField.ToString());
        rows.Add(currentRow);

        return rows;

        bool IsAtFieldStart()
        {
            if (currentField.Length > 0 && !allowSpaceAroundQuotes)
                return false;

            for (int i = 0; i < currentField.Length; i++)
            {
                if (currentField[i] != ' ')
                    return false;
            }

            return true;
        }
    }

    private static bool LooksStructured(List<List<string>> rows)
    {
        if (rows.Count == 0)
            return false;

        List<List<string>> nonEmptyRows = rows.Where(row => row.Any(value => !string.IsNullOrWhiteSpace(value))).ToList();
        if (nonEmptyRows.Count == 0)
            return false;

        int maxColumns = nonEmptyRows.Max(row => row.Count);
        if (maxColumns < 2)
            return false;

        int matchingStructuredRows = nonEmptyRows.Count(row => row.Count == maxColumns && maxColumns > 1);
        if (matchingStructuredRows >= 2)
            return true;

        return nonEmptyRows.Count == 1 && maxColumns >= 2;
    }

    /// <summary>
    /// Looser check for tab-delimited text whose rows don't all share the widest row's column
    /// count: at least two rows must have multiple columns, and they must make up at least
    /// half of the non-empty rows so prose with a stray tab doesn't qualify.
    /// </summary>
    private static bool LooksLikeRaggedTable(List<List<string>> rows)
    {
        List<List<string>> nonEmptyRows = rows.Where(row => row.Any(value => !string.IsNullOrWhiteSpace(value))).ToList();
        int multiColumnRows = nonEmptyRows.Count(row => row.Count >= 2);

        return multiColumnRows >= 2 && multiColumnRows * 2 >= nonEmptyRows.Count;
    }

    private int InferLogicalColumnCount()
    {
        for (int columnIndex = ColumnNames.Count - 1; columnIndex >= 0; columnIndex--)
        {
            foreach (List<string> row in Rows)
            {
                if (columnIndex < row.Count && !string.IsNullOrEmpty(row[columnIndex]))
                    return columnIndex + 1;
            }
        }

        return ColumnNames.Count > 0 ? 1 : 0;
    }

    private static void TrimParserAddedTerminalRow(string originalText, List<List<string>> rows)
    {
        if (rows.Count < 2 || string.IsNullOrEmpty(originalText))
            return;

        bool endsWithNewLine = originalText.EndsWith("\r", StringComparison.Ordinal)
            || originalText.EndsWith("\n", StringComparison.Ordinal);

        if (!endsWithNewLine)
            return;

        List<string> lastRow = rows[^1];
        if (lastRow.All(string.IsNullOrEmpty))
            rows.RemoveAt(rows.Count - 1);
    }

    /// <summary>Whether a value has to be quoted to read back as one field with the same text.</summary>
    private static bool NeedsQuotes(string value, char delimiter) =>
        value.Contains(delimiter)
        || value.Contains('"')
        || value.Contains('\r')
        || value.Contains('\n');

    private static string EscapeDelimitedValue(string value, char delimiter)
    {
        if (!NeedsQuotes(value, delimiter))
            return value;

        return $"\"{value.Replace("\"", "\"\"")}\"";
    }

    private static string DetectNewLineSequence(string text)
    {
        int carriageReturnLineFeedIndex = text.IndexOf("\r\n", StringComparison.Ordinal);
        if (carriageReturnLineFeedIndex >= 0)
            return "\r\n";

        if (text.Contains('\n'))
            return "\n";

        if (text.Contains('\r'))
            return "\r";

        return Environment.NewLine;
    }

    private static string NormalizeLineEndings(string text, string newLineSequence)
    {
        return text
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace("\r", "\n", StringComparison.Ordinal)
            .Replace("\n", newLineSequence, StringComparison.Ordinal);
    }

    private static List<string> BuildGenericColumnNames(int count)
    {
        List<string> columnNames = [];
        for (int index = 0; index < count; index++)
            columnNames.Add(GetDefaultColumnName(index));

        return columnNames;
    }

    public static string GetSpreadsheetColumnLabel(int index)
    {
        return ToSpreadsheetColumnName(index);
    }

    private static string GetDefaultColumnName(int index)
    {
        return $"Column {GetSpreadsheetColumnLabel(index)}";
    }

    private static string ToSpreadsheetColumnName(int index)
    {
        int workingIndex = index + 1;
        StringBuilder builder = new();

        while (workingIndex > 0)
        {
            workingIndex--;
            builder.Insert(0, (char)('A' + (workingIndex % 26)));
            workingIndex /= 26;
        }

        return builder.ToString();
    }

    private static string EnsureUniqueColumnName(string desiredName, IEnumerable<string> existingNames)
    {
        string baseName = string.IsNullOrWhiteSpace(desiredName) ? "Column" : desiredName.Trim();
        HashSet<string> existingNameSet = new(existingNames, StringComparer.OrdinalIgnoreCase);

        if (!existingNameSet.Contains(baseName))
            return baseName;

        int suffix = 2;
        while (existingNameSet.Contains($"{baseName} {suffix}"))
            suffix++;

        return $"{baseName} {suffix}";
    }

    private static void AddUnique(ICollection<string> names, string name)
    {
        if (!names.Contains(name, StringComparer.OrdinalIgnoreCase))
            names.Add(name);
    }

    private static XName CreateXmlName(string? rawName, string fallbackPrefix, int index)
    {
        string safeName = string.IsNullOrWhiteSpace(rawName)
            ? $"{fallbackPrefix}{index + 1}"
            : rawName.Trim();

        safeName = safeName.Replace(' ', '_');
        safeName = XmlConvert.EncodeLocalName(safeName);

        if (char.IsDigit(safeName[0]))
            safeName = $"_{safeName}";

        return XName.Get(safeName);
    }
}
