using System.Text;

namespace Text_Grab.Core.Editing;

/// <summary>Combines two sets of changes made to the same text.</summary>
public static class TextMerge
{
    /// <summary>
    /// <paramref name="mine"/> with the changes <paramref name="theirs"/> made to <paramref name="original"/>,
    /// or null when both changed the same lines, or both added lines at the same place, and not in the same way.
    /// </summary>
    /// <remarks>When <paramref name="theirs"/> ends its lines another way than the original, the result does too.</remarks>
    public static string? TryMerge(string original, string mine, string theirs)
    {
        ArgumentNullException.ThrowIfNull(original);
        ArgumentNullException.ThrowIfNull(mine);
        ArgumentNullException.ThrowIfNull(theirs);

        // Many tools write a whole file with their own line endings. That isn't a change to every line.
        if (FindOnlyLineEnding(theirs) is string lineEnding
            && FindOnlyLineEnding(original) is string originalLineEnding
            && lineEnding != originalLineEnding)
        {
            original = UseLineEnding(original, lineEnding);
            mine = UseLineEnding(mine, lineEnding);
        }

        LineDiff myDiff = LineDiff.Between(original, mine);
        LineDiff theirDiff = LineDiff.Between(original, theirs);
        List<(LineHunk Hunk, LineDiff Diff)> changes = [.. myDiff.Hunks.Select(hunk => (hunk, myDiff))];
        foreach (LineHunk theirHunk in theirDiff.Hunks)
        {
            bool isAlsoMine = false;
            foreach (LineHunk myHunk in myDiff.Hunks)
            {
                if (!Collides(myHunk, theirHunk))
                    continue;

                if (myHunk.OldStart != theirHunk.OldStart
                    || myHunk.OldCount != theirHunk.OldCount
                    || !myDiff.NewLines(myHunk.NewStart, myHunk.NewEnd).SequenceEqual(theirDiff.NewLines(theirHunk.NewStart, theirHunk.NewEnd)))
                {
                    return null;
                }

                isAlsoMine = true;
            }

            if (!isAlsoMine)
                changes.Add((theirHunk, theirDiff));
        }

        StringBuilder merged = new(mine.Length + theirs.Length / 4);
        int line = 0;
        foreach ((LineHunk hunk, LineDiff diff) in changes.OrderBy(change => change.Hunk.OldStart))
        {
            merged.Append(myDiff.OldLines(line, hunk.OldStart));
            merged.Append(diff.NewLines(hunk.NewStart, hunk.NewEnd));
            line = hunk.OldEnd;
        }

        merged.Append(myDiff.OldLines(line, myDiff.OldLineCount));
        return merged.ToString();
    }

    /// <summary>
    /// Whether two changes can't both be made. Changing one line and the next can be, but where lines were
    /// only added, touching the other change leaves their order open.
    /// </summary>
    private static bool Collides(LineHunk first, LineHunk second) =>
        first.OldCount == 0 || second.OldCount == 0
            ? first.OldStart <= second.OldEnd && second.OldStart <= first.OldEnd
            : first.OldStart < second.OldEnd && second.OldStart < first.OldEnd;

    /// <summary>The line ending all lines of <paramref name="text"/> have, or null when they differ or there is none.</summary>
    private static string? FindOnlyLineEnding(string text)
    {
        string? found = null;
        for (int index = text.AsSpan().IndexOfAny('\r', '\n'); index >= 0;)
        {
            string lineEnding = text[index] == '\n' ? "\n"
                : index + 1 < text.Length && text[index + 1] == '\n' ? "\r\n"
                : "\r";
            if (found is not null && found != lineEnding)
                return null;

            found = lineEnding;
            int next = index + lineEnding.Length;
            int offset = text.AsSpan(next).IndexOfAny('\r', '\n');
            index = offset < 0 ? -1 : next + offset;
        }

        return found;
    }

    // string.ReplaceLineEndings also replaces form feeds and Unicode's separators, which are not line endings here.
    private static string UseLineEnding(string text, string lineEnding) =>
        text.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .Replace("\n", lineEnding, StringComparison.Ordinal);
}
