using System.Drawing;
using Text_Grab.Models;
using Text_Grab.Utilities;

namespace Text_Grab.Tests.Core;

public class TableTextBuilderTests
{
    [Fact]
    public void SmartJoinLines_JoinsWrappedLinesWithSpace()
    {
        Assert.Equal(
            "Alex Morgan alerts the on-call lead",
            TableCellTextBuilder.SmartJoinLines(["Alex Morgan alerts", "the on-call lead"], isSpaceJoining: true));
    }

    [Theory]
    [InlineData("3. Jordan Lee coordinates")]
    [InlineData("b) Second option")]
    [InlineData("(4) Fourth")]
    [InlineData("• Bullet point")]
    [InlineData("- Dash item")]
    public void SmartJoinLines_KeepsLineBreakBeforeListItem(string listLine)
    {
        Assert.Equal(
            $"1. First item\n{listLine}",
            TableCellTextBuilder.SmartJoinLines(["1. First item", listLine], isSpaceJoining: true));
    }

    [Fact]
    public void SmartJoinLines_JoinsHyphenatedWordWithoutSpace()
    {
        Assert.Equal("a well-known step", TableCellTextBuilder.SmartJoinLines(["a well-", "known step"], isSpaceJoining: true));
        Assert.Equal("Phase 2 - Review", TableCellTextBuilder.SmartJoinLines(["Phase 2 -", "Review"], isSpaceJoining: true));
    }

    [Fact]
    public void SmartJoinLines_NonSpaceJoiningLanguageJoinsWithNothing()
    {
        Assert.Equal("表格文字", TableCellTextBuilder.SmartJoinLines(["表格", "文字"], isSpaceJoining: false));
    }

    [Fact]
    public void SmartJoinLines_SkipsBlankLines()
    {
        Assert.Equal("One two", TableCellTextBuilder.SmartJoinLines(["  One ", "", "two"], isSpaceJoining: true));
        Assert.Equal(string.Empty, TableCellTextBuilder.SmartJoinLines([" ", ""], isSpaceJoining: true));
    }

    [Fact]
    public void BuildCellText_ReadsWordsLeftToRight_EvenWithUnevenTops()
    {
        // A list number in a smaller font sits a little lower than the words after it, which the
        // old tie-threshold sort read out of order ("Alex 1. Morgan").
        List<(RectangleF Rect, string Text)> pieces =
        [
            (new RectangleF(52, 0, 40, 12), "Morgan"),
            (new RectangleF(0, 3, 10, 8), "1."),
            (new RectangleF(14, 1, 34, 12), "Alex"),
            (new RectangleF(0, 18, 10, 8), "3."),
            (new RectangleF(14, 16, 30, 12), "Lee"),
        ];

        Assert.Equal("1. Alex Morgan\n3. Lee", TableCellTextBuilder.BuildCellText(pieces, isSpaceJoining: true));
    }

    [Fact]
    public void ToTabSeparatedText_QuotesCellsWithLineBreaksOrTabsOrQuotes()
    {
        string text = TableTextBuilder.ToTabSeparatedText(
            [
                ["Plain", "Two\nlines", "Has \"quote\"\tand tab"],
                ["A", "B", "C"],
            ],
            newLine: "\r\n");

        Assert.Equal("Plain\t\"Two\nlines\"\t\"Has \"\"quote\"\"\tand tab\"\r\nA\tB\tC", text);
    }

    [Fact]
    public void ToTabSeparatedText_RoundTripsThroughSpreadsheetParser()
    {
        List<List<string>> rows =
        [
            ["Severity", "Process", "Response Time"],
            ["Level 1", "1. Alex alerts the lead.\n3. Jordan posts an update.", "Less than 1hr"],
            ["Level 2", "Says \"hi\"", ""],
        ];

        List<string[]> parsed = EditTextTableDocument.ParseTabSeparatedRows(TableTextBuilder.ToTabSeparatedText(rows));

        Assert.Equal(rows.Count, parsed.Count);
        for (int index = 0; index < rows.Count; index++)
            Assert.Equal(rows[index], parsed[index]);
    }

    [Fact]
    public void QuoteFieldsIfNeeded_QuotesFieldsWithLineBreaksOrALeadingQuote()
    {
        Assert.Equal("A\t\"B\nC\"\tD", TableTextBuilder.QuoteFieldsIfNeeded("A\tB\nC\tD"));
        Assert.Equal("A\tB 5\"", TableTextBuilder.QuoteFieldsIfNeeded("A\tB 5\""));

        string quoted = TableTextBuilder.QuoteFieldsIfNeeded("\"Quoted\"\tB");
        Assert.Equal(["\"Quoted\"", "B"], Assert.Single(EditTextTableDocument.ParseTabSeparatedRows(quoted)));
    }

