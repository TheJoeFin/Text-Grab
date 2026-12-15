using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using Text_Grab.Models;

namespace Text_Grab.Utilities;

/// <summary>
/// Finds a table's grid in positioned words, optionally helped by the lines drawn on the page.
/// <para>
/// With drawn lines (a PDF's vector cell borders) the grid is read straight from them. Without
/// them it is worked out from the text: columns from white-space gutters, rows from vertical gaps,
/// keeping a cell whose text wraps onto several lines as one row.
/// </para>
/// Every threshold is relative to the median word height, so the result does not depend on the
/// display scale the coordinates were taken at.
/// </summary>
public static class TableGridDetector
{
    private const double DefaultWordHeight = 10;

    public static TableGridLayout? Detect(
        IEnumerable<WordBorderInfo> words,
        IEnumerable<TableRulingLine>? rulingLines,
        TableGridDetectionMode mode = TableGridDetectionMode.Auto)
    {
        List<WordBorderInfo> usableWords = [.. words.Where(IsUsableWord)];
        List<TableRulingLine> lines = rulingLines is null ? [] : [.. rulingLines.Where(line => line.Length > 0)];

        if (usableWords.Count == 0)
            return null;

        double wordHeight = GetMedianWordHeight(usableWords);
        bool useRulingLines = mode != TableGridDetectionMode.TextAlignment;

        if (useRulingLines
            && TryDetectFromRulingLines(usableWords, lines, wordHeight) is TableGridLayout latticeLayout)
        {
            return latticeLayout;
        }

        return DetectFromTextAlignment(
            usableWords,
            useRulingLines ? lines : [],
            wordHeight,
            rulingLinesUnavailable: mode == TableGridDetectionMode.RulingLines);
    }

    /// <summary>
    /// The grid formed by drawn lines: the connected set of horizontal and vertical lines that
    /// holds the most words, when it has at least two cells. Null when there is no such grid.
    /// </summary>
    public static TableGridLayout? TryDetectFromRulingLines(
        IReadOnlyList<WordBorderInfo> words,
        IReadOnlyCollection<TableRulingLine> rulingLines,
        double wordHeight)
    {
        double snap = Math.Max(1.5, wordHeight * 0.2);
        double joinGap = Math.Max(2, wordHeight * 0.5);
        double minimumLength = Math.Max(4, wordHeight * 0.8);

        List<TableRulingLine> horizontals = [.. MergeCollinear(rulingLines.Where(line => line.IsHorizontal), snap, joinGap)
            .Where(line => line.Length >= minimumLength)];
        List<TableRulingLine> verticals = [.. MergeCollinear(rulingLines.Where(line => !line.IsHorizontal), snap, joinGap)
            .Where(line => line.Length >= minimumLength)];

        if (horizontals.Count < 2 || verticals.Count < 2)
            return null;

        // Connected components of lines that touch.
        int[] parent = [.. Enumerable.Range(0, horizontals.Count + verticals.Count)];
        for (int h = 0; h < horizontals.Count; h++)
        {
            for (int v = 0; v < verticals.Count; v++)
            {
                if (Touches(horizontals[h], verticals[v], snap))
                    Union(parent, h, horizontals.Count + v);
            }
        }

        TableGridLayout? bestLayout = null;
        int bestWordCount = 0;
        double bestArea = 0;

        foreach (IGrouping<int, int> component in Enumerable.Range(0, parent.Length).GroupBy(index => Find(parent, index)))
        {
            List<TableRulingLine> componentHorizontals = [.. component.Where(index => index < horizontals.Count).Select(index => horizontals[index])];
            List<TableRulingLine> componentVerticals = [.. component.Where(index => index >= horizontals.Count).Select(index => verticals[index - horizontals.Count])];

            if (BuildLatticeLayout(componentHorizontals, componentVerticals, snap) is not TableGridLayout layout)
                continue;

            int wordCount = words.Count(word => layout.LocateCell(CenterX(word), CenterY(word)) is not null);
            double area = layout.Bounds.Width * layout.Bounds.Height;

            if (wordCount > bestWordCount || (wordCount == bestWordCount && wordCount > 0 && area > bestArea))
            {
                bestLayout = layout;
                bestWordCount = wordCount;
                bestArea = area;
            }
        }

        return bestWordCount > 0 ? bestLayout : null;
    }

