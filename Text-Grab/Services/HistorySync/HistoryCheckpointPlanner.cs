using System;
using Text_Grab.Models;

namespace Text_Grab.Services;

internal enum HistoryCheckpointAction
{
    /// <summary>The window has nothing that history doesn't.</summary>
    Unchanged,

    /// <summary>Save a first item.</summary>
    Create,

    /// <summary>Replace the version the window last saw.</summary>
    Replace,

    /// <summary>The item changed somewhere else, or is gone. Save to the branch's own copy and go on there.</summary>
    Copy,

    /// <summary>The item was deleted. Save nothing.</summary>
    Detached,
}

/// <param name="Id">The item to save to.</param>
/// <param name="Draft">The checkpoint the saved item is marked with; null when there is nothing to save.</param>
/// <param name="Existing">The item now in history at <paramref name="Id"/>; null when there is none.</param>
internal sealed record HistoryCheckpointPlan(
    HistoryCheckpointAction Action, string Id, HistorySyncDraft? Draft, HistoryInfo? Existing);

internal enum HistoryRefreshAction
{
    None,

    /// <summary>The editor needs no change: take the version, leave the editor alone.</summary>
    AdvanceBase,

    /// <summary>Nothing would be lost: show the new version.</summary>
    Apply,

    /// <summary>The hub already moved this window's edits to their own copy: go on there.</summary>
    ContinueInCopy,

    /// <summary>The editor has work of its own: keep it, and tell the user about the new version.</summary>
    Offer,
}

/// <summary>
/// The decisions of sync H3, with no editor, list or clock: where a window's content may be saved, and
/// whether a version from the hub may replace what a window shows.
/// </summary>
internal static class HistoryCheckpointPlanner
{
    /// <param name="contentHash">The content to save.</param>
    /// <param name="find">The text history item with an ID, or null.</param>
    /// <param name="wasDeleted">
    /// Whether the user deleted the item with an ID, rather than it having been trimmed. Given the time of
    /// the version the window saw, it also covers Clear History.
    /// </param>
    public static HistoryCheckpointPlan PlanSave(EditorHistoryBinding binding, string contentHash,
        Func<string, HistoryInfo?> find, Func<string, DateTimeOffset?, bool> wasDeleted)
    {
        if (binding.IsDetached)
            return new HistoryCheckpointPlan(HistoryCheckpointAction.Detached, binding.Id, null, null);

        HistoryInfo? row = binding.Id.Length == 0 ? null : find(binding.Id);

        if (binding.Base is not HistoryRowVersion seen)
        {
            return row is null
                ? new HistoryCheckpointPlan(HistoryCheckpointAction.Create, binding.EnsureId(), NewBranch(), null)
                : PlanCopy(binding, contentHash, find, wasDeleted);
        }

        bool hasLocalEdits = binding.HasLocalEdits(() => contentHash);
        if (row is null)
        {
            // Missing isn't deleted: the oldest items are trimmed. Neither is ever saved again at the same
            // ID. A trimmed item's unsaved edits go into a copy.
            if (wasDeleted(binding.Id, seen.CaptureDateTime))
                return new HistoryCheckpointPlan(HistoryCheckpointAction.Detached, binding.Id, null, null);

            return hasLocalEdits || !binding.IsLastCheckpointWritten
                ? PlanCopy(binding, contentHash, find, wasDeleted)
                : new HistoryCheckpointPlan(HistoryCheckpointAction.Unchanged, binding.Id, null, null);
        }

        HistoryRowVersion current = HistoryRowVersion.Of(row);

        // A window with no edits has nothing to save, whatever the item has become, unless the item lost a
        // checkpoint this window saved.
        if (current.ContentHash == contentHash
            || (!hasLocalEdits && (current.ContentHash == seen.ContentHash || binding.IsSafeSuccessor(row))))
        {
            return new HistoryCheckpointPlan(HistoryCheckpointAction.Unchanged, row.ID, null, row);
        }

        // Compared by content. A newer revision of the same content is still what these edits started from.
        if (current.ContentHash != seen.ContentHash)
            return PlanCopy(binding, contentHash, find, wasDeleted);

        HistorySyncDraft draft = binding.LastCheckpoint is HistorySyncDraft last
            ? last with { Checkpoint = last.Checkpoint + 1 }
            : NewBranch();
        return new HistoryCheckpointPlan(HistoryCheckpointAction.Replace, row.ID, draft, row);
    }