    [Fact]
    public void OcrTableText_KeepsQuotesAroundAWholeCell()
    {
        List<WordBorderInfo> words =
        [
            new() { Word = "\"Draft\"", BorderRect = new RectangleF(0, 0, 40, 10), ResultRowID = 0, ResultColumnID = 0 },
            new() { Word = "B", BorderRect = new RectangleF(60, 0, 40, 10), ResultRowID = 0, ResultColumnID = 1 },
        ];
        System.Text.StringBuilder text = new();

        ResultTable.GetTextFromTabledWordBorders(text, words, isSpaceJoining: true);

        Assert.Equal(["\"Draft\"", "B"], Assert.Single(EditTextTableDocument.ParseTabSeparatedRows(text.ToString())));
    }

    [Fact]
    public void JoinPages_TablesKeepTheirTrailingEmptyCellsAndRows()
    {
        string firstPage = TableTextBuilder.ToTabSeparatedText([["A", "B"], ["1", ""], ["", ""]]);
        string secondPage = TableTextBuilder.ToTabSeparatedText([["C", "D"], ["", ""]]);

        string joined = TableTextBuilder.JoinPages([firstPage, secondPage], arePagesTables: true, insertBlankLineBetweenPages: false);

        EditTextTableDocument document = EditTextTableDocument.CreateFromTabSeparatedText(joined);
        Assert.Equal(5, document.RowCount);
        Assert.Equal(2, document.ColumnCount);
        Assert.Equal("1", document.Rows[1][0]);
        Assert.Equal("C", document.Rows[3][0]);
    }

    [Fact]
    public void JoinPages_OneColumnTableKeepsItsLastEmptyRow()
    {
        string page = TableTextBuilder.ToTabSeparatedText([["A"], [""], ["B"], [""]]);

        string joined = TableTextBuilder.JoinPages([page], arePagesTables: true, insertBlankLineBetweenPages: false);

        Assert.Equal(4, EditTextTableDocument.CreateFromTabSeparatedText(joined).RowCount);
    }

    [Fact]
    public void JoinPages_PlainPagesAreTrimmedAndBlankOnesLeftOut()
    {
        string joined = TableTextBuilder.JoinPages(["One \r\n", "  ", "Two\r\n\r\n"], arePagesTables: false, insertBlankLineBetweenPages: true);

        Assert.Equal($"One{Environment.NewLine}{Environment.NewLine}Two", joined);
    }

    [Fact]
    public void BuildRows_TextOutsideTheGridBecomesRowsOfItsOwn()
    {
        TableGridLayout layout = new TableGridLayout { Bounds = new RectangleF(0, 20, 200, 40) }
            .WithSeparators([40], [100]);

        List<(RectangleF Rect, string Text)> pieces =
        [
            (new RectangleF(10, 0, 60, 10), "Title"),
            (new RectangleF(10, 25, 30, 10), "A1"),
            (new RectangleF(110, 25, 30, 10), "B1"),
            (new RectangleF(10, 45, 30, 10), "A2"),
            (new RectangleF(10, 70, 60, 10), "Footnote"),
        ];

        List<List<string>> rows = TableTextBuilder.BuildRows(layout, pieces, isSpaceJoining: true, skipEmptyRows: true);

        Assert.Equal(
            [
                ["Title", ""],
                ["A1", "B1"],
                ["A2", ""],
                ["Footnote", ""],
            ],
            rows);
    }

    [Fact]
    public void BuildRows_SkipsEmptyRowsOnlyWhenAsked()
    {
        TableGridLayout layout = new TableGridLayout { Bounds = new RectangleF(0, 0, 100, 60) }
            .WithSeparators([20, 40], []);
        List<(RectangleF Rect, string Text)> pieces = [(new RectangleF(10, 5, 30, 10), "Only")];

        Assert.Single(TableTextBuilder.BuildRows(layout, pieces, true, skipEmptyRows: true));
        Assert.Equal(3, TableTextBuilder.BuildRows(layout, pieces, true, skipEmptyRows: false).Count);
    }

    [Fact]
    public void BuildGridRows_IsOneRowPerGridRow_WithoutTextOutsideTheGrid()
    {
        TableGridLayout layout = new TableGridLayout { Bounds = new RectangleF(0, 20, 200, 60) }
            .WithSeparators([40, 60], [100]);

        List<(RectangleF Rect, string Text)> pieces =
        [
            (new RectangleF(10, 0, 60, 10), "Title"),
            (new RectangleF(10, 25, 30, 10), "A1"),
            (new RectangleF(110, 25, 30, 10), "B1"),
            (new RectangleF(110, 65, 30, 10), "B3"),
            (new RectangleF(10, 90, 60, 10), "Footnote"),
        ];

        List<List<string>> rows = TableTextBuilder.BuildGridRows(layout, pieces, isSpaceJoining: true);

        Assert.Equal(
            [
                ["A1", "B1"],
                ["", ""],
                ["", "B3"],
            ],
            rows);
    }
}