    /// <summary>
    /// The grid read from the text alone, or with rows taken from full-width horizontal rules
    /// when the page draws one between every row.
    /// </summary>
    public static TableGridLayout DetectFromTextAlignment(
        IReadOnlyList<WordBorderInfo> words,
        IReadOnlyCollection<TableRulingLine> rulingLines,
        double wordHeight,
        bool rulingLinesUnavailable = false)
    {
        RectangleF wordBounds = GetBounds(words);
        float padding = (float)Math.Max(2, wordHeight * 0.3);
        RectangleF bounds = RectangleF.FromLTRB(
            wordBounds.Left - padding,
            wordBounds.Top - padding,
            wordBounds.Right + padding,
            wordBounds.Bottom + padding);

        List<double> columnSeparators = DetectColumnSeparators(words, wordHeight);
        List<double>? ruledRowSeparators = TryGetRowSeparatorsFromHorizontalRules(words, rulingLines, wordBounds, wordHeight);
        List<double> rowSeparators = ruledRowSeparators ?? DetectRowSeparators(words, columnSeparators, wordHeight);

        return new TableGridLayout
        {
            Bounds = bounds,
            RowSeparators = rowSeparators,
            ColumnSeparators = columnSeparators,
            RowSource = ruledRowSeparators is null ? TableGridSource.TextAlignment : TableGridSource.RulingLines,
            ColumnSource = TableGridSource.TextAlignment,
            RulingLinesUnavailable = rulingLinesUnavailable,
        };
    }

    /// <summary>
    /// Column separators from white-space gutters. Each text line is cut into segments at gaps
    /// much wider than a space; segments are clustered by horizontal overlap, narrowest first, so
    /// real columns form before wide text (a title, a header spanning two columns) is looked at.
    /// A segment that spans two clusters bridges them; clusters bridged by many lines are one
    /// column after all, clusters bridged by one or two (a title) stay apart.
    /// </summary>
    public static List<double> DetectColumnSeparators(IReadOnlyList<WordBorderInfo> words, double wordHeight)
    {
        List<List<WordBorderInfo>> lines = TableCellTextBuilder.GroupIntoLines(words, word => word.BorderRect);
        double spaceWidth = GetMedianSpaceWidth(lines, wordHeight);
        double segmentGap = Math.Max(0.8 * wordHeight, 2.5 * spaceWidth);

        List<(int Line, double Left, double Right)> segments = [];
        for (int lineIndex = 0; lineIndex < lines.Count; lineIndex++)
        {
            List<WordBorderInfo> line = lines[lineIndex];
            double left = line[0].BorderRect.Left;
            double right = line[0].BorderRect.Right;

            for (int i = 1; i < line.Count; i++)
            {
                RectangleF rect = line[i].BorderRect;
                if (rect.Left - right > segmentGap)
                {
                    segments.Add((lineIndex, left, right));
                    left = rect.Left;
                }

                right = Math.Max(right, rect.Right);
            }

            segments.Add((lineIndex, left, right));
        }

        List<(double Left, double Right)> clusters = [];
        foreach ((int _, double left, double right) in segments.OrderBy(segment => segment.Right - segment.Left))
        {
            List<int> overlapping = [.. Enumerable.Range(0, clusters.Count).Where(index => Overlaps(left, right, clusters[index].Left, clusters[index].Right))];

            if (overlapping.Count == 0)
                clusters.Add((left, right));
            else if (overlapping.Count == 1)
                clusters[overlapping[0]] = (Math.Min(left, clusters[overlapping[0]].Left), Math.Max(right, clusters[overlapping[0]].Right));
            // More than one: the segment bridges columns; judged below.
        }

        clusters = MergeOverlappingIntervals(clusters);

        // Merge neighbors that many lines bridge: a column whose text was split at wide spaces.
        bool merged = true;
        while (merged && clusters.Count > 1)
        {
            merged = false;
            for (int i = 0; i < clusters.Count - 1; i++)
            {
                (double leftA, double rightA) = clusters[i];
                (double leftB, double rightB) = clusters[i + 1];

                HashSet<int> bridgingLines = [.. segments
                    .Where(segment => Overlaps(segment.Left, segment.Right, leftA, rightA) && Overlaps(segment.Left, segment.Right, leftB, rightB))
                    .Select(segment => segment.Line)];
                HashSet<int> touchingLines = [.. segments
                    .Where(segment => Overlaps(segment.Left, segment.Right, leftA, rightA) || Overlaps(segment.Left, segment.Right, leftB, rightB))
                    .Select(segment => segment.Line)];

                if (bridgingLines.Count >= 2 && bridgingLines.Count >= touchingLines.Count * 0.25)
                {
                    clusters[i] = (leftA, Math.Max(rightA, rightB));
                    clusters.RemoveAt(i + 1);
                    merged = true;
                    break;
                }
            }
        }

        // Drop a lone stray (a page number, a short footer) that forms a "column" of its own.
        if (lines.Count >= 8 && clusters.Count > 1)
        {
            clusters.RemoveAll(cluster =>
            {
                List<(int Line, double Left, double Right)> supporting = [.. segments.Where(segment => Overlaps(segment.Left, segment.Right, cluster.Left, cluster.Right))];
                return supporting.Count == 1 && segments.Count(segment => segment.Line == supporting[0].Line) == 1;
            });
        }

        List<double> separators = [];
        for (int i = 0; i < clusters.Count - 1; i++)
            separators.Add((clusters[i].Right + clusters[i + 1].Left) / 2);

        return separators;
    }

