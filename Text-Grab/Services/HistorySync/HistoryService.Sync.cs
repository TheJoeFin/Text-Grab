using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Text_Grab.Models;
using Text_Grab.Utilities;

namespace Text_Grab.Services;

/// <summary>
/// Changes from the sync hub, applied through the same lists and save timer as the app's own
/// windows. The sync pipe calls these on the UI thread only.
/// </summary>
public partial class HistoryService : IHistorySyncTarget
{
    /// <summary>The longest <see cref="HistoryInfo.TextContent"/> the hub may send, in characters.</summary>
    internal const int MaxExternalTextLength = 4_194_304;

    public HistorySyncResult ApplyExternalUpsert(HistoryInfo item, HistorySyncList list,
        DateTimeOffset? ifUnchangedSince, string? newImageFileName) =>
        ApplyExternalUpsert(item, list, ifUnchangedSince, newImageFileName, baseCheckpoint: null);

    public HistorySyncResult ApplyExternalUpsert(HistoryInfo item, HistorySyncList list,
        DateTimeOffset? ifUnchangedSince, string? newImageFileName, HistorySyncCheckpoint? baseCheckpoint)
    {
        // After Dispose nothing would write the change, so it must not be reported as applied.
        if (_disposed)
            return HistorySyncResult.Failure(HistorySyncErrors.Failed);

        if (!DefaultSettings.UseHistory)
            return HistorySyncResult.Failure(HistorySyncErrors.HistoryOff);

        if (!Guid.TryParse(item.ID, out Guid guid)
            || !SourceModeFits(item.SourceMode, list)
            || item.TextContent is null
            || item.TextContent.Length > MaxExternalTextLength)
        {
            return HistorySyncResult.Failure(HistorySyncErrors.Invalid);
        }

        string id = guid.ToString();
        List<HistoryInfo> history = LoadedList(list, out bool canMutate);
        HistoryInfo? existing = history.FirstOrDefault(h => string.Equals(h.ID, id, StringComparison.Ordinal));

        // A null ifUnchangedSince creates: the item must not exist yet.
        if (existing is null
            ? ifUnchangedSince is not null
            : ifUnchangedSince is not DateTimeOffset since || !existing.CaptureDateTime.Equals(since))
        {
            return HistorySyncResult.ChangedSince(existing?.CaptureDateTime);
        }

        if (!canMutate)
            return HistorySyncResult.Failure(HistorySyncErrors.Failed);

        // An image comes only with a new image item, as a bare file name the pipe chose.
        bool isNew = existing is null;
        bool imageExpected = isNew && list == HistorySyncList.Image;
        if (imageExpected != newImageFileName is not null
            || (newImageFileName is not null
                && (string.IsNullOrWhiteSpace(newImageFileName) || Path.GetFileName(newImageFileName) != newImageFileName)))
        {
            return HistorySyncResult.Failure(HistorySyncErrors.Invalid);
        }

        // The request never names files: they come from the existing item, or Text Grab names them.
        item.ID = id;
        if (existing is not null)
        {
            item.ImagePath = existing.ImagePath;
            item.WordBorderInfoFileName = existing.WordBorderInfoFileName;
            item.WordBorderInfoJson = existing.WordBorderInfoJson;
        }
        else
        {
            item.ImagePath = newImageFileName ?? string.Empty;
            item.WordBorderInfoFileName = null;
            item.WordBorderInfoJson = null;
        }

        item.ImageContent = null;

        MatchTableToText(item, existing);
        item.SyncDraft = list == HistorySyncList.Text ? HistoryCheckpointPlanner.DraftToKeep(item, existing) : null;
        HistoryFileUtilities.NormalizeHistoryCompatibilityData(item);

        // Replace, never mutate: an open window may hold the existing object and save from it.
        if (existing is not null)
            history.Remove(existing);

        history.Add(item);
        MarkHistoryDirty(list);

        if (list == HistorySyncList.Text)
        {
            // Proof only when the version just replaced is that very checkpoint.
            bool isProven = baseCheckpoint is not null
                && existing?.SyncDraft is HistorySyncDraft draft
                && draft.Id == baseCheckpoint.Id
                && draft.Checkpoint == baseCheckpoint.Checkpoint;
            ExternalTextItemChanged?.Invoke(existing, item, isProven ? baseCheckpoint : null);
        }

        return HistorySyncResult.Success(created: isNew);
    }

