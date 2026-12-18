using System;
using System.Collections.Generic;
using Text_Grab.Models;

namespace Text_Grab.Services;

/// <summary>
/// What one open Edit Text Window knows about its text history item: which item it saves to, the exact
/// version it last saw there, whether its editor has changed since, and which checkpoints it saved
/// (sync H3). State only; <see cref="HistoryCheckpointPlanner"/> decides what to do with it.
/// </summary>
/// <remarks>Used on the UI thread only, like the history lists.</remarks>
internal sealed class EditorHistoryBinding
{
    // The content of each checkpoint of the current branch, to recognize a copy the hub made of one.
    private readonly Dictionary<long, string> checkpointHashes = [];

    // EditCount when the editor last matched Base, or -1 when only its content can tell.
    private long baseEditCount;

    // What the editor itself gave for Base: a Markdown round trip can make it differ from the item's text.
    private string? baseEditorHash;
    private HistoryRowVersion? trustedSuccessor;
    private long submission;

    /// <summary>The item this window saves to, or "" when it has none yet.</summary>
    public string Id { get; private set; } = string.Empty;

    /// <summary>The version of the item this window last loaded, adopted or saved. Null when it was never in history.</summary>
    public HistoryRowVersion? Base { get; private set; }

    /// <summary>
    /// True when <see cref="Base"/> is a checkpoint this window saved. The hub may not have it, so a
    /// newer version replaces the editor's text only with proof that it includes the checkpoint.
    /// </summary>
    public bool IsBaseOwnCheckpoint { get; private set; }

    /// <summary>The last checkpoint of the current edit branch, or null before the first one.</summary>
    public HistorySyncDraft? LastCheckpoint { get; private set; }

    /// <summary>The item was deleted from history. Nothing is saved until the user asks for a new item.</summary>
    public bool IsDetached { get; private set; }

    /// <summary>How many local changes the document has had. It only grows.</summary>
    public long EditCount { get; private set; }

    /// <summary>False until the last checkpoint has reached the disk.</summary>
    public bool IsLastCheckpointWritten { get; private set; } = true;

    public string? SyncRevision => Base?.SyncRevision;

    /// <summary>The ID kept for this branch's copy, while the branch is still on the item it started from.</summary>
    public string? ReservedCopyId => LastCheckpoint is { ConflictOf: null } draft ? draft.Id : null;

    /// <summary>Whether the document changed at all since <see cref="Base"/>, even if it was changed back.</summary>
    public bool HasChangedSinceBase => EditCount != baseEditCount;

    /// <summary>The one place a window without a history item gets an ID.</summary>
    public string EnsureId()
    {
        if (string.IsNullOrWhiteSpace(Id))
            Id = Guid.NewGuid().ToString();

        return Id;
    }

    /// <summary>Records a local change to the document: text, editor mode or code language.</summary>
    public void NoteLocalEdit() => EditCount++;

    /// <summary>
    /// Whether the editor holds something <see cref="Base"/> doesn't. Content that was changed and then
    /// changed back is not an edit.
    /// </summary>
    public bool HasLocalEdits(Func<string> editorHash)
    {
        if (Base is not HistoryRowVersion seen)
            return true;

        if (!HasChangedSinceBase)
            return false;

        string hash = editorHash();
        return hash != baseEditorHash && hash != seen.ContentHash;
    }

    /// <summary>The editor now shows <paramref name="row"/>. Editing from here starts a new branch.</summary>
    public void Bind(HistoryInfo row, string editorHash)
    {
        Unbind();
        Id = row.ID;
        Base = HistoryRowVersion.Of(row);
        SetEditorBaseline(editorHash);
    }

    /// <summary>The editor's content as it stands is <see cref="Base"/>'s content.</summary>
    public void SetEditorBaseline(string editorHash)
    {
        baseEditorHash = editorHash;
        baseEditCount = EditCount;
    }

    /// <summary>
    /// Takes a newer version that needs no change to the editor. When its content is still
    /// <see cref="Base"/>'s, only its revision moved on: local edits made to that content, and their
    /// branch, stay as they are. Otherwise the editor already shows the new content.
    /// </summary>
    public void AdvanceBase(HistoryInfo row, Func<string> editorHash)
    {
        HistoryRowVersion version = HistoryRowVersion.Of(row);
        if (Base?.ContentHash != version.ContentHash)
        {
            Bind(row, editorHash());
            return;
        }

        if (trustedSuccessor == version)
            IsBaseOwnCheckpoint = false;

        Base = version;
        trustedSuccessor = null;
    }

