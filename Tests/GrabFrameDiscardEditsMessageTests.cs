using Text_Grab.Views;

namespace Tests;

public class GrabFrameDiscardEditsMessageTests
{
    [Fact]
    public void WordEditsOnly_KeepsTheOriginalPrompt()
    {
        string message = GrabFrame.BuildDiscardEditsMessage(hasWordEdits: true, addedDividers: 0, removedDividers: 0, isRefresh: false);

        Assert.Equal(
            "This Grab Frame has edits that haven't been saved. Continuing will discard them and re-run OCR.\n\nContinue anyway?",
            message);
    }

    [Fact]
    public void Refresh_WithTableAdjustmentsOnly_SaysTheyWillBeUndone()
    {
        string message = GrabFrame.BuildDiscardEditsMessage(hasWordEdits: false, addedDividers: 0, removedDividers: 1, isRefresh: true);

        Assert.Equal(
            "This Grab Frame has table adjustments (1 divider removed). Refreshing will undo them and re-run OCR.\n\nRefresh anyway?",
            message);
    }

    [Fact]
    public void Refresh_WithWordEditsAndTableAdjustments_NamesBoth()
    {
        string message = GrabFrame.BuildDiscardEditsMessage(hasWordEdits: true, addedDividers: 2, removedDividers: 3, isRefresh: true);

        Assert.Equal(
            "This Grab Frame has edits that haven't been saved and table adjustments (2 dividers added, 3 removed). Refreshing will undo them and re-run OCR.\n\nRefresh anyway?",
            message);
    }

    [Fact]
    public void AddedDividersOnly_OutsideRefresh_CountsThemAsDiscarded()
    {
        string message = GrabFrame.BuildDiscardEditsMessage(hasWordEdits: false, addedDividers: 1, removedDividers: 0, isRefresh: false);

        Assert.StartsWith("This Grab Frame has table adjustments (1 divider added). Continuing will discard them", message);
    }

    [Theory]
    [InlineData(false, false, true, false)]
    [InlineData(true, false, false, true)]
    [InlineData(false, true, true, true)]
    [InlineData(false, true, false, false)] // unfreezing keeps the dividers: nothing to warn about
    [InlineData(true, true, false, true)]
    public void PromptsOnlyWhenSomethingWouldBeLost(bool hasWordEdits, bool hasDividerEdits, bool discardsTableAdjustments, bool expected)
    {
        Assert.Equal(expected, GrabFrame.WouldDiscardEdits(hasWordEdits, hasDividerEdits, discardsTableAdjustments));
    }
}
