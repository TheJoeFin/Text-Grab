using System.Drawing;
using Text_Grab.Models;
using Text_Grab.Utilities;

namespace Text_Grab.Tests.Core;

public class TableGridDetectorTests
{
    private const float WordHeight = 10;

    [Fact]
    public void Detect_ReadsGridFromRulingLines()
    {
        List<WordBorderInfo> words =
        [
            Word("Name", 10, 5), Word("Qty", 110, 5),
            Word("Apple", 10, 35), Word("2", 110, 35),
        ];
        List<TableRulingLine> lines =
        [
            H(0, 0, 200), H(25, 0, 200), H(55, 0, 200),
            V(0, 0, 55), V(100, 0, 55), V(200, 0, 55),
        ];

        TableGridLayout? layout = TableGridDetector.Detect(words, lines);

        Assert.NotNull(layout);
        Assert.Equal(TableGridSource.RulingLines, layout.RowSource);
        Assert.Equal(TableGridSource.RulingLines, layout.ColumnSource);
        Assert.Equal([25d], layout.RowSeparators);
        Assert.Equal([100d], layout.ColumnSeparators);
    }

    [Fact]
    public void Detect_SingleRuledBoxIsNotAGrid_FallsBackToTextAlignment()
    {
        List<WordBorderInfo> words =
        [
            Word("Name", 10, 5), Word("Qty", 110, 5),
            Word("Apple", 10, 35), Word("2", 110, 35),
        ];
        List<TableRulingLine> box = [H(0, 0, 200), H(55, 0, 200), V(0, 0, 55), V(200, 0, 55)];

        TableGridLayout? layout = TableGridDetector.Detect(words, box);

        Assert.NotNull(layout);
        Assert.Equal(TableGridSource.TextAlignment, layout.ColumnSource);
        Assert.Equal(2, layout.ColumnCount);
        Assert.Equal(2, layout.RowCount);
    }

    [Fact]
    public void Detect_RulingLinesModeWithoutLines_SaysSoAndUsesTextAlignment()
    {
        List<WordBorderInfo> words = [Word("Name", 10, 5), Word("Qty", 110, 5), Word("Apple", 10, 35), Word("2", 110, 35)];

        TableGridLayout? layout = TableGridDetector.Detect(words, [], TableGridDetectionMode.RulingLines);

        Assert.NotNull(layout);
        Assert.True(layout.RulingLinesUnavailable);
        Assert.Equal(TableGridSource.TextAlignment, layout.ColumnSource);
    }

    [Fact]
    public void Detect_TextAlignment_KeepsWrappedCellInOneRow()
    {
        List<WordBorderInfo> words =
        [
            Word("Name", 0, 0, 40), Word("Notes", 100, 0, 50), Word("Qty", 300, 0, 30),
            Word("Apple", 0, 30, 45), Word("Fresh", 100, 30, 40), Word("fruit", 143, 30, 35), Word("2", 300, 30, 10),
            Word("from", 100, 44, 35), Word("farm", 138, 44, 35),
            Word("Pear", 0, 74, 35), Word("Ripe", 100, 74, 35), Word("5", 300, 74, 10),
        ];

        TableGridLayout? layout = TableGridDetector.Detect(words, null, TableGridDetectionMode.TextAlignment);

        Assert.NotNull(layout);
        List<List<string>> rows = TableTextBuilder.BuildRows(layout, Pieces(words), isSpaceJoining: true, skipEmptyRows: true);
        Assert.Equal(
            [
                ["Name", "Notes", "Qty"],
                ["Apple", "Fresh fruit from farm", "2"],
                ["Pear", "Ripe", "5"],
            ],
            rows);
    }

