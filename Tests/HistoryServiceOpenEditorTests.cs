using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Text_Grab;
using Text_Grab.Models;
using Text_Grab.Services;
using Text_Grab.Tests.Core;
using Text_Grab.Utilities;
using static Tests.EditTextWindowTestHost;

namespace Tests;

/// <summary>
/// An open Edit Text Window kept in step with its history item (sync H3): real windows and a real
/// HistoryService in a temporary profile, on a clock the test moves.
/// </summary>
public partial class HistoryServiceTests
{
    [WpfFact]
    public void Autosave_WaitsForFiveQuietSeconds_AndSavesOnce()
    {
        using OpenEditor editor = new("autosave-idle");
        EditTextWindow window = editor.OpenNew();

        for (int second = 0; second < 12; second += 3)
        {
            RawTextBox(window).AppendText("typing ");
            editor.Advance(3);
        }

        Assert.Empty(editor.Rows);
        editor.Advance(1.9);
        Assert.Empty(editor.Rows);

        editor.Advance(0.2);
        HistoryInfo saved = Assert.Single(editor.Rows);
        Assert.Equal("typing typing typing typing ", saved.TextContent);
        Assert.Equal(1, saved.SyncDraft!.Checkpoint);

        editor.Advance(60);
        Assert.Same(saved, Assert.Single(editor.Rows));
    }

    [WpfFact]
    public void TurningOnAutosave_SchedulesEditorsThatAreAlreadyDirty()
    {
        using OpenEditor editor = new("autosave-enabled-while-dirty", autosave: false);
        EditTextWindow untitled = editor.OpenNew();
        EditTextWindow bound = editor.Open(editor.Add("A"));
        RawTextBox(untitled).Text = "untitled draft";
        RawTextBox(bound).Clear();
        editor.Advance(6);
        Assert.Equal("A", Assert.Single(editor.Rows).TextContent);

        AppUtilities.TextGrabSettings.EtwAutosaveToHistory = true;
        editor.Advance(4.9);
        Assert.Equal("A", Assert.Single(editor.Rows).TextContent);

        editor.Advance(0.1);
        Assert.Equal(new[] { "", "untitled draft" }, editor.Rows.Select(row => row.TextContent).Order());
    }

    [WpfFact]
    public void TurningOffAutosave_CancelsThePendingTimer()
    {
        using OpenEditor editor = new("autosave-disabled-while-pending");
        EditTextWindow window = editor.OpenNew();
        RawTextBox(window).Text = "draft";
        editor.Advance(3);
        Assert.NotNull(GetPrivateField<ITimer?>(window, "historyAutosaveTimer"));

        AppUtilities.TextGrabSettings.EtwAutosaveToHistory = false;
        Assert.Null(GetPrivateField<ITimer?>(window, "historyAutosaveTimer"));
        editor.Advance(6);
        Assert.Empty(editor.Rows);
    }

    /// <summary>Paste, undo and redo are edits. Moving the caret and loading an item are not.</summary>
    [WpfFact]
    public void Autosave_CountsEveryEdit_AndOnlyEdits()
    {
        using OpenEditor editor = new("autosave-edits");
        HistoryInfo item = editor.Add("A");
        EditTextWindow window = editor.Open(item);
        TextBox box = RawTextBox(window);

        box.Select(1, 0);
        editor.Advance(10);
        Assert.Same(item, Assert.Single(editor.Rows));

        box.SelectedText = " pasted";
        editor.Advance(6);
        Assert.Equal("A pasted", Assert.Single(editor.Rows).TextContent);
        Assert.Equal(item.ID, Assert.Single(editor.Rows).ID);

        Assert.True(box.Undo());
        editor.Advance(6);
        Assert.Equal("A", Assert.Single(editor.Rows).TextContent);
        Assert.Equal(2, Assert.Single(editor.Rows).SyncDraft!.Checkpoint);

        // Typed and taken back within the five seconds: nothing new.
        HistoryInfo last = Assert.Single(editor.Rows);
        box.AppendText("x");
        Assert.True(box.Undo());
        editor.Advance(6);
        Assert.Same(last, Assert.Single(editor.Rows));
    }

    [WpfFact]
    public void Autosave_WaitsForAnInputMethodToFinish()
    {
        using OpenEditor editor = new("autosave-ime");
        EditTextWindow window = editor.OpenNew();
        TextBox box = RawTextBox(window);

        RaiseComposition(box, TextCompositionManager.PreviewTextInputStartEvent);
        box.AppendText("にh");
        editor.Advance(30);
        Assert.Empty(editor.Rows);

        box.Text = "日本";
        RaiseComposition(box, TextCompositionManager.PreviewTextInputEvent);
        editor.Advance(6);
        Assert.Equal("日本", Assert.Single(editor.Rows).TextContent);
    }

    [WpfTheory]
    [InlineData(EtwEditorMode.Text)]
    [InlineData(EtwEditorMode.Code)]
    [InlineData(EtwEditorMode.Markdown)]
    public void Autosave_SavesWhatTheModesOwnEditorHolds(EtwEditorMode mode)
    {
        using OpenEditor editor = new($"autosave-{mode}");
        EditTextWindow window = editor.Open(editor.Add("# Title\r\n\r\nText", mode));
        editor.Advance(10);
        Assert.Null(Assert.Single(editor.Rows).SyncDraft);

        EditAsTheUser(window, mode, " more");
        editor.Advance(6);

        HistoryInfo saved = Assert.Single(editor.Rows);
        Assert.Contains("more", saved.TextContent);
        Assert.Equal(mode, saved.EditorMode);
        Assert.Equal(1, saved.SyncDraft!.Checkpoint);

        // Saving doesn't count as an edit, or it would save again every five seconds.
        editor.Advance(30);
        window.SaveWindowTextToHistoryIfNeeded();
        Assert.Same(saved, Assert.Single(editor.Rows));
    }

