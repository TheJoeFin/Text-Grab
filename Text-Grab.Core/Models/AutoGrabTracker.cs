using System;
using System.Collections.Generic;
using System.Linq;
using Text_Grab.Utilities;
using static Text_Grab.Utilities.OcrTextComparer;

namespace Text_Grab.Models;

/// <summary>
/// Remembers what a Grab Frame has auto-grabbed and works out what each new read of the screen adds to it.
/// </summary>
public sealed class AutoGrabTracker
{
    /// <summary>How many grabbed lines are remembered; the ones seen longest ago are forgotten first.</summary>
    internal const int MaximumRememberedLines = 500;

    /// <summary>Lines with fewer letters than this ("ok", "Yes.") are common enough to be said again.</summary>
    private const int ShortLineLength = 8;

    private const int SameLineScore = 3;
    private const int GrowingLineScore = 2;

    /// <summary>The grabbed lines in the order they appear in the content, which may be scrolled back over.</summary>
    private List<GrabbedLine> grabbedLines = [];
    private string? lastGrabbedText;
    private int readNumber;

    private sealed class GrabbedLine(OcrLine line)
    {
        public OcrLine Line { get; set; } = line;
        public int LastSeenInRead { get; set; }
        public bool WasLastInRead { get; set; }
    }

    /// <summary>Forgets everything, so the next read is grabbed in full.</summary>
    public void Reset()
    {
        grabbedLines = [];
        lastGrabbedText = null;
        readNumber = 0;
    }

    /// <summary>The part of a completed read that <paramref name="mode"/> grabs, or null for nothing.</summary>
    public string? GetTextToGrab(GrabFrameAutoGrabMode mode, string text)
    {
        // Between captions there is often nothing on the screen. That is neither text nor a change to it.
        if (string.IsNullOrWhiteSpace(text))
            return null;

        switch (mode)
        {
            case GrabFrameAutoGrabMode.Timer:
            case GrabFrameAutoGrabMode.ImageChanged:
                return text;
            case GrabFrameAutoGrabMode.TextChanged:
                if (lastGrabbedText is not null && AreSameText(lastGrabbedText, text))
                    return null;

                lastGrabbedText = text;
                return text;
            case GrabFrameAutoGrabMode.NewText:
                return GetNewLines(text);
            default:
                return null;
        }
    }

    /// <summary>
    /// Lines up the read with the lines already grabbed, keeping both in order, and returns the ones left over.
    /// Going by order rather than by text alone is what lets a chat say "ok" twice, and scrolling back over
    /// lines grabbed earlier adds nothing.
    /// </summary>
    private string? GetNewLines(string text)
    {
        OcrLine[] lines = SplitLines(text);
        if (lines.Length == 0)
            return null;

        int previousRead = readNumber++;
        int[] matches = MatchLines(lines, previousRead);

        List<string> newText = [];
        Dictionary<int, List<GrabbedLine>> insertedAfter = [];
        int firstMatch = matches.FirstOrDefault(match => match >= 0, grabbedLines.Count);
        int position = firstMatch - 1;

        for (int index = 0; index < lines.Length; index++)
        {
            GrabbedLine grabbedLine;
            if (matches[index] >= 0)
            {
                position = matches[index];
                grabbedLine = grabbedLines[position];

                if (IsStillGrowing(grabbedLine, previousRead)
                    && GetAddedWords(grabbedLine.Line, lines[index]) is string addedWords)
                {
                    newText.Add(addedWords);
                    grabbedLine.Line = lines[index];
                }
            }
            else
            {
                grabbedLine = new GrabbedLine(lines[index]);
                newText.Add(lines[index].Text);

                if (!insertedAfter.TryGetValue(position, out List<GrabbedLine>? inserted))
                    insertedAfter[position] = inserted = [];
                inserted.Add(grabbedLine);
            }

            grabbedLine.LastSeenInRead = readNumber;
            grabbedLine.WasLastInRead = index == lines.Length - 1;
        }

        Remember(insertedAfter);
        return newText.Count == 0 ? null : string.Join(Environment.NewLine, newText);
    }

