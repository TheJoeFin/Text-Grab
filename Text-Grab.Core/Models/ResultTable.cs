using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Text;
using Text_Grab.Utilities;

namespace Text_Grab.Models;

public class ResultTable
{
    public List<ResultColumn> Columns { get; set; } = [];

    public List<ResultRow> Rows { get; set; } = [];

    public RectangleF BoundingRect { get; set; } = new();

    public List<double> ColumnLines { get; set; } = [];

    public List<double> ManualColumnSeparators { get; private set; } = [];

    public List<double> ManualRowSeparators { get; private set; } = [];

    public List<double> RowLines { get; set; } = [];

    public ResultTable()
    {

    }

    private void ParseRowAndColumnLines()
    {
        // Draw Bounding Rect
        int topBound = 0;
        int bottomBound = topBound;
        int leftBound = 0;
        int rightBound = leftBound;

        if (Rows.Count >= 1)
        {
            topBound = (int)Rows[0].Top;
            bottomBound = (int)Rows[^1].Bottom;
        }

        if (Columns.Count >= 1)
        {
            leftBound = (int)Columns[0].Left;
            rightBound = (int)Columns[^1].Right;
        }

        BoundingRect = new()
        {
            Width = rightBound - leftBound + 10,
            Height = bottomBound - topBound + 10,
            X = leftBound - 5,
            Y = topBound - 5
        };

        // parse columns
        ColumnLines = [];

        for (int i = 0; i < Columns.Count - 1; i++)
        {
            double columnMid = (Columns[i].Right + Columns[i + 1].Left) / 2;
            ColumnLines.Add(columnMid);
        }


        // parse rows
        RowLines = [];

        for (int i = 0; i < Rows.Count - 1; i++)
        {
            double rowMid = (Rows[i].Bottom + Rows[i + 1].Top) / 2;
            RowLines.Add(rowMid);
        }
    }

    // New core analyzer that operates on WordBorderInfo (pure model)
    public void AnalyzeAsTable(ICollection<WordBorderInfo> wordBorders, Rectangle rectCanvasSize)
    {
        AnalyzeAsTable(wordBorders, rectCanvasSize, null, null);
    }

    /// <summary>
    /// Restricts a set of word borders to those whose center point falls within
    /// <paramref name="bounds"/>, so the table algorithm only considers words inside a
    /// user-repositioned table boundary rather than every word border in the frame.
    /// </summary>
    public static List<WordBorderInfo> FilterWordBordersWithinBounds(
        IEnumerable<WordBorderInfo> wordBorders,
        RectangleF bounds)
    {
        List<WordBorderInfo> filtered = [];

        foreach (WordBorderInfo wordBorder in wordBorders)
        {
            float centerX = wordBorder.BorderRect.X + (wordBorder.BorderRect.Width / 2f);
            float centerY = wordBorder.BorderRect.Y + (wordBorder.BorderRect.Height / 2f);

            if (bounds.Contains(centerX, centerY))
                filtered.Add(wordBorder);
        }

        return filtered;
    }

    public void AnalyzeAsTable(
        ICollection<WordBorderInfo> wordBorders,
        Rectangle rectCanvasSize,
        IReadOnlyCollection<double>? manualRowSeparators,
        IReadOnlyCollection<double>? manualColumnSeparators)
    {
        AnalyzeAsTable(wordBorders, rectCanvasSize, manualRowSeparators, manualColumnSeparators, null, null);
    }

