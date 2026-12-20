using System;
using System.ComponentModel;
using System.Data;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Threading;
using Text_Grab.Core.Editing;
using Text_Grab.Models;
using Text_Grab.Properties;
using Text_Grab.Services;
using Text_Grab.Utilities;

namespace Text_Grab;

/// <summary>
/// Keeps an open window and its text history item in step (sync H3): saves the document to history once
/// it has been left alone for five seconds, and shows a version a phone made when nothing here would be
/// lost. See <c>docs/sync/H3-Open-Editor-Sync.md</c>.
/// </summary>
/// <remarks>
/// <see cref="EditorHistoryBinding"/> holds what the window knows, <see cref="HistoryCheckpointPlanner"/>
/// decides, and <see cref="HistoryService.SaveCheckpoint"/> saves. Windows with a file open, and history
/// shared with another Text Grab process, keep saving as they did before, on close.
/// </remarks>
public partial class EditTextWindow
{
    internal static readonly TimeSpan HistoryAutosaveDelay = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan HistoryRefreshRetryDelay = TimeSpan.FromSeconds(1);

    private enum HistoryNotice
    {
        None,

        /// <summary>The item has a newer version, which isn't shown because this window has edits.</summary>
        NewerVersion,

        /// <summary>The item changed somewhere else, so this window now saves to a copy.</summary>
        SavedAsCopy,

        /// <summary>The user asked for the newer version, but the edits here couldn't be saved first.</summary>
        CopyNotSaved,

        CloseNotSaved,

        Deleted,
    }

    private readonly EditorHistoryBinding historyBinding = new();
    private HistoryService? observedHistoryService;
    private TimeProvider historyTimeProvider = TimeProvider.System;
    private ITimer? historyAutosaveTimer;
    private ITimer? historyRefreshRetryTimer;
    private int historyAutosaveVersion;
    private bool isHistoryRefreshQueued;

    // Set while the editor is being given a version from history, which is not an edit.
    private bool isShowingHistoryVersion;

    // Set while the Markdown editor's own edit is copied into the text. Other copies only rewrite it.
    private bool isCopyingMarkdownEdit;
    private bool isComposingText;
    private HistoryNotice historyNotice;

    private string historyNoticeOpenItemId = string.Empty;
    private string historyNoticeUseItemId = string.Empty;

    /// <summary>What this window knows about its history item.</summary>
    internal EditorHistoryBinding HistoryBinding => historyBinding;

    private HistoryService CurrentHistoryService => observedHistoryService ?? Singleton<HistoryService>.Instance;

    #region Lifetime

    /// <summary>Starts saving to, and listening to, <paramref name="service"/>. Called once the window is loaded.</summary>
    internal void StartHistorySync(HistoryService service, TimeProvider timeProvider)
    {
        if (observedHistoryService is not null)
            return;

        observedHistoryService = service;
        historyTimeProvider = timeProvider;
        service.ExternalTextItemChanged += History_ExternalTextItemChanged;
        service.TextItemDeleted += History_TextItemDeleted;
        service.HistoriesReloaded += QueueHistoryRefresh;
        service.TextHistoryWritten += historyBinding.HistoryWritten;
        DefaultSettings.PropertyChanged += HistoryAutosaveSettingsChanged;

        AddHandler(TextCompositionManager.PreviewTextInputStartEvent, new TextCompositionEventHandler(History_TextInputStart), handledEventsToo: true);
        AddHandler(TextCompositionManager.PreviewTextInputEvent, new TextCompositionEventHandler(History_TextInputEnd), handledEventsToo: true);
        AddHandler(Keyboard.LostKeyboardFocusEvent, new KeyboardFocusChangedEventHandler(History_LostKeyboardFocus), handledEventsToo: true);

        ResetHistoryEditorBaseline();

        // Text this window was made with, such as a grab's, isn't in history yet.
        if (historyBinding.Base is null && !string.IsNullOrWhiteSpace(Session.Text))
            RestartHistoryAutosave();

        // The item may have changed since it was opened.
        QueueHistoryRefresh();
    }