    /// <summary>
    /// The Markdown editor writes hard line breaks its own way, and the spreadsheet quotes cells and ends
    /// rows its own way. Opening and closing such an item must not make a new version of it, and neither may
    /// the checks on the way.
    /// </summary>
    [WpfTheory]
    [InlineData("one\r\ntwo\r\n\r\n* a\r\n* b", EtwEditorMode.Markdown)]
    [InlineData("Part\tQty\r\nBolt\t1", EtwEditorMode.Spreadsheet)]
    [InlineData("\"Part\",Qty\nBolt,\"1\"\nNut\n", EtwEditorMode.Spreadsheet)]
    [InlineData("var x = 1;", EtwEditorMode.Code)]
    [InlineData("plain", EtwEditorMode.Text)]
    public void AnItemOpenedAndClosed_KeepsItsVersion(string text, EtwEditorMode mode)
    {
        using OpenEditor editor = new($"unedited-{mode}");
        HistoryInfo item = editor.Add(text, mode);
        EditTextWindow window = editor.Open(item);

        _ = window.AsHistoryItem();
        editor.Advance(10);
        window.SaveWindowTextToHistoryIfNeeded();

        HistoryInfo row = Assert.Single(editor.Rows);
        Assert.Equal(text, row.TextContent);
        Assert.Equal(item.CaptureDateTime, row.CaptureDateTime);
        Assert.Null(row.SyncDraft);
    }

    [WpfTheory]
    [InlineData(EtwEditorMode.Text)]
    [InlineData(EtwEditorMode.Code)]
    [InlineData(EtwEditorMode.Markdown)]
    public void APhonesEdit_ShowsInACleanWindow_WithoutBeingSavedAgain(EtwEditorMode mode)
    {
        using OpenEditor editor = new($"refresh-{mode}");
        HistoryInfo item = editor.Add("first\r\n\r\nlast", mode);
        EditTextWindow window = editor.Open(item);
        window.Session.Selection = new(9, 2);

        HistoryInfo phone = editor.PhoneEdits(item, "first\r\n\r\nmiddle\r\n\r\nlast");
        DoEvents();

        Assert.Equal(phone.TextContent, window.Session.Text);
        Assert.Equal(phone.SyncRevision, window.HistoryBinding.SyncRevision);
        Assert.Equal(Visibility.Collapsed, Notice(window).Visibility);
        if (mode != EtwEditorMode.Markdown)
            Assert.Equal("la", window.Session.SelectedText);
        if (mode == EtwEditorMode.Code)
            Assert.Equal(phone.TextContent, CodeEditor(window).Text);
        if (mode == EtwEditorMode.Markdown)
            Assert.Contains("middle", RenderedMarkdown(window));

        editor.Advance(30);
        Assert.Same(phone, Assert.Single(editor.Rows));

        // Closing may add how the window looked, but it is still the phone's version.
        window.SaveWindowTextToHistoryIfNeeded();
        AssertSameVersion(phone, Assert.Single(editor.Rows));
    }

    /// <summary>Where the selection is after text was inserted before it, at its start, inside it and after it.</summary>
    [WpfTheory]
    [InlineData("new one two three", 8, 3)]
    [InlineData("one new two three", 8, 3)]
    [InlineData("one twnewo three", 4, 6)]
    [InlineData("one two new three", 4, 3)]
    [InlineData("one  three", 4, 0)]
    public void APhonesEdit_KeepsTheSelection(string text, int start, int length)
    {
        using OpenEditor editor = new($"refresh-selection-{start}-{length}-{text.Length}");
        HistoryInfo item = editor.Add("one two three");
        EditTextWindow window = editor.Open(item);
        window.Session.Selection = new(4, 3);

        editor.PhoneEdits(item, text);
        DoEvents();

        Assert.Equal(text, RawText(window));
        Assert.Equal((start, length), (window.Session.Selection.Start, window.Session.Selection.Length));
    }

    [WpfFact]
    public void APhonesEdit_CanBeUndone_LikeAnyEdit()
    {
        using OpenEditor editor = new("refresh-undo");
        HistoryInfo item = editor.Add("A");
        EditTextWindow window = editor.Open(item);
        editor.PhoneEdits(item, "A and B");
        DoEvents();

        Assert.True(RawTextBox(window).Undo());

        Assert.Equal("A", RawText(window));
        editor.Advance(6);
        Assert.Equal("A", Assert.Single(editor.Rows).TextContent);
        Assert.Equal("phone 1", Assert.Single(editor.Rows).SyncRevision);
    }

    /// <summary>Nothing is changed while the hub waits for its answer, and only the latest version is shown.</summary>
    [WpfFact]
    public void PhoneEdits_AreShownLater_AndTogether()
    {
        using OpenEditor editor = new("refresh-coalesce");
        HistoryInfo item = editor.Add("A");
        EditTextWindow window = editor.Open(item);
        int changes = 0;
        RawTextBox(window).TextChanged += (_, _) => changes++;

        HistoryInfo first = editor.PhoneEdits(item, "B");
        editor.PhoneEdits(first, "B2");
        Assert.Equal("A", RawText(window));

        DoEvents();
        Assert.Equal("B2", RawText(window));
        Assert.Equal(1, changes);
    }

    [WpfFact]
    public void APhonesEdit_OfAnotherItem_LeavesTheWindowAlone()
    {
        using OpenEditor editor = new("refresh-other");
        HistoryInfo other = editor.Add("same text");
        EditTextWindow window = editor.Open(editor.Add("same text"));

        editor.PhoneEdits(other, "changed");
        DoEvents();

        Assert.Equal("same text", RawText(window));
        Assert.Equal(Visibility.Collapsed, Notice(window).Visibility);
    }

