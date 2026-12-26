using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation.Peers;
using Text_Grab.Core.Abstractions;
using Text_Grab.Core.Editing;
using Text_Grab.Core.Layouts;
using Text_Grab.Models;
using Text_Grab.Services;
using Text_Grab.Utilities;

namespace Text_Grab;

/// <summary>
/// Keeps an open window in step with its file when another app changes it. A change that loses nothing here
/// is shown right away, together with any unsaved edits; otherwise the window asks which version to keep.
/// See <c>docs/Open-File-Changes.md</c>.
/// </summary>
/// <remarks>
/// <see cref="FolderWatcherService"/> notices the change, <see cref="OpenedFileReader"/> reads it,
/// <see cref="FileChangePlanner"/> decides, and <c>EditTextWindow.ShowInPlace.cs</c>, shared with history
/// sync, shows it. Saving goes through the same check, so it never writes over a change nobody has seen.
/// </remarks>
public partial class EditTextWindow
{
    /// <summary>How long the file must be left alone before it is read. One save is often several writes.</summary>
    internal static readonly TimeSpan OpenedFileQuietTime = TimeSpan.FromMilliseconds(300);

    /// <summary>A file that is written all the time, such as a log, is read this often.</summary>
    private static readonly TimeSpan OpenedFileLongestWait = TimeSpan.FromSeconds(2);

    private static readonly TimeSpan OpenedFileRetryDelay = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan UnreadableFileRetryDelay = TimeSpan.FromSeconds(5);

    /// <summary>Text isn't changed under someone who is typing. It waits for a pause this long.</summary>
    private static readonly TimeSpan TypingPause = TimeSpan.FromSeconds(1);

    private enum FileNotice
    {
        None,

        /// <summary>Most of the file's text is gone or different.</summary>
        Rewritten,

        /// <summary>The file changed in the same places as the unsaved edits here.</summary>
        Conflict,

        /// <summary>The user tried to save, which would have written over a change they haven't accepted.</summary>
        NotSaved,

        /// <summary>The user tried to save while another app had the file locked, or kept writing it.</summary>
        InUse,

        /// <summary>The user asked for the file's version, but the edits here couldn't be saved to history first.</summary>
        EditsNotKept,

        Missing,
    }

    // Null until the window is loaded.
    private TimeProvider? fileSyncTimeProvider;
    private ITriggerSource? openedFileWatcher;
    private string? watchedFilePath;
    private ITimer? openedFileRetryTimer;

    // The file's text when it was last loaded, saved or accepted here. savedFileText is the same version as the
    // current editor writes it, which the Markdown editor and the spreadsheet do their own way.
    private string openedFileText = string.Empty;
    private OpenedFileStamp? openedFileStamp;

    // Counts up when the window loads or saves a file, so that a read from before that isn't mistaken for a change.
    private int openedFileVersion;

    // The file's text that the user has been asked about.
    private string? newerFileText;
    private bool isOpenedFileMissing;
    private bool mayOpenedFileBeMissing;
    private Task? openedFileCheck;
    private bool isOpenedFileCheckQueued;
    private DateTimeOffset lastEditTime = DateTimeOffset.MinValue;
    private FileNotice fileNotice;

    #region Watching

    /// <summary>
    /// Makes what notices changes to the file at a path. Starting or disposing the result can take many seconds
    /// when the file is on a network that doesn't answer, so neither is done on the UI thread.
    /// </summary>
    internal Func<string, TimeProvider, ITriggerSource> CreateOpenedFileWatcher { get; set; } =
        static (path, timeProvider) => new FolderWatcherService(
            Path.GetDirectoryName(path)!,
            Path.GetFileName(path),
            debounce: OpenedFileQuietTime,
            timeProvider: timeProvider,
            longestWait: OpenedFileLongestWait,
            reportDeletions: true);

    /// <summary>Starts following the opened file, now and whenever another one is opened. Called once the window is loaded.</summary>
    internal void StartFileSync(TimeProvider timeProvider)
    {
        if (fileSyncTimeProvider is not null)
            return;

        fileSyncTimeProvider = timeProvider;
        WatchOpenedFile();
        QueueOpenedFileCheck();
    }

