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

    // On a same-row conflict, leave the pending generation intact. Give the caller the disk rows so
    // a stale conditional request still sees the correct version, but do not allow a mutation.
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
        if (_historyWrite is HistoryWrite write && (text ? write.TextGeneration : write.ImageGeneration) is not null)
        {
            publicationInFlight = !write.Publication.IsCompleted;
            if (!publicationInFlight)
            {
                FinishInFlightHistoryWrite();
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
                if (baseline is null || !TryRebaseHistory(baseline.Rows, items, disk, out List<HistoryInfo> merged))
                {
                    Debug.WriteLine($"Pending changes to '{fileName}.json' overlap newer disk changes. Leaving both intact.");
                    items = disk;
                    return false;
                }

                if (text)
                {
                    _textIndexBaseline = new(stamp, [.. disk]);
                    HistoryTextOnly = merged;
                }
                else
                {
                    _imageIndexBaseline = new(stamp, [.. disk]);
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

    private static bool TryRebaseHistory(HistoryInfo[] baseline, List<HistoryInfo> pending, List<HistoryInfo> disk,
        out List<HistoryInfo> merged)
    {
        Dictionary<string, HistoryInfo> original = baseline.DistinctBy(row => row.ID).ToDictionary(row => row.ID);
        Dictionary<string, HistoryInfo> local = pending.DistinctBy(row => row.ID).ToDictionary(row => row.ID);
        Dictionary<string, HistoryInfo> published = disk.ToDictionary(row => row.ID);
        HashSet<string> changedIds = [];
        foreach (string id in original.Keys.Union(local.Keys))
        {
            HistoryInfo? before = original.GetValueOrDefault(id);
            HistoryInfo? after = local.GetValueOrDefault(id);
            if (ReferenceEquals(before, after))
                continue; // Content and view-state edits replace rows in the live list.

            HistoryInfo? onDisk = published.GetValueOrDefault(id);
            if (SamePersistedRow(after, onDisk))
                continue;

            if (!SamePersistedRow(before, onDisk))
            {
                merged = [];
                return false;
            }

            changedIds.Add(id);
        }

        merged = [.. disk.Where(row => !changedIds.Contains(row.ID)), .. pending.Where(row => changedIds.Contains(row.ID))];
        return true;
    }

    private static bool SamePersistedRow(HistoryInfo? left, HistoryInfo? right) =>
        ReferenceEquals(left, right)
        || (left is not null && right is not null && left.CaptureDateTime == right.CaptureDateTime
            && JsonElement.DeepEquals(JsonSerializer.SerializeToElement(left), JsonSerializer.SerializeToElement(right)));
}
