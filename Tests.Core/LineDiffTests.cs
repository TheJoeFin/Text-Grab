using Text_Grab.Core.Editing;

namespace Text_Grab.Tests.Core;

public class LineDiffTests
{
    [Theory]
    [InlineData("", "")]
    [InlineData("a", "a")]
    [InlineData("a\nb\n", "a\nb\n")]
    public void EqualTexts_HaveNoHunks(string oldText, string newText)
        => Assert.Empty(LineDiff.Between(oldText, newText).Hunks);

    [Fact]
    public void SeparateChanges_AreSeparateHunks()
    {
        LineDiff diff = LineDiff.Between("a\nb\nc\nd\ne\n", "a\nB\nc\nd\ne\nf\n");

        Assert.Equal(new[] { new LineHunk(1, 1, 1, 1), new LineHunk(5, 0, 5, 1) }, diff.Hunks);
    }

    [Fact]
    public void LineEndings_CountUnlessIgnored()
    {
        Assert.Equal(new[] { new LineHunk(0, 2, 0, 2) }, LineDiff.Between("a\r\nb\r\n", "a\nb\n").Hunks);
        Assert.Empty(LineDiff.Between("a\r\nb\r\n", "a\nb\n", ignoreLineEndings: true).Hunks);
    }

    /// <summary>Whatever the texts, taking the hunks' lines from the new one and the rest from the old one gives the new one.</summary>
    [Fact]
    public void Hunks_TurnTheOldTextIntoTheNewOne()
    {
        Random random = new(20261222);
        string[] lines = ["a\n", "b\n", "c\r\n", "\n", "d\r"];
        for (int run = 0; run < 3000; run++)
        {
            string oldText = RandomText(random, lines);
            string newText = RandomText(random, lines);
            LineDiff diff = LineDiff.Between(oldText, newText);

            string rebuilt = string.Empty;
            int line = 0;
            foreach (LineHunk hunk in diff.Hunks)
            {
                Assert.True(line == 0 || hunk.OldStart > line, "Hunks must not touch.");
                rebuilt += diff.OldLines(line, hunk.OldStart).ToString() + diff.NewLines(hunk.NewStart, hunk.NewEnd).ToString();
                line = hunk.OldEnd;
            }

            Assert.Equal(newText, rebuilt + diff.OldLines(line, diff.OldLineCount).ToString());

            int last = 0;
            for (int offset = 0; offset <= oldText.Length; offset++)
            {
                int mapped = diff.MapOffset(offset);
                Assert.InRange(mapped, 0, newText.Length);
                Assert.InRange(diff.MapOffset(offset, afterInsertion: true), mapped, newText.Length);
                last = Math.Max(last, mapped);
            }
        }
    }

    [Fact]
    public void TooManyChanges_BecomeOneHunk()
    {
        string oldText = "same\n" + string.Concat(Enumerable.Range(0, 3000).Select(n => $"old {n}\n")) + "end\n";
        string newText = "same\n" + string.Concat(Enumerable.Range(0, 3000).Select(n => $"new {n}\n")) + "end\n";

        Assert.Equal(new[] { new LineHunk(1, 3000, 1, 3000) }, LineDiff.Between(oldText, newText).Hunks);
    }

    /// <summary>A place between two changes stays with its line, which one replacement around both can't do.</summary>
    [Fact]
    public void MapOffset_FollowsALineBetweenTwoChanges()
    {
        const string oldText = "top\none\ntwo\nthree\nend\n";
        const string newText = "top\nadded\nadded too\none\ntwo\nthree\nEND\n";
        LineDiff diff = LineDiff.Between(oldText, newText);

        int offset = oldText.IndexOf("wo\n", StringComparison.Ordinal);
        Assert.Equal(newText.IndexOf("wo\n", StringComparison.Ordinal), diff.MapOffset(offset));
    }

    [Fact]
    public void MapOffset_FollowsALineWhenOnlyLineEndingsChange()
    {
        LineDiff diff = LineDiff.Between("one\r\ntwo\r\nthree", "one\ntwo\nthree", ignoreLineEndings: true);

        Assert.Equal(4, diff.MapOffset(5));
        Assert.Equal(6, diff.MapOffset(7));
        Assert.Equal(13, diff.MapOffset(15));
    }

    [Theory]
    [InlineData(false, 4)]
    [InlineData(true, 8)]
    public void MapOffset_AtInsertedLines_GoesWhereAsked(bool afterInsertion, int expected)
        => Assert.Equal(expected, LineDiff.Between("one\ntwo\n", "one\nnew\ntwo\n").MapOffset(4, afterInsertion));

    [Fact]
    public void MapSpan_LeavesOutWhatIsInsertedAroundIt()
    {
        const string newText = "zero\none\ntwo\nthree\n";
        LineDiff diff = LineDiff.Between("one\ntwo\n", newText);

        Assert.Equal(new TextSpan(5, 8), diff.MapSpan(new TextSpan(0, 8)));
        Assert.Equal(new TextSpan(0, 0), diff.MapSpan(new TextSpan(0, 0)));
    }

    private static string RandomText(Random random, string[] lines)
        => string.Concat(Enumerable.Range(0, random.Next(12)).Select(_ => lines[random.Next(lines.Length)]))
            + (random.Next(3) == 0 ? "tail" : string.Empty);
}