    /// <param name="suppressedRowSeparators">Automatic row dividers the user removed; any found
    /// within <see cref="GrabFrameTableEditState.SeparatorMatchTolerance"/> of one is left out.</param>
    /// <param name="suppressedColumnSeparators">The same for column dividers.</param>
    public void AnalyzeAsTable(
        ICollection<WordBorderInfo> wordBorders,
        Rectangle rectCanvasSize,
        IReadOnlyCollection<double>? manualRowSeparators,
        IReadOnlyCollection<double>? manualColumnSeparators,
        IReadOnlyCollection<double>? suppressedRowSeparators,
        IReadOnlyCollection<double>? suppressedColumnSeparators)
    {
        if (wordBorders == null || wordBorders.Count == 0)
        {
            Rows.Clear();
            Columns.Clear();
            RowLines.Clear();
            ColumnLines.Clear();
            ManualRowSeparators = [];
            ManualColumnSeparators = [];
            return;
        }

        foreach (WordBorderInfo wb in wordBorders)
        {
            if (wb.Word is string s && s.Length > 0)
                wb.Word = s.Trim();
        }

        double medianHeight = Median(wordBorders.Select(w => (double)w.BorderRect.Height).Where(h => h > 0));
        if (double.IsNaN(medianHeight) || medianHeight <= 0) medianHeight = 20;
        double rowCenterThreshold = Math.Max(4, medianHeight * 0.75);

        double medianWidth = Median(wordBorders.Select(w => (double)w.BorderRect.Width).Where(w => w > 0));
        if (double.IsNaN(medianWidth) || medianWidth <= 0) medianWidth = 40;
        double columnCenterThreshold = Math.Max(24, medianWidth * 0.9);

        List<ResultRow> resultRows = BuildRowsByCenterClustering(wordBorders, rowCenterThreshold, medianHeight);
        List<ResultColumn> resultColumns = BuildColumnsByCenterClustering(wordBorders, columnCenterThreshold);

        Rows.Clear();
        Rows.AddRange(resultRows);
        Columns.Clear();
        Columns.AddRange(resultColumns);
        ParseRowAndColumnLines();
        RowLines = RemoveSuppressedSeparators(RowLines, suppressedRowSeparators);
        ColumnLines = RemoveSuppressedSeparators(ColumnLines, suppressedColumnSeparators);
        ApplyManualSeparators(manualRowSeparators, manualColumnSeparators);
        AssignWordBordersToFinalGrid(wordBorders);
    }

    private static List<double> RemoveSuppressedSeparators(List<double> separators, IReadOnlyCollection<double>? suppressedSeparators)
    {
        if (suppressedSeparators is null || suppressedSeparators.Count == 0)
            return separators;

        return [.. separators.Where(position => !suppressedSeparators.Any(removed =>
            Math.Abs(removed - position) <= GrabFrameTableEditState.SeparatorMatchTolerance))];
    }

