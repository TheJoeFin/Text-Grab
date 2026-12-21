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
}
