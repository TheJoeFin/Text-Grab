using Text_Grab.Models;
using Text_Grab.Utilities;

namespace Text_Grab.Tests.Core;

public class AutoGrabTrackerTests
{
    private readonly AutoGrabTracker tracker = new();

    private static string Lines(params string[] lines) => string.Join(Environment.NewLine, lines);

    private string? Read(params string[] lines) =>
        tracker.GetTextToGrab(GrabFrameAutoGrabMode.NewText, Lines(lines));

    [Theory]
    [InlineData(GrabFrameAutoGrabMode.Timer)]
    [InlineData(GrabFrameAutoGrabMode.ImageChanged)]
    public void TimerAndImageModes_GrabTheSameTextEveryTime(GrabFrameAutoGrabMode mode)
    {
        Assert.Equal("Hello", tracker.GetTextToGrab(mode, "Hello"));
        Assert.Equal("Hello", tracker.GetTextToGrab(mode, "Hello"));
    }

    [Theory]
    [InlineData(GrabFrameAutoGrabMode.Timer)]
    [InlineData(GrabFrameAutoGrabMode.ImageChanged)]
    [InlineData(GrabFrameAutoGrabMode.TextChanged)]
    [InlineData(GrabFrameAutoGrabMode.NewText)]
    public void BlankReads_AreNeverGrabbed(GrabFrameAutoGrabMode mode)
        => Assert.Null(tracker.GetTextToGrab(mode, " \r\n "));

    [Fact]
    public void GrabButtonMode_GrabsNothing()
        => Assert.Null(tracker.GetTextToGrab(GrabFrameAutoGrabMode.GrabButton, "Hello"));

    [Fact]
    public void TextChanged_GrabsEverythingOnlyWhenTheTextDiffers()
    {
        Assert.Equal("Score: 12", tracker.GetTextToGrab(GrabFrameAutoGrabMode.TextChanged, "Score: 12"));
        Assert.Null(tracker.GetTextToGrab(GrabFrameAutoGrabMode.TextChanged, "Score: l2"));
        Assert.Null(tracker.GetTextToGrab(GrabFrameAutoGrabMode.TextChanged, ""));
        Assert.Null(tracker.GetTextToGrab(GrabFrameAutoGrabMode.TextChanged, "score 12"));
        Assert.Equal("Score: 13", tracker.GetTextToGrab(GrabFrameAutoGrabMode.TextChanged, "Score: 13"));
        Assert.Equal("Score: 12", tracker.GetTextToGrab(GrabFrameAutoGrabMode.TextChanged, "Score: 12"));
    }

    [Fact]
    public void Reset_GrabsEverythingAgain()
    {
        Assert.Equal("Hello", Read("Hello"));
        Assert.Null(Read("Hello"));
        tracker.Reset();
        Assert.Equal("Hello", Read("Hello"));
    }

    [Fact]
    public void NewText_ScrollingDownGrabsOnlyTheLinesAdded()
    {
        Assert.Equal(Lines("first line", "second line", "third line"), Read("first line", "second line", "third line"));
        Assert.Equal("fourth line", Read("second line", "third line", "fourth line"));
        Assert.Equal(Lines("fifth line", "sixth line"), Read("fourth line", "fifth line", "sixth line"));
    }

    [Fact]
    public void NewText_ScrollingBackAndForthGrabsNothingTwice()
    {
        Read("alpha", "bravo", "charlie");
        Read("charlie", "delta", "echo");

        Assert.Null(Read("alpha", "bravo", "charlie"));
        Assert.Null(Read("bravo", "charlie", "delta"));
        Assert.Equal("foxtrot", Read("delta", "echo", "foxtrot"));
        Assert.Equal("start", Read("start", "alpha", "bravo"));
    }

    [Fact]
    public void NewText_ARepeatedMessageIsNew()
    {
        Read("Are you there?", "ok");

        Assert.Equal("ok", Read("Are you there?", "ok", "ok"));
        Assert.Null(Read("Are you there?", "ok", "ok"));
    }

    [Fact]
    public void NewText_AShortLineSaidAgainAfterAJumpIsNew()
    {
        Read("Shall we begin?", "Yes.", "Then I will start");
        Read("Here is the plan", "We leave at noon");

        Assert.Equal(Lines("Any objections to it?", "Yes.", "What are they then?"), Read("Any objections to it?", "Yes.", "What are they then?"));
    }