    internal void StopFileSync()
    {
        fileSyncTimeProvider = null;
        StopWatchingOpenedFile();
    }

    private void StopWatchingOpenedFile()
    {
        openedFileRetryTimer?.Dispose();
        openedFileRetryTimer = null;
        if (openedFileWatcher is ITriggerSource watcher)
            Task.Run(watcher.Dispose);

        openedFileWatcher = null;
        watchedFilePath = null;
    }

    /// <summary>Picks the watcher for the opened file. The next check of the file starts it.</summary>
    private void WatchOpenedFile()
    {
        if (fileSyncTimeProvider is null)
            return;

        string? path = string.IsNullOrWhiteSpace(OpenedFilePath) ? null : Path.GetFullPath(OpenedFilePath);
        if (path == watchedFilePath)
            return;

        StopWatchingOpenedFile();
        if (path is null || Path.GetDirectoryName(path) is null)
            return;

        ITriggerSource watcher = CreateOpenedFileWatcher(path, fileSyncTimeProvider);
        watcher.Triggered += (_, _) => Dispatcher.BeginInvoke(() =>
        {
            // One that is being disposed can still report something.
            if (ReferenceEquals(watcher, openedFileWatcher))
                QueueOpenedFileCheck();
        });
        openedFileWatcher = watcher;
        watchedFilePath = path;
    }

    /// <summary>
    /// Starts the watcher, unless it already runs, and reads the file. In that order, so that a change made
    /// after the file is read is always noticed. Not on the UI thread.
    /// </summary>
    private static OpenedFileRead WatchAndRead(ITriggerSource? watcher, string path, OpenedFileStamp? knownStamp)
    {
        try
        {
            watcher?.Start();
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or ObjectDisposedException)
        {
            // The folder is gone or can't be watched, or the window has moved on. Every check tries again, and
            // activating the window is one.
        }

        return OpenedFileReader.Read(path, knownStamp);
    }

    /// <summary>The window has just loaded or saved the file, so it is in step with it.</summary>
    private void ResetOpenedFileSync()
    {
        openedFileVersion++;
        openedFileText = savedFileText;
        openedFileStamp = null;
        lastEditTime = DateTimeOffset.MinValue;
        newerFileText = null;
        isOpenedFileMissing = false;
        mayOpenedFileBeMissing = false;
        openedFileRetryTimer?.Dispose();
        openedFileRetryTimer = null;
        HideFileNotice();
        WatchOpenedFile();

        // Starts the watcher, and catches a change made before it runs.
        if (openedFileWatcher is not null)
            QueueOpenedFileCheck();
    }

    /// <summary>Not every file system reports changes, so coming back to the window looks too.</summary>
    internal void CheckOpenedFileOnActivation()
    {
        if (fileSyncTimeProvider is null || string.IsNullOrWhiteSpace(OpenedFilePath))
            return;

        _ = CheckOpenedFileAsync(onlyIfStampChanged: true);
    }

    private void QueueOpenedFileCheck() => _ = CheckOpenedFileAsync();

    private void RetryOpenedFileCheck(TimeSpan delay)
    {
        openedFileRetryTimer?.Dispose();
        openedFileRetryTimer = fileSyncTimeProvider?.CreateTimer(
            _ => Dispatcher.BeginInvoke(QueueOpenedFileCheck), null, delay, Timeout.InfiniteTimeSpan);
    }

    private void NoteFileEdit()
    {
        if (fileSyncTimeProvider is not null && !isLoadingOpenedFile)
            lastEditTime = fileSyncTimeProvider.GetUtcNow();
    }

    #endregion Watching

    #region Checking