    private void Remember(Dictionary<int, List<GrabbedLine>> insertedAfter)
    {
        if (insertedAfter.Count == 0)
            return;

        List<GrabbedLine> merged = [];
        for (int index = -1; index < grabbedLines.Count; index++)
        {
            if (index >= 0)
                merged.Add(grabbedLines[index]);
            if (insertedAfter.TryGetValue(index, out List<GrabbedLine>? inserted))
                merged.AddRange(inserted);
        }

        int excess = merged.Count - MaximumRememberedLines;
        if (excess > 0)
        {
            HashSet<GrabbedLine> forgotten = [.. merged.OrderBy(line => line.LastSeenInRead).Take(excess)];
            merged.RemoveAll(forgotten.Contains);
        }

        grabbedLines = merged;
    }

    /// <summary>
    /// For each line of the read, the index of the grabbed line it is, or -1: the longest common subsequence,
    /// taking the most recent of equally good ones.
    /// </summary>
    private int[] MatchLines(OcrLine[] lines, int previousRead)
    {
        int[,] scores = new int[lines.Length, grabbedLines.Count];
        int[,] best = new int[lines.Length + 1, grabbedLines.Count + 1];

        for (int row = 1; row <= lines.Length; row++)
        {
            for (int column = 1; column <= grabbedLines.Count; column++)
            {
                int score = GetMatchScore(grabbedLines[column - 1], lines[row - 1], previousRead);
                scores[row - 1, column - 1] = score;
                int unmatched = Math.Max(best[row - 1, column], best[row, column - 1]);
                best[row, column] = score > 0 ? Math.Max(unmatched, best[row - 1, column - 1] + score) : unmatched;
            }
        }

        int[] matches = [.. Enumerable.Repeat(-1, lines.Length)];
        for (int row = lines.Length, column = grabbedLines.Count; row > 0 && column > 0;)
        {
            int score = scores[row - 1, column - 1];
            if (score > 0 && best[row, column] == best[row - 1, column - 1] + score)
                matches[--row] = --column;
            else if (best[row, column] == best[row - 1, column])
                row--;
            else
                column--;
        }

        DropChanceMatches(lines, matches, previousRead);
        return matches;
    }

    /// <summary>
    /// A short line that was not just on the screen, among lines that don't match around it, is more likely
    /// someone saying "ok" again than the same "ok" scrolled back into view.
    /// </summary>
    private void DropChanceMatches(OcrLine[] lines, int[] matches, int previousRead)
    {
        int[] original = [.. matches];
        for (int index = 0; index < matches.Length; index++)
        {
            int match = original[index];
            if (match < 0
                || lines[index].Folded.Length >= ShortLineLength
                || grabbedLines[match].LastSeenInRead == previousRead)
                continue;

            bool hasMatchingNeighbor = (index > 0 && original[index - 1] == match - 1 && match > 0)
                || (index + 1 < original.Length && original[index + 1] == match + 1);
            if (!hasMatchingNeighbor)
                matches[index] = -1;
        }
    }

    private static int GetMatchScore(GrabbedLine grabbed, OcrLine line, int previousRead)
    {
        if (AreSameLine(grabbed.Line, line))
            return SameLineScore;

        // Growing, or having lost its end to the next line as the text wrapped.
        return IsStillGrowing(grabbed, previousRead)
            && (GetAddedWords(grabbed.Line, line) ?? GetAddedWords(line, grabbed.Line)) is not null
                ? GrowingLineScore
                : 0;
    }

    /// <summary>
    /// Live captions add words to the bottom line, so only that one is taken to be growing. Cells of a table
    /// row (separated by tabs) would lose their columns if part of the row were grabbed.
    /// </summary>
    private static bool IsStillGrowing(GrabbedLine grabbed, int previousRead) =>
        grabbed.WasLastInRead
        && grabbed.LastSeenInRead == previousRead
        && !grabbed.Line.Text.Contains('\t');
}