    [WpfFact]
    public void AnEditedWindow_KeepsItsText_AndSavesItAsACopy()
    {
        using OpenEditor editor = new("conflict");
        HistoryInfo item = editor.Add("A");
        EditTextWindow window = editor.Open(item);
        RawTextBox(window).Text = "C";

        HistoryInfo phone = editor.PhoneEdits(item, "B");
        DoEvents();
        Assert.Equal("C", RawText(window));
        Assert.Contains("newer version", NoticeText(window));

        editor.Advance(6);

        Assert.Equal("C", RawText(window));
        Assert.Contains("separate history item", NoticeText(window));
        Assert.Same(phone, editor.Row(item.ID));
        HistoryInfo copy = editor.Row(window.HistoryBinding.Id)!;
        Assert.Equal("C", copy.TextContent);
        Assert.Equal(item.ID, copy.SyncDraft!.ConflictOf);
        EditTextWindow opened = Assert.IsType<EditTextWindow>(window.CreateHistoryNoticeWindow());
        Assert.Equal(copy.ID, opened.HistoryBinding.Id);
        Assert.Equal("C", RawText(opened));

        RawTextBox(window).Text = "C2";
        window.SaveWindowTextToHistoryIfNeeded();
        Assert.Equal("C2", editor.Row(copy.ID)!.TextContent);
        Assert.Equal(2, editor.Rows.Count);

        Click(window, "HistoryNoticeUseButton");
        Assert.Equal(item.ID, window.HistoryBinding.Id);
        Assert.Equal("B", RawText(window));
    }

    /// <summary>Autosave being off doesn't let closing a stale window write over the phone's edit.</summary>
    [WpfFact]
    public void WithAutosaveOff_AStaleWindowStillClosesIntoACopy_AndACleanOneStillRefreshes()
    {
        using OpenEditor editor = new("conflict-close", autosave: false);
        HistoryInfo item = editor.Add("A");
        EditTextWindow window = editor.Open(item);
        EditTextWindow clean = editor.Open(item);
        RawTextBox(window).Text = "C";
        HistoryInfo phone = editor.PhoneEdits(item, "B");
        editor.Advance(60);
        Assert.Same(phone, Assert.Single(editor.Rows));
        Assert.Equal("B", RawText(clean));

        window.SaveWindowTextToHistoryIfNeeded();
        clean.SaveWindowTextToHistoryIfNeeded();

        AssertSameVersion(phone, editor.Row(item.ID)!);
        Assert.Equal("C", editor.Row(window.HistoryBinding.Id)!.TextContent);
        Assert.Equal(2, editor.Rows.Count);
    }