    public HistorySyncResult ApplyExternalDelete(string id, HistorySyncList list, DateTimeOffset? ifUnchangedSince)
    {
        if (_disposed)
            return HistorySyncResult.Failure(HistorySyncErrors.Failed);

        if (string.IsNullOrWhiteSpace(id))
            return HistorySyncResult.Failure(HistorySyncErrors.Invalid);

        string normalizedId = id.ToLowerInvariant();
        HistoryInfo? existing = LoadedList(list, out bool canMutate)
            .FirstOrDefault(h => string.Equals(h.ID, normalizedId, StringComparison.Ordinal));

        if (existing is null)
        {
            return ifUnchangedSince is null
                ? HistorySyncResult.Success(found: false)
                : HistorySyncResult.ChangedSince(null);
        }

        if (ifUnchangedSince is DateTimeOffset since && !existing.CaptureDateTime.Equals(since))
            return HistorySyncResult.ChangedSince(existing.CaptureDateTime);

        if (!canMutate)
            return HistorySyncResult.Failure(HistorySyncErrors.Failed);

        // Use the local path, including journaling and artifact cleanup after publication.
        if (list == HistorySyncList.Text)
            RemoveTextHistoryItem(existing);
        else
            RemoveImageHistoryItem(existing);

        return HistorySyncResult.Success(found: true);
    }

    public bool FlushPendingWrites()
    {
        if (_disposed)
            return false;

        // The cached bitmap is left alone: SaveTimer_Tick owns its lifetime.
        if (HasPendingWrite)
        {
            saveTimer.Stop();
            WriteHistory();
        }

        bool saved = !HasPendingWrite && !_historyDeletionRejectedSinceFlush;
        _historyDeletionRejectedSinceFlush = false;
        return saved;
    }

    /// <summary>
    /// The text wins: rebuilds a spreadsheet's table when it is missing or says something else, as after
    /// a phone's edit. Column widths, row heights and wrapping stay where <paramref name="existing"/> has
    /// them, by position, as when the text of an open spreadsheet changes.
    /// </summary>
    private static void MatchTableToText(HistoryInfo item, HistoryInfo? existing)
    {
        if (item.EditorMode != EtwEditorMode.Spreadsheet
            || EditTextTableDocument.TryDeserialize(item.EditTextTableDocumentJson)?.SerializeToText() == item.TextContent)
        {
            return;
        }

        EditTextTableDocument? previous = EditTextTableDocument.TryDeserialize(existing?.EditTextTableDocumentJson);
        EditTextTableDocument rebuilt = EditTextTableDocument.CreateFromText(
            item.TextContent,
            previous?.MinimumRowCount ?? EditTextTableDocument.DefaultMinimumRowCount,
            previous?.MinimumColumnCount ?? EditTextTableDocument.DefaultMinimumColumnCount);

        if (previous is not null)
            rebuilt.ApplyViewMetricsFrom(previous);

        item.EditTextTableDocumentJson = rebuilt.SerializeToJson();
    }

    private List<HistoryInfo> LoadedList(HistorySyncList list, out bool canMutate)
    {
        if (list == HistorySyncList.Text)
            EnsureTextHistoryLoaded();
        else
            EnsureImageHistoryLoaded();

        TouchHistoryCache();
        canMutate = TryRefreshHistoryIndex(list, out List<HistoryInfo> items);
        return items;
    }

    private static bool SourceModeFits(TextGrabMode mode, HistorySyncList list) => list switch
    {
        HistorySyncList.Text => mode == TextGrabMode.EditText,
        HistorySyncList.Image => mode is TextGrabMode.GrabFrame or TextGrabMode.Fullscreen,
        _ => false,
    };
}