    /// <summary>
    /// Row separators from vertical gaps. Words that overlap vertically form a band; a cell whose
    /// text wraps keeps its band whole when a neighbor's text spans the gap. A band with no text in
    /// the anchor (first well-filled) column, sitting a line-spacing below the band above, continues
    /// the row above instead of starting one.
    /// </summary>
    public static List<double> DetectRowSeparators(
        IReadOnlyList<WordBorderInfo> words,
        IReadOnlyList<double> columnSeparators,
        double wordHeight)
    {
        List<(double Top, double Bottom, HashSet<int> Columns)> bands = [];

        foreach (WordBorderInfo word in words.OrderBy(word => word.BorderRect.Top))
        {
            RectangleF rect = word.BorderRect;
            int column = CountBefore(columnSeparators, CenterX(word));

            if (bands.Count > 0 && rect.Top <= bands[^1].Bottom)
            {
                (double top, double bottom, HashSet<int> columns) = bands[^1];
                columns.Add(column);
                bands[^1] = (top, Math.Max(bottom, rect.Bottom), columns);
                continue;
            }

            bands.Add((rect.Top, rect.Bottom, [column]));
        }

        if (bands.Count <= 1)
            return [];

        int columnCount = columnSeparators.Count + 1;
        int[] bandCountPerColumn = new int[columnCount];
        foreach ((double _, double _, HashSet<int> columns) in bands)
        {
            foreach (int column in columns)
                bandCountPerColumn[column]++;
        }

        int anchorColumn = Enumerable.Range(0, columnCount)
            .FirstOrDefault(column => bandCountPerColumn[column] >= bands.Count * 0.3, -1);
        if (anchorColumn < 0)
            anchorColumn = Array.IndexOf(bandCountPerColumn, bandCountPerColumn.Max());

        double minimumGap = Enumerable.Range(1, bands.Count - 1)
            .Select(index => bands[index].Top - bands[index - 1].Bottom)
            .Where(gap => gap > 0)
            .DefaultIfEmpty(0)
            .Min();
        double continuationGap = Math.Min(minimumGap * 1.5, wordHeight * 0.6);

        List<(double Top, double Bottom)> rows = [(bands[0].Top, bands[0].Bottom)];
        for (int i = 1; i < bands.Count; i++)
        {
            double gap = bands[i].Top - bands[i - 1].Bottom;
            bool continuesRowAbove = !bands[i].Columns.Contains(anchorColumn)
                && minimumGap > 0
                && gap <= continuationGap;

            if (continuesRowAbove)
                rows[^1] = (rows[^1].Top, Math.Max(rows[^1].Bottom, bands[i].Bottom));
            else
                rows.Add((bands[i].Top, bands[i].Bottom));
        }

        List<double> separators = [];
        for (int i = 0; i < rows.Count - 1; i++)
            separators.Add((rows[i].Bottom + rows[i + 1].Top) / 2);

        return separators;
    }

