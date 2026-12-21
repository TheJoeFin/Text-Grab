using System;
using System.Collections.Generic;
using System.Linq;

namespace Text_Grab.Models;

/// <summary>
/// The rows a Grab Frame is showing live in a spreadsheet it is linked to. Each update replaces the
/// last one where it is, until the block is committed by a grab; the next update then starts a new
/// block below. A block the user has since changed (edited, moved, undone) counts as theirs and is
/// left alone.
/// </summary>
public sealed class SpreadsheetLiveBlock
{
    private IReadOnlyList<string[]> shownRows = [];
    private int startRow;
    private string? shownText;
    private bool isCommitted;

    /// <summary>
    /// Whether <paramref name="text"/> is what the block last showed, committed or not, so writing it
    /// again would only repeat it.
    /// </summary>
    public bool IsShowing(string text) => string.Equals(shownText, text, StringComparison.Ordinal);

    /// <summary>Whether there are uncommitted rows that <see cref="Clear"/> would look for.</summary>
    public bool HasLiveRows => !isCommitted && shownRows.Count > 0;

    /// <summary>
    /// Takes over rows already in the document that the frame put there another way: as text, before
    /// the window switched to its spreadsheet. The last rows that read as <paramref name="text"/>
    /// become the block.
    /// </summary>
    public bool TryAdopt(EditTextTableDocument document, string text)
    {
        ArgumentNullException.ThrowIfNull(document);

        List<string[]> rows = EditTextTableDocument.ParseTabSeparatedRows(text);
        if (rows.Count == 0 || rows.All(row => row.All(string.IsNullOrEmpty)))
            return false;

        document.EnsureMinimumSize();
        for (int row = document.Rows.Count - rows.Count; row >= 0; row--)
        {
            if (!HoldsRowsAt(document, rows, row))
                continue;

            shownRows = rows;
            startRow = row;
            shownText = text;
            isCommitted = false;
            return true;
        }

        return false;
    }

    /// <summary>Shows <paramref name="text"/> (tab-separated rows) in place of what the block showed.</summary>
    public void Write(EditTextTableDocument document, string text)
    {
        ArgumentNullException.ThrowIfNull(document);
        document.EnsureMinimumSize();

        List<string[]> rows = EditTextTableDocument.ParseTabSeparatedRows(text);
        int replacedRowCount = Clear(document) ? shownRows.Count : 0;
        if (replacedRowCount == 0)
            startRow = document.GetFirstFullyEmptyRowIndex();

        // Rows added under the block since push down rather than being written over.
        int addedRowCount = rows.Count - replacedRowCount;
        int blockEnd = startRow + replacedRowCount;
        if (replacedRowCount > 0 && addedRowCount > 0 && document.GetFirstFullyEmptyRowIndex() > blockEnd)
        {
            for (int row = 0; row < addedRowCount; row++)
                document.InsertRow(blockEnd);
        }

        document.WriteGrid(rows, startRow, 0);
        shownRows = rows;
        shownText = text;
        isCommitted = false;
    }

    /// <summary>
    /// Empties the block's cells. Returns false, changing nothing, when it has none or they no longer
    /// hold what it showed.
    /// </summary>
    public bool Clear(EditTextTableDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        document.EnsureMinimumSize();

        if (!HasLiveRows || !HoldsRowsAt(document, shownRows, startRow))
            return false;

        for (int row = 0; row < shownRows.Count; row++)
        {
            for (int column = 0; column < shownRows[row].Length; column++)
                document.Rows[startRow + row][column] = string.Empty;
        }

        return true;
    }

    /// <summary>Leaves the shown rows in the document for good.</summary>
    public void Commit() => isCommitted = true;

    /// <summary>Forgets the block without touching the document.</summary>
    public void Reset()
    {
        shownRows = [];
        shownText = null;
        isCommitted = false;
    }

    private static bool HoldsRowsAt(EditTextTableDocument document, IReadOnlyList<string[]> rows, int firstRow)
    {
        if (firstRow < 0 || firstRow + rows.Count > document.Rows.Count)
            return false;

        for (int row = 0; row < rows.Count; row++)
        {
            List<string> documentRow = document.Rows[firstRow + row];
            for (int column = 0; column < rows[row].Length; column++)
            {
                string cell = column < documentRow.Count ? documentRow[column] ?? string.Empty : string.Empty;
                if (NormalizeLineBreaks(cell) != NormalizeLineBreaks(rows[row][column]))
                    return false;
            }
        }

        return true;
    }

    private static string NormalizeLineBreaks(string cell) => cell.Replace("\r\n", "\n", StringComparison.Ordinal);
}
