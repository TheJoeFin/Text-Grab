namespace Text_Grab.Core.Editing;

/// <summary>
/// Lines <see cref="OldStart"/> up to <see cref="OldEnd"/> of one text, which lines
/// <see cref="NewStart"/> up to <see cref="NewEnd"/> of another take the place of. Lines count from 0.
/// </summary>
public readonly record struct LineHunk(int OldStart, int OldCount, int NewStart, int NewCount)
{
    public int OldEnd => OldStart + OldCount;

    public int NewEnd => NewStart + NewCount;
}

/// <summary>
/// Which lines differ between two texts, and where a place in the old text is in the new one.
/// </summary>
/// <remarks>
/// Unlike <see cref="TextEdit"/>, which is one replacement around everything that changed, this keeps
/// what lies between two changes, so a caret or scroll position there stays with its line.
/// </remarks>
public sealed class LineDiff
{
    /// <summary>
    /// How many added and removed lines are matched up one by one. Beyond that, everything between the first
    /// and the last change counts as one, so comparing two large unrelated texts stays quick.
    /// </summary>
    private const int MaximumEdits = 2000;

    private readonly string oldText;
    private readonly string newText;

    // Where each line starts, and the text's length last.
    private readonly int[] oldStarts;
    private readonly int[] newStarts;

    private LineDiff(string oldText, string newText, bool ignoreLineEndings)
    {
        this.oldText = oldText;
        this.newText = newText;
        oldStarts = FindLineStarts(oldText);
        newStarts = FindLineStarts(newText);

        // Each distinct line gets a number, so that comparing lines is comparing numbers.
        Dictionary<string, int> numbers = new(StringComparer.Ordinal);
        Hunks = Compare(
            NumberLines(oldText, oldStarts, numbers, ignoreLineEndings),
            NumberLines(newText, newStarts, numbers, ignoreLineEndings));
    }

    /// <summary>What changed, from top to bottom. Hunks never touch: an equal line lies between any two.</summary>
    public IReadOnlyList<LineHunk> Hunks { get; }

    public int OldLineCount => oldStarts.Length - 1;

    public int NewLineCount => newStarts.Length - 1;

    /// <param name="ignoreLineEndings">Treat lines that only end another way (<c>\r\n</c>, <c>\n</c>) as equal.</param>
    public static LineDiff Between(string oldText, string newText, bool ignoreLineEndings = false)
    {
        ArgumentNullException.ThrowIfNull(oldText);
        ArgumentNullException.ThrowIfNull(newText);
        return new LineDiff(oldText, newText, ignoreLineEndings);
    }

    /// <summary>Lines <paramref name="start"/> up to <paramref name="end"/> of the old text, with their line endings.</summary>
    public ReadOnlySpan<char> OldLines(int start, int end) => oldText.AsSpan(oldStarts[start]..oldStarts[end]);

    /// <summary>Lines <paramref name="start"/> up to <paramref name="end"/> of the new text, with their line endings.</summary>
    public ReadOnlySpan<char> NewLines(int start, int end) => newText.AsSpan(newStarts[start]..newStarts[end]);

    /// <summary>
    /// Where <paramref name="offset"/> of the old text is in the new text: at the same place in the same line,
    /// or as near as can be told when that line changed.
    /// </summary>
    /// <param name="afterInsertion">
    /// Where text was inserted exactly at the offset, whether to stay with what follows it rather than what precedes it.
    /// </param>
    public int MapOffset(int offset, bool afterInsertion = false)
    {
        offset = Math.Clamp(offset, 0, oldText.Length);
        int line = FindLine(offset);
        int column = offset - oldStarts[line];
        int shift = 0;

        foreach (LineHunk hunk in Hunks)
        {
            if (line < hunk.OldStart)
                break;

            if (hunk.OldCount == 0 && line == hunk.OldStart && column == 0 && !afterInsertion)
                return newStarts[hunk.NewStart];

            if (line < hunk.OldEnd)
            {
                // Lines changed one for one are paired up. Otherwise only the block as a whole can be.
                (int oldStart, int oldEnd, int newStart, int newEnd) = hunk.OldCount == hunk.NewCount
                    ? (line, line + 1, line - hunk.OldStart + hunk.NewStart, line - hunk.OldStart + hunk.NewStart + 1)
                    : (hunk.OldStart, hunk.OldEnd, hunk.NewStart, hunk.NewEnd);
                TextEdit edit = TextEdit.Between(OldLines(oldStart, oldEnd).ToString(), NewLines(newStart, newEnd).ToString());
                return newStarts[newStart] + edit.MapOffset(offset - oldStarts[oldStart], afterInsertion);
            }

            shift = hunk.NewEnd - hunk.OldEnd;
        }

        int newLine = line + shift;
        return newLine >= NewLineCount
            ? newText.Length
            : newStarts[newLine] + Math.Min(column, LengthWithoutLineEnding(NewLines(newLine, newLine + 1)));
    }

    /// <summary>
    /// Where a selection of the old text is in the new text. Text inserted right before or right after it stays out of it.
    /// </summary>
    public TextSpan MapSpan(TextSpan span)
    {
        if (span.Length == 0)
            return new TextSpan(MapOffset(span.Start), 0);

        int start = MapOffset(span.Start, afterInsertion: true);
        return new TextSpan(start, Math.Max(0, MapOffset(span.End) - start));
    }

