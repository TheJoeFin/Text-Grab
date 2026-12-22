using Text_Grab.Models;

namespace Text_Grab.Tests.Core;

public class SpreadsheetLiveBlockTests
{
    private static EditTextTableDocument Existing() => EditTextTableDocument.CreateFromText("Name\tAge\r\nJoe\t42");

    [Fact]
    public void Updates_ReplaceTheBlockInsteadOfAppending()
    {
        EditTextTableDocument document = Existing();
        SpreadsheetLiveBlock block = new();

        block.Write(document, "a\tb\tc\r\nd\te\tf");
        block.Write(document, "x\ty");

        Assert.Equal("Joe", document.Rows[1][0]);
        Assert.Equal(["x", "y", ""], document.Rows[2].Take(3));
        Assert.Equal(3, document.GetFirstFullyEmptyRowIndex());
        Assert.True(block.IsShowing("x\ty"));
    }

    [Fact]
    public void AGrowingBlock_PushesDownRowsAddedUnderIt()
    {
        EditTextTableDocument document = Existing();
        SpreadsheetLiveBlock block = new();
        block.Write(document, "a\tb");
        document.WriteGrid([["mine", "too"]], 3, 0);

        block.Write(document, "a\tb\r\nc\td\r\ne\tf");

        Assert.Equal("a", document.Rows[2][0]);
        Assert.Equal("e", document.Rows[4][0]);
        Assert.Equal(["mine", "too"], document.Rows[5].Take(2));
    }

    [Fact]
    public void ABlockTheUserChanged_IsLeftAlone()
    {
        EditTextTableDocument document = Existing();
        SpreadsheetLiveBlock block = new();
        block.Write(document, "a\tb");
        document.Rows[2][1] = "corrected";

        block.Write(document, "c\td");

        Assert.Equal(["a", "corrected"], document.Rows[2].Take(2));
        Assert.Equal(["c", "d"], document.Rows[3].Take(2));
    }

    [Fact]
    public void ACommittedBlock_StaysAndIsNotRepeated()
    {
        EditTextTableDocument document = Existing();
        SpreadsheetLiveBlock block = new();
        block.Write(document, "a\tb");
        block.Commit();

        Assert.True(block.IsShowing("a\tb"));
        Assert.False(block.Clear(document));

        block.Write(document, "c\td");
        Assert.Equal("a", document.Rows[2][0]);
        Assert.Equal("c", document.Rows[3][0]);
    }

    [Fact]
    public void Clear_RemovesOnlyTheBlock()
    {
        EditTextTableDocument document = Existing();
        SpreadsheetLiveBlock block = new();
        block.Write(document, "a\t\"two\nlines\"");

        Assert.True(block.Clear(document));

        Assert.Equal(2, document.GetFirstFullyEmptyRowIndex());
        Assert.Equal("Joe", document.Rows[1][0]);
    }

    [Fact]
    public void Adopt_TakesOverRowsMirroredAsText()
    {
        EditTextTableDocument document = EditTextTableDocument.CreateFromText("Name\tAge\r\na\tb\r\nc\td");
        SpreadsheetLiveBlock block = new();

        Assert.False(block.TryAdopt(document, "not\tthere"));
        Assert.True(block.TryAdopt(document, "a\tb\r\nc\td"));
        block.Write(document, "x\ty");

        Assert.Equal("Name", document.Rows[0][0]);
        Assert.Equal("x", document.Rows[1][0]);
        Assert.Equal(2, document.GetFirstFullyEmptyRowIndex());
    }

    [Fact]
    public void AnEmptyReadBetweenUpdates_KeepsTheBlocksPlaceAboveTheUsersRows()
    {
        EditTextTableDocument document = Existing();
        SpreadsheetLiveBlock block = new();
        block.Write(document, "a\tb\r\nc\td\r\ne\tf");
        document.WriteGrid([["my note"]], 5, 0);

        // Shrinking and growing again leaves no gap either.
        foreach (string text in new[] { "1\t2\r\n3\t4\r\n5\t6", "1\t2", "1\t2\r\n3\t4\r\n5\t6\r\n7\t8" })
        {
            block.Write(document, string.Empty);
            Assert.False(block.HasLiveRows);
            block.Write(document, text);

            int rowCount = text.Split("\r\n").Length;
            Assert.Equal("Joe", document.Rows[1][0]);
            Assert.Equal(["1", "2"], document.Rows[2].Take(2));
            Assert.Equal("my note", document.Rows[2 + rowCount][0]);
            Assert.Equal(3 + rowCount, document.GetFirstFullyEmptyRowIndex());
        }
    }

    [Fact]
    public void ABlankedBlockTheUserTypedIn_IsLeftAlone()
    {
        EditTextTableDocument document = Existing();
        SpreadsheetLiveBlock block = new();
        block.Write(document, "a\tb");
        block.Write(document, string.Empty);
        document.Rows[2][0] = "mine";

        block.Write(document, "c\td");

        Assert.Equal("mine", document.Rows[2][0]);
        Assert.Equal(["c", "d"], document.Rows[3].Take(2));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AWideningBlock_LeavesWhatTheUserPutBesideIt(bool isEmptiedFirst)
    {
        EditTextTableDocument document = Existing();
        SpreadsheetLiveBlock block = new();
        block.Write(document, "a\tb");
        document.Rows[2][2] = "my note";

        // The same width still updates in place.
        block.Write(document, "1\t2");
        Assert.Equal(["1", "2", "my note"], document.Rows[2].Take(3));

        if (isEmptiedFirst)
            block.Write(document, string.Empty);
        block.Write(document, "1\t2\t3");

        Assert.Equal("my note", document.Rows[2][2]);
        Assert.Equal(["1", "2", "3"], document.Rows[3].Take(3));

        // The new block goes on updating in place.
        block.Write(document, "4\t5\t6");
        Assert.Equal(["4", "5", "6"], document.Rows[3].Take(3));
        Assert.Equal(4, document.GetFirstFullyEmptyRowIndex());
    }

    [Fact]
    public void AWideningBlock_WithNothingBesideIt_StaysInPlace()
    {
        EditTextTableDocument document = Existing();
        SpreadsheetLiveBlock block = new();
        block.Write(document, "a\tb");
        document.WriteGrid([["x", "y", "below"]], 3, 0);

        block.Write(document, "1\t2\t3");

        Assert.Equal(["1", "2", "3"], document.Rows[2].Take(3));
        Assert.Equal(["x", "y", "below"], document.Rows[3].Take(3));
    }

    [Fact]
    public void TextThatIsNotATable_KeepsItsQuotesAndLines()
    {
        const string text = "\"I have a dream\r\nthat one day\"";
        EditTextTableDocument document = Existing();
        SpreadsheetLiveBlock block = new();

        block.Write(document, text, isTable: false);

        Assert.Equal("\"I have a dream", document.Rows[2][0]);
        Assert.Equal("that one day\"", document.Rows[3][0]);
        Assert.True(new SpreadsheetLiveBlock().TryAdopt(document, text));
    }
}