    private static List<ResultRow> BuildRowsByCenterClustering(ICollection<WordBorderInfo> wordBorders, double centerThreshold, double medianHeight)
    {
        List<WordBorderInfo> ordered = [.. wordBorders
            .OrderBy(w => w.BorderRect.Top + (w.BorderRect.Height / 2.0))
            .ThenBy(w => w.BorderRect.Left)];

        List<(double Top, double Bottom, List<WordBorderInfo> Words)> clusters = [];

        foreach (WordBorderInfo? wb in ordered)
        {
            double centerY = wb.BorderRect.Top + (wb.BorderRect.Height / 2.0);

            if (clusters.Count == 0)
            {
                clusters.Add((wb.BorderRect.Top, wb.BorderRect.Bottom, new List<WordBorderInfo> { wb }));
                continue;
            }

            (double Top, double Bottom, List<WordBorderInfo> Words) = clusters[^1];
            double lastCenter = (Top + Bottom) / 2.0;

            if (Math.Abs(centerY - lastCenter) <= centerThreshold)
            {
                Words.Add(wb);
                double newTop = Math.Min(Top, wb.BorderRect.Top);
                double newBottom = Math.Max(Bottom, wb.BorderRect.Bottom);
                clusters[^1] = (newTop, newBottom, Words);
            }
            else
            {
                clusters.Add((wb.BorderRect.Top, wb.BorderRect.Bottom, new List<WordBorderInfo> { wb }));
            }
        }

        double mergeThreshold = Math.Max(centerThreshold * 1.5, medianHeight);
        int idx = 0;
        while (idx < clusters.Count - 1)
        {
            (double Top, double Bottom, List<WordBorderInfo> Words) = clusters[idx];
            (double Top, double Bottom, List<WordBorderInfo> Words) nxt = clusters[idx + 1];
            double curCenter = (Top + Bottom) / 2.0;
            double nxtCenter = (nxt.Top + nxt.Bottom) / 2.0;
            double gap = Math.Abs(nxtCenter - curCenter);

            if (Words.Count <= 1 && gap <= mergeThreshold)
            {
                nxt.Words.InsertRange(0, Words);
                double newTop = Math.Min(Top, nxt.Top);
                double newBottom = Math.Max(Bottom, nxt.Bottom);
                clusters[idx + 1] = (newTop, newBottom, nxt.Words);
                clusters.RemoveAt(idx);
                continue;
            }
            idx++;
        }

        idx = 1;
        while (idx < clusters.Count)
        {
            (double Top, double Bottom, List<WordBorderInfo> Words) = clusters[idx - 1];
            (double Top, double Bottom, List<WordBorderInfo> Words) cur = clusters[idx];
            double prevCenter = (Top + Bottom) / 2.0;
            double curCenter2 = (cur.Top + cur.Bottom) / 2.0;
            double gap = Math.Abs(curCenter2 - prevCenter);
            if (cur.Words.Count <= 1 && gap <= mergeThreshold)
            {
                Words.AddRange(cur.Words);
                double newTop = Math.Min(cur.Top, Top);
                double newBottom = Math.Max(cur.Bottom, Bottom);
                clusters[idx - 1] = (newTop, newBottom, Words);
                clusters.RemoveAt(idx);
                continue;
            }
            idx++;
        }

        // Convert clusters to ResultRow with sequential IDs
        List<ResultRow> rows = [];
        for (int i = 0; i < clusters.Count; i++)
        {
            (double Top, double Bottom, List<WordBorderInfo> Words) = clusters[i];
            rows.Add(new ResultRow
            {
                ID = i,
                Top = Top,
                Bottom = Bottom,
                Height = Bottom - Top
            });
        }

        return rows;
    }

    // Overload for WordBorderInfo
    private static List<ResultColumn> BuildColumnsByCenterClustering(ICollection<WordBorderInfo> wordBorders, double centerThreshold)
    {
        List<WordBorderInfo> ordered = [.. wordBorders
            .OrderBy(w => w.BorderRect.Left + (w.BorderRect.Width / 2.0))
            .ThenBy(w => w.BorderRect.Top)];

        List<(double Left, double Right, List<WordBorderInfo> Words)> clusters = [];

        foreach (WordBorderInfo? wb in ordered)
        {
            double centerX = wb.BorderRect.Left + (wb.BorderRect.Width / 2.0);

            if (clusters.Count == 0)
            {
                clusters.Add((wb.BorderRect.Left, wb.BorderRect.Right, new List<WordBorderInfo> { wb }));
                continue;
            }

            (double Left, double Right, List<WordBorderInfo> Words) = clusters[^1];
            double lastCenter = (Left + Right) / 2.0;

            if (Math.Abs(centerX - lastCenter) <= centerThreshold)
            {
                Words.Add(wb);
                double newLeft = Math.Min(Left, wb.BorderRect.Left);
                double newRight = Math.Max(Right, wb.BorderRect.Right);
                clusters[^1] = (newLeft, newRight, Words);
            }
            else
            {
                clusters.Add((wb.BorderRect.Left, wb.BorderRect.Right, new List<WordBorderInfo> { wb }));
            }
        }

        double avgWidth = clusters.Select(c => c.Right - c.Left).DefaultIfEmpty(0).Average();
        int ci = 0;
        while (ci < clusters.Count - 1)
        {
            (double Left, double Right, List<WordBorderInfo> Words) = clusters[ci];
            (double Left, double Right, List<WordBorderInfo> Words) nxt = clusters[ci + 1];
            double curWidth = Right - Left;
            double gap = nxt.Left - Right;
            if ((Words.Count <= 1 && curWidth < avgWidth * 0.4) || gap < Math.Max(6, centerThreshold * 0.25))
            {
                double newLeft = Math.Min(Left, nxt.Left);
                double newRight = Math.Max(Right, nxt.Right);
                nxt.Words.InsertRange(0, Words);
                clusters[ci + 1] = (newLeft, newRight, nxt.Words);
                clusters.RemoveAt(ci);
                continue;
            }
            ci++;
        }

        List<ResultColumn> cols = [];
        for (int i = 0; i < clusters.Count; i++)
        {
            (double Left, double Right, List<WordBorderInfo> Words) = clusters[i];
            cols.Add(new ResultColumn
            {
                ID = i,
                Left = Left,
                Right = Right,
                Width = Right - Left
            });
        }

        return cols;
    }

