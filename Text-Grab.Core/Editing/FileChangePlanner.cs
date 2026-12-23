namespace Text_Grab.Core.Editing;

/// <summary>What an editor does about a file that was changed by something else.</summary>
public enum FileChangeAction
{
    /// <summary>The editor already shows the file's text.</summary>
    AlreadyShown,

    /// <summary>Show the file's text. There are no unsaved edits, and most of the text is still there.</summary>
    Show,

    /// <summary>Show the unsaved edits and the file's changes together.</summary>
    Merge,

    /// <summary>Ask: so much of the text changed that it may not be wanted.</summary>
    AskAboutRewrite,

    /// <summary>Ask: the file changed in the same places as the unsaved edits.</summary>
    AskAboutConflict,
}

/// <param name="Text">The text to show for <see cref="FileChangeAction.Show"/> and <see cref="FileChangeAction.Merge"/>.</param>
public readonly record struct FileChangePlan(FileChangeAction Action, string Text);

/// <summary>
/// Decides what happens to an open editor when its file was changed by something else. A change that loses
/// nothing is taken as it is; otherwise it is the person's choice.
/// </summary>
public static class FileChangePlanner
{
    /// <summary>Replacing fewer lines than this is never a rewrite, however short the text is. It can be undone.</summary>
    internal const int MinimumRewrittenLines = 10;

    /// <param name="savedText">The file's text as the editor last loaded or saved it.</param>
    /// <param name="editorText">What the editor holds now.</param>
    /// <param name="fileText">The file's text now, written the way the editor writes it.</param>
    public static FileChangePlan Plan(string savedText, string editorText, string fileText)
    {
        ArgumentNullException.ThrowIfNull(savedText);
        ArgumentNullException.ThrowIfNull(editorText);
        ArgumentNullException.ThrowIfNull(fileText);

        if (editorText == fileText)
            return new FileChangePlan(FileChangeAction.AlreadyShown, editorText);

        if (IsRewrite(savedText, fileText))
            return new FileChangePlan(FileChangeAction.AskAboutRewrite, fileText);

        if (editorText == savedText)
            return new FileChangePlan(FileChangeAction.Show, fileText);

        return TextMerge.TryMerge(savedText, editorText, fileText) is string merged
            ? new FileChangePlan(FileChangeAction.Merge, merged)
            : new FileChangePlan(FileChangeAction.AskAboutConflict, fileText);
    }

    /// <summary>
    /// Whether <paramref name="newText"/> keeps so little of <paramref name="oldText"/> that it is another
    /// text: it is blank, or more than half of the lines are gone or different.
    /// </summary>
    internal static bool IsRewrite(string oldText, string newText)
    {
        if (string.IsNullOrWhiteSpace(oldText))
            return false;

        if (string.IsNullOrWhiteSpace(newText))
            return true;

        LineDiff diff = LineDiff.Between(oldText, newText, ignoreLineEndings: true);
        int lost = 0;
        foreach (LineHunk hunk in diff.Hunks)
            lost += CountLinesWithText(diff, hunk.OldStart, hunk.OldEnd);

        return lost >= MinimumRewrittenLines && lost * 2 > CountLinesWithText(diff, 0, diff.OldLineCount);
    }

    private static int CountLinesWithText(LineDiff diff, int start, int end)
    {
        int count = 0;
        for (int line = start; line < end; line++)
        {
            if (!diff.OldLines(line, line + 1).IsWhiteSpace())
                count++;
        }

        return count;
    }
}