    [WpfTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void OpeningAGrabWithATextCopy_KeepsTheGrabTextAndSavesUnderANewId(bool reuseWindow)
    {
        using OpenEditor editor = new("grab-with-text-copy", autosave: false);
        HistoryInfo textCopy = editor.Add("edited copy");
        HistoryInfo grab = ImageItem(textCopy.ID, "grab.bmp");
        grab.TextContent = "original grab";
        grab.BottomBarFileExtension = ".log";
        Assert.True(editor.Service.ApplyExternalUpsert(grab, HistorySyncList.Image, null, grab.ImagePath).Ok);

        EditTextWindow window;
        if (reuseWindow)
        {
            window = editor.Open(textCopy);
            textCopy = editor.PhoneEdits(textCopy, "latest text copy"); // Queue a refresh before changing documents.
            window.ShowHistoryItem(grab);
        }
        else
        {
            window = editor.Open(grab);
        }

        DoEvents();
        Assert.Equal("original grab", RawText(window));

        RawTextBox(window).AppendText(" with a new edit");
        window.SaveWindowTextToHistoryIfNeeded();
        editor.Service.FlushPendingWrites();

        using HistoryService reload = new();
        AssertSameVersion(textCopy, Assert.IsType<HistoryInfo>(reload.GetTextHistoryById(textCopy.ID)));
        HistoryInfo saved = Assert.Single(reload.GetEditWindows(), row => row.ID != grab.ID);
        Assert.Equal("original grab with a new edit", saved.TextContent);
        Assert.Equal(".log", saved.BottomBarFileExtension);
        HistoryInfo reloadedGrab = Assert.IsType<HistoryInfo>(reload.GetImageHistoryById(grab.ID));
        AssertSameVersion(grab, reloadedGrab);
        Assert.Equal("grab.bmp", reloadedGrab.ImagePath);

        EditTextWindow textWindow = editor.Open(textCopy);
        HistoryInfo refreshed = editor.PhoneEdits(textCopy, "newer text copy");
        DoEvents();
        Assert.Equal(refreshed.TextContent, RawText(textWindow));
    }

    /// <summary>Only the hub's word that it has the checkpoint lets a newer version replace saved work.</summary>
    [WpfTheory]
    [InlineData(true)]
    [InlineData(false)]
    public void AfterACheckpoint_APhonesEditIsShown_OnlyWithProof(bool proven)
    {
        using OpenEditor editor = new($"proof-{proven}");
        HistoryInfo item = editor.Add("A");
        EditTextWindow window = editor.Open(item);
        RawTextBox(window).Text = "C";
        editor.Advance(6);
        HistoryInfo checkpoint = editor.Row(item.ID)!;
        HistorySyncDraft draft = checkpoint.SyncDraft!;

        HistoryInfo phone = editor.PhoneEdits(checkpoint, "C and B",
            proven ? new HistorySyncCheckpoint(draft.Id, draft.Checkpoint) : null);
        DoEvents();

        Assert.Equal(proven ? "C and B" : "C", RawText(window));
        Assert.Equal(proven ? Visibility.Collapsed : Visibility.Visible, Notice(window).Visibility);

        // Without proof, the checkpoint is nowhere in history any more, so it is put back as a copy.
        editor.Advance(6);
        Assert.Same(phone, editor.Row(item.ID));
        Assert.Equal(proven ? 1 : 2, editor.Rows.Count);
        Assert.Equal(proven ? null : "C", editor.Row(draft.Id)?.TextContent);
    }

    /// <summary>The hub made the copy, from an older checkpoint. The window goes on in it with its own text.</summary>
    [WpfTheory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public void ACopyTheHubMade_IsContinued_WithoutShowingItsOlderText(bool newerTextWasCheckpointed, bool autosaveOnAdoption)
    {
        using OpenEditor editor = new("hub-copy");
        HistoryInfo item = editor.Add("A");
        EditTextWindow window = editor.Open(item);
        RawTextBox(window).Text = "C";
        editor.Advance(6);
        HistoryInfo checkpoint = editor.Row(item.ID)!;
        RawTextBox(window).Text = "C2";

        HistoryInfo beforePhoneEdit = checkpoint;
        if (newerTextWasCheckpointed)
        {
            editor.Advance(6);
            beforePhoneEdit = Assert.IsType<HistoryInfo>(editor.Row(item.ID));
            Assert.Equal("C2", beforePhoneEdit.TextContent);
            Assert.True(editor.Service.FlushPendingWrites());
        }

        AppUtilities.TextGrabSettings.EtwAutosaveToHistory = autosaveOnAdoption;
        HistoryInfo phone = editor.PhoneEdits(beforePhoneEdit, "B");
        editor.HubCopies(checkpoint);
        DoEvents();

        Assert.Equal("C2", RawText(window));
        Assert.Equal(checkpoint.SyncDraft!.Id, window.HistoryBinding.Id);
        Assert.Contains("separate history item", NoticeText(window));
        EditTextWindow opened = Assert.IsType<EditTextWindow>(window.CreateHistoryNoticeWindow());
        Assert.Equal(checkpoint.SyncDraft.Id, opened.HistoryBinding.Id);
        Assert.Equal("C", RawText(opened));

        editor.Advance(4);
        Assert.Equal("C", editor.Row(checkpoint.SyncDraft.Id)?.TextContent);
        editor.Advance(2);
        Assert.True(editor.Service.FlushPendingWrites());

        using HistoryService reopened = new();
        AssertSameVersion(phone, Assert.IsType<HistoryInfo>(reopened.GetTextHistoryById(item.ID)));
        HistoryInfo copy = Assert.IsType<HistoryInfo>(reopened.GetTextHistoryById(checkpoint.SyncDraft.Id));
        Assert.Equal(autosaveOnAdoption ? "C2" : "C", copy.TextContent);
        long expectedCheckpoint = autosaveOnAdoption ? beforePhoneEdit.SyncDraft!.Checkpoint + 1 : checkpoint.SyncDraft.Checkpoint;
        Assert.Equal(new HistorySyncDraft(copy.ID, expectedCheckpoint, item.ID), copy.SyncDraft);
        Assert.Equal(2, reopened.GetEditWindows().Count);
        Assert.Equal("C2", RawText(window));
    }

    [WpfTheory]
    [InlineData("C")]
    [InlineData("")]
    [InlineData(" \t ")]
    public void UsingTheNewerVersion_SavesTheDraftFirst(string draft)
    {
        using OpenEditor editor = new("use-newer", autosave: false);
        HistoryInfo item = editor.Add("A");
        EditTextWindow window = editor.Open(item);
        RawTextBox(window).Text = draft;
        editor.PhoneEdits(item, "B");
        DoEvents();

        Click(window, "HistoryNoticeUseButton");

        Assert.Equal("B", RawText(window));
        Assert.Equal(item.ID, window.HistoryBinding.Id);
        Assert.Equal(Visibility.Collapsed, Notice(window).Visibility);
        Assert.Equal(new[] { "B", draft }.Order(), editor.TextsOnDisk());
    }

    [WpfTheory]
    [InlineData("C")]
    [InlineData("")]
    [InlineData(" \t ")]
    public void UsingTheNewerVersion_ReplacesNothing_WhenTheDraftCannotBeSaved(string draft)
    {
        using OpenEditor editor = new("use-newer-fails", autosave: false);
        HistoryInfo item = editor.Add("A");
        EditTextWindow window = editor.Open(item);
        RawTextBox(window).Text = draft;
        editor.PhoneEdits(item, "B");
        DoEvents();
        editor.Service.FlushPendingWrites();

        using (new FileStream(editor.TextFile, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Click(window, "HistoryNoticeUseButton");
            Assert.Equal(draft, RawText(window));
            Assert.Contains("couldn't be saved", NoticeText(window));
            Assert.Equal(["B"], editor.TextsOnDisk());
        }

        Click(window, "HistoryNoticeUseButton");
        Assert.Equal("B", RawText(window));
        Assert.Equal(new[] { "B", draft }.Order(), editor.TextsOnDisk());
    }

    /// <summary>The Markdown editor can't take new text without losing its undo history, so it asks.</summary>
    [WpfFact]
    public void AMarkdownWindowWithUndoHistory_OffersTheNewerVersionInstead()
    {
        using OpenEditor editor = new("markdown-undo");
        EditTextWindow window = editor.Open(editor.Add("Text", EtwEditorMode.Markdown));
        EditAsTheUser(window, EtwEditorMode.Markdown, " more");
        editor.Advance(6);
        HistoryInfo checkpoint = Assert.Single(editor.Rows);
        Assert.True(MarkdownEditor(window).CanUndo);

        HistoryInfo phone = editor.PhoneEdits(checkpoint, "Text more and B",
            new HistorySyncCheckpoint(checkpoint.SyncDraft!.Id, 1));
        DoEvents();

        Assert.DoesNotContain("and B", window.Session.Text);
        Assert.Contains("newer version", NoticeText(window));

        // The newer version has the window's text in it, so there is nothing to copy.
        editor.Advance(6);
        Assert.Same(phone, Assert.Single(editor.Rows));
        Click(window, "HistoryNoticeUseButton");
        Assert.Contains("and B", window.Session.Text);
        Assert.Same(phone, Assert.Single(editor.Rows));
    }

    [WpfTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void ADeletedItem_StaysDeleted_UntilTheUserSavesItAgain(bool clearAll)
    {
        using OpenEditor editor = new($"deleted-{clearAll}");
        HistoryInfo item = editor.Add("A");
        EditTextWindow window = editor.Open(item);
        RawTextBox(window).Text = "C";

        if (clearAll)
            editor.Service.DeleteHistory();
        else
            editor.Service.RemoveTextHistoryItem(item);

        Assert.Contains("deleted", NoticeText(window));
        RawTextBox(window).Text = "C2";
        editor.Advance(30);
        window.SaveWindowTextToHistoryIfNeeded();
        Assert.Empty(editor.Rows);
        Assert.Equal("C2", RawText(window));

        Click(window, "HistoryNoticeSaveAsNewButton");
        HistoryInfo saved = Assert.Single(editor.Rows);
        Assert.Equal("C2", saved.TextContent);
        Assert.NotEqual(item.ID, saved.ID);
        Assert.Equal(Visibility.Collapsed, Notice(window).Visibility);
    }

    /// <summary>The save was due, but its window moved on before the UI thread got to it.</summary>
    [WpfTheory]
    [InlineData("delete")]
    [InlineData("other item")]
    [InlineData("history off")]
    [InlineData("autosave off")]
    [InlineData("closed")]
    public void ADueAutosave_IsDropped_WhenTheWindowMovedOn(string what)
    {
        using OpenEditor editor = new($"late-{what.Replace(' ', '-')}");
        HistoryInfo item = editor.Add("A");
        HistoryInfo other = editor.Add("other");
        EditTextWindow window = editor.Open(item);
        RawTextBox(window).Text = "C";
        editor.Clock.Advance(TimeSpan.FromSeconds(6));

        switch (what)
        {
            case "delete":
                editor.Service.RemoveTextHistoryItem(item);
                break;
            case "other item":
                window.ShowHistoryItem(other);
                break;
            case "history off":
                AppUtilities.TextGrabSettings.UseHistory = false;
                break;
            case "autosave off":
                AppUtilities.TextGrabSettings.EtwAutosaveToHistory = false;
                break;
            default:
                window.StopHistorySync();
                break;
        }

        DoEvents();
        editor.Advance(30);

        Assert.DoesNotContain(editor.Rows, row => row.TextContent == "C");
        Assert.Equal("other", editor.Row(other.ID)!.TextContent);
        Assert.Equal(what == "delete" ? null : "A", editor.Row(item.ID)?.TextContent);
    }

    [WpfFact]
    public void AClearedItem_IsSavedEmpty_ButABlankNewWindowIsNotSaved()
    {
        using OpenEditor editor = new("cleared");
        HistoryInfo item = editor.Add("A");
        EditTextWindow window = editor.Open(item);
        EditTextWindow blank = editor.OpenNew();
        RawTextBox(blank).Text = "  ";

        RawTextBox(window).Clear();
        editor.Advance(6);
        window.SaveWindowTextToHistoryIfNeeded();
        blank.SaveWindowTextToHistoryIfNeeded();

        HistoryInfo row = Assert.Single(editor.Rows);
        Assert.Equal((item.ID, string.Empty), (row.ID, row.TextContent));
    }

    /// <summary>Before H3, closing a cleared window left its item as it was. That stays so without autosave.</summary>
    [WpfFact]
    public void WithAutosaveOff_ClosingAClearedWindowLeavesItsItem()
    {
        using OpenEditor editor = new("cleared-off", autosave: false);
        HistoryInfo item = editor.Add("A");
        EditTextWindow window = editor.Open(item);
        RawTextBox(window).Clear();

        window.SaveWindowTextToHistoryIfNeeded();

        Assert.Same(item, Assert.Single(editor.Rows));
    }

    [WpfFact]
    public async Task ClosingAnEditor_QueuesTheLatestDraftWhileTheImageIndexIsBlocked()
    {
        TaskCompletionSource<HistoryFileStamp?> imageAttempted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource releaseImage = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using OpenEditor editor = new("close-during-image-write", autosave: false, service: new(WriteSnapshotAsync));
        HistoryInfo original = editor.Add("original");
        editor.Service.WriteHistory();
        EditTextWindow window = editor.Open(original);
        File.WriteAllText(editor.ImageFile, "[]");

        List<long> written = [];
        editor.Service.TextHistoryWritten += written.Add;
        long[] writtenBeforeImageReleased;
        try
        {
            using FileStream lockedImage = File.Open(editor.ImageFile, FileMode.Open, FileAccess.Read, FileShare.Read);
            SaveLocalHistoryItem(editor.Service, HistorySyncList.Image, "pending grab");
            RawTextBox(window).Text = "first draft";
            window.SaveWindowTextToHistoryIfNeeded();

            Assert.Null(await imageAttempted.Task.WaitAsync(HistoryWriteBarrier.Timeout));
            Assert.Equal(["first draft"], editor.TextsOnDisk());

            RawTextBox(window).Text = "latest draft";
            Assert.False(AttemptEditorClose(window));
            writtenBeforeImageReleased = [.. written];
        }
        finally
        {
            releaseImage.TrySetResult();
        }

        editor.Service.FlushPendingWrites();
        using HistoryService reopened = new();
        Assert.Equal("latest draft", reopened.GetTextHistoryById(original.ID)?.TextContent);
        Assert.Equal("pending grab", Assert.Single(reopened.GetRecentGrabs()).TextContent);
        Assert.Equal([1L], writtenBeforeImageReleased);
        Assert.Equal([1L, 2L], written);

        async Task<HistoryFileStamp?> WriteSnapshotAsync(HistoryInfo[] snapshot, string fileName, HistoryFileStamp? expected)
        {
            HistoryFileStamp? stamp = await HistoryFileUtilities.WriteHistorySnapshotAsync(snapshot, fileName, expected);
            if (fileName == "HistoryWithImage" && imageAttempted.TrySetResult(stamp))
                await releaseImage.Task.WaitAsync(HistoryWriteBarrier.Timeout);
            return stamp;
        }
    }

    [WpfFact]
    public async Task ClosingAnEditor_IsCanceledWhenTheLatestDraftCannotBeQueued()
    {
        TaskCompletionSource<HistoryFileStamp?> textPublished = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource releaseText = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using OpenEditor editor = new("close-before-publication-completes", autosave: false, service: new(WriteSnapshotAsync));
        HistoryInfo original = editor.Add("original");
        editor.Service.WriteHistory();
        EditTextWindow window = editor.Open(original);

        try
        {
            RawTextBox(window).Text = "first draft";
            window.SaveWindowTextToHistoryIfNeeded();
            Assert.NotNull(await textPublished.Task.WaitAsync(HistoryWriteBarrier.Timeout));
            Assert.Equal(["first draft"], editor.TextsOnDisk());

            RawTextBox(window).Text = "latest draft";
            Assert.True(AttemptEditorClose(window));
            Assert.Equal("latest draft", RawText(window));
            Assert.Contains("couldn't be saved", NoticeText(window));
        }
        finally
        {
            releaseText.TrySetResult();
        }

        editor.Service.FlushPendingWrites();
        Assert.False(AttemptEditorClose(window));
        editor.Service.FlushPendingWrites();
        Assert.Equal(["latest draft"], editor.TextsOnDisk());

        async Task<HistoryFileStamp?> WriteSnapshotAsync(HistoryInfo[] snapshot, string fileName, HistoryFileStamp? expected)
        {
            HistoryFileStamp? stamp = await HistoryFileUtilities.WriteHistorySnapshotAsync(snapshot, fileName, expected);
            // Leave the new stamp visible while the dispatcher can't yet account for the publication.
            if (snapshot.Any(row => row.TextContent == "first draft") && textPublished.TrySetResult(stamp))
                await releaseText.Task.WaitAsync(HistoryWriteBarrier.Timeout);
            return stamp;
        }
    }

    /// <summary>
    /// Another program keeps the history file to itself, and it has to be read again. Every way of saving on
    /// close has to notice, or the window closes and takes the only copy of its text with it.
    /// </summary>
    [WpfTheory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public void ClosingAnEditor_IsCanceledWhileHistoryCannotBeRead(bool autosave, bool isAlone)
    {
        using OpenEditor editor = new($"close-unreadable-{autosave}-{isAlone}", autosave) { IsAlone = isAlone };
        HistoryInfo item = editor.Add("original");
        EditTextWindow onlyLookedAt = editor.Open(item);
        EditTextWindow edited = editor.Open(item);
        EditTextWindow untitled = editor.OpenNew();
        RawTextBox(edited).Text = "edited";
        RawTextBox(untitled).Text = "untitled";
        editor.Service.ReleaseLoadedHistories();

        using (File.Open(editor.TextFile, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.True(onlyLookedAt.SaveWindowTextToHistoryIfNeeded());
            Assert.False(AttemptEditorClose(onlyLookedAt));

            foreach ((EditTextWindow window, string text) in new[] { (edited, "edited"), (untitled, "untitled") })
            {
                // By itself first: an exception while the window closes would take the test runner down.
                Assert.False(window.SaveWindowTextToHistoryIfNeeded());
                Assert.True(AttemptEditorClose(window));
                Assert.Equal(text, RawText(window));
                Assert.Contains("couldn't be saved", NoticeText(window));
            }

            // It may never get better, and then the user decides.
            Assert.False(AttemptEditorClose(edited, () => Click(edited, "HistoryNoticeCloseButton")));
        }

        Assert.False(AttemptEditorClose(untitled));
        editor.Service.FlushPendingWrites();
        Assert.Equal(["original", "untitled"], editor.TextsOnDisk());
    }

    /// <summary><b>Save to History</b> in the prompt on closing a file, while history can't be read or can't be replaced.</summary>
    [WpfTheory]
    [InlineData(FileShare.None)]
    [InlineData(FileShare.Read)]
    public async Task SavingAFileWindowToHistory_KeepsItOpen_UntilTheTextIsOnDisk(FileShare othersMay)
    {
        using OpenEditor editor = new($"file-to-history-{othersMay}");
        editor.Add("original");
        EditTextWindow window = editor.OpenNew();
        string path = Path.Combine(editor.Root, "notes.txt");
        File.WriteAllText(path, "from the file");
        await window.OpenPath(path);
        RawTextBox(window).AppendText(", edited");
        editor.Service.ReleaseLoadedHistories();

        using (File.Open(editor.TextFile, FileMode.Open, FileAccess.Read, othersMay))
        {
            Assert.False(window.SaveToHistoryBeforeClosing());
            Assert.Contains("couldn't be saved", NoticeText(window));
            Assert.Equal("from the file, edited", RawText(window));
        }

        Assert.True(window.SaveToHistoryBeforeClosing());
        Assert.Equal(Visibility.Collapsed, Notice(window).Visibility);
        Assert.Equal(["from the file, edited", "original"], editor.TextsOnDisk());
    }

    private static bool AttemptEditorClose(EditTextWindow window, Action? close = null)
    {
        string previousPlacement = AppUtilities.TextGrabSettings.EditTextWindowSizeAndPosition;
        bool? canceled = null;
        window.Closing += ObserveClose;
        try
        {
            (close ?? window.Close)();
            return Assert.IsType<bool>(canceled);
        }
        finally
        {
            window.Closing -= ObserveClose;
            AppUtilities.TextGrabSettings.EditTextWindowSizeAndPosition = previousPlacement;
        }

        void ObserveClose(object? sender, CancelEventArgs e)
        {
            canceled = e.Cancel;
            e.Cancel = true; // Skip Window_Closed, which saves the user's settings.
        }
    }

    /// <summary>
    /// With another Text Grab process, an item keeps the save it always had, on close only: no autosave, no
    /// refresh, and the item replaced as it was.
    /// </summary>
    [WpfTheory]
    [InlineData(EtwEditorMode.Text)]
    [InlineData(EtwEditorMode.Spreadsheet)]
    public void WithAnotherProcess_SavingIsAsItWas(EtwEditorMode mode)
    {
        using OpenEditor editor = new($"legacy-{mode}");
        editor.IsAlone = false;
        HistoryInfo item = editor.Add("a\tb", mode);
        EditTextWindow window = editor.Open(item);
        RawTextBox(window).Text = "C";

        editor.Advance(30);
        Assert.Same(item, Assert.Single(editor.Rows));
        editor.PhoneEdits(item, "B");
        editor.Advance(30);
        Assert.DoesNotContain("B", window.Session.Text);
        Assert.Equal(Visibility.Collapsed, Notice(window).Visibility);

        window.SaveWindowTextToHistoryIfNeeded();
        HistoryInfo row = Assert.Single(editor.Rows);
        Assert.Equal(item.ID, row.ID);
        Assert.NotEqual("B", row.TextContent);
        Assert.Null(row.SyncDraft);
    }

    /// <summary>
    /// Another process started after this window saved a checkpoint. Autosave and refresh stop, and
    /// closing still doesn't write over what the window hasn't seen.
    /// </summary>
    [WpfFact]
    public void WhenAnotherProcessStarts_AutosaveAndRefreshStop()
    {
        using OpenEditor editor = new("second-process");
        HistoryInfo item = editor.Add("A");
        EditTextWindow window = editor.Open(item);
        RawTextBox(window).Text = "C";
        editor.Advance(6);
        HistoryInfo checkpoint = Assert.Single(editor.Rows);

        editor.IsAlone = false;
        RawTextBox(window).Text = "C2";
        editor.Advance(30);
        Assert.Same(checkpoint, Assert.Single(editor.Rows));

        HistoryInfo phone = editor.PhoneEdits(checkpoint, "B");
        editor.Advance(30);
        Assert.Equal("C2", RawText(window));
        Assert.Equal(Visibility.Collapsed, Notice(window).Visibility);

        window.SaveWindowTextToHistoryIfNeeded();
        Assert.Same(phone, editor.Row(item.ID));
        Assert.Equal("C2", editor.Row(checkpoint.SyncDraft!.Id)!.TextContent);
    }

    /// <summary>The other process was there when the save and the refresh were due. Neither needs another edit.</summary>
    [WpfFact]
    public void WhenAnotherProcessEnds_TheWaitingSaveAndRefreshHappen()
    {
        using OpenEditor editor = new("second-process-ends");
        HistoryInfo item = editor.Add("A");
        HistoryInfo other = editor.Add("B");
        EditTextWindow edited = editor.Open(item);
        EditTextWindow clean = editor.Open(other);

        editor.IsAlone = false;
        RawTextBox(edited).Text = "C";
        editor.PhoneEdits(other, "B2");
        editor.Advance(30);
        Assert.Equal("A", editor.Row(item.ID)!.TextContent);
        Assert.Equal("B", RawText(clean));

        editor.IsAlone = true;
        editor.Advance(6);
        Assert.Equal("C", editor.Row(item.ID)!.TextContent);
        Assert.Equal("B2", RawText(clean));
    }

    /// <summary>The close path of a window that was never in history, with autosave off: it takes over an equal item.</summary>
    [WpfFact]
    public void WithAutosaveOff_ANewWindowStillTakesOverAnItemWithItsText()
    {
        using OpenEditor editor = new("legacy-same-text", autosave: false);
        HistoryInfo item = editor.Add("same");
        EditTextWindow window = editor.OpenNew();
        RawTextBox(window).Text = "same";
        editor.Advance(30);
        Assert.Same(item, Assert.Single(editor.Rows));

        window.SaveWindowTextToHistoryIfNeeded();

        Assert.Equal(item.ID, Assert.Single(editor.Rows).ID);
        Assert.NotSame(item, Assert.Single(editor.Rows));
    }

    [WpfFact]
    public async Task AFileWindow_IsNeverSavedToHistory_UnlessAsked()
    {
        using OpenEditor editor = new("file");
        HistoryInfo item = editor.Add("A");
        EditTextWindow window = editor.Open(item);
        string path = Path.Combine(editor.Root, "notes.txt");
        File.WriteAllText(path, "from the file");
        await window.OpenPath(path);
        RawTextBox(window).AppendText(", edited");

        editor.Advance(30);
        window.SaveWindowTextToHistoryIfNeeded();
        Assert.Same(item, Assert.Single(editor.Rows));

        // "Save to History" in the close prompt. The item the window showed before isn't this text's.
        window.SaveWindowTextToHistoryNow();
        Assert.Same(item, editor.Row(item.ID));
        Assert.Equal("from the file, edited", Assert.Single(editor.Rows, row => row.ID != item.ID).TextContent);
        Assert.Equal("from the file", File.ReadAllText(path));
    }

    /// <summary>A window on a branch that becomes a spreadsheet still can't write over the phone's edit.</summary>
    [WpfFact]
    public void ACheckpointedWindow_TurnedIntoASpreadsheet_AutosavesIntoACopy()
    {
        using OpenEditor editor = new("to-spreadsheet");
        HistoryInfo item = editor.Add("A");
        EditTextWindow window = editor.Open(item);
        RawTextBox(window).Text = "C";
        editor.Advance(6);
        SwitchMode(window, EtwEditorMode.Spreadsheet);
        HistoryInfo phone = editor.PhoneEdits(editor.Row(item.ID)!, "B");
        editor.Advance(30);
        Assert.Same(phone, editor.Row(item.ID));
        HistoryInfo copy = Assert.Single(editor.Rows, row => row.ID != item.ID);
        Assert.Equal(EtwEditorMode.Spreadsheet, copy.EditorMode);

        window.SaveWindowTextToHistoryIfNeeded();

        Assert.Same(phone, editor.Row(item.ID));
        AssertSameVersion(copy, Assert.Single(editor.Rows, row => row.ID != item.ID));
    }

    [WpfFact]
    public void TwoWindowsOnOneItem_NeverOverwriteEachOther()
    {
        using OpenEditor editor = new("two-windows");
        HistoryInfo item = editor.Add("A");
        EditTextWindow first = editor.Open(item);
        EditTextWindow second = editor.Open(item);
        RawTextBox(first).Text = "from the first";
        editor.Advance(6);
        RawTextBox(second).Text = "from the second";
        editor.Advance(6);

        Assert.Equal("from the first", editor.Row(item.ID)!.TextContent);
        Assert.Equal("from the second", editor.Row(second.HistoryBinding.Id)!.TextContent);
        Assert.Equal(2, editor.Rows.Count);
    }

    private static void AssertSameVersion(HistoryInfo expected, HistoryInfo actual) =>
        Assert.Equal(
            (expected.ID, expected.TextContent, expected.CaptureDateTime, expected.SyncRevision, expected.SyncDraft),
            (actual.ID, actual.TextContent, actual.CaptureDateTime, actual.SyncRevision, actual.SyncDraft));

    private static Border Notice(EditTextWindow window) => (Border)window.FindName("HistoryNoticeBar");

    private static string NoticeText(EditTextWindow window)
    {
        Assert.Equal(Visibility.Visible, Notice(window).Visibility);
        return ((TextBlock)window.FindName("HistoryNoticeText")).Text;
    }

    private static void Click(EditTextWindow window, string button)
    {
        Button control = (Button)window.FindName(button);
        Assert.Equal(Visibility.Visible, control.Visibility);
        control.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent, control));
    }

    private static void EditAsTheUser(EditTextWindow window, EtwEditorMode mode, string text)
    {
        switch (mode)
        {
            case EtwEditorMode.Markdown:
                MarkdownEditor(window).CaretPosition = MarkdownEditor(window).Document.ContentEnd;
                MarkdownEditor(window).CaretPosition.InsertTextInRun(text);
                break;
            case EtwEditorMode.Code:
                CodeEditor(window).Document.Insert(CodeEditor(window).Document.TextLength, text);
                break;
            default:
                RawTextBox(window).AppendText(text);
                break;
        }

        DoEvents();
    }

    private static void RaiseComposition(TextBox box, RoutedEvent routedEvent) =>
        box.RaiseEvent(new TextCompositionEventArgs(
            Keyboard.PrimaryDevice, new TextComposition(InputManager.Current, box, "に")) { RoutedEvent = routedEvent });

    /// <summary>A temporary profile, its history, the windows open on it, and the clock they save by.</summary>
    private sealed class OpenEditor : IDisposable
    {
        private readonly TemporaryProfile profile;
        private readonly bool previousAutosave;
        private readonly List<EditTextWindow> windows = [];
        private int revision;

        public OpenEditor(string name, bool autosave = true, HistoryService? service = null)
        {
            profile = TemporaryProfile.Create(name);
            previousAutosave = AppUtilities.TextGrabSettings.EtwAutosaveToHistory;
            AppUtilities.TextGrabSettings.EtwAutosaveToHistory = autosave;
            Service = service ?? ServiceWith(profile, text: [], images: null);
            Service.IsOnlyHistoryWriter = () => IsAlone;
            WriteHistoryFile(profile, "HistoryTextOnly.json", "[]"u8.ToArray());
        }

        public HistoryService Service { get; }

        public ManualTimeProvider Clock { get; } = new();

        public bool IsAlone { get; set; } = true;

        public string Root => profile.Root;

        public string TextFile => Path.Combine(profile.HistoryDirectory, "HistoryTextOnly.json");

        public string ImageFile => Path.Combine(profile.HistoryDirectory, "HistoryWithImage.json");

        public List<HistoryInfo> Rows => Service.GetEditWindows();

        public HistoryInfo? Row(string id) => Service.GetTextHistoryById(id);

        public string[] TextsOnDisk() =>
            [.. ReadHistoryFile(profile, "HistoryTextOnly.json").Select(row => row.GetProperty("TextContent").GetString()!).Order()];

        public HistoryInfo Add(string text, EtwEditorMode mode = EtwEditorMode.Text)
        {
            HistoryInfo row = SyncTextItem(Guid.NewGuid().ToString(), text);
            row.EditorMode = mode;
            Assert.True(Service.ApplyExternalUpsert(row, HistorySyncList.Text, null, null).Ok);
            return row;
        }

        /// <summary>A spreadsheet item as a window saves it, with its table. The width is the first column's.</summary>
        public HistoryInfo AddSheet(string text, double? columnWidth = null)
        {
            EditTextTableDocument table = EditTextTableDocument.CreateFromText(text);
            table.SetColumnWidth(0, columnWidth);
            HistoryInfo row = SyncTableItem(Guid.NewGuid().ToString(), text, table.SerializeToJson());
            Assert.True(Service.ApplyExternalUpsert(row, HistorySyncList.Text, null, null).Ok);
            return row;
        }

        /// <summary>A window as Window_Loaded leaves it: the item's mode applied, then started.</summary>
        public EditTextWindow Open(HistoryInfo item)
        {
            EditTextWindow window = new(item);
            LayOut(window);
            if (item.EditorMode != EtwEditorMode.Text)
                SwitchMode(window, item.EditorMode);

            return Start(window);
        }

        public EditTextWindow OpenNew() => Start(CreateWindow(string.Empty));

        /// <summary>What the hub sends when a phone changed the item: a new revision of the version it read.</summary>
        public HistoryInfo PhoneEdits(HistoryInfo read, string text, HistorySyncCheckpoint? accepted = null)
        {
            HistoryInfo row = read.ShallowCopy();
            row.TextContent = text;
            row.SyncRevision = $"phone {++revision}";
            row.CaptureDateTime = read.CaptureDateTime.AddSeconds(1);
            Assert.True(Service.ApplyExternalUpsert(row, HistorySyncList.Text, read.CaptureDateTime, null, accepted).Ok);
            return row;
        }

        /// <summary>What the hub sends when it finds that a checkpoint conflicts: the checkpoint, as its branch's copy.</summary>
        public void HubCopies(HistoryInfo checkpoint)
        {
            HistoryInfo row = checkpoint.ShallowCopy();
            row.ID = checkpoint.SyncDraft!.Id;
            row.SyncDraft = checkpoint.SyncDraft with { ConflictOf = checkpoint.ID };
            Assert.True(Service.ApplyExternalUpsert(row, HistorySyncList.Text, null, null).Ok);
        }

        /// <summary>Moves the clock a second at a time, letting the windows do what comes due.</summary>
        public void Advance(double seconds)
        {
            for (; seconds > 0; seconds -= 1)
            {
                Clock.Advance(TimeSpan.FromSeconds(Math.Min(seconds, 1)));
                DoEvents();
            }
        }

        public void Dispose()
        {
            foreach (EditTextWindow window in windows)
                window.StopHistorySync();

            Service.Dispose();
            AppUtilities.TextGrabSettings.EtwAutosaveToHistory = previousAutosave;
            profile.Dispose();
        }

        private EditTextWindow Start(EditTextWindow window)
        {
            windows.Add(window);
            window.StartHistorySync(Service, Clock);
            DoEvents();
            return window;
        }
    }
}
