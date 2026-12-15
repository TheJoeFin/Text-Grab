using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Text_Grab.Utilities;

/// <summary>
/// Turns the positioned words (or word boxes) that fall in one table cell into that cell's text:
/// groups them into lines by vertical overlap, reads each line left to right, and joins the lines.
/// Works on positions only, so it gives the same answer at any display scale.
/// </summary>
public static partial class TableCellTextBuilder
{
    /// <summary>
    /// Groups items into text lines. An item joins the line it overlaps most vertically, when
    /// that overlap is at least half of the shorter of the two heights. Lines come back top to
    /// bottom with their items left to right.
    /// </summary>
    public static List<List<T>> GroupIntoLines<T>(IEnumerable<T> items, Func<T, RectangleF> getRect)
    {
        List<T> ordered = [.. items
            .Where(item => getRect(item) is { Width: >= 0, Height: > 0 })
            .OrderBy(item => getRect(item).Top + (getRect(item).Height / 2f))
            .ThenBy(item => getRect(item).Left)];

        List<(float Top, float Bottom, List<T> Items)> lines = [];

        foreach (T item in ordered)
        {
            RectangleF rect = getRect(item);
            int bestLine = -1;
            float bestOverlap = 0;

            for (int i = 0; i < lines.Count; i++)
            {
                (float top, float bottom, _) = lines[i];
                float overlap = Math.Min(bottom, rect.Bottom) - Math.Max(top, rect.Top);
                float minHeight = Math.Min(bottom - top, rect.Height);
                if (minHeight <= 0 || overlap < minHeight * 0.5f || overlap <= bestOverlap)
                    continue;

                bestLine = i;
                bestOverlap = overlap;
            }

            if (bestLine < 0)
            {
                lines.Add((rect.Top, rect.Bottom, [item]));
                continue;
            }

            (float lineTop, float lineBottom, List<T> lineItems) = lines[bestLine];
            lineItems.Add(item);
            lines[bestLine] = (Math.Min(lineTop, rect.Top), Math.Max(lineBottom, rect.Bottom), lineItems);
        }

        return [.. lines
            .OrderBy(line => (line.Top + line.Bottom) / 2f)
            .Select(line => line.Items.OrderBy(item => getRect(item).Left).ToList())];
    }

    /// <summary>
    /// The text of each line the pieces form, top to bottom, with the pieces of a line joined by
    /// a space (or nothing, for languages written without spaces).
    /// </summary>
    public static List<string> BuildLineTexts(IEnumerable<(RectangleF Rect, string Text)> pieces, bool isSpaceJoining)
    {
        string separator = isSpaceJoining ? " " : string.Empty;

        return [.. GroupIntoLines(pieces.Where(piece => !string.IsNullOrWhiteSpace(piece.Text)), piece => piece.Rect)
            .Select(line => string.Join(separator, line.Select(piece => piece.Text.Trim())))
            .Where(text => text.Length > 0)];
    }

    /// <summary>
    /// The text of one cell: its pieces grouped into lines, the lines joined by
    /// <see cref="SmartJoinLines"/>.
    /// </summary>
    public static string BuildCellText(IEnumerable<(RectangleF Rect, string Text)> pieces, bool isSpaceJoining)
    {
        return SmartJoinLines(BuildLineTexts(pieces, isSpaceJoining), isSpaceJoining);
    }

    /// <summary>
    /// Joins a cell's lines the way a reader would: a line that only wraps is joined with a space,
    /// but a line that starts a new list item ("3.", "b)", "•", "-") keeps its line break. A word
    /// hyphenated across the break ("follow-" / "up") is joined without a space.
    /// </summary>
    public static string SmartJoinLines(IReadOnlyList<string> lines, bool isSpaceJoining)
    {
        List<string> nonEmpty = [.. lines.Select(line => line.Trim()).Where(line => line.Length > 0)];
        if (nonEmpty.Count == 0)
            return string.Empty;

        StringBuilder builder = new(nonEmpty[0]);
        for (int i = 1; i < nonEmpty.Count; i++)
        {
            string line = nonEmpty[i];

            if (StartsListItem(line))
                builder.Append('\n');
            else if (isSpaceJoining && !IsHyphenatedBreak(builder, line))
                builder.Append(' ');

            builder.Append(line);
        }

        return builder.ToString();
    }

    /// <summary>
    /// True when the line begins with a list marker: a number or a single letter followed by "."
    /// or ")", or a bullet or dash, followed by white space.
    /// </summary>
    public static bool StartsListItem(string line)
    {
        return !string.IsNullOrEmpty(line) && ListItemStartRegex().IsMatch(line);
    }

    private static bool IsHyphenatedBreak(StringBuilder previous, string next)
    {
        if (previous.Length < 2 || next.Length == 0)
            return false;

        return previous[^1] == '-'
            && char.IsLetter(previous[^2])
            && char.IsLower(next[0]);
    }

    [GeneratedRegex(@"^\s*(?:\(?\d{1,3}[.)]|\(?[A-Za-z][.)]|[•●○◦▪▫■□‣⁃∙·*\-–—])\s")]
    private static partial Regex ListItemStartRegex();
}