    private static double Median(IEnumerable<double> source)
    {
        if (source == null) return double.NaN;
        List<double> list = [.. source.Where(d => !double.IsNaN(d) && !double.IsInfinity(d)).OrderBy(d => d)];
        if (list.Count == 0) return double.NaN;
        int mid = list.Count / 2;
        if (list.Count % 2 == 0)
            return (list[mid - 1] + list[mid]) / 2.0;
        return list[mid];
    }

    // Build text from model-only borders
    public static void GetTextFromTabledWordBorders(StringBuilder stringBuilder, List<WordBorderInfo> wordBorders, bool isSpaceJoining)
    {
        List<(int RowId, string Line)> lines = BuildTabledLines(wordBorders);
        for (int i = 0; i < lines.Count; i++)
        {
            if (i > 0)
                stringBuilder.Append(Environment.NewLine);

            // A merged cell can hold a line break, and any cell can start with a quote mark; quote
            // those so they read back as they are.
            stringBuilder.Append(TableTextBuilder.QuoteFieldsIfNeeded(lines[i].Line));
        }
    }

    /// <summary>
    /// The cells of each row <see cref="GetTextFromTabledWordBorders"/> writes, unquoted, keyed by
    /// the row's <see cref="WordBorderInfo.ResultRowID"/>: cell <c>i</c> holds column <c>i</c>'s
    /// text. A row ends at its last column with text; a row with no words is left out.
    /// </summary>
    public static SortedDictionary<int, List<string>> GetCellsFromTabledWordBorders(List<WordBorderInfo> wordBorders)
    {
        SortedDictionary<int, List<string>> rows = [];
        foreach ((int rowId, string line) in BuildTabledLines(wordBorders))
            rows[rowId] = [.. line.Split('\t')];

        return rows;
    }

