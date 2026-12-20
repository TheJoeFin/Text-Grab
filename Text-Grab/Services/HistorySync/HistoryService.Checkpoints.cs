using System;
using System.Diagnostics;
using System.Linq;
using Text_Grab.Models;
using Text_Grab.Utilities;

namespace Text_Grab.Services;

/// <summary>
/// Saving an open Edit Text Window to history without ever writing over a version it hasn't seen, and
/// telling open windows when their item changes underneath them (sync H3). UI thread only.
/// </summary>
public partial class HistoryService
{
    // Numbers each checkpoint, so a finished write can say which ones it holds.
    private long _lastCheckpointSubmission;

    // The text history file as last read or written here; null when unknown.
    private HistoryFileStamp? _textFileStamp;

    /// <summary>
    /// Whether this is the only Text Grab process using the history folder. Each process keeps its own
    /// copy of the list, so a checked save can only be trusted with one. False until the app sets it.
    /// </summary>
    internal Func<bool>? IsOnlyHistoryWriter { get; set; }

    /// <summary>
    /// The hub added or replaced a text item: the version replaced (null for a new item), the new one,
    /// and the checkpoint the hub proved the new one includes, if any. Raised after the change, while the
    /// hub waits, so handlers must not touch an editor.
    /// </summary>
    internal event Action<HistoryInfo?, HistoryInfo, HistorySyncCheckpoint?>? ExternalTextItemChanged;

    /// <summary>The user deleted a text item, here or through the hub. Null when they cleared all history.</summary>
    internal event Action<string?>? TextItemDeleted;

    /// <summary>The lists were read again, for example after importing settings.</summary>
    internal event Action? HistoriesReloaded;

    /// <summary>A history write reached the disk, holding every checkpoint up to this number.</summary>
    internal event Action<long>? TextHistoryWritten;

    /// <summary>
    /// Saves what an open window shows, as <see cref="HistoryCheckpointPlanner.PlanSave"/> decides, and
    /// moves <paramref name="binding"/> to the saved item. Never takes over another item that happens to
    /// have the same text. Returns null when history is off.
    /// </summary>
    /// <param name="snapshot">
    /// The window's content. Its ID, time, revision and marker are set here; the object goes into the list.
    /// </param>
    internal HistoryCheckpointAction? SaveCheckpoint(EditorHistoryBinding binding, HistoryInfo snapshot)
    {
        if (_disposed || !DefaultSettings.UseHistory)
            return null;

        ReloadTextHistoryIfFileChanged();
        EnsureTextHistoryLoaded();
        TouchHistoryCache();

        string contentHash = HistoryContentHash.Of(snapshot);
        HistoryCheckpointPlan plan = HistoryCheckpointPlanner.PlanSave(binding, contentHash, FindTextItem, WasTextItemDeleted);

        if (plan.Action == HistoryCheckpointAction.Detached)
        {
            binding.Detach();
            return plan.Action;
        }

        if (plan.Action == HistoryCheckpointAction.Unchanged)
        {
            if (plan.Existing is HistoryInfo row && HistoryContentHash.Of(row) == contentHash)
            {
                if (HistoryRowVersion.Of(row) != binding.Base)
                    binding.AdvanceBase(row, () => contentHash);

                binding.SetEditorBaseline(contentHash);
            }

            return plan.Action;
        }

        if (plan.Draft is not HistorySyncDraft draft)
        {
            // The hub already saved this very content as the branch's copy.
            binding.ContinueInCopy(plan.Existing!);
            return plan.Action;
        }

        DateTimeOffset now = DateTimeOffset.Now;
        snapshot.ID = plan.Id;
        snapshot.SyncDraft = draft;
        snapshot.SyncRevision = plan.Existing?.SyncRevision;
        // Later than the version it replaces, whatever the clock says: the hub tells versions apart by it.
        snapshot.CaptureDateTime = plan.Existing is HistoryInfo previous && previous.CaptureDateTime >= now
            ? previous.CaptureDateTime.AddTicks(1)
            : now;
        HistoryFileUtilities.NormalizeHistoryCompatibilityData(snapshot);

        // Replace, never mutate: an open window may hold the existing object.
        if (plan.Existing is not null)
            HistoryTextOnly.Remove(plan.Existing);

        HistoryTextOnly.Add(snapshot);
        binding.CheckpointSaved(snapshot, draft, ++_lastCheckpointSubmission);
        MarkHistoryDirty(HistorySyncList.Text);
        return plan.Action;
    }