    internal void StopHistorySync()
    {
        CancelHistoryAutosave();
        historyRefreshRetryTimer?.Dispose();
        historyRefreshRetryTimer = null;

        if (observedHistoryService is not HistoryService service)
            return;

        observedHistoryService = null;
        service.ExternalTextItemChanged -= History_ExternalTextItemChanged;
        service.TextItemDeleted -= History_TextItemDeleted;
        service.HistoriesReloaded -= QueueHistoryRefresh;
        service.TextHistoryWritten -= historyBinding.HistoryWritten;
        DefaultSettings.PropertyChanged -= HistoryAutosaveSettingsChanged;

        RemoveHandler(TextCompositionManager.PreviewTextInputStartEvent, new TextCompositionEventHandler(History_TextInputStart));
        RemoveHandler(TextCompositionManager.PreviewTextInputEvent, new TextCompositionEventHandler(History_TextInputEnd));
        RemoveHandler(Keyboard.LostKeyboardFocusEvent, new KeyboardFocusChangedEventHandler(History_LostKeyboardFocus));
    }

    /// <summary>Bind only to Edit Text history; a grab supplies text for a new document.</summary>
    private void SetHistoryOrigin(HistoryInfo history)
    {
        if (history.SourceMode != TextGrabMode.EditText)
        {
            UnbindFromHistory();
            RestartHistoryAutosave();
            return;
        }

        historyBinding.Bind(history, HistoryContentHash.Of(history));
        ResetHistoryEditorBaseline();
        CancelHistoryAutosave();
        HideHistoryNotice();
    }

    /// <summary>The window shows another document, which is not the history item.</summary>
    private void UnbindFromHistory()
    {
        historyBinding.Unbind();
        CancelHistoryAutosave();
        HideHistoryNotice();
    }

    /// <summary>
    /// Takes what the editor gives back for an item it just loaded as that item's content. Does nothing
    /// once the document has been edited.
    /// </summary>
    private void ResetHistoryEditorBaseline()
    {
        if (historyBinding.Base is null || historyBinding.HasChangedSinceBase)
            return;

        // The Markdown editor and the spreadsheet can write the same document another way than it was saved.
        string? text = editorMode switch
        {
            EtwEditorMode.Markdown when markdownOffsetMapSourceText is not null =>
                MarkdownFlowDocumentUtilities.SerializeToMarkdown(MarkdownEditorControl.Document, preserveLiteralMarkdown: true),
            EtwEditorMode.Spreadsheet when tableDocument is not null => tableDocument.SerializeToText(),
            _ => Session.Text,
        };
        historyBinding.SetEditorBaseline(HistoryContentHash.Of(text, editorMode, CodeLanguageToSave()));
    }

    #endregion Lifetime

    #region Saving

    private bool IsHistoryAutosaveOn => DefaultSettings.UseHistory && DefaultSettings.EtwAutosaveToHistory;

    private bool IsOnlyHistoryWriter => CurrentHistoryService.IsOnlyHistoryWriter?.Invoke() is true;

    /// <summary>
    /// Whether this window saves to history through <see cref="HistoryService.SaveCheckpoint"/>. A window
    /// that has saved a checkpoint always does, so nothing it does later can write over a phone's edit.
    /// </summary>
    private bool UsesHistoryCheckpoints()
    {
        if (historyBinding.IsDetached || historyBinding.LastCheckpoint is not null)
            return true;

        if (!DefaultSettings.UseHistory || !IsOnlyHistoryWriter)
            return false;

        return historyBinding.Base is not null || IsHistoryAutosaveOn;
    }

    /// <summary>An edit is half made, or the document is half loaded, so it must not be saved or replaced.</summary>
    private bool IsHistoryDocumentBusy =>
        isComposingText
        || isLoadingOpenedFile
        || isApplyingMarkdownDocument
        || LoadingStack.Visibility == Visibility.Visible
        || CodeEditorControl.Document.IsInUpdate;

    private bool IsSpreadsheetEditInProgress =>
        editorMode == EtwEditorMode.Spreadsheet
        && (activeSpreadsheetCellEditor is not null || ((IEditableCollectionView)SpreadsheetDataGrid.Items).IsEditingItem);