    /// <summary>Each row of the table as one tab-separated line, unquoted, with its row's ID.</summary>
    private static List<(int RowId, string Line)> BuildTabledLines(List<WordBorderInfo> wordBorders)
    {
        List<(int RowId, string Line)> lines = [];

        // Work on a local copy to avoid mutating caller's list
        List<WordBorderInfo> selectedBorders = [.. wordBorders];

        // Sort using a custom comparer to handle vertically stacked header text
        double leftTieThreshold = 12; // pixels considered aligned vertically
        selectedBorders.Sort((a, b) =>
        {
            int rowCmp = a.ResultRowID.CompareTo(b.ResultRowID);
            if (rowCmp != 0) return rowCmp;
            int colCmp = a.ResultColumnID.CompareTo(b.ResultColumnID);
            if (colCmp != 0) return colCmp;

            double leftDiff = Math.Abs(a.BorderRect.Left - b.BorderRect.Left);
            if (leftDiff <= leftTieThreshold)
            {
                int topCmp = a.BorderRect.Top.CompareTo(b.BorderRect.Top);
                if (topCmp != 0) return topCmp;
                return a.BorderRect.Left.CompareTo(b.BorderRect.Left);
            }
            int leftCmp = a.BorderRect.Left.CompareTo(b.BorderRect.Left);
            if (leftCmp != 0) return leftCmp;
            return a.BorderRect.Top.CompareTo(b.BorderRect.Top);
        });

        // Precompute rows that contain footnote tokens like (1)
        HashSet<int> rowsWithFootnote = [];
        for (int i = 0; i < selectedBorders.Count; i++)
        {
            WordBorderInfo wb = selectedBorders[i];
            if (!rowsWithFootnote.Contains(wb.ResultRowID) && IsFootnoteToken(wb.Word))
                rowsWithFootnote.Add(wb.ResultRowID);
        }

        // Heuristic: detect the percent column using a single pass
        Dictionary<int, int> percentCounts = [];
        for (int i = 0; i < selectedBorders.Count; i++)
        {
            WordBorderInfo w = selectedBorders[i];
            string s = w.Word;
            if (s.Length == 0) continue;
            bool hasPercent = s.Contains('%') || s.Trim() == "%" || s.EndsWith("1%", StringComparison.Ordinal);
            if (hasPercent)
            {
                percentCounts.TryGetValue(w.ResultColumnID, out int cur);
                percentCounts[w.ResultColumnID] = cur + 1;
            }
        }
        int percentColumnId = -1;
        if (percentCounts.Count > 0)
        {
            int bestCol = -1;
            int bestCount = -1;
            foreach (KeyValuePair<int, int> kvp in percentCounts)
            {
                if (kvp.Value > bestCount || (kvp.Value == bestCount && kvp.Key < bestCol))
                {
                    bestCol = kvp.Key;
                    bestCount = kvp.Value;
                }
            }
            percentColumnId = bestCol;
        }

        // Build line-by-line using precise control over spaces/tabs
        StringBuilder lineSb = new();
        bool firstLineStarted = false;
        int lastLineNum = 0;
        int lastColumnNum = 0;
        WordBorderInfo? prevBorderOnLine = null;

        for (int i = 0; i < selectedBorders.Count; i++)
        {
            WordBorderInfo border = selectedBorders[i];

            if (!firstLineStarted)
            {
                lastLineNum = border.ResultRowID;
                lastColumnNum = 0;
                prevBorderOnLine = null;
                lineSb.Clear();
                firstLineStarted = true;
            }

            if (border.ResultRowID != lastLineNum)
            {
                // flush previous line
                lines.Add((lastLineNum, lineSb.ToString()));

                // reset for new line
                lineSb.Clear();
                lastLineNum = border.ResultRowID;
                lastColumnNum = 0;
                prevBorderOnLine = null;
            }

            if (border.ResultColumnID != lastColumnNum)
            {
                int numberOfOffColumns = border.ResultColumnID - lastColumnNum;
                if (numberOfOffColumns < 0)
                    lastColumnNum = 0;

                numberOfOffColumns = border.ResultColumnID - lastColumnNum;

                if (numberOfOffColumns > 0)
                {
                    for (int t = 0; t < numberOfOffColumns; t++)
                        lineSb.Append('\t');
                }
            }
            lastColumnNum = border.ResultColumnID;

            // Merge a standalone '%' with the previous token when visually adjacent in the same cell
            if (lineSb.Length > 0 && prevBorderOnLine is not null
                && prevBorderOnLine.ResultColumnID == border.ResultColumnID
                && prevBorderOnLine.ResultRowID == border.ResultRowID)
            {
                double visualGap = border.BorderRect.Left - prevBorderOnLine.BorderRect.Right;
                double tolerance = Math.Max(3, Math.Min(prevBorderOnLine.BorderRect.Height, border.BorderRect.Height) * 0.25);

                // Case 1: current is just "%"
                if (border.Word == "%")
                {
                    if (visualGap <= tolerance)
                    {
                        // append directly without a space
                        lineSb.Append('%');
                        prevBorderOnLine = border;
                        continue;
                    }
                }

                // Case 2: current is "1%" artifact immediately after a number
                if (border.Word == "1%" && visualGap <= tolerance)
                {
                    char lastCh = lineSb.Length > 0 ? lineSb[^1] : '\0';
                    if (char.IsDigit(lastCh))
                    {
                        lineSb.Append('%');
                        prevBorderOnLine = border;
                        continue;
                    }
                }
            }

            // Normalize token
            string wordToAdd = border.Word;
            if (wordToAdd.Length > 0)
                wordToAdd = wordToAdd.Replace("\\u0026", "&", StringComparison.Ordinal);

            // Normalize: if token looks like "digits  %" collapse to "digits%" unless row has a footnote
            if (wordToAdd.Contains('%'))
            {
                bool rowHasFootnote = rowsWithFootnote.Contains(border.ResultRowID);
                if (!rowHasFootnote)
                {
                    int pct = wordToAdd.LastIndexOf('%');
                    if (pct > 0)
                    {
                        int idx2 = pct - 1;
                        while (idx2 >= 0 && wordToAdd[idx2] == ' ') idx2--;
                        if (idx2 >= 0 && char.IsDigit(wordToAdd[idx2]))
                        {
                            int start = idx2 + 1;
                            int len = pct - start;
                            if (len > 0)
                                wordToAdd = wordToAdd.Remove(start, len);
                        }
                    }
                }
            }

            // Add a space between tokens in the same cell (not around tabs)
            bool sameCellAsPrev = prevBorderOnLine is not null
                && prevBorderOnLine.ResultColumnID == border.ResultColumnID
                && prevBorderOnLine.ResultRowID == border.ResultRowID;
            if (sameCellAsPrev)
            {
                if (lineSb.Length > 0)
                {
                    char lastCh = lineSb[^1];
                    if (lastCh is not '\t' and not '\n' and not '\r')
                    {
                        // glue % tokens to previous number
                        if (!(wordToAdd.Length == 1 && wordToAdd[0] == '%' && (char.IsDigit(lastCh) || lastCh == ')')))
                            lineSb.Append(' ');
                    }
                }
            }

            // Append token text
            lineSb.Append(wordToAdd);
            prevBorderOnLine = border;

            // If this is the percent column and we just added a numeric-only token without a following percent in the same cell, append '%'
            if (border.ResultColumnID == percentColumnId && LooksLikePlainNumber(wordToAdd))
            {
                bool nextHasPercent = false;
                for (int j = i + 1; j < selectedBorders.Count; j++)
                {
                    WordBorderInfo nb = selectedBorders[j];
                    if (nb.ResultRowID != border.ResultRowID) break; // next row
                    if (nb.ResultColumnID != border.ResultColumnID) break; // next column in this row
                    string nxtWord = nb.Word;
                    if (nxtWord.IndexOf('%') >= 0 || nxtWord.Trim() == "%")
                    {
                        nextHasPercent = true;
                        break;
                    }
                }

                if (!nextHasPercent)
                    lineSb.Append('%');
            }
        }

        if (firstLineStarted)
            lines.Add((lastLineNum, lineSb.ToString()));

        return lines;
    }