    /// <summary>
    /// Reads the file, off the UI thread, and does what its text calls for. While a check is running, another
    /// one follows it, and the task is that of both.
    /// </summary>
    /// <param name="onlyIfStampChanged">Don't read a file that has the size and time it had when it was last read.</param>
    internal Task CheckOpenedFileAsync(bool onlyIfStampChanged = false)
    {
        if (openedFileCheck is { IsCompleted: false })
        {
            isOpenedFileCheckQueued = true;
            return openedFileCheck;
        }

        return openedFileCheck = RunOpenedFileCheckAsync(onlyIfStampChanged);
    }

    private async Task RunOpenedFileCheckAsync(bool onlyIfStampChanged)
    {
        do
        {
            isOpenedFileCheckQueued = false;
            if (_isClosed || string.IsNullOrWhiteSpace(OpenedFilePath))
                return;

            string path = OpenedFilePath;
            int version = openedFileVersion;
            OpenedFileStamp? knownStamp = onlyIfStampChanged ? openedFileStamp : null;
            ITriggerSource? watcher = openedFileWatcher;
            OpenedFileRead read = await Task.Run(() => WatchAndRead(watcher, path, knownStamp));
            if (_isClosed)
                return;

            if (version == openedFileVersion && path == OpenedFilePath)
                HandleOpenedFileRead(read);
            else
                isOpenedFileCheckQueued = true;

            onlyIfStampChanged = false;
        }
        while (isOpenedFileCheckQueued);
    }

    private void HandleOpenedFileRead(OpenedFileRead read)
    {
        switch (read.Status)
        {
            case OpenedFileStatus.Unchanged:
                return;

            case OpenedFileStatus.Unreadable:
                RetryOpenedFileCheck(UnreadableFileRetryDelay);
                return;

            case OpenedFileStatus.Missing:
                NoteOpenedFileMissing();
                return;
        }

        mayOpenedFileBeMissing = false;
        if (isOpenedFileMissing)
        {
            isOpenedFileMissing = false;
            HideFileNotice();
            UpdatePendingFileEditState();
        }

        if (read.Text == openedFileText)
        {
            // Also when a change the user was asked about has been taken back.
            openedFileStamp = read.Stamp;
            newerFileText = null;
            HideFileNotice();
            return;
        }

        if (IsOpenedFileEditorBusy)
        {
            RetryOpenedFileCheck(OpenedFileRetryDelay);
            return;
        }

        openedFileStamp = read.Stamp;
        CopySpreadsheetEditsIntoText();

        // Dismissing the notice is an answer until the file changes again.
        bool wasAsked = read.Text == newerFileText;
        if (TryShowFileChange(read.Text) is FileNotice question && !wasAsked)
            ShowFileNotice(question);
    }

    private void NoteOpenedFileMissing()
    {
        openedFileStamp = null;
        if (isOpenedFileMissing)
            return;

        // Some apps save by deleting the file and writing it again, so it is given a moment to come back.
        if (!mayOpenedFileBeMissing)
        {
            mayOpenedFileBeMissing = true;
            RetryOpenedFileCheck(OpenedFileRetryDelay);
            return;
        }

        isOpenedFileMissing = true;
        newerFileText = null;
        UpdatePendingFileEditState();
        ShowFileNotice(FileNotice.Missing);
    }

    private bool IsOpenedFileEditorBusy =>
        IsHistoryDocumentBusy
        || IsSpreadsheetEditInProgress
        || IsMouseCaptureWithin
        || isShowingPendingFileClosePrompt
        || (fileSyncTimeProvider is not null && fileSyncTimeProvider.GetUtcNow() - lastEditTime < TypingPause);

    /// <summary>
    /// Shows what changed in the file, unless that is for the user to decide: then the editor is left alone, and
    /// the question to ask is returned.
    /// </summary>
    private FileNotice? TryShowFileChange(string fileText)
    {
        string newSavedText = AsThisEditorWritesIt(fileText);
        FileChangePlan plan = FileChangePlanner.Plan(savedFileText, Session.Text, newSavedText);
        switch (plan.Action)
        {
            case FileChangeAction.AskAboutRewrite:
                newerFileText = fileText;
                return FileNotice.Rewritten;

            case FileChangeAction.AskAboutConflict:
                newerFileText = fileText;
                return FileNotice.Conflict;

            case FileChangeAction.Show:
                ShowFileText(fileText);
                break;

            case FileChangeAction.Merge:
                ShowTextInPlace(plan.Text);
                AcceptFileText(fileText, newSavedText);
                break;

            default:
                AcceptFileText(fileText, newSavedText);
                break;
        }

        return null;
    }

