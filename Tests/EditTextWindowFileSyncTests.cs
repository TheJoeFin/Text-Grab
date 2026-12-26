using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Threading;
using Text_Grab;
using Text_Grab.Core.Abstractions;
using Text_Grab.Models;
using Text_Grab.Services;
using Text_Grab.Tests.Core;
using Text_Grab.Utilities;
using Wpf.Ui.Appearance;
using Wpf.Ui.Markup;
using static Tests.EditTextWindowTestHost;

namespace Tests;

/// <summary>
/// An open Edit Text Window whose file is changed by another app: real windows and real files, on a clock the
/// test moves. Most tests ask the window to look at the file; the last ones leave that to the file watcher.
/// </summary>
[Collection("History service")]
public sealed class EditTextWindowFileSyncTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), $"text-grab-file-sync-{Guid.NewGuid():N}");
    private readonly string files;
    private readonly string textHistoryFile;
    private readonly IDisposable profileScope;
    private readonly ManualTimeProvider clock = new();
    private readonly List<EditTextWindow> windows = [];

    public EditTextWindowFileSyncTests()
    {
        AutomationProfile profile = AutomationProfile.TryCreate(
            new[] { "Text-Grab.exe" },
            name => name == AutomationProfile.ProfileEnvironmentVariable ? root : null)
            ?? throw new InvalidOperationException("Failed to create automation profile.");
        profileScope = AutomationProfile.OverrideCurrentForTests(profile);
        files = Path.Combine(root, "files");
        Directory.CreateDirectory(files);
        textHistoryFile = Path.Combine(profile.HistoryDirectory, "HistoryTextOnly.json");
    }

    public void Dispose()
    {
        foreach (EditTextWindow window in windows)
            window.StopFileSync();

        profileScope.Dispose();
        try
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
        catch (IOException)
        {
            // A watcher's handle can linger briefly.
        }
    }

    [WpfTheory]
    [InlineData("notes.txt", EtwEditorMode.Text)]
    [InlineData("code.cs", EtwEditorMode.Code)]
    [InlineData("notes.md", EtwEditorMode.Markdown)]
    [InlineData("table.csv", EtwEditorMode.Spreadsheet)]
    public async Task AChange_IsShown_WhenNothingHereIsUnsaved(string name, EtwEditorMode mode)
    {
        string before = mode == EtwEditorMode.Spreadsheet ? "a,b\r\n1,2\r\n" : "first\r\n\r\nlast";
        string after = mode == EtwEditorMode.Spreadsheet ? "a,b\r\n1,2\r\n3,4\r\n" : "first\r\n\r\nmiddle\r\n\r\nlast";
        (EditTextWindow window, string path) = await Open(name, before);
        Assert.Equal(mode, window.Session.Mode);

        await ChangeFile(window, path, after);

        AssertNoNotice(window);
        AssertSaved(window);
        Assert.Contains(mode == EtwEditorMode.Spreadsheet ? "3,4" : "middle", window.Session.Text);
        if (mode == EtwEditorMode.Code)
            Assert.Equal(after, CodeEditor(window).Text);
        if (mode == EtwEditorMode.Markdown)
            Assert.Contains("middle", RenderedMarkdown(window));
        if (mode == EtwEditorMode.Spreadsheet)
            Assert.Equal("4", ((System.Data.DataRowView)Grid(window).Items[mode == EtwEditorMode.Spreadsheet ? RowOf(window, "3") : 0])[1]);

        // Looking doesn't write anything.
        Assert.Equal(after, File.ReadAllText(path));
    }

    [WpfTheory]
    [InlineData("notes.txt")]
    [InlineData("code.cs")]
    [InlineData("notes.md")]
    public async Task AChangeElsewhere_IsMergedWithUnsavedEdits_AndSavedWithThem(string name)
    {
        (EditTextWindow window, string path) = await Open(name, "one\r\n\r\ntwo\r\n\r\nthree\r\n\r\nfour");
        Edit(window, "one", "one, edited here");
        clock.Advance(TimeSpan.FromSeconds(2));

        await ChangeFile(window, path, "one\r\n\r\ntwo\r\n\r\nthree\r\n\r\nfour, changed there");

        AssertNoNotice(window);
        AssertUnsaved(window);
        Assert.Contains("one, edited here", window.Session.Text);
        Assert.Contains("four, changed there", window.Session.Text);

        Save(window);
        Assert.Equal(window.Session.Text, File.ReadAllText(path));
        AssertSaved(window);
    }

    [WpfFact]
    public async Task AChangedRow_IsMergedWithAnUnsavedCell()
    {
        (EditTextWindow window, string path) = await Open("table.csv", "name,count\r\nbolt,1\r\nnut,2\r\nwasher,3\r\n");
        ((System.Data.DataRowView)Grid(window).Items[RowOf(window, "bolt")])[1] = "10";
        clock.Advance(TimeSpan.FromSeconds(2));

        await ChangeFile(window, path, "name,count\r\nbolt,1\r\nnut,2\r\nwasher,30\r\n");

        AssertNoNotice(window);
        AssertUnsaved(window);
        Assert.Contains("bolt,10", window.Session.Text);
        Assert.Contains("washer,30", window.Session.Text);
        Assert.Equal("30", ((System.Data.DataRowView)Grid(window).Items[RowOf(window, "washer")])[1]);
    }

    [WpfFact]
    public async Task AShownChange_CanBeUndone()
    {
        (EditTextWindow window, string path) = await Open("notes.txt", "one\r\ntwo\r\n");
        await ChangeFile(window, path, "one\r\ntwo\r\nthree\r\n");
        Assert.Equal("one\r\ntwo\r\nthree\r\n", RawText(window));

        Assert.True(RawTextBox(window).Undo());

        Assert.Equal("one\r\ntwo\r\n", RawText(window));
        AssertUnsaved(window);
    }

    [WpfFact]
    public async Task AChangeInTheSamePlace_IsAskedAbout_AndKeepingMineLetsItBeSaved()
    {
        (EditTextWindow window, string path) = await Conflict();

        Click(window, "FileNoticeKeepButton");

        AssertNoNotice(window);
        AssertUnsaved(window);
        Assert.Equal("mine\r\ntwo\r\n", RawText(window));
        Assert.Equal("theirs\r\ntwo\r\n", File.ReadAllText(path));

        // The next change is compared with the version that was turned down, so it doesn't bring that back.
        clock.Advance(TimeSpan.FromSeconds(2));
        await ChangeFile(window, path, "theirs\r\ntwo, changed\r\n");
        AssertNoNotice(window);
        Assert.Equal("mine\r\ntwo, changed\r\n", RawText(window));

        Save(window);
        Assert.Equal("mine\r\ntwo, changed\r\n", File.ReadAllText(path));
    }

    [WpfFact]
    public async Task UsingTheFilesVersion_KeepsTheUnsavedEditsInHistory()
    {
        bool useHistory = AppUtilities.TextGrabSettings.UseHistory;
        AppUtilities.TextGrabSettings.UseHistory = true;
        try
        {
            (EditTextWindow window, _) = await Conflict();

            Click(window, "FileNoticeUseButton");

            AssertNoNotice(window);
            AssertSaved(window);
            Assert.Equal("theirs\r\ntwo\r\n", RawText(window));
            Assert.Contains(Singleton<HistoryService>.Instance.GetEditWindows(), item => item.TextContent == "mine\r\ntwo\r\n");
        }
        finally
        {
            AppUtilities.TextGrabSettings.UseHistory = useHistory;
        }
    }

    /// <summary>
    /// Another program has the history file open in a way that it can't be read, or can't be replaced. The
    /// window then holds the only copy of the edits.
    /// </summary>
    [WpfTheory]
    [InlineData(FileShare.None)]
    [InlineData(FileShare.Read)]
    public async Task UsingTheFilesVersion_ReplacesNothing_UntilTheEditsAreInHistory(FileShare othersMay)
    {
        bool useHistory = AppUtilities.TextGrabSettings.UseHistory;
        AppUtilities.TextGrabSettings.UseHistory = true;
        Directory.CreateDirectory(Path.GetDirectoryName(textHistoryFile)!);
        File.WriteAllText(textHistoryFile, "[]");
        using HistoryService service = new();
        (EditTextWindow window, string path) = await Conflict();
        window.StartHistorySync(service, clock);
        try
        {
            using (File.Open(textHistoryFile, FileMode.Open, FileAccess.Read, othersMay))
                Click(window, "FileNoticeUseButton");

            Assert.Equal("mine\r\ntwo\r\n", RawText(window));
            Assert.Contains("couldn't be saved to history", NoticeText(window));
            AssertUnsaved(window);

            Click(window, "FileNoticeUseButton");

            AssertNoNotice(window);
            AssertSaved(window);
            Assert.Equal(File.ReadAllText(path), RawText(window));
            using HistoryService reopened = new();
            Assert.Equal("mine\r\ntwo\r\n", Assert.Single(reopened.GetEditWindows()).TextContent);
        }
        finally
        {
            window.StopHistorySync();
            AppUtilities.TextGrabSettings.UseHistory = useHistory;
        }
    }

    /// <summary>However narrow the window is, the buttons can be reached and there is room left to edit in.</summary>
    [WpfTheory]
    [InlineData(200, 350)]
    [InlineData(350, 220)]
    [InlineData(480, 160)]
    [InlineData(600, 140)]
    [InlineData(800, 120)]
    [InlineData(1400, 80)]
    public void ANotice_FitsTheWindow(double width, double tallest)
    {
        EditTextWindow window = CreateWindow("text");
        window.Resources.MergedDictionaries.Add(new ThemesDictionary { Theme = ApplicationTheme.Light });
        window.Resources.MergedDictionaries.Add(new ControlsDictionary());

        // The longest texts and the most buttons that are shown together.
        ShowNotice("HistoryNotice", "This text also changed somewhere else. Your version is now saved as a separate history item.",
            "Open", "Use", "Dismiss");
        ShowNotice("FileNotice", "meeting notes.txt was changed outside this window, in the same places as your unsaved edits. Your text here hasn't changed.",
            "Open", "Use", "Keep", "Dismiss");
        LayOut(window, width);

        CheckNotice("HistoryNotice");
        CheckNotice("FileNotice");

        void ShowNotice(string notice, string text, params string[] buttons)
        {
            ((TextBlock)window.FindName($"{notice}Text")).Text = text;
            foreach (ButtonBase button in Buttons(notice))
                button.Visibility = buttons.Any(name => button.Name == $"{notice}{name}Button") ? Visibility.Visible : Visibility.Collapsed;
            Bar(notice).Visibility = Visibility.Visible;
        }

        void CheckNotice(string notice)
        {
            Border bar = Bar(notice);
            Assert.InRange(bar.ActualHeight, 30, tallest);
            foreach (ButtonBase button in Buttons(notice).Where(button => button.Visibility == Visibility.Visible))
            {
                Rect bounds = button.TransformToAncestor(bar).TransformBounds(new Rect(button.RenderSize));
                Assert.True(bounds.Width > 20 && bounds.Height > 20, $"{button.Name} has no size.");
                Assert.True(new Rect(bar.RenderSize).Contains(bounds), $"{button.Name} is cut off: {bounds} in {bar.RenderSize}.");
            }
        }

        Border Bar(string notice) => (Border)window.FindName($"{notice}Bar");

        IEnumerable<ButtonBase> Buttons(string notice) => new[] { "Open", "Use", "SaveAsNew", "Close", "Keep", "Save", "Dismiss" }
            .Select(name => window.FindName($"{notice}{name}Button")).OfType<ButtonBase>();
    }

    [WpfFact]
    public async Task ADismissedNotice_StaysAway_UntilTheFileChangesAgain()
    {
        (EditTextWindow window, string path) = await Conflict();
        Click(window, "FileNoticeDismissButton");

        await window.CheckOpenedFileAsync();
        AssertNoNotice(window);

        await ChangeFile(window, path, "theirs again\r\ntwo\r\n");
        Assert.Contains("same places", NoticeText(window));

        // Taken back: there is nothing left to choose.
        await ChangeFile(window, path, "one\r\ntwo\r\n");
        AssertNoNotice(window);
        Assert.Equal("mine\r\ntwo\r\n", RawText(window));
    }

    [WpfFact]
    public async Task Saving_NeverWritesOverAChangeNobodyHasSeen()
    {
        (EditTextWindow window, string path) = await Open("notes.txt", "one\r\ntwo\r\n");
        Edit(window, "one", "mine");
        File.WriteAllText(path, "theirs\r\ntwo\r\n");

        // Before the window has noticed.
        Save(window);

        Assert.Equal("theirs\r\ntwo\r\n", File.ReadAllText(path));
        Assert.Contains("wasn't saved", NoticeText(window));
        AssertUnsaved(window);

        Click(window, "FileNoticeKeepButton");
        Assert.Equal("mine\r\ntwo\r\n", File.ReadAllText(path));
        AssertNoNotice(window);
        AssertSaved(window);
    }

    [WpfFact]
    public async Task Saving_WaitsForAFileAnotherAppHasLocked()
    {
        (EditTextWindow window, string path) = await Open("notes.txt", "one\r\ntwo\r\n");
        Edit(window, "one", "mine");

        using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Save(window);

        Assert.Contains("in use by another app", NoticeText(window));
        Assert.Equal("one\r\ntwo\r\n", File.ReadAllText(path));
        AssertUnsaved(window);

        Click(window, "FileNoticeSaveButton");
        Assert.Equal("mine\r\ntwo\r\n", File.ReadAllText(path));
        AssertNoNotice(window);
        AssertSaved(window);
    }

    [WpfFact]
    public async Task Saving_TakesInAChangeElsewhereFirst()
    {
        (EditTextWindow window, string path) = await Open("notes.txt", "one\r\ntwo\r\nthree\r\n");
        Edit(window, "one", "mine");
        File.WriteAllText(path, "one\r\ntwo\r\ntheirs\r\n");

        Save(window);

        Assert.Equal("mine\r\ntwo\r\ntheirs\r\n", File.ReadAllText(path));
        Assert.Equal("mine\r\ntwo\r\ntheirs\r\n", RawText(window));
        AssertSaved(window);
    }

    [WpfTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ARewrite_IsAskedAbout_EvenWithNothingUnsaved(bool isCleared)
    {
        string before = Lines("line", 30);
        string after = isCleared ? string.Empty : Lines("other", 30);
        (EditTextWindow window, string path) = await Open("notes.txt", before);

        await ChangeFile(window, path, after);

        Assert.Equal(before, RawText(window));
        Assert.Contains("Most of notes.txt", NoticeText(window));

        Click(window, "FileNoticeUseButton");
        Assert.Equal(after, RawText(window));
        AssertNoNotice(window);
        AssertSaved(window);
    }

    [WpfFact]
    public async Task ADeletedFile_LeavesTheText_AndCanBeSavedAgain()
    {
        (EditTextWindow window, string path) = await Open("notes.txt", "one\r\n");
        File.Delete(path);

        // It may only be being replaced.
        await window.CheckOpenedFileAsync();
        AssertNoNotice(window);

        clock.Advance(TimeSpan.FromSeconds(1));
        await WaitUntil(() => IsNoticeShown(window));
        Assert.Contains("deleted or moved", NoticeText(window));
        Assert.Equal("one\r\n", RawText(window));
        AssertUnsaved(window);

        Click(window, "FileNoticeSaveButton");
        Assert.Equal("one\r\n", File.ReadAllText(path));
        AssertNoNotice(window);
        AssertSaved(window);
    }

    [WpfFact]
    public async Task ADeletedFileThatComesBack_IsFollowedAgain()
    {
        (EditTextWindow window, string path) = await Open("notes.txt", "one\r\n");
        File.Delete(path);
        await window.CheckOpenedFileAsync();
        await window.CheckOpenedFileAsync();
        Assert.Contains("deleted or moved", NoticeText(window));

        await ChangeFile(window, path, "one\r\ntwo\r\n");

        AssertNoNotice(window);
        AssertSaved(window);
        Assert.Equal("one\r\ntwo\r\n", RawText(window));
    }

    [WpfFact]
    public async Task AChange_WaitsForAPauseInTyping()
    {
        (EditTextWindow window, string path) = await Open("notes.txt", "one\r\ntwo\r\nthree\r\n");
        Edit(window, "one", "typing");

        await ChangeFile(window, path, "one\r\ntwo\r\ntheirs\r\n");
        Assert.Equal("typing\r\ntwo\r\nthree\r\n", RawText(window));

        clock.Advance(TimeSpan.FromSeconds(1));
        await WaitUntil(() => RawText(window) == "typing\r\ntwo\r\ntheirs\r\n");
    }

    /// <summary>Lines added above the view move the text down, but not on the screen.</summary>
    [WpfTheory]
    [InlineData("long.txt")]
    [InlineData("long.cs")]
    [InlineData("long.md")]
    public async Task AChangeAboveTheView_KeepsTheSameLinesInView(string name)
    {
        string separator = name.EndsWith(".md") ? "\r\n\r\n" : "\r\n";
        string[] lines = [.. Enumerable.Range(0, 300).Select(n => $"Line {n} of the text")];
        (EditTextWindow window, string path) = await Open(name, string.Join(separator, lines));
        LayOut(window);
        ScrollViewer viewer = Viewer(window);
        viewer.ScrollToVerticalOffset(2000);
        LayOut(window);
        double before = viewer.VerticalOffset;
        Assert.InRange(before, 1900, 2100);
        string topLine = TopLine(window);

        await ChangeFile(window, path, string.Join(separator, lines[..10].Concat(Enumerable.Repeat("added", 5)).Concat(lines[10..^1]).Append("changed end")));
        LayOut(window);

        AssertNoNotice(window);
        Assert.Contains("changed end", window.Session.Text);
        Assert.Equal(topLine, TopLine(window));
        Assert.True(viewer.VerticalOffset > before, "The added lines are above the view, so it has to move down with the text.");
    }

    [WpfFact]
    public async Task AChange_KeepsTheSelection_BetweenTwoChanges()
    {
        (EditTextWindow window, string path) = await Open("notes.txt", "one\r\ntwo\r\nthree\r\nfour\r\n");
        window.Session.Selection = new("one\r\ntwo\r\n".Length, "three".Length);

        await ChangeFile(window, path, "zero\r\none\r\ntwo\r\nthree\r\nFOUR\r\n");

        Assert.Equal("three", window.Session.SelectedText);
    }

    [WpfFact]
    public async Task AChange_KeepsTheMarkdownSelection_InAListAndATable()
    {
        (EditTextWindow window, string path) = await Open("notes.md", "1. first\r\n2. the second\r\n\r\n| a | b |\r\n| --- | --- |\r\n| cell | other |\r\n");
        RichTextBox editor = MarkdownEditor(window);
        SelectInMarkdown(editor, "second");

        await ChangeFile(window, path, "Intro\r\n\r\n1. first\r\n2. added\r\n3. the second\r\n\r\n| a | b |\r\n| --- | --- |\r\n| cell | other |\r\n");
        Assert.Equal("second", editor.Selection.Text);

        SelectInMarkdown(editor, "other");
        await ChangeFile(window, path, "1. first\r\n2. added\r\n3. the second\r\n\r\n| a | b |\r\n| --- | --- |\r\n| new | row |\r\n| cell | other |\r\n");
        Assert.Equal("other", editor.Selection.Text);
        AssertSaved(window);
    }

    [WpfFact]
    public async Task OpeningAnotherFile_ForgetsTheFirst()
    {
        (EditTextWindow window, string first) = await Conflict();
        string second = Path.Combine(files, "second.txt");
        File.WriteAllText(second, "second");

        await window.OpenPath(second);
        AssertNoNotice(window);

        File.WriteAllText(first, "changed again");
        await window.CheckOpenedFileAsync();
        Assert.Equal("second", RawText(window));
        AssertSaved(window);
    }

    /// <summary>The ways apps save: in place, by replacing the file, and by deleting it first.</summary>
    [WpfTheory]
    [InlineData("write")]
    [InlineData("replace")]
    [InlineData("delete")]
    public async Task TheWatcher_NoticesEveryWayOfSaving(string how)
    {
        (EditTextWindow window, string path) = await Open("notes.txt", "one\r\n");
        string temporary = path + ".tmp";
        const string after = "one\r\ntwo\r\n";
        if (how == "write")
        {
            File.WriteAllText(path, after);
        }
        else
        {
            File.WriteAllText(temporary, after);
            if (how == "delete")
                File.Delete(path);
            File.Move(temporary, path, overwrite: true);
        }

        await WaitUntil(() => RawText(window) == after, advance: true);
        AssertNoNotice(window);
        AssertSaved(window);
    }

    [WpfFact]
    public async Task TheWatcher_FollowsAFileSavedUnderAnotherName_AndStopsWithTheWindow()
    {
        (EditTextWindow window, string first) = await Open("notes.txt", "one\r\n");
        string second = Path.Combine(files, "second.txt");
        File.WriteAllText(second, "one\r\n");
        await window.OpenPath(second);

        File.WriteAllText(second, "one\r\ntwo\r\n");
        await WaitUntil(() => RawText(window) == "one\r\ntwo\r\n", advance: true);

        window.StopFileSync();
        File.WriteAllText(second, "one\r\ntwo\r\nthree\r\n");
        await Task.Delay(300);
        clock.Advance(TimeSpan.FromSeconds(5));
        DoEvents();
        Assert.Equal("one\r\ntwo\r\n", RawText(window));
        Assert.True(File.Exists(first));
    }

    /// <summary>Starting to watch a folder on a network that doesn't answer takes some 20 seconds.</summary>
    [WpfFact]
    public async Task AFolderThatDoesNotAnswer_HoldsUpNothing_AndAChangeMadeMeanwhileIsShown()
    {
        using UnansweredWatcher watcher = new();
        (EditTextWindow window, string path) = await OpenUnanswered(watcher);

        // Coming back to the window meanwhile neither waits nor starts another wait.
        window.CheckOpenedFileOnActivation();
        window.CheckOpenedFileOnActivation();
        DoEvents();
        Assert.Equal(1, watcher.Starts);

        File.WriteAllText(path, "one\r\ntwo\r\n");
        watcher.Answer();

        // The watcher has nothing to report: that was before it ran.
        await WaitUntil(() => RawText(window) == "one\r\ntwo\r\n");
        window.StopFileSync();
        await watcher.Disposed.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(watcher.WasUsedOnTheUiThread);
    }

    [WpfFact]
    public async Task LeavingAFolderThatDoesNotAnswer_HoldsUpNothing()
    {
        using UnansweredWatcher watcher = new();
        (EditTextWindow window, _) = await OpenUnanswered(watcher);
        string second = Path.Combine(files, "second.txt");
        File.WriteAllText(second, "second");

        await window.OpenPath(second);

        Assert.Equal("second", RawText(window));
        Assert.False(watcher.Disposed.IsCompleted);
        watcher.Answer();
        await watcher.Disposed.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(watcher.WasUsedOnTheUiThread);
    }

    private async Task<(EditTextWindow Window, string Path)> OpenUnanswered(UnansweredWatcher watcher)
    {
        string path = Path.Combine(files, "notes.txt");
        File.WriteAllText(path, "one\r\n");
        EditTextWindow window = CreateWindow(string.Empty);
        windows.Add(window);
        window.CreateOpenedFileWatcher = (_, _) => watcher;
        window.StartFileSync(clock);
        await window.OpenPath(path);
        Assert.Equal("one\r\n", RawText(window));
        await WaitUntil(() => watcher.Starts > 0 || watcher.WasUsedOnTheUiThread);
        return (window, path);
    }

    /// <summary>
    /// Like a <see cref="FolderWatcherService"/> whose folder doesn't answer: starting it waits for that, and so
    /// does disposing it. On the test's own thread it only notes that it would have.
    /// </summary>
    private sealed class UnansweredWatcher : ITriggerSource
    {
        private readonly int uiThread = Environment.CurrentManagedThreadId;
        private readonly ManualResetEventSlim answered = new();
        private readonly TaskCompletionSource disposed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int starts;

        public event EventHandler<TriggerPayload>? Triggered { add { } remove { } }

        public int Starts => Volatile.Read(ref starts);

        public bool WasUsedOnTheUiThread { get; private set; }

        public Task Disposed => disposed.Task;

        public void Answer() => answered.Set();

        public void Start()
        {
            if (IsOnUiThread())
                return;

            Interlocked.Increment(ref starts);
            answered.Wait(TimeSpan.FromSeconds(30));
        }

        public void Stop() { }

        public void Dispose()
        {
            // The test's own "using", which comes last. A test that failed may have left a thread waiting.
            if (IsOnUiThread())
            {
                answered.Set();
                return;
            }

            answered.Wait(TimeSpan.FromSeconds(30));
            disposed.TrySetResult();
        }

        private bool IsOnUiThread()
        {
            if (Environment.CurrentManagedThreadId != uiThread)
                return false;

            WasUsedOnTheUiThread = true;
            return true;
        }
    }

    private async Task<(EditTextWindow Window, string Path)> Open(string name, string text)
    {
        string path = Path.Combine(files, name);
        File.WriteAllText(path, text);
        EditTextWindow window = CreateWindow(string.Empty);
        windows.Add(window);
        window.StartFileSync(clock);
        await window.OpenPath(path);

        // The window isn't loaded, so opening a file only notes the mode. Loading applies it.
        if (window.Session.Mode is EtwEditorMode mode and not EtwEditorMode.Text)
            SwitchMode(window, mode);
        DoEvents();
        clock.Advance(TimeSpan.FromSeconds(2));
        await window.CheckOpenedFileAsync();
        LayOut(window);
        AssertNoNotice(window);
        AssertSaved(window);
        return (window, path);
    }

    private async Task<(EditTextWindow Window, string Path)> Conflict()
    {
        (EditTextWindow window, string path) = await Open("notes.txt", "one\r\ntwo\r\n");
        Edit(window, "one", "mine");
        clock.Advance(TimeSpan.FromSeconds(2));
        await ChangeFile(window, path, "theirs\r\ntwo\r\n");
        Assert.Equal("mine\r\ntwo\r\n", RawText(window));
        Assert.Contains("same places", NoticeText(window));
        return (window, path);
    }

    private static async Task ChangeFile(EditTextWindow window, string path, string text)
    {
        File.WriteAllText(path, text);
        await window.CheckOpenedFileAsync();
        DoEvents();
    }

    /// <summary>Changes text as typing in the mode's own editor does.</summary>
    private static void Edit(EditTextWindow window, string oldText, string newText)
    {
        switch (window.Session.Mode)
        {
            case EtwEditorMode.Markdown:
                RichTextBox editor = MarkdownEditor(window);
                SelectInMarkdown(editor, oldText);
                editor.Selection.Text = newText;
                break;
            case EtwEditorMode.Code:
                CodeEditor(window).Document.Replace(CodeEditor(window).Text.IndexOf(oldText, StringComparison.Ordinal), oldText.Length, newText);
                break;
            default:
                TextBox box = RawTextBox(window);
                box.Select(box.Text.IndexOf(oldText, StringComparison.Ordinal), oldText.Length);
                box.SelectedText = newText;
                break;
        }

        DoEvents();
        AssertUnsaved(window);
    }

    private static void SelectInMarkdown(RichTextBox editor, string text)
    {
        for (TextPointer? position = editor.Document.ContentStart; position is not null; position = position.GetNextContextPosition(LogicalDirection.Forward))
        {
            if (position.GetPointerContext(LogicalDirection.Forward) != TextPointerContext.Text)
                continue;

            int index = position.GetTextInRun(LogicalDirection.Forward).IndexOf(text, StringComparison.Ordinal);
            if (index < 0)
                continue;

            editor.Selection.Select(position.GetPositionAtOffset(index), position.GetPositionAtOffset(index + text.Length));
            return;
        }

        Assert.Fail($"\"{text}\" is not in the document.");
    }

    private static int RowOf(EditTextWindow window, string firstCell) =>
        Grid(window).Items.OfType<System.Data.DataRowView>().ToList().FindIndex(row => row[0] as string == firstCell);

    private static ScrollViewer Viewer(EditTextWindow window) => WindowUtilities.GetScrollViewer(window.Session.Mode switch
    {
        EtwEditorMode.Markdown => MarkdownEditor(window),
        EtwEditorMode.Code => CodeEditor(window),
        _ => RawTextBox(window),
    })!;

    private static string TopLine(EditTextWindow window)
    {
        switch (window.Session.Mode)
        {
            case EtwEditorMode.Markdown:
                Paragraph paragraph = MarkdownEditor(window).GetPositionFromPoint(new Point(2, 2), true)!.Paragraph!;
                return new System.Windows.Documents.TextRange(paragraph.ContentStart, paragraph.ContentEnd).Text;
            case EtwEditorMode.Code:
                Text_Grab.Controls.CodeEditor editor = CodeEditor(window);
                return editor.Document.GetText(editor.TextArea.TextView.GetDocumentLineByVisualTop(editor.TextArea.TextView.ScrollOffset.Y));
            default:
                return RawTextBox(window).GetLineText(RawTextBox(window).GetFirstVisibleLineIndex());
        }
    }

    private static string Lines(string word, int count) => string.Concat(Enumerable.Range(0, count).Select(n => $"{word} {n}\r\n"));

    private static void Save(EditTextWindow window)
    {
        typeof(EditTextWindow).GetMethod("SaveBTN_Click", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .Invoke(window, [window, new RoutedEventArgs()]);
        DoEvents();
    }

    private static void Click(EditTextWindow window, string buttonName)
    {
        ButtonBase button = (ButtonBase)window.FindName(buttonName);
        Assert.Equal(Visibility.Visible, button.Visibility);
        button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, button));
        DoEvents();
    }

    private static bool IsNoticeShown(EditTextWindow window) => ((UIElement)window.FindName("FileNoticeBar")).Visibility == Visibility.Visible;

    private static string NoticeText(EditTextWindow window)
    {
        Assert.True(IsNoticeShown(window), "No notice is shown.");
        return ((TextBlock)window.FindName("FileNoticeText")).Text;
    }

    private static void AssertNoNotice(EditTextWindow window)
        => Assert.False(IsNoticeShown(window), $"Unexpected notice: {((TextBlock)window.FindName("FileNoticeText")).Text}");

    private static void AssertSaved(EditTextWindow window) => Assert.DoesNotContain("*", window.Title);

    private static void AssertUnsaved(EditTextWindow window) => Assert.Contains("*", window.Title);

    /// <summary>The file is read on another thread, and the file system reports changes when it gets to it.</summary>
    private async Task WaitUntil(Func<bool> condition, bool advance = false)
    {
        Stopwatch elapsed = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(elapsed.Elapsed < TimeSpan.FromSeconds(10), "It didn't happen in time.");
            await Task.Delay(20);
            if (advance)
                clock.Advance(TimeSpan.FromMilliseconds(100));
            DoEvents();
        }
    }
}