    /// <summary>
    /// Copies the grid into the text. Changing a cell doesn't do that by itself, so until then the window
    /// looks unedited. Ends the edit of a cell.
    /// </summary>
    private void CopySpreadsheetEditsIntoText()
    {
        if (editorMode != EtwEditorMode.Spreadsheet)
            return;

        CommitSpreadsheetEditsAndCapturePendingHistory();
        SyncSpreadsheetDocumentFromTable();
    }

    /// <summary>Called by the text box's TextChanged, in every mode.</summary>
    private void NoteHistoryTextChanged()
    {
        if (!SessionImpl.IsSyncingTextFromMarkdown || isCopyingMarkdownEdit)
            NoteHistoryEdit();
    }

    /// <summary>The document changed here: its text, mode or code language. The five seconds start over.</summary>
    private void NoteHistoryEdit()
    {
        if (isShowingHistoryVersion)
            return;

        historyBinding.NoteLocalEdit();
        RestartHistoryAutosave();
    }

    private void HistoryAutosaveSettingsChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (nameof(Settings.EtwAutosaveToHistory) or nameof(Settings.UseHistory) or null or ""))
            return;

        if (Dispatcher.CheckAccess())
            UpdateHistoryAutosaveForSettings();
        else
            Dispatcher.BeginInvoke(UpdateHistoryAutosaveForSettings);
    }

    private void UpdateHistoryAutosaveForSettings()
    {
        if (observedHistoryService is null || _isClosed)
            return;

        if (!CanAutosaveToHistory)
            CancelHistoryAutosave();
        else if (historyBinding.HasLocalEdits(GetHistoryContentHash)
            && (historyBinding.Base is not null || !string.IsNullOrWhiteSpace(Session.Text)))
            RestartHistoryAutosave();
    }

    private void RestartHistoryAutosave()
    {
        CancelHistoryAutosave();
        if (observedHistoryService is null || !CanAutosaveToHistory)
            return;

        int version = historyAutosaveVersion;
        historyAutosaveTimer = historyTimeProvider.CreateTimer(
            _ => Dispatcher.BeginInvoke(() => HistoryAutosaveDue(version)), null, HistoryAutosaveDelay, Timeout.InfiniteTimeSpan);
    }

    /// <summary>Also stops a save that is due but still waiting for the UI thread.</summary>
    private void CancelHistoryAutosave()
    {
        historyAutosaveVersion++;
        historyAutosaveTimer?.Dispose();
        historyAutosaveTimer = null;
    }

    private bool CanAutosaveToHistory =>
        IsHistoryAutosaveOn
        && !historyBinding.IsDetached
        && string.IsNullOrEmpty(OpenedFilePath);

    private void HistoryAutosaveDue(int version)
    {
        if (version != historyAutosaveVersion || _isClosed || observedHistoryService is null || !CanAutosaveToHistory)
            return;

        // Another Text Grab process may be running. Many end soon, so the text waits for that.
        if (IsHistoryDocumentBusy || !IsOnlyHistoryWriter)
        {
            RestartHistoryAutosave();
            return;
        }

        // A spreadsheet can have a new row edit in progress after a paste or a prior commit.
        if (editorMode == EtwEditorMode.Spreadsheet)
            SyncSpreadsheetDocumentFromTable(rowVersion: DataRowVersion.Current);

        if (historyBinding.Base is not null || !string.IsNullOrWhiteSpace(Session.Text))
            SaveHistoryCheckpoint(commitSpreadsheetEdits: false);
    }

    private HistoryCheckpointAction? SaveHistoryCheckpoint(bool commitSpreadsheetEdits = true)
    {
        if (commitSpreadsheetEdits)
            CopySpreadsheetEditsIntoText();

        CancelHistoryAutosave();

        string itemId = historyBinding.Id;
        HistoryCheckpointAction? action = CurrentHistoryService.SaveCheckpoint(historyBinding, CreateHistoryItem());

        if (action == HistoryCheckpointAction.Detached)
            ShowHistoryNotice(HistoryNotice.Deleted);
        else if (action == HistoryCheckpointAction.Copy && CurrentHistoryService.GetTextHistoryById(itemId) is not null)
            ShowHistoryNotice(HistoryNotice.SavedAsCopy, itemId);
        else if (action is not null && historyNotice == HistoryNotice.CloseNotSaved)
            HideHistoryNotice();

        return action;
    }

    /// <summary>The closing window's save, when no file is open in it.</summary>
    private bool TrySaveHistoryCheckpointOnClose()
    {
        CopySpreadsheetEditsIntoText();

        // A cleared window only clears its item when it autosaves, which would have done it already.
        // Otherwise closing it leaves the item alone, as it always has.
        if (string.IsNullOrWhiteSpace(Session.Text) && (historyBinding.Base is null || !CanAutosaveToHistory))
            return true;

        HistoryCheckpointAction? action = SaveHistoryCheckpoint(commitSpreadsheetEdits: false);
        if (action is null && historyBinding.HasLocalEdits(GetHistoryContentHash))
        {
            ShowHistoryNotice(HistoryNotice.CloseNotSaved);
            RestartHistoryAutosave();
            return false;
        }

        if (action == HistoryCheckpointAction.Unchanged)
            CurrentHistoryService.SaveViewState(historyBinding, CreateHistoryItem());
        return true;
    }

    private string GetHistoryContentHash() =>
        HistoryContentHash.Of(Session.Text, editorMode, CodeLanguageToSave());

    private void History_TextInputStart(object sender, TextCompositionEventArgs e) => isComposingText = true;

    private void History_TextInputEnd(object sender, TextCompositionEventArgs e) => isComposingText = false;

    private void History_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e) => isComposingText = false;

    #endregion Saving

    #region Refreshing

    // The service calls these while the hub waits for its answer, so they only take notes.
    private void History_ExternalTextItemChanged(HistoryInfo? replaced, HistoryInfo row, HistorySyncCheckpoint? accepted)
    {
        if (row.ID == historyBinding.Id)
        {
            if (replaced is not null)
                historyBinding.ObserveReplacement(replaced, row, accepted);

            QueueHistoryRefresh();
        }
        else if (row.ID == historyBinding.ReservedCopyId)
        {
            QueueHistoryRefresh();
        }
    }

    private void History_TextItemDeleted(string? id)
    {
        if (historyBinding.Base is null || (id is not null && id != historyBinding.Id) || !UsesHistoryCheckpoints())
            return;

        // The file is this window's document now. The item it was once saved as no longer matters.
        if (!string.IsNullOrEmpty(OpenedFilePath))
        {
            UnbindFromHistory();
            return;
        }

        historyBinding.Detach();
        CancelHistoryAutosave();
        ShowHistoryNotice(HistoryNotice.Deleted);
    }

    /// <summary>Looks at the item soon. Any number of changes before then count as one.</summary>
    private void QueueHistoryRefresh()
    {
        if (isHistoryRefreshQueued || observedHistoryService is null)
            return;

        isHistoryRefreshQueued = true;
        Dispatcher.BeginInvoke(RefreshFromHistory, DispatcherPriority.Background);
    }

    private void RefreshFromHistory()
    {
        isHistoryRefreshQueued = false;
        if (_isClosed || observedHistoryService is not HistoryService service
            || historyBinding.Base is null || historyBinding.IsDetached
            || !string.IsNullOrEmpty(OpenedFilePath)
            || !DefaultSettings.UseHistory)
        {
            return;
        }

        // Capturing the mouse means a selection is being dragged. Another process can stay for long, so
        // that is looked at less often.
        bool isOnlyWriter = IsOnlyHistoryWriter;
        if (!isOnlyWriter || IsHistoryDocumentBusy || IsSpreadsheetEditInProgress || IsMouseCaptureWithin)
        {
            historyRefreshRetryTimer?.Dispose();
            historyRefreshRetryTimer = historyTimeProvider.CreateTimer(
                _ => Dispatcher.BeginInvoke(QueueHistoryRefresh), null,
                isOnlyWriter ? HistoryRefreshRetryDelay : HistoryAutosaveDelay, Timeout.InfiniteTimeSpan);
            return;
        }

        HistoryInfo? row = service.GetTextHistoryById(historyBinding.Id);
        HistoryInfo? copy = service.GetTextHistoryById(historyBinding.ReservedCopyId ?? string.Empty);
        string itemId = historyBinding.Id;

        // Before the plan, or a cell the user changed would be replaced as if it weren't an edit.
        if (row is not null && HistoryRowVersion.Of(row) != historyBinding.Base)
            CopySpreadsheetEditsIntoText();

        switch (HistoryCheckpointPlanner.PlanRefresh(historyBinding, row, copy, GetHistoryContentHash))
        {
            case HistoryRefreshAction.AdvanceBase:
                historyBinding.AdvanceBase(row!, GetHistoryContentHash);
                if (historyNotice is HistoryNotice.NewerVersion or HistoryNotice.CopyNotSaved)
                    HideHistoryNotice();
                break;

            case HistoryRefreshAction.Apply when CanShowHistoryVersionInPlace(row!):
                ShowHistoryVersionInPlace(row!);
                break;

            case HistoryRefreshAction.ContinueInCopy:
                historyBinding.ContinueInCopy(copy!);
                ShowHistoryNotice(HistoryNotice.SavedAsCopy, itemId);
                if (CanAutosaveToHistory && historyBinding.HasLocalEdits(GetHistoryContentHash))
                    RestartHistoryAutosave();
                break;

            case HistoryRefreshAction.Apply:
            case HistoryRefreshAction.Offer:
                ShowHistoryNotice(HistoryNotice.NewerVersion, itemId);
                // A checkpoint saved here may have just been replaced by a version without it. Unless the
                // hub's copy of it turns up first, the next autosave makes one.
                RestartHistoryAutosave();
                break;
        }
    }

    /// <summary>
    /// Whether <paramref name="row"/> can take the place of the editor's text without disturbing the user.
    /// The Markdown editor is rebuilt to show new text, which loses its selection and undo history.
    /// </summary>
    private bool CanShowHistoryVersionInPlace(HistoryInfo row) =>
        row.EditorMode == editorMode
        && (editorMode != EtwEditorMode.Markdown
            || (!MarkdownEditorControl.CanUndo && !MarkdownEditorControl.CanRedo && MarkdownEditorControl.Selection.IsEmpty));

    /// <summary>Shows a newer version, keeping the caret or selection, the scroll position and the focus.</summary>
    private void ShowHistoryVersionInPlace(HistoryInfo row)
    {
        isShowingHistoryVersion = true;
        try
        {
            if (editorMode == EtwEditorMode.Spreadsheet)
            {
                ReplaceSpreadsheetKeepingSelection(row);
            }
            else
            {
                if (editorMode == EtwEditorMode.Markdown)
                    ReplaceMarkdownKeepingCaret(row.TextContent);
                else
                    ReplaceTextKeepingSelection(row.TextContent);

                tableDocument = EditTextTableDocument.TryDeserialize(row.EditTextTableDocumentJson);
            }

            RestoreCodeLanguage(row);
            SetHistoryOrigin(row);
        }
        finally
        {
            isShowingHistoryVersion = false;
        }
    }

    private void ReplaceTextKeepingSelection(string text)
    {
        TextEdit edit = TextEdit.Between(Session.Text, text);
        if (edit.IsEmpty)
            return;

        ScrollViewer? viewer = WindowUtilities.GetScrollViewer(GetReadingEditor());
        double offset = viewer?.VerticalOffset ?? 0;
        TextSpan selection = Session.Selection;
        int start = MapOffset(edit, selection.Start);
        int end = MapOffset(edit, selection.End);

        // Text inserted right before the selection stays out of it.
        if (selection.Length > 0 && edit.Removed.Length == 0 && selection.Start == edit.Removed.Start)
            start += edit.Inserted.Length;

        // Only what changed, as one undoable edit.
        Session.ReplaceRange(edit.Removed, edit.Inserted);

        // The text box moves a selection that would split a line break or a surrogate pair.
        if (Session.Text != text)
            Session.Text = text;

        Session.Selection = new TextSpan(start, end - start).ClampTo(Session.Text.Length);
        viewer?.ScrollToVerticalOffset(offset);
    }

    private void ReplaceMarkdownKeepingCaret(string text)
    {
        ScrollViewer? viewer = WindowUtilities.GetScrollViewer(MarkdownEditorControl);
        double offset = viewer?.VerticalOffset ?? 0;
        int caret = GetMarkdownPlainTextOffset(MarkdownEditorControl.CaretPosition);
        string before = RenderedText();

        // Rebuilds the rendered document.
        Session.Text = text;

        TextPointer position = GetMarkdownTextPointerAtPlainTextOffset(MapOffset(TextEdit.Between(before, RenderedText()), caret));
        MarkdownEditorControl.Selection.Select(position, position);
        viewer?.ScrollToVerticalOffset(offset);

        string RenderedText() =>
            new TextRange(MarkdownEditorControl.Document.ContentStart, MarkdownEditorControl.Document.ContentEnd).Text;
    }

    /// <summary>
    /// Shows the cells of <paramref name="row"/> as one undoable change. The column widths, row heights and
    /// wrapping stay as this window has them, by position.
    /// </summary>
    private void ReplaceSpreadsheetKeepingSelection(HistoryInfo row)
    {
        SpreadsheetUndoState? before = CreateCurrentSpreadsheetUndoState();
        EditTextTableDocument newer = EditTextTableDocument.TryDeserialize(row.EditTextTableDocumentJson)
            ?? EditTextTableDocument.CreateFromText(row.TextContent);

        // The grid never gets smaller, so what is selected is still there.
        newer.MinimumRowCount = Math.Max(newer.MinimumRowCount, spreadsheetTable.Rows.Count);
        newer.MinimumColumnCount = Math.Max(newer.MinimumColumnCount, spreadsheetTable.Columns.Count);
        if (tableDocument is not null)
            newer.ApplyViewMetricsFrom(tableDocument);

        tableDocument = newer;
        ShowSpreadsheetDocumentInPlace();
        SessionImpl.SetTextFromEditor(EtwEditorMode.Spreadsheet, row.TextContent);
        RecordSpreadsheetUndoChange(before, CreateCurrentSpreadsheetUndoState());
    }

    /// <summary>Where <paramref name="offset"/> is after <paramref name="edit"/>.</summary>
    private static int MapOffset(TextEdit edit, int offset)
    {
        if (offset <= edit.Removed.Start)
            return offset;

        return offset >= edit.Removed.End
            ? offset + edit.Inserted.Length - edit.Removed.Length
            : Math.Min(offset, edit.Removed.Start + edit.Inserted.Length);
    }

    #endregion Refreshing

    #region Notice

    private void ShowHistoryNotice(HistoryNotice notice, string itemId = "")
    {
        historyNotice = notice;
        historyNoticeOpenItemId = notice == HistoryNotice.SavedAsCopy ? historyBinding.Id : itemId;
        historyNoticeUseItemId = itemId;
        HistoryNoticeText.Text = notice switch
        {
            HistoryNotice.NewerVersion => "There is a newer version of this text in history. Your text here hasn't changed.",
            HistoryNotice.SavedAsCopy => "This text also changed somewhere else. Your version is now saved as a separate history item.",
            HistoryNotice.CopyNotSaved => "Your version couldn't be saved to history, so it wasn't replaced. Try again in a moment.",
            HistoryNotice.CloseNotSaved => "Your changes couldn't be saved to history. Try closing this window again in a moment.",
            _ => "This text was deleted from history. It won't be saved there again unless you save it as a new item.",
        };

        bool isDeleted = notice == HistoryNotice.Deleted;
        Visibility versionActions = isDeleted || notice == HistoryNotice.CloseNotSaved ? Visibility.Collapsed : Visibility.Visible;
        HistoryNoticeOpenButton.Visibility = versionActions;
        HistoryNoticeOpenButton.ToolTip = notice == HistoryNotice.SavedAsCopy
            ? "Open your saved copy in another window"
            : "Show the version in history in another window";
        HistoryNoticeUseButton.Visibility = versionActions;
        HistoryNoticeUseButton.Content = notice == HistoryNotice.SavedAsCopy ? "Use the newer version" : "Use that version";
        HistoryNoticeDismissButton.Visibility = isDeleted ? Visibility.Collapsed : Visibility.Visible;
        HistoryNoticeSaveAsNewButton.Visibility = isDeleted ? Visibility.Visible : Visibility.Collapsed;
        HistoryNoticeBar.Visibility = Visibility.Visible;
        UIElementAutomationPeer.FromElement(HistoryNoticeText)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    private void HideHistoryNotice()
    {
        historyNotice = HistoryNotice.None;
        historyNoticeOpenItemId = string.Empty;
        historyNoticeUseItemId = string.Empty;
        HistoryNoticeBar.Visibility = Visibility.Collapsed;
    }

    private void HistoryNoticeDismissButton_Click(object sender, RoutedEventArgs e) => HideHistoryNotice();

    /// <summary>Opens the version in history in a window of its own, to compare. This window stays as it is.</summary>
    private void HistoryNoticeOpenButton_Click(object sender, RoutedEventArgs e)
    {
        if (CreateHistoryNoticeWindow() is EditTextWindow window)
            window.Show();
        else
            HideHistoryNotice();
    }

    internal EditTextWindow? CreateHistoryNoticeWindow() =>
        CurrentHistoryService.GetTextHistoryById(historyNoticeOpenItemId) is HistoryInfo row ? new(row) : null;

    private void HistoryNoticeUseButton_Click(object sender, RoutedEventArgs e) => UseNewerHistoryVersion();

    /// <summary>
    /// Shows the version in history in this window. What the window holds is saved first, and has to have
    /// reached the disk before anything is replaced.
    /// </summary>
    internal void UseNewerHistoryVersion()
    {
        HistoryService service = CurrentHistoryService;
        string itemId = historyNoticeUseItemId;
        CopySpreadsheetEditsIntoText();

        // Blank text is still a version of a bound item, including an unwritten checkpoint.
        if (historyBinding.Base is not null || !string.IsNullOrWhiteSpace(Session.Text))
        {
            HistoryCheckpointAction? saved = SaveHistoryCheckpoint();
            service.FlushPendingWrites();
            if (saved is null or HistoryCheckpointAction.Detached || !historyBinding.IsLastCheckpointWritten)
            {
                if (saved != HistoryCheckpointAction.Detached)
                    ShowHistoryNotice(HistoryNotice.CopyNotSaved, itemId);
                return;
            }
        }

        if (service.GetTextHistoryById(itemId) is HistoryInfo newer)
            ShowHistoryItem(newer);
        else
            HideHistoryNotice();
    }

    private void HistoryNoticeSaveAsNewButton_Click(object sender, RoutedEventArgs e) => SaveAsNewHistoryItem();

    /// <summary>Puts the text of a deleted item back into history, as another item.</summary>
    internal void SaveAsNewHistoryItem()
    {
        CopySpreadsheetEditsIntoText();
        if (string.IsNullOrWhiteSpace(Session.Text))
            return;

        UnbindFromHistory();
        SaveHistoryCheckpoint();
    }

    /// <summary>
    /// Whether closing would lose edits the user was never asked about: the item was deleted, so they
    /// have nowhere to be saved.
    /// </summary>
    private bool HasUnsavedDeletedHistoryItem =>
        historyBinding.IsDetached
        && DefaultSettings.UseHistory
        && string.IsNullOrEmpty(OpenedFilePath)
        && !string.IsNullOrWhiteSpace(Session.Text)
        && historyBinding.HasLocalEdits(GetHistoryContentHash);

    private async Task HandleDeletedHistoryItemClosePromptAsync()
    {
        try
        {
            Wpf.Ui.Controls.ContentDialog promptDialog = new(PendingFileCloseDialogHost)
            {
                Title = "Save this text before closing?",
                Content = "Its history item was deleted, so the edits you made here aren't saved anywhere.",
                PrimaryButtonText = "Save as new item",
                SecondaryButtonText = "Don't Save",
                CloseButtonText = "Cancel",
                DefaultButton = Wpf.Ui.Controls.ContentDialogButton.Primary,
            };

            Wpf.Ui.Controls.ContentDialogResult result = await promptDialog.ShowAsync();
            if (result == Wpf.Ui.Controls.ContentDialogResult.None)
                return;

            if (result == Wpf.Ui.Controls.ContentDialogResult.Primary)
                SaveAsNewHistoryItem();

            allowCloseAfterPendingFilePrompt = true;
            Close();
        }
        finally
        {
            isShowingPendingFileClosePrompt = false;
        }
    }

    #endregion Notice
}