    /// <summary>What saving <paramref name="fileText"/> from the current editor, unedited, would write.</summary>
    private string AsThisEditorWritesIt(string fileText) => editorMode switch
    {
        EtwEditorMode.Markdown => MarkdownFlowDocumentUtilities.SerializeToMarkdown(
            MarkdownFlowDocumentUtilities.CreateFlowDocument(
                fileText, MarkdownEditorControl.FontFamily, MarkdownEditorControl.FontSize, OpenedFilePath),
            preserveLiteralMarkdown: true),
        EtwEditorMode.Spreadsheet => CreateSpreadsheetDocumentFromText(fileText, tableDocument).SerializeToText(),
        _ => fileText,
    };

    /// <summary>Shows the file's own text, with nothing left to save.</summary>
    private void ShowFileText(string fileText)
    {
        ShowTextInPlace(fileText);
        SessionImpl.SyncTextFromActiveEditor();
        AcceptFileText(fileText, Session.Text);
    }

    private void ShowTextInPlace(string text)
    {
        if (text == Session.Text)
            return;

        isShowingNewerVersion = true;
        try
        {
            if (editorMode == EtwEditorMode.Spreadsheet)
                ReplaceSpreadsheetKeepingSelection(CreateSpreadsheetDocumentFromText(text, tableDocument), text);
            else if (editorMode == EtwEditorMode.Markdown)
                ReplaceMarkdownKeepingSelection(text);
            else
                ReplaceTextKeepingSelection(text);
        }
        finally
        {
            isShowingNewerVersion = false;
        }
    }

    /// <summary>
    /// From here on, <paramref name="fileText"/> is the version the edits in this window are based on. What
    /// differs from it is unsaved.
    /// </summary>
    private void AcceptFileText(string fileText, string newSavedText)
    {
        openedFileText = fileText;
        savedFileText = newSavedText;
        newerFileText = null;
        HideFileNotice();
        UpdatePendingFileEditState();
    }

    /// <summary>
    /// Called before the file is written. Changes to it that weren't seen yet are taken in first. Returns false
    /// when they can't be without a choice, which the window then asks for.
    /// </summary>
    private bool TakeFileChangesBeforeSaving(string path)
    {
        OpenedFileRead read = OpenedFileReader.Read(path);

        // Another app is writing it right now. That is a change too, and doesn't take long.
        for (int attempt = 0; attempt < 5 && read.Status == OpenedFileStatus.Unreadable; attempt++)
        {
            Thread.Sleep(50);
            read = OpenedFileReader.Read(path);
        }

        // What is in it can't be told, so it can't be known what saving would write over.
        if (read.Status == OpenedFileStatus.Unreadable)
        {
            ShowFileNotice(FileNotice.InUse);
            return false;
        }

        if (read.Status != OpenedFileStatus.Read
            || read.Text == openedFileText
            || TryShowFileChange(read.Text) is null)
        {
            return true;
        }

        ShowFileNotice(FileNotice.NotSaved);
        return false;
    }

    #endregion Checking

    #region Notice