    /// <summary>
    /// Remembers how the window looked (layout, calc pane, bottom bar, a spreadsheet's column widths, row
    /// heights and wrapping) on the item it shows, without making a new version of it. Does nothing when
    /// the item has changed since.
    /// </summary>
    internal void SaveViewState(EditorHistoryBinding binding, HistoryInfo snapshot)
    {
        if (_disposed || !DefaultSettings.UseHistory
            || GetTextHistoryById(binding.Id) is not HistoryInfo row
            || HistoryRowVersion.Of(row) != binding.Base)
        {
            return;
        }

        string? reformattedTable = ReformattedTable(row, snapshot);
        if (reformattedTable is null
            && row.LayoutId == snapshot.LayoutId
            && row.HasCalcPaneOpen == snapshot.HasCalcPaneOpen
            && row.CalcPaneWidth == snapshot.CalcPaneWidth
            && row.BottomBarFileExtension == snapshot.BottomBarFileExtension)
        {
            return;
        }

        HistoryInfo updated = row.ShallowCopy();
        updated.EditTextTableDocumentJson = reformattedTable ?? row.EditTextTableDocumentJson;
        updated.LayoutId = snapshot.LayoutId;
        updated.HasCalcPaneOpen = snapshot.HasCalcPaneOpen;
        updated.CalcPaneWidth = snapshot.CalcPaneWidth;
        updated.BottomBarFileExtension = snapshot.BottomBarFileExtension;
        HistoryTextOnly[HistoryTextOnly.IndexOf(row)] = updated;
        MarkHistoryDirty(HistorySyncList.Text);
    }

    /// <summary>
    /// The spreadsheet table of <paramref name="row"/> with the formatting of <paramref name="snapshot"/>'s,
    /// or null when it looks like that already.
    /// </summary>
    private static string? ReformattedTable(HistoryInfo row, HistoryInfo snapshot)
    {
        if (row.EditorMode != EtwEditorMode.Spreadsheet || snapshot.EditorMode != EtwEditorMode.Spreadsheet
            || EditTextTableDocument.TryDeserialize(snapshot.EditTextTableDocumentJson) is not EditTextTableDocument shown)
        {
            return null;
        }

        EditTextTableDocument table = EditTextTableDocument.TryDeserialize(row.EditTextTableDocumentJson)
            ?? EditTextTableDocument.CreateFromText(row.TextContent);
        if (table.HasSameViewFormatting(shown))
            return null;

        table.ApplyViewMetricsFrom(shown);
        return table.SerializeToJson();
    }

    private HistoryInfo? FindTextItem(string id) =>
        HistoryTextOnly.FirstOrDefault(item => item.SourceMode == TextGrabMode.EditText && item.ID == id);

    /// <summary>
    /// Whether the sync journal says the user deleted the item with <paramref name="id"/>, or cleared
    /// history after <paramref name="seen"/>. False when the journal can't be read: the text is then kept
    /// as a copy rather than lost.
    /// </summary>
    private static bool WasTextItemDeleted(string id, DateTimeOffset? seen)
    {
        try
        {
            HistorySyncJournal journal = HistorySyncJournalUtilities.Load();
            return journal.Deleted.Any(entry => string.Equals(entry.Id, id, StringComparison.OrdinalIgnoreCase))
                || (seen is DateTimeOffset time && journal.ClearedBefore >= time);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Could not read the history sync journal. {ex.GetType().Name}");
            return false;
        }
    }

    /// <summary>
    /// Reads the text list again when the file isn't the one last read or written here. An open window
    /// keeps the list loaded for as long as someone types, and another Text Grab process that came and
    /// went meanwhile may have added to the file.
    /// </summary>
    private void ReloadTextHistoryIfFileChanged()
    {
        if (!_textHistoryLoaded || _textHistoryDirty || _textFileStamp is not HistoryFileStamp stamp
            || stamp == HistoryFileUtilities.GetHistoryFileStamp(nameof(HistoryTextOnly)))
        {
            return;
        }

        ReleaseTextHistory();
    }
}