    /// <summary>
    /// Merges lines that lie on the same position and touch or nearly touch end to end.
    /// </summary>
    public static List<TableRulingLine> MergeCollinear(IEnumerable<TableRulingLine> lines, double snap, double joinGap)
    {
        List<TableRulingLine> ordered = [.. lines.OrderBy(line => line.Position).ThenBy(line => line.Start)];
        List<List<TableRulingLine>> positionGroups = [];

        foreach (TableRulingLine line in ordered)
        {
            if (positionGroups.Count > 0 && Math.Abs(line.Position - positionGroups[^1][0].Position) <= snap)
                positionGroups[^1].Add(line);
            else
                positionGroups.Add([line]);
        }

        List<TableRulingLine> merged = [];
        foreach (List<TableRulingLine> group in positionGroups)
        {
            double position = group.Average(line => line.Position);
            List<TableRulingLine> byStart = [.. group.OrderBy(line => line.Start)];
            double start = byStart[0].Start;
            double end = byStart[0].End;

            for (int i = 1; i < byStart.Count; i++)
            {
                if (byStart[i].Start <= end + joinGap)
                {
                    end = Math.Max(end, byStart[i].End);
                    continue;
                }

                merged.Add(new TableRulingLine(byStart[0].IsHorizontal, position, start, end));
                start = byStart[i].Start;
                end = byStart[i].End;
            }

            merged.Add(new TableRulingLine(byStart[0].IsHorizontal, position, start, end));
        }

        return merged;
    }

    private static TableGridLayout? BuildLatticeLayout(
        List<TableRulingLine> horizontals,
        List<TableRulingLine> verticals,
        double snap)
    {
        if (horizontals.Count < 2 || verticals.Count < 2)
            return null;

        List<double> rowPositions = ClusterPositions(horizontals.Select(line => line.Position), snap);
        List<double> columnPositions = ClusterPositions(verticals.Select(line => line.Position), snap);

        if (rowPositions.Count < 2 || columnPositions.Count < 2)
            return null;

        double left = Math.Min(columnPositions[0], horizontals.Min(line => line.Start));
        double right = Math.Max(columnPositions[^1], horizontals.Max(line => line.End));
        double top = Math.Min(rowPositions[0], verticals.Min(line => line.Start));
        double bottom = Math.Max(rowPositions[^1], verticals.Max(line => line.End));

        List<double> rowSeparators = [.. rowPositions.Where(position => position > top + snap && position < bottom - snap)];
        List<double> columnSeparators = [.. columnPositions.Where(position => position > left + snap && position < right - snap)];

        // A single boxed cell is a frame around text, not a table.
        if (rowSeparators.Count == 0 && columnSeparators.Count == 0)
            return null;

        return new TableGridLayout
        {
            Bounds = RectangleF.FromLTRB((float)left, (float)top, (float)right, (float)bottom),
            RowSeparators = rowSeparators,
            ColumnSeparators = columnSeparators,
            RowSource = TableGridSource.RulingLines,
            ColumnSource = TableGridSource.RulingLines,
        };
    }

    private static List<double>? TryGetRowSeparatorsFromHorizontalRules(
        IReadOnlyList<WordBorderInfo> words,
        IReadOnlyCollection<TableRulingLine> rulingLines,
        RectangleF wordBounds,
        double wordHeight)
    {
        if (rulingLines.Count == 0 || wordBounds.Width <= 0)
            return null;

        double snap = Math.Max(1.5, wordHeight * 0.2);
        List<double> interiorRules = [.. MergeCollinear(rulingLines.Where(line => line.IsHorizontal), snap, Math.Max(2, wordHeight * 0.5))
            .Where(line => Math.Min(line.End, wordBounds.Right) - Math.Max(line.Start, wordBounds.Left) >= wordBounds.Width * 0.6)
            .Select(line => line.Position)
            .Where(position => position > wordBounds.Top && position < wordBounds.Bottom)];

        interiorRules = ClusterPositions(interiorRules, snap);

        // One rule under a header (a booktabs-style table) says nothing about the other rows.
        if (interiorRules.Count < 2)
            return null;

        // Every band between rules must hold text, or the rules are not row dividers.
        List<double> edges = [wordBounds.Top - 1, .. interiorRules, wordBounds.Bottom + 1];
        for (int i = 0; i < edges.Count - 1; i++)
        {
            double bandTop = edges[i];
            double bandBottom = edges[i + 1];
            if (!words.Any(word => CenterY(word) > bandTop && CenterY(word) < bandBottom))
                return null;
        }

        // A rule must not cut through a line of text.
        if (words.Any(word => interiorRules.Any(rule => rule > word.BorderRect.Top + (word.BorderRect.Height * 0.25) && rule < word.BorderRect.Bottom - (word.BorderRect.Height * 0.25))))
            return null;

        return interiorRules;
    }