    private static bool IsFootnoteToken(string? token)
    {
        if (string.IsNullOrWhiteSpace(token)) return false;
        token = token.Trim();
        if (token.Length >= 3 && token[0] == '(' && token[^1] == ')')
        {
            for (int i = 1; i < token.Length - 1; i++)
            {
                if (!char.IsDigit(token[i])) return false;
            }
            return true;
        }
        return false;
    }

    private static bool LooksLikePlainNumber(string token)
    {
        if (string.IsNullOrWhiteSpace(token)) return false;
        string t = token.Trim();
        if (t.Contains('%')) return false;
        if (t.Contains('/')) return false; // N/A or dates
        if (t.Contains('$')) return false;
        if (t.Contains("N/A", StringComparison.OrdinalIgnoreCase)) return false;
        // remove commas
        t = t.Replace(",", "");
        // strip parentheses only if it's a negative number (e.g., "(-123)")
        if (t.StartsWith('(') && t.EndsWith(')') && t.Length > 3 && t[1] == '-')
            t = t[2..^1]; // remove '(' and ')' and leading '-'
        return t.All(ch => char.IsDigit(ch));
    }

    // Overload for WordBorderInfo
    private void AssignWordBordersToFinalGrid(ICollection<WordBorderInfo> wordBorders)
    {
        if (Rows.Count == 0 && Columns.Count == 0)
            return;

        foreach (WordBorderInfo wb in wordBorders)
        {
            double centerX = wb.BorderRect.Left + (wb.BorderRect.Width / 2.0);
            double centerY = wb.BorderRect.Top + (wb.BorderRect.Height / 2.0);
            wb.ResultRowID = CountSeparatorsBefore(RowLines, centerY);
            wb.ResultColumnID = CountSeparatorsBefore(ColumnLines, centerX);
        }
    }