    /// <summary>Forgets the history item, so the next save creates a new one.</summary>
    public void Unbind()
    {
        Id = string.Empty;
        Base = null;
        IsBaseOwnCheckpoint = false;
        LastCheckpoint = null;
        IsDetached = false;
        checkpointHashes.Clear();
        trustedSuccessor = null;
        submission = 0;
        IsLastCheckpointWritten = true;
        baseEditorHash = null;
        baseEditCount = EditCount;
    }

    /// <summary>The item was deleted. The editor keeps its text, and nothing is saved from here on.</summary>
    public void Detach() => IsDetached = true;

    /// <summary>The editor's content was saved as <paramref name="row"/>.</summary>
    /// <param name="submission">The save's number, for <see cref="HistoryWritten"/>.</param>
    public void CheckpointSaved(HistoryInfo row, HistorySyncDraft draft, long submission)
    {
        if (draft.Id != LastCheckpoint?.Id)
            checkpointHashes.Clear();

        HistoryRowVersion version = HistoryRowVersion.Of(row);
        Id = row.ID;
        Base = version;
        IsBaseOwnCheckpoint = true;
        LastCheckpoint = draft;
        checkpointHashes[draft.Checkpoint] = version.ContentHash;
        trustedSuccessor = null;
        this.submission = submission;
        IsLastCheckpointWritten = false;
        SetEditorBaseline(version.ContentHash);
    }

    /// <summary>
    /// A history write succeeded, holding every save up to <paramref name="lastSubmission"/>. A write
    /// from before this window's last checkpoint says nothing about it.
    /// </summary>
    public void HistoryWritten(long lastSubmission)
    {
        if (submission <= lastSubmission)
            IsLastCheckpointWritten = true;
    }

    /// <summary>
    /// Whether <paramref name="copy"/> is this branch's own copy, unchanged since one of its checkpoints.
    /// The marker alone isn't enough: someone may have edited the copy.
    /// </summary>
    public bool IsOwnCopy(HistoryInfo copy) =>
        copy.SyncDraft is HistorySyncDraft draft
        && draft.Id == copy.ID
        && draft.Id == ReservedCopyId
        && draft.ConflictOf == Id
        && checkpointHashes.TryGetValue(draft.Checkpoint, out string? hash)
        && hash == HistoryContentHash.Of(copy);

    /// <summary>
    /// The branch goes on in its own copy. The copy may hold an older checkpoint than the editor, so the
    /// editor keeps its text, and only its content decides whether it has edits to save.
    /// </summary>
    public void ContinueInCopy(HistoryInfo copy)
    {
        LastCheckpoint = LastCheckpoint! with { ConflictOf = Id };
        HistoryRowVersion version = HistoryRowVersion.Of(copy);
        Id = copy.ID;
        Base = version;
        IsBaseOwnCheckpoint = true;
        trustedSuccessor = null;
        baseEditorHash = version.ContentHash;
        baseEditCount = -1;
    }

    /// <summary>
    /// The hub replaced the item. Remembers whether the new version is proven to include this window's
    /// checkpoint: directly, or by replacing a version that was.
    /// </summary>
    public void ObserveReplacement(HistoryInfo replaced, HistoryInfo row, HistorySyncCheckpoint? accepted)
    {
        HistoryRowVersion before = HistoryRowVersion.Of(replaced);
        bool isProven = before == Base
            && accepted is not null
            && accepted.Id == LastCheckpoint?.Id
            && accepted.Checkpoint == LastCheckpoint.Checkpoint;

        trustedSuccessor = isProven || trustedSuccessor == before ? HistoryRowVersion.Of(row) : null;
    }

    /// <summary>Whether <paramref name="row"/> can replace <see cref="Base"/> without losing anything saved here.</summary>
    public bool IsSafeSuccessor(HistoryInfo row) =>
        !IsBaseOwnCheckpoint || trustedSuccessor == HistoryRowVersion.Of(row);
}