    private static List<double> ClusterPositions(IEnumerable<double> positions, double snap)
    {
        List<double> ordered = [.. positions.OrderBy(position => position)];
        List<List<double>> groups = [];

        foreach (double position in ordered)
        {
            if (groups.Count > 0 && position - groups[^1][^1] <= snap)
                groups[^1].Add(position);
            else
                groups.Add([position]);
        }

        return [.. groups.Select(group => group.Average())];
    }

    private static List<(double Left, double Right)> MergeOverlappingIntervals(List<(double Left, double Right)> intervals)
    {
        List<(double Left, double Right)> merged = [];
        foreach ((double left, double right) in intervals.OrderBy(interval => interval.Left))
        {
            if (merged.Count > 0 && left < merged[^1].Right)
                merged[^1] = (merged[^1].Left, Math.Max(merged[^1].Right, right));
            else
                merged.Add((left, right));
        }

        return merged;
    }

    private static bool Touches(TableRulingLine horizontal, TableRulingLine vertical, double tolerance)
    {
        return vertical.Position >= horizontal.Start - tolerance
            && vertical.Position <= horizontal.End + tolerance
            && horizontal.Position >= vertical.Start - tolerance
            && horizontal.Position <= vertical.End + tolerance;
    }

    private static bool Overlaps(double leftA, double rightA, double leftB, double rightB)
    {
        return leftA < rightB && rightA > leftB;
    }

    private static int Find(int[] parent, int index)
    {
        while (parent[index] != index)
        {
            parent[index] = parent[parent[index]];
            index = parent[index];
        }

        return index;
    }

    private static void Union(int[] parent, int a, int b)
    {
        int rootA = Find(parent, a);
        int rootB = Find(parent, b);
        if (rootA != rootB)
            parent[rootB] = rootA;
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

    private static double GetMedianSpaceWidth(List<List<WordBorderInfo>> lines, double wordHeight)
    {
        List<double> gaps = [];
        foreach (List<WordBorderInfo> line in lines)
        {
            for (int i = 1; i < line.Count; i++)
            {
                double gap = line[i].BorderRect.Left - line[i - 1].BorderRect.Right;
                if (gap > 0 && gap < wordHeight * 2)
                    gaps.Add(gap);
            }
        }

        return gaps.Count == 0 ? wordHeight * 0.3 : Median(gaps);
    }

    private static double GetMedianWordHeight(IReadOnlyList<WordBorderInfo> words)
    {
        double median = Median([.. words.Select(word => (double)word.BorderRect.Height)]);
        return double.IsFinite(median) && median > 0 ? median : DefaultWordHeight;
    }

    private static double Median(List<double> values)
    {
        if (values.Count == 0)
            return double.NaN;

        values.Sort();
        int middle = values.Count / 2;
        return values.Count % 2 == 0
            ? (values[middle - 1] + values[middle]) / 2
            : values[middle];
    }

    private static RectangleF GetBounds(IReadOnlyList<WordBorderInfo> words)
    {
        return RectangleF.FromLTRB(
            words.Min(word => word.BorderRect.Left),
            words.Min(word => word.BorderRect.Top),
            words.Max(word => word.BorderRect.Right),
            words.Max(word => word.BorderRect.Bottom));
    }

    private static bool IsUsableWord(WordBorderInfo word)
    {
        return !string.IsNullOrWhiteSpace(word.Word)
            && word.BorderRect.Width > 0
            && word.BorderRect.Height > 0;
    }

    private static float CenterX(WordBorderInfo word) => word.BorderRect.Left + (word.BorderRect.Width / 2f);

    private static float CenterY(WordBorderInfo word) => word.BorderRect.Top + (word.BorderRect.Height / 2f);
}