    private void ApplyManualSeparators(
        IReadOnlyCollection<double>? manualRowSeparators,
        IReadOnlyCollection<double>? manualColumnSeparators)
    {
        ManualRowSeparators = SanitizeManualSeparators(
            manualRowSeparators,
            RowLines,
            BoundingRect.Top,
            BoundingRect.Bottom);
        ManualColumnSeparators = SanitizeManualSeparators(
            manualColumnSeparators,
            ColumnLines,
            BoundingRect.Left,
            BoundingRect.Right);

        RowLines = MergeSeparatorLines(RowLines, ManualRowSeparators);
        ColumnLines = MergeSeparatorLines(ColumnLines, ManualColumnSeparators);
    }

    private static int CountSeparatorsBefore(IEnumerable<double> separators, double coordinate)
    {
        int count = 0;

        foreach (double separator in separators)
        {
            if (coordinate > separator)
                count++;
        }

        return count;
    }

    private static List<double> MergeSeparatorLines(IEnumerable<double> automaticSeparators, IEnumerable<double> manualSeparators)
    {
        return [.. automaticSeparators
            .Concat(manualSeparators)
            .Where(double.IsFinite)
            .Distinct()
            .OrderBy(position => position)];
    }

    private static List<double> SanitizeManualSeparators(
        IEnumerable<double>? manualSeparators,
        IEnumerable<double> automaticSeparators,
        double minimumPosition,
        double maximumPosition)
    {
        if (manualSeparators is null)
            return [];

        List<double> appliedSeparators = [];
        List<double> existingSeparators = MergeSeparatorLines(automaticSeparators, []);

        foreach (double manualSeparator in manualSeparators
            .Where(double.IsFinite)
            .OrderBy(position => position))
        {
            if (!GrabFrameTableEditState.TryNormalizeSeparatorPosition(
                manualSeparator,
                minimumPosition + GrabFrameTableEditState.MinimumSeparatorGap,
                maximumPosition - GrabFrameTableEditState.MinimumSeparatorGap,
                existingSeparators,
                GrabFrameTableEditState.MinimumSeparatorGap,
                out double normalizedSeparator))
            {
                continue;
            }

            appliedSeparators.Add(normalizedSeparator);
            existingSeparators.Add(normalizedSeparator);
            existingSeparators.Sort();
        }

        return appliedSeparators;
    }
}


public class ResultColumn
{
    public double Width { get; set; } = 0;

    public double Left { get; set; } = 0;

    public double Right { get; set; } = 0;

    public int ID { get; set; } = 0;
}

public class ResultRow
{
    public double Height { get; set; } = 0;

    public double Top { get; set; } = 0;

    public double Bottom { get; set; } = 0;

    public int ID { get; set; } = 0;
}

public class ResultTableCell
{
    public int ResultRowID { get; set; } = 0;
    public int ResultColumnID { get; set; } = 0;

    public string ResultText { get; set; } = "";
}
