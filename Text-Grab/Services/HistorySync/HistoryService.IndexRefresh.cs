using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using Text_Grab.Models;
using Text_Grab.Utilities;

namespace Text_Grab.Services;

public partial class HistoryService
{
    private bool TryRefreshHistoryForWrite(HistorySyncList list)
    {
        try
        {
            return TryRefreshHistoryIndex(list, out _);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Debug.WriteLine($"Could not refresh the {list} history index before saving. {ex}");
            return false;
        }
    }

    private bool TryRefreshHistoryIndex(HistorySyncList list, out List<HistoryInfo> items)
    {
        bool text = list == HistorySyncList.Text;
        string fileName = text ? nameof(HistoryTextOnly) : nameof(HistoryWithImage);
        items = text ? HistoryTextOnly : HistoryWithImage;
        HistoryIndexBaseline? baseline = text ? _textIndexBaseline : _imageIndexBaseline;
        if (baseline is null)
            return true;

        HistoryFileStamp stamp = HistoryFileUtilities.GetHistoryFileStamp(fileName);
        if (stamp == baseline.Stamp)
            return true;

        bool publicationInFlight = false;
        if (_historyWrite is HistoryWrite write)
        {
            publicationInFlight = !TryAccountForIndexWrite(write, list);
            if (!publicationInFlight)
            {
                items = text ? HistoryTextOnly : HistoryWithImage;
                baseline = text ? _textIndexBaseline : _imageIndexBaseline;
                if (stamp == baseline?.Stamp)
                    return true;
            }
        }

        for (int attempt = 0; attempt < 3; attempt++)
        {
            var loaded = HistoryFileUtilities.LoadHistoryBlocking(fileName, waitForRecoveryLease: false);
            HistoryFileStamp afterLoad = HistoryFileUtilities.GetHistoryFileStamp(fileName);
            if (stamp != afterLoad)
            {
                stamp = afterLoad;
                continue;
            }

            // It might be our own publication; don't rebase until we can account for its generation.
            if (publicationInFlight)
            {
                Debug.WriteLine($"The {fileName} history index changed during an in-flight save. Deferring mutations.");
                items = loaded.HistoryItems;
                return false;
            }

            if (text ? _textHistoryDirty : _imageHistoryDirty)
            {
                List<HistoryInfo> disk = loaded.HistoryItems;
                HistoryFileUtilities.NormalizeHistoryIds(disk);
                HistoryFileUtilities.NormalizeHistoryCompatibilityData(disk);
                if (baseline is null)
                {
                    Debug.WriteLine($"Could not rebase pending changes to '{fileName}.json' without a baseline.");
                    items = disk;
                    return false;
                }

                HistoryIndexSnapshot snapshot = HistoryIndexSnapshot.Capture([.. disk]);
                List<HistoryInfo> merged = RebaseHistory(list, baseline.Snapshot, items, disk);
                if (text)
                {
                    _textIndexBaseline = new(stamp, snapshot);
                    HistoryTextOnly = merged;
                }
                else
                {
                    _imageIndexBaseline = new(stamp, snapshot);
                    HistoryWithImage = merged;
                }
            }
            else if (text)
                SetLoadedTextHistory(loaded, stamp);
            else
                SetLoadedImageHistory(loaded, stamp);

            items = text ? HistoryTextOnly : HistoryWithImage;
            if (text)
                HistoriesReloaded?.Invoke();
            return true;
        }

        throw new IOException($"The {fileName} history index kept changing while it was being loaded.");
    }

    private List<HistoryInfo> RebaseHistory(HistorySyncList list, HistoryIndexSnapshot baseline,
        List<HistoryInfo> pending, List<HistoryInfo> disk)
    {
        Dictionary<string, HistoryInfo> original = baseline.Values.DistinctBy(row => row.ID).ToDictionary(row => row.ID);
        HashSet<HistoryInfo> originalLiveRows = new(baseline.LiveRows, ReferenceEqualityComparer.Instance);
        Dictionary<string, HistoryInfo> local = pending.DistinctBy(row => row.ID).ToDictionary(row => row.ID);
        Dictionary<string, HistoryInfo> published = disk.ToDictionary(row => row.ID);
        HashSet<string> changedIds = [];
        HashSet<string> usedIds = new(local.Keys.Concat(published.Keys), StringComparer.OrdinalIgnoreCase);
        Lazy<HashSet<string>?>? deletedTextIds = list == HistorySyncList.Text ? new(LoadDeletedTextIds) : null;
        List<HistoryInfo> copies = [];
        foreach (string id in original.Keys.Union(local.Keys))
        {
            HistoryInfo? before = original.GetValueOrDefault(id);
            HistoryInfo? after = local.GetValueOrDefault(id);
            if (after is not null && originalLiveRows.Contains(after))
                continue; // Content and view-state edits replace rows in the live list.

            HistoryInfo? onDisk = published.GetValueOrDefault(id);
            if (SamePersistedRow(after, onDisk))
                continue;

            if (!SamePersistedRow(before, onDisk))
            {
                if (after is not null)
                    copies.Add(CreateRebasedConflictCopy(list, after, usedIds, deletedTextIds));
                else
                    RejectHistoryDeletion(list, id);
                continue;
            }

            changedIds.Add(id);
        }

        return [.. disk.Where(row => !changedIds.Contains(row.ID)),
            .. pending.Where(row => changedIds.Contains(row.ID)), .. copies];
    }

    private static HistoryInfo CreateRebasedConflictCopy(HistorySyncList list, HistoryInfo local, HashSet<string> usedIds,
        Lazy<HashSet<string>?>? deletedTextIds)
    {
        HistoryInfo copy = local.ShallowCopy();
        copy.SyncRevision = null;
        copy.SyncDraft = null;
        copy.CaptureDateTime = DateTimeOffset.Now;

        if (local.SyncDraft is { ConflictOf: null } draft
            && Guid.TryParse(local.ID, out Guid originalId) && originalId.ToString() == local.ID
            && !usedIds.Contains(draft.Id) && deletedTextIds?.Value is { } deleted && !deleted.Contains(draft.Id))
        {
            // An open editor already knows how to continue in its branch's reserved copy.
            copy.ID = draft.Id;
            usedIds.Add(copy.ID);
            copy.SyncDraft = draft with { ConflictOf = local.ID };
        }
        else
        {
            do { copy.ID = Guid.NewGuid().ToString(); }
            while (!usedIds.Add(copy.ID));
        }

        Debug.WriteLine($"Preserved a conflicting {list} history edit to '{local.ID}' as '{copy.ID}'.");
        return copy;
    }

    private HashSet<string>? LoadDeletedTextIds()
    {
        try
        {
            return HistorySyncJournalUtilities.Load().Deleted.Concat(_pendingHistoryDeletes.Select(deletion => deletion.Entry))
                .Where(entry => entry.List == HistorySyncJournalUtilities.TextList)
                .Select(entry => entry.Id)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or TimeoutException)
        {
            Debug.WriteLine($"Could not read deleted text history IDs. Using fresh IDs for conflict copies. {ex}");
            return null;
        }
    }

    private static bool SamePersistedRow(HistoryInfo? left, HistoryInfo? right) =>
        ReferenceEquals(left, right)
        || (left is not null && right is not null && left.CaptureDateTime == right.CaptureDateTime
            && JsonElement.DeepEquals(JsonSerializer.SerializeToElement(left), JsonSerializer.SerializeToElement(right)));
}