    [Fact]
    public void Detect_TextAlignment_SparseColumnStillCounts()
    {
        List<WordBorderInfo> words = [];
        for (int row = 0; row < 6; row++)
        {
            float top = row * 20;
            words.Add(Word($"Item{row}", 0, top, 45));
            if (row % 2 == 0)
                words.Add(Word($"Note{row}", 120, top, 45));
            words.Add(Word($"{row}", 300, top, 10));
        }

        TableGridLayout? layout = TableGridDetector.Detect(words, null, TableGridDetectionMode.TextAlignment);

        Assert.NotNull(layout);
        Assert.Equal(3, layout.ColumnCount);
        Assert.Equal(6, layout.RowCount);
    }

    [Fact]
    public void Detect_TextAlignment_SpanningTitleDoesNotJoinColumns()
    {
        List<WordBorderInfo> words =
        [
            Word("Quarterly", 0, 0, 70), Word("fruit", 73, 0, 35), Word("inventory", 111, 0, 70), Word("report", 184, 0, 50),
        ];
        for (int row = 1; row <= 9; row++)
        {
            float top = row * 20;
            words.Add(Word($"Item{row}", 0, top, 45));
            words.Add(Word($"Place{row}", 120, top, 45));
            words.Add(Word($"{row}", 300, top, 10));
        }

        TableGridLayout? layout = TableGridDetector.Detect(words, null, TableGridDetectionMode.TextAlignment);

        Assert.NotNull(layout);
        Assert.Equal(3, layout.ColumnCount);
    }

    [Theory]
    [InlineData(0.8)]
    [InlineData(1.0)]
    [InlineData(1.5)]
    [InlineData(2.5)]
    public void Detect_TextAlignment_GivesTheSameGridAtAnyScale(double scale)
    {
        List<WordBorderInfo> words =
        [
            Word("Name", 0, 0, 40), Word("Notes", 100, 0, 50), Word("Qty", 300, 0, 30),
            Word("Apple", 0, 30, 45), Word("Fresh", 100, 30, 40), Word("fruit", 143, 30, 35), Word("2", 300, 30, 10),
            Word("from", 100, 44, 35), Word("farm", 138, 44, 35),
            Word("Pear", 0, 74, 35), Word("Ripe", 100, 74, 35), Word("5", 300, 74, 10),
        ];
        List<WordBorderInfo> scaled = [.. words.Select(word => new WordBorderInfo
        {
            Word = word.Word,
            BorderRect = new RectangleF(
                (float)(word.BorderRect.X * scale),
                (float)(word.BorderRect.Y * scale),
                (float)(word.BorderRect.Width * scale),
                (float)(word.BorderRect.Height * scale)),
        })];

        TableGridLayout? layout = TableGridDetector.Detect(scaled, null, TableGridDetectionMode.TextAlignment);

        Assert.NotNull(layout);
        Assert.Equal(3, layout.ColumnCount);
        Assert.Equal(3, layout.RowCount);
    }

    [Fact]
    public void Detect_NoWords_ReturnsNull()
    {
        Assert.Null(TableGridDetector.Detect([], [H(0, 0, 100), H(50, 0, 100), V(0, 0, 50), V(100, 0, 50)]));
    }

    [Fact]
    public void Layout_WithSeparators_KeepsOnlyInteriorSortedSeparators()
    {
        TableGridLayout layout = new() { Bounds = new RectangleF(0, 0, 100, 50) };

        TableGridLayout edited = layout.WithSeparators([30, 10, 60, -5], [120, 40, 40]);

        Assert.Equal([10d, 30d], edited.RowSeparators);
        Assert.Equal([40d], edited.ColumnSeparators);
        Assert.Equal((1, 0), edited.LocateCell(20, 20));
        Assert.Null(edited.LocateCell(150, 20));
    }

    private static WordBorderInfo Word(string text, float left, float top, float width = 40) => new()
    {
        Word = text,
        BorderRect = new RectangleF(left, top, width, WordHeight),
    };

    private static IEnumerable<(RectangleF Rect, string Text)> Pieces(IEnumerable<WordBorderInfo> words) =>
        words.Select(word => (word.BorderRect, word.Word));

    private static TableRulingLine H(double y, double start, double end) => new(true, y, start, end);

    private static TableRulingLine V(double x, double start, double end) => new(false, x, start, end);
}
