using System;
using Text_Grab.Models;

namespace Text_Grab.Services;

/// <summary>
/// What the history sync pipe changes. <see cref="HistoryService"/> implements it. Every member is
/// called on the UI thread, never from the pipe's thread.
/// </summary>
public interface IHistorySyncTarget
{
    /// <summary>
    /// Adds <paramref name="item"/>, or replaces the item with its ID. A null
    /// <paramref name="ifUnchangedSince"/> means the item must not exist yet. For a new image item,
    /// <paramref name="newImageFileName"/> is the image file already written to the history folder.
    /// </summary>
    HistorySyncResult ApplyExternalUpsert(HistoryInfo item, HistorySyncList list,
        DateTimeOffset? ifUnchangedSince, string? newImageFileName);

    /// <summary>
    /// The same, when the hub also says <paramref name="baseCheckpoint"/> is part of what
    /// <paramref name="item"/> was made from (sync H3). It never changes whether the upsert is accepted.
    /// </summary>
    HistorySyncResult ApplyExternalUpsert(HistoryInfo item, HistorySyncList list,
        DateTimeOffset? ifUnchangedSince, string? newImageFileName, HistorySyncCheckpoint? baseCheckpoint) =>
        ApplyExternalUpsert(item, list, ifUnchangedSince, newImageFileName);

    /// <summary>Deletes the item with <paramref name="id"/>, as if the user had deleted it.</summary>
    HistorySyncResult ApplyExternalDelete(string id, HistorySyncList list, DateTimeOffset? ifUnchangedSince);

    /// <summary>Writes pending history changes now. False if anything is still unwritten or a stale deletion was rejected.</summary>
    bool FlushPendingWrites();
}