    private void ShowFileNotice(FileNotice notice)
    {
        fileNotice = notice;
        string fileName = Path.GetFileName(OpenedFilePath) ?? string.Empty;
        FileNoticeText.Text = notice switch
        {
            FileNotice.Rewritten => $"Most of {fileName} was changed outside this window. Your text here hasn't changed.",
            FileNotice.Conflict => $"{fileName} was changed outside this window, in the same places as your unsaved edits. Your text here hasn't changed.",
            FileNotice.NotSaved => $"{fileName} was changed outside this window, so your version wasn't saved over it. Choose which one to keep.",
            FileNotice.InUse => $"{fileName} is in use by another app, so your text wasn't saved. Try again in a moment.",
            FileNotice.EditsNotKept => $"Your edits couldn't be saved to history, so they weren't replaced by the version in {fileName}. Try again in a moment.",
            _ => $"{fileName} was deleted or moved, or can't be reached. Your text is still here.",
        };

        bool canOnlySave = notice is FileNotice.Missing or FileNotice.InUse;
        Visibility versionActions = canOnlySave ? Visibility.Collapsed : Visibility.Visible;
        FileNoticeOpenButton.Visibility = versionActions;
        FileNoticeUseButton.Visibility = versionActions;
        FileNoticeUseButton.ToolTip = DefaultSettings.UseHistory
            ? "Show the file's version here. Your unsaved edits are kept in history."
            : "Show the file's version here instead of your text";
        FileNoticeKeepButton.Visibility = versionActions;
        FileNoticeKeepButton.Content = notice == FileNotice.NotSaved ? "Save my version" : "Keep my version";
        FileNoticeKeepButton.ToolTip = notice == FileNotice.NotSaved
            ? "Replace the file with your text"
            : "Keep your text here. Saving will replace the file.";
        FileNoticeSaveButton.Visibility = canOnlySave ? Visibility.Visible : Visibility.Collapsed;
        FileNoticeSaveButton.Content = notice == FileNotice.InUse ? "Try again" : "Save the file again";
        FileNoticeBar.Visibility = Visibility.Visible;
        UIElementAutomationPeer.FromElement(FileNoticeText)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    private void HideFileNotice()
    {
        fileNotice = FileNotice.None;
        FileNoticeBar.Visibility = Visibility.Collapsed;
    }

    private void FileNoticeDismissButton_Click(object sender, RoutedEventArgs e) => HideFileNotice();

    /// <summary>Opens the file in a window of its own, to compare. This window stays as it is.</summary>
    private async void FileNoticeOpenButton_Click(object sender, RoutedEventArgs e)
    {
        if (OpenedFilePath is not string path)
            return;

        EditTextWindow window = new(new LayoutRequest(FilePath: path));
        window.Show();
        window.Activate();
        await window.OpenPath(path);
    }

    private void FileNoticeUseButton_Click(object sender, RoutedEventArgs e) => UseFileVersion();

    /// <summary>
    /// Shows the file's version in this window. Unsaved edits go to history first, and have to have reached the
    /// disk before they are replaced.
    /// </summary>
    internal void UseFileVersion()
    {
        if (newerFileText is not string fileText)
        {
            HideFileNotice();
            return;
        }

        CopySpreadsheetEditsIntoText();
        UpdatePendingFileEditState();
        if (hasPendingFileEdits && DefaultSettings.UseHistory && !string.IsNullOrWhiteSpace(Session.Text))
        {
            bool hadHistoryItem = historyBinding.Base is not null;
            if (!SaveWindowTextToHistoryNow())
            {
                ShowFileNotice(FileNotice.EditsNotKept);
                return;
            }

            // Edits that are kept this way another time are another item.
            if (!hadHistoryItem)
                UnbindFromHistory();
        }

        ShowFileText(fileText);
    }

    private void FileNoticeKeepButton_Click(object sender, RoutedEventArgs e) => KeepEditorVersion();

    /// <summary>
    /// Keeps the text in this window. The file's version has been seen, so saving may replace it; a save that
    /// was waiting for that goes ahead.
    /// </summary>
    internal void KeepEditorVersion()
    {
        bool wasSaving = fileNotice == FileNotice.NotSaved;
        if (newerFileText is string fileText)
            AcceptFileText(fileText, AsThisEditorWritesIt(fileText));
        else
            HideFileNotice();

        if (wasSaving)
            _ = SaveCurrentDocument();
    }

    private void FileNoticeSaveButton_Click(object sender, RoutedEventArgs e) => _ = SaveCurrentDocument();

    #endregion Notice
}
