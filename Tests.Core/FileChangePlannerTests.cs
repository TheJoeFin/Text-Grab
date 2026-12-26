using Text_Grab.Core.Editing;

namespace Text_Grab.Tests.Core;

public class FileChangePlannerTests
{
    private static readonly string TwentyLines = Lines(0, 20);

    [Fact]
    public void WithoutUnsavedEdits_AChangeIsShown()
    {
        string fileText = TwentyLines.Replace("line 3\n", "changed\n") + "added\n";

        Assert.Equal(new(FileChangeAction.Show, fileText), FileChangePlanner.Plan(TwentyLines, TwentyLines, fileText));
    }

    [Fact]
    public void WithUnsavedEditsElsewhere_BothAreKept()
    {
        string editorText = TwentyLines.Replace("line 3\n", "mine\n");
        string fileText = TwentyLines.Replace("line 12\n", "theirs\n");

        Assert.Equal(
            new(FileChangeAction.Merge, editorText.Replace("line 12\n", "theirs\n")),
            FileChangePlanner.Plan(TwentyLines, editorText, fileText));
    }

    [Fact]
    public void WithUnsavedEditsInTheSamePlace_ItAsks()
    {
        string editorText = TwentyLines.Replace("line 3\n", "mine\n");
        string fileText = TwentyLines.Replace("line 3\n", "theirs\n");

        Assert.Equal(FileChangeAction.AskAboutConflict, FileChangePlanner.Plan(TwentyLines, editorText, fileText).Action);
    }

    [Fact]
    public void WhenTheEditorAlreadyHoldsTheFilesText_NothingChanges()
        => Assert.Equal(FileChangeAction.AlreadyShown, FileChangePlanner.Plan("a", "b", "b").Action);

    [Fact]
    public void ARewrite_IsAskedAbout_WithAndWithoutUnsavedEdits()
    {
        string fileText = Lines(9, 30);

        Assert.Equal(FileChangeAction.AskAboutRewrite, FileChangePlanner.Plan(Lines(0, 18), Lines(0, 18), Lines(10, 30)).Action);
        Assert.Equal(FileChangeAction.AskAboutRewrite, FileChangePlanner.Plan(Lines(0, 18), "mine\n" + Lines(0, 18), Lines(10, 30)).Action);

        // Nine of eighteen lines are left, so it isn't most of them.
        Assert.Equal(FileChangeAction.Show, FileChangePlanner.Plan(Lines(0, 18), Lines(0, 18), fileText).Action);
    }

    [Theory]
    [InlineData("one\ntwo\n", "", true)]
    [InlineData("one", " \n", true)]
    [InlineData("", "one", false)]
    [InlineData("one\ntwo\n", "three\nfour\n", false)]
    public void ShortTexts_AreOnlyRewrittenWhenCleared(string oldText, string newText, bool expected)
        => Assert.Equal(expected, FileChangePlanner.IsRewrite(oldText, newText));

    [Fact]
    public void AddingALot_OrChangingLineEndings_IsNotARewrite()
    {
        Assert.False(FileChangePlanner.IsRewrite(TwentyLines, TwentyLines + Lines(100, 5000)));
        Assert.False(FileChangePlanner.IsRewrite(TwentyLines, TwentyLines.Replace("\n", "\r\n")));
    }

    private static string Lines(int from, int to) => string.Concat(Enumerable.Range(from, to - from).Select(n => $"line {n}\n"));
}