    /// <summary>
    /// The line <paramref name="offset"/> is in. The end of a text that ends with a line break is in the empty
    /// line after it, which isn't one of the text's lines.
    /// </summary>
    private int FindLine(int offset)
    {
        int index = Array.BinarySearch(oldStarts, offset);
        int line = index >= 0 ? index : ~index - 1;
        bool isAtEndOfLastLine = line == OldLineCount && line > 0 && oldText[^1] is not ('\r' or '\n');
        return isAtEndOfLastLine ? line - 1 : line;
    }

    private static int[] FindLineStarts(string text)
    {
        List<int> starts = [];
        int start = 0;
        while (start < text.Length)
        {
            starts.Add(start);
            int lineBreak = text.AsSpan(start).IndexOfAny('\r', '\n');
            if (lineBreak < 0)
                break;

            int end = start + lineBreak;
            start = end + (text[end] == '\r' && end + 1 < text.Length && text[end + 1] == '\n' ? 2 : 1);
        }

        starts.Add(text.Length);
        return [.. starts];
    }

    private static int[] NumberLines(string text, int[] starts, Dictionary<string, int> numbers, bool ignoreLineEndings)
    {
        Dictionary<string, int>.AlternateLookup<ReadOnlySpan<char>> lookup = numbers.GetAlternateLookup<ReadOnlySpan<char>>();
        int[] lines = new int[starts.Length - 1];
        for (int index = 0; index < lines.Length; index++)
        {
            ReadOnlySpan<char> line = text.AsSpan(starts[index]..starts[index + 1]);
            if (ignoreLineEndings)
                line = line[..LengthWithoutLineEnding(line)];

            if (!lookup.TryGetValue(line, out int number))
            {
                number = numbers.Count;
                lookup[line] = number;
            }

            lines[index] = number;
        }

        return lines;
    }

    private static int LengthWithoutLineEnding(ReadOnlySpan<char> line) => line.TrimEnd("\r\n").Length;

    private static List<LineHunk> Compare(int[] oldLines, int[] newLines)
    {
        int prefix = oldLines.AsSpan().CommonPrefixLength(newLines);
        int oldCount = oldLines.Length - prefix;
        int newCount = newLines.Length - prefix;
        while (oldCount > 0 && newCount > 0 && oldLines[prefix + oldCount - 1] == newLines[prefix + newCount - 1])
        {
            oldCount--;
            newCount--;
        }

        if (oldCount == 0 && newCount == 0)
            return [];

        bool[] removed = new bool[oldCount];
        bool[] added = new bool[newCount];
        if (oldCount == 0 || newCount == 0
            || !TryMatch(oldLines.AsSpan(prefix, oldCount), newLines.AsSpan(prefix, newCount), removed, added))
        {
            return [new LineHunk(prefix, oldCount, prefix, newCount)];
        }

        List<LineHunk> hunks = [];
        int oldLine = 0;
        int newLine = 0;
        while (oldLine < oldCount || newLine < newCount)
        {
            int oldStart = oldLine;
            int newStart = newLine;
            while (oldLine < oldCount && removed[oldLine])
                oldLine++;
            while (newLine < newCount && added[newLine])
                newLine++;

            if (oldLine > oldStart || newLine > newStart)
            {
                hunks.Add(new LineHunk(prefix + oldStart, oldLine - oldStart, prefix + newStart, newLine - newStart));
                continue;
            }

            oldLine++;
            newLine++;
        }

        return hunks;
    }

    /// <summary>
    /// Finds the fewest lines to remove and add (Myers' algorithm), and marks them. Returns false when that takes
    /// more than <see cref="MaximumEdits"/>.
    /// </summary>
    private static bool TryMatch(ReadOnlySpan<int> oldLines, ReadOnlySpan<int> newLines, bool[] removed, bool[] added)
    {
        int maximum = Math.Min(oldLines.Length + newLines.Length, MaximumEdits);

        // On each diagonal (old line - new line), how far into the old lines the edits so far can reach.
        int[] reach = new int[2 * maximum + 3];
        int middle = maximum + 1;
        List<int[]> earlierReach = [];

        for (int edits = 0; edits <= maximum; edits++)
        {
            earlierReach.Add(reach[(middle - edits)..(middle + edits + 1)]);
            for (int diagonal = -edits; diagonal <= edits; diagonal += 2)
            {
                bool isAddition = diagonal == -edits
                    || (diagonal != edits && reach[middle + diagonal - 1] < reach[middle + diagonal + 1]);
                int oldLine = isAddition ? reach[middle + diagonal + 1] : reach[middle + diagonal - 1] + 1;
                int newLine = oldLine - diagonal;
                while (oldLine < oldLines.Length && newLine < newLines.Length && oldLines[oldLine] == newLines[newLine])
                {
                    oldLine++;
                    newLine++;
                }

                reach[middle + diagonal] = oldLine;
                if (oldLine >= oldLines.Length && newLine >= newLines.Length)
                {
                    MarkEdits(earlierReach, oldLines.Length, newLines.Length, removed, added);
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>Follows the edits back from the end of both texts to their start.</summary>
    private static void MarkEdits(List<int[]> earlierReach, int oldLine, int newLine, bool[] removed, bool[] added)
    {
        for (int edits = earlierReach.Count - 1; edits > 0; edits--)
        {
            int[] reach = earlierReach[edits];
            int diagonal = oldLine - newLine;
            bool isAddition = diagonal == -edits
                || (diagonal != edits && reach[edits + diagonal - 1] < reach[edits + diagonal + 1]);
            int previousDiagonal = isAddition ? diagonal + 1 : diagonal - 1;
            oldLine = reach[edits + previousDiagonal];
            newLine = oldLine - previousDiagonal;
            if (isAddition)
                added[newLine] = true;
            else
                removed[oldLine] = true;
        }
    }
}