    private static HistoryCheckpointPlan PlanCopy(EditorHistoryBinding binding, string contentHash,
        Func<string, HistoryInfo?> find, Func<string, DateTimeOffset?, bool> wasDeleted)
    {
        if (binding.ReservedCopyId is string reserved)
        {
            HistorySyncDraft draft = binding.LastCheckpoint! with
            {
                Checkpoint = binding.LastCheckpoint.Checkpoint + 1,
                ConflictOf = binding.Id,
            };

            HistoryInfo? copy = find(reserved);
            if (copy is null && !wasDeleted(reserved, null))
                return new HistoryCheckpointPlan(HistoryCheckpointAction.Copy, reserved, draft, null);

            // The hub got there first. A copy that was edited is someone else's work, so it is left alone,
            // and one that was deleted isn't brought back.
            if (copy is not null && binding.IsOwnCopy(copy))
            {
                return new HistoryCheckpointPlan(HistoryCheckpointAction.Copy, reserved,
                    HistoryContentHash.Of(copy) == contentHash ? null : draft, copy);
            }
        }

        HistorySyncDraft newBranch = NewBranch();
        return new HistoryCheckpointPlan(
            HistoryCheckpointAction.Copy, newBranch.Id, newBranch with { ConflictOf = binding.Id }, null);
    }

    /// <param name="row">The item now in history at the window's ID.</param>
    /// <param name="reservedCopy">The item now in history at the window's reserved copy ID.</param>
    /// <param name="editorHash">The content of the editor.</param>
    public static HistoryRefreshAction PlanRefresh(EditorHistoryBinding binding, HistoryInfo? row,
        HistoryInfo? reservedCopy, Func<string> editorHash)
    {
        if (binding.IsDetached || row is null || binding.Base is not HistoryRowVersion seen)
            return HistoryRefreshAction.None;

        HistoryRowVersion current = HistoryRowVersion.Of(row);
        if (current == seen)
            return HistoryRefreshAction.None;

        if (current.ContentHash == seen.ContentHash || current.ContentHash == editorHash())
            return HistoryRefreshAction.AdvanceBase;

        if (!binding.HasLocalEdits(editorHash) && binding.IsSafeSuccessor(row))
            return HistoryRefreshAction.Apply;

        return reservedCopy is not null && binding.IsOwnCopy(reservedCopy)
            ? HistoryRefreshAction.ContinueInCopy
            : HistoryRefreshAction.Offer;
    }

    /// <summary>
    /// The marker an item from the hub may keep, or null. A marker says its item's content <em>is</em> that
    /// checkpoint. A hub that doesn't know the marker sends it back with a phone's text, because it starts
    /// from the item it last read, so it is kept only where it can be true.
    /// </summary>
    public static HistorySyncDraft? DraftToKeep(HistoryInfo incoming, HistoryInfo? existing)
    {
        if (incoming.SyncDraft is not HistorySyncDraft draft)
            return null;

        bool isOnItsCopy = draft.Id == incoming.ID;
        if (isOnItsCopy != draft.ConflictOf is not null)
            return null;

        if (existing is null)
            return isOnItsCopy ? draft : null;

        if (existing.SyncDraft is not HistorySyncDraft before || before.Id != draft.Id)
            return null;

        // The same checkpoint with other content isn't that checkpoint. A later one can only come from the
        // hub on the branch's copy, where it sends the branch's later saves.
        if (before.Checkpoint == draft.Checkpoint)
            return HistoryContentHash.Of(existing) == HistoryContentHash.Of(incoming) ? draft : null;

        return isOnItsCopy && draft.Checkpoint > before.Checkpoint ? draft : null;
    }

    private static HistorySyncDraft NewBranch() => new(Guid.NewGuid().ToString(), 1);
}