    [Fact]
    public void NewText_FixedHeaderAndFooterAreGrabbedOnce()
    {
        Read("Team chat", "message one", "message two", "Type a message");

        Assert.Equal("message three", Read("Team chat", "message two", "message three", "Type a message"));
        Assert.Equal("message four", Read("Team chat", "message three", "message four", "Type a message"));
        Assert.Equal(Lines("message eight", "message nine"), Read("Team chat", "message eight", "message nine", "Type a message"));
        Assert.Equal("message ten", Read("Team chat", "message nine", "message ten", "Type a message"));
    }

    [Fact]
    public void NewText_OcrFlickerIsNotNew()
    {
        Read("The quick brown fox jumps over", "lO:45 Started");

        Assert.Null(Read("The quick brovn fox jumps over.", "10:45 started"));
        Assert.Null(Read("the quick brown fox jumps over", "|", "10.45  Started"));
    }

    [Fact]
    public void NewText_ALineMissedByOneReadIsNotGrabbedAgain()
    {
        Read("alpha", "ok", "charlie");

        Assert.Null(Read("alpha", "charlie"));
        Assert.Null(Read("alpha", "ok", "charlie"));
    }

    [Fact]
    public void NewText_LogLinesThatDifferOnlyByNumberAreAllNew()
    {
        Read("Processed item 101 of the batch successfully");

        Assert.Equal(
            "Processed item 102 of the batch successfully",
            Read("Processed item 101 of the batch successfully", "Processed item 102 of the batch successfully"));
    }

    [Fact]
    public void NewText_AGrowingCaptionAddsOnlyItsNewWords()
    {
        Assert.Equal("So today", Read("So today"));
        Assert.Equal("we are going", Read("So today we are going"));
        Assert.Equal("to look at a much longer line", Read("So today, we are going to look at a much longer line"));
        Assert.Equal("at", Read("So today we are going to look at a much longer line at"));
        Assert.Equal("which wraps", Read("So today we are going to look at a much longer line at", "which wraps"));
    }

    [Fact]
    public void NewText_ACaptionThatWrapsIsNotGrabbedAgain()
    {
        Read("This is the first part of it and");

        Assert.Equal("and then more", Read("This is the first part of it", "and then more"));
    }

    [Fact]
    public void NewText_OnlyTheBottomLineGrows()
    {
        Read("Error", "Waiting for input");

        Assert.Equal("Error reading file", Read("Error reading file", "Waiting for input"));
    }

    [Fact]
    public void NewText_TableRowsAreGrabbedWhole()
    {
        Read("Name\tAge", "Joseph");
        Read("Name\tAge", "Joseph\t42");

        Assert.Equal("Joseph\t42\tDenver", Read("Name\tAge", "Joseph\t42\tDenver"));
    }

    [Fact]
    public void NewText_RemembersTheMostRecentLinesOfALongSession()
    {
        for (int start = 0; start < AutoGrabTracker.MaximumRememberedLines * 2; start += 10)
        {
            string[] window = [.. Enumerable.Range(start, 20).Select(number => $"Entry {number}")];
            string[] expected = start == 0 ? window : window[10..];
            Assert.Equal(Lines(expected), Read(window));
        }
    }

    [Theory]
    [InlineData("Hello world", "hello  world.", true)]
    [InlineData("Total: 1O0", "Total: 100", true)]
    [InlineData("cat", "bat", false)]
    [InlineData("See you Monday", "See you Sunday", false)]
    [InlineData("The temperature today is 21 degrees outside", "The temperature today is 22 degrees outside", false)]
    [InlineData("สวัสดี", "สวสด", false)]
    [InlineData("こんにちは", "こんばんは", false)]
    public void AreSameLine_ForgivesMisreadsButNotChanges(string first, string second, bool expected)
    {
        Assert.Equal(expected, OcrTextComparer.AreSameLine(first, second));
        Assert.Equal(expected, OcrTextComparer.AreSameLine(second, first));
    }

    [Fact]
    public void AreSameText_IgnoresAMovedLineBreak()
    {
        Assert.True(OcrTextComparer.AreSameText("one two\r\nthree", "one two three"));
        Assert.False(OcrTextComparer.AreSameText("one two\r\nthree", "one two\r\nfour"));
    }
}
