using Text_Grab.Core.Editing;

namespace Text_Grab.Tests.Core;

public class TextMergeTests
{
    [Theory]
    // Different lines, in either order.
    [InlineData("a\nb\nc\nd\n", "A\nb\nc\nd\n", "a\nb\nc\nD\n", "A\nb\nc\nD\n")]
    [InlineData("a\nb\nc\nd\n", "a\nb\nc\nD\n", "new\na\nb\nc\nd\n", "new\na\nb\nc\nD\n")]
    // Neighboring lines.
    [InlineData("a\nb\nc\n", "a\nB\nc\n", "a\nb\nC\n", "a\nB\nC\n")]
    // Lines removed here and added there.
    [InlineData("a\nb\nc\nd\n", "b\nc\nd\n", "a\nb\nc\nd\ne\n", "b\nc\nd\ne\n")]
    // The same change on both sides is made once.
    [InlineData("a\nb\nc\n", "a\nB\nc\n", "a\nB\nc\nd\n", "a\nB\nc\nd\n")]
    // No line break at the end.
    [InlineData("a\nb", "A\nb", "a\nb\nc", "A\nb\nc")]
    // Only one side changed.
    [InlineData("a\nb\n", "a\nb\n", "a\nc\n", "a\nc\n")]
    [InlineData("a\nb\n", "a\nc\n", "a\nb\n", "a\nc\n")]
    public void ChangesInDifferentPlaces_AreBothMade(string original, string mine, string theirs, string expected)
    {
        Assert.Equal(expected, TextMerge.TryMerge(original, mine, theirs));
        Assert.Equal(expected, TextMerge.TryMerge(original, theirs, mine));
    }

    [Theory]
    [InlineData("a\nb\nc\n", "a\nX\nc\n", "a\nY\nc\n")]
    [InlineData("a\n", "a\nmine\n", "a\ntheirs\n")]
    [InlineData("a", "a\nmine", "a\ntheirs")]
    [InlineData("a\nb\nc\n", "a\nc\n", "a\nB\nc\n")]
    [InlineData("", "mine", "theirs")]
    public void ChangesInTheSamePlace_AreNotMerged(string original, string mine, string theirs)
    {
        Assert.Null(TextMerge.TryMerge(original, mine, theirs));
        Assert.Null(TextMerge.TryMerge(original, theirs, mine));
    }

    /// <summary>A tool that writes the whole file with other line endings didn't change every line.</summary>
    [Fact]
    public void OtherLineEndings_AreTakenOver_AndAreNotAConflict()
        => Assert.Equal("A\nb\nC\n", TextMerge.TryMerge("a\r\nb\r\nc\r\n", "A\r\nb\r\nc\r\n", "a\nb\nC\n"));

    [Fact]
    public void LinesAddedOnEitherSide_AreNeverLost()
    {
        Random random = new(42);
        int merges = 0;
        for (int run = 0; run < 2000; run++)
        {
            List<string> original = [.. Enumerable.Range(0, random.Next(1, 10)).Select(n => $"line {n}\n")];
            List<string> mine = [.. original];
            List<string> theirs = [.. original];
            for (int n = random.Next(1, 4); n > 0; n--)
                mine.Insert(random.Next(mine.Count + 1), $"mine {n}\n");
            for (int n = random.Next(1, 4); n > 0; n--)
                theirs.Insert(random.Next(theirs.Count + 1), $"theirs {n}\n");

            if (TextMerge.TryMerge(string.Concat(original), string.Concat(mine), string.Concat(theirs)) is not string merged)
                continue;

            merges++;
            Assert.Equal(
                mine.Concat(theirs).Distinct().Order(StringComparer.Ordinal),
                merged.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => line + "\n").Order(StringComparer.Ordinal));
        }

        Assert.True(merges > 200, $"Only {merges} runs merged.");
    }
}
