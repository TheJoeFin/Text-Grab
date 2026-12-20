# H3 · Sync an open Edit Text Window

**Status:** The Text Grab half is implemented on `sync/h3-open-editor-sync`, behind a setting
that is off by default. The hub half ([Text Grab Sync work](#text-grab-sync-work)) is not, so the
setting's switch is disabled until it ships: a comment in `Pages/EditTextWindowSettings.xaml` says
how to enable it. The packaged run and the paired-phone check wait for the hub too. Depends on Text Grab's [H1](H1-History-Files-For-Sync.md) and
[H2](H2-History-Sync-Pipe.md).

**Before merging:** See the [local history stability review and fix tracker](Local-History-Stability.md). The findings also affect installations without Text Grab Sync; LH-03 covers opening a grab whose ID matches a text-history copy.

This file was written in the hub's repo and corrected here after building the Text Grab half:
see [What building it settled](#what-building-it-settled). Where the two copies differ, this one
is right. The `SyncDraft` and `baseCheckpoint` details there are part of the contract the hub needs.

## What users should see

- An edit from a phone refreshes the matching open Edit Text Window (ETW) automatically **only
  when it is safe to do so**. It does not open or focus a window. An editor with local changes
  keeps its text and shows a notice that a newer version is available.
- After **five seconds without a local content edit**, Text Grab saves the changed document
  to history. Continuous typing keeps postponing the save; there is no maximum interval.
  The existing hub watcher picks up the save, so phones can receive it without the window closing.
- Use an explicit Text Grab opt-in for open-window history autosave: drafts can enter history
  and sync before close. `UseHistory` must also be on. Turning autosave off does not turn off
  safe incoming refresh. Closing the window is still a fallback, not a requirement for sync.
- First release: history-backed and untitled ETWs in Text, Markdown, and Code modes. Do not
  autosave file-backed buffers to history or change their Save, Don't Save, or recovery behavior.
  Spreadsheet windows refresh and close safely too, but don't autosave (see
  [Spreadsheets](#what-building-it-settled)). No new Grab Frame behavior or phone UI.

## Text Grab work

Start with `Views/EditTextWindow.xaml.cs`, its `Files` and `Menus` partials, `IEditorSession`,
`Services/HistoryService.cs`, and H2's `HistorySyncPipeHost`. The existing ETW history snapshot
is `AsHistoryItem()`. The history service already debounces disk writes by about 500 ms;
H3's five-second timer decides **when to submit** a snapshot, not how to write its file.

### Save while open

1. Keep one dispatcher debounce per eligible window. Reset it on a genuine local document edit,
   including undo/redo that changes content. Use the authoritative document for the current
   editor mode, not the contents of a hidden control. Initial loads, history navigation, remote
   refresh, caret and layout changes, and presentation-only notifications are not edits.
   Do not capture during IME composition or an incomplete editor transaction. Cancel or
   invalidate pending work when the document, mode, setting, or window changes.
2. Track the bound history ID, the history version the window observed, the last meaningfully
   changed snapshot saved to history, and the checkpoint identity below. Compare a snapshot
   before assigning a new `CaptureDateTime`: an unchanged or already-saved close makes no new
   checkpoint. An untitled window gets one stable GUID on its first eligible nonblank save.
   A bound document deliberately cleared to empty is an edit, not a delete. Never let the
   existing same-text deduplication take over a different item's ID on this save path.
3. Use a single checked save path for timer and eligible close saves. On the history dispatcher,
   compare the current row with the exact base that window observed (ID, full-precision
   `CaptureDateTime`, `SyncRevision`, and relevant content), then replace the row through
   `HistoryService`; do not mutate a shared `HistoryInfo`. Carry the version's opaque
   `SyncRevision` through successive local writes; do not mint or promote a hub revision.
   Distinct history writes need distinct `CaptureDateTime` values for H2's conditional check.
   If a newer row is already present, preserve local work as a separately identified copy
   and rebind the editing session after the copy is saved. Never save a stale buffer back over
   the original, even on close.
4. Persist through the H1 safe writer. Do not mark the captured generation saved until the
   write succeeds; a failure retains the dirty checkpoint and retries without resetting the
   five-second edit timer or forgetting newer input. A completion for an older generation
   or a previous document cannot mark the current one saved. Close saves the last actual
   changes through the same path without waiting for the hub or phone.

### Refresh from an accepted H2 write

1. After an H2 text upsert passes `ifUnchangedSince` and replaces the history row, publish a
   process-local observation to ETWs bound to that exact ID. Never target by window title,
   visible text, or most recently focused window. Deliver on the editor dispatcher; recheck
   the binding and latest history snapshot when applying, and coalesce older observations.
   Do not run editor actions reentrantly inside the history mutation. Unsubscribe on close.
   No hub-side window automation or extra IPC.
2. Automatically apply only if the editor still shows its last loaded or adopted history
   version, or exactly matches a local checkpoint the hub confirms it accepted on that same
   item. Defer during composition or an active edit transaction. **An autosave alone does not
   make an editor safe to overwrite.** Compare against the canonical editor snapshot, so
   uncheckpointed changes still block the refresh. If the incoming snapshot already equals
   the editor, advance its observed base without replacing the buffer or adding an undo entry;
   never adopt the incoming `SyncRevision` while still showing different local text.
3. Use the mode's normal document update path with local change tracking suppressed. Preserve
   focus, selection, scroll and undo where that mode can do so safely; if replacing would
   discard user state, defer and offer review instead. Applying a remote update must not
   schedule a save, modify a disk file, or re-upload the update.
4. With a divergent draft, show an in-window notice. Keep the buffer editable. Offer review
   and a way to open/adopt the current history version without losing the draft; adopting
   different text requires the draft to be durably preserved first. A delete or Clear History
   detaches the window without closing or clearing it. Cancel its pending saves and require
   an explicit **Save as new history item** before publishing that buffer again. If a row
   is merely trimmed, never infer a synced deletion or blindly write against the missing ID.

### Checkpoint and conflict identity

A save to PC history can race ahead of the hub's writeback. For example, ETW starts at `A`;
the phone publishes `B`, while the PC checkpoints `C` and then `C2` before `B` reaches Text
Grab. The outcome must be `B` at the original ID, `C2` at a separate conflict ID, and the
window still showing the user's work. `C2` must not replace `B` because `C` was processed.

Use this **optional, Windows-only history property** for eligible ETW checkpoints. Preserve
it through H1 serialization and H2's existing `item` shape when materializing a checkpoint.
It is not a phone field.

| `SyncDraft` member | Contract |
|---|---|
| `id` | A fresh lowercase GUID allocated for one local edit branch, not the original history ID. Reserve it as that branch's first conflict-copy ID. Separate windows get separate branch IDs. |
| `checkpoint` | A positive 64-bit integer increasing within the branch. Keep the same value on retry; advance only for a new meaningful snapshot. |
| `conflictOf` | Absent on the original. On a PC-created or hub-materialized fork, the GUID of the item it forked from. |

- If Text Grab detects divergence first, save the copy at the reserved ID. If the hub detects
  it first, it materializes the same copy through H2. Recognize an existing copy as this
  window's only when the branch and checkpoint/payload match. Rebinding must not replace
  the displayed editor with an older checkpoint. If a materialized copy was independently
  edited or deleted, do not overwrite or resurrect it: preserve any new divergent work in a
  new branch under the same conflict rules. Start a fresh branch when editing from a newly
  adopted base rather than carrying an old checkpoint counter across documents.
- A normal phone upsert or a repair of the original must not stamp a different payload as the
  PC checkpoint. Keep the branch marker on a pushed copy only when the contents really are
  that checkpoint. Compare branch metadata in addition to the snapshot before treating a
  writeback as recognition of that draft.
- For a later update to a checkpoint the hub accepted **on the same item**, H2 `hello.result`
  advertises optional `etwCheckpoints: true`. On such a connection, an `upsert` may carry
  optional `baseCheckpoint: { "id": "<draft GUID>", "checkpoint": 3 }` beside `item`.
  The hub sends it only if the checkpoint was integrated into that record's lineage, not
  forked or merely seen. Text Grab offers it to the editor only if the row being replaced
  passed H2's timestamp check and has that exact checkpoint marker. A timestamp or
  `SyncRevision` alone is not proof. Without a matching proof, protect the local buffer and
  offer review. Do not change H2's version, operations, or history acceptance checks.
- Do not infer cross-process safety from the dispatcher. H2 has one host per history folder,
  but Text Grab can run multiple processes. For v1, enable H3 only in a single-writer history
  profile. Fall back to the existing behavior in a shared multi-writer profile unless the
  writes can be routed through the owning process. Use isolated history for the tests.

### What building it settled

The code is `Views/EditTextWindow.HistorySync.cs` (the window), `EditorHistoryBinding` (what a
window knows), `HistoryCheckpointPlanner` (the decisions) and `HistoryService.Checkpoints.cs` (the
checked save).

**Contract with the hub**

- `SyncDraft` is written as `"SyncDraft":{"id":"<guid>","checkpoint":3,"conflictOf":"<guid>"}`, with
  `conflictOf` left out on the original. The property name is PascalCase like the rest of the item,
  its members are camelCase. A malformed marker is read as none; it never rejects the item.
- A marker is kept on an item from the hub only where it can be true: on the original, with the same
  checkpoint and the same content; on the branch's copy (`id` equals the item's ID, and `conflictOf`
  is set), when the copy is new, unchanged, or at a later checkpoint. Elsewhere Text Grab drops it
  and still accepts the item. This matters because H2's hub starts from the item it last read, so it
  returns the marker with a phone's text.
- A missing or null `baseCheckpoint` means no proof. One that is present but malformed is `badRequest`,
  like H2's other fields. A proof carries on through later hub versions of the same item, so a
  window that looks late still refreshes.
- **Without proof, the window saves its text as a conflict copy** at the next autosave or on close,
  even if the phone's edit was made from that very checkpoint. With a hub that doesn't send
  `baseCheckpoint`, each phone edit of an autosaved, still open item therefore makes a copy. This is
  the main reason the hub goes first.

**Saving**

- Content is the text, the editor mode and the code language (Code mode only). Changing the mode or
  picking a language is an edit. A detected language is not.
- The base is compared by that content, not by revision. If only `SyncRevision` or
  `CaptureDateTime` moved on, unsaved edits go on from the newer row instead of forking.
- The Markdown editor and the spreadsheet can write an untouched document another way than it was
  saved. That rewrite is not an edit, so opening and closing such an item no longer changes it.
- Closing an unedited window makes no new version, so it no longer moves the item to the top of
  Recent. How the window looked (layout, calculation pane, bottom bar) is still saved on the item,
  with the same `CaptureDateTime`.
- With autosave off, a window opened from history still closes through the checked save, so it can't
  replace a phone's edit. A new window still closes the old way, same-text takeover included, and
  closing a cleared window still leaves its item alone. Clearing is saved only with autosave on.
- Opening a file in a window that shows a history item ends their connection: the file is another
  document. Before, **Save to History** in the close prompt replaced that item.

**Spreadsheets**

The first build left these alone: an open spreadsheet kept the old cells, and closing it wrote them
over the phone's edit. Now a spreadsheet item works like the others, except for autosave.

- A phone's edit shows in an open spreadsheet as one undoable change. Only the cells that differ are
  written. The grid is rebuilt only when the columns change, and then the selection, scroll position
  and focus are put back.
- **An open cell makes the refresh wait**, even if nothing was typed in it. The window looks again
  every second and refreshes after the cell is committed or cancelled.
- Changing a cell doesn't change the window's text right away, so the window copies the grid into the
  text before it decides whether it has edits. Without that, a changed cell would be replaced.
- **The table is not content.** The text holds the cells. The rest of the table is column widths, row
  heights and wrapping, which is how the window looked. Changing only those makes no new version and
  doesn't stop a refresh. Closing saves them on the item, with the same `CaptureDateTime`. They are
  kept by position, so a row or column the phone adds in the middle moves the cells but not them.
- A spreadsheet is saved only on close, through the checked save, as a checkpoint with a `SyncDraft`.
  Text that is still being typed in a cell is included. A cleared spreadsheet leaves its item alone
  even with autosave on, because it doesn't autosave.
- Closing a spreadsheet whose item was deleted no longer brings the item back. As in the other modes,
  it asks first if there are unsaved edits.
- The hub still compares the whole table. It takes the table that Text Grab rebuilds after a phone's
  edit for an edit made on the PC. So a second phone edit, made before the phone has pulled again,
  becomes a conflict copy, and so does a phone's edit that meets a new column width from the PC. That
  has to be fixed in the hub.

**Refreshing**

- Text and Code apply only the part that changed, as one undoable edit. The Markdown editor is
  rebuilt to show new text, so it refreshes by itself only with no selection and nothing to undo or
  redo; otherwise it offers the version. So does a version in another editor mode.
- Known limit: when the phone deletes or rewrites the selected words, the selection can end up on a
  letter or two of what is left, because the change is worked out from the two texts.
- While an input method is composing, a document is loading or a selection is being dragged, the
  refresh tries again after a second and the autosave after another five.

**Deleted or trimmed**

- H1's journal tells them apart. An item named there, or last seen before the latest Clear History,
  was deleted: the window detaches. Any other missing item was trimmed: unsaved edits go into a copy.
- **Added:** closing a detached window with unsaved edits asks first (Save as new item, Don't Save,
  Cancel). The spec's rule alone would have dropped them silently.

**One process**

- The pipe can't show that there is only one writer: a process that isn't the host still writes
  history. Every Text Grab process instead holds one of 32 numbered named mutexes for its history
  folder, and H3 works only while no other number exists. It checks at every autosave and refresh,
  and tries again every five seconds, so a process that starts and ends only delays them.
- So with Text Grab in the tray and a second process started from the Start menu, autosave and
  refresh wait in both until one exits. A window that already saved a checkpoint still closes
  through the checked save.
- A build from before H3 doesn't register, so a process of one running beside this one isn't seen.
- A long-open window reads the history file again before saving if another process changed it.

## Text Grab Sync work

1. **Fix the stale-base race before enabling the timer.** In `SyncEngine.ObserveTextGrabItem`,
   do not advance a stale branch's base to the retained original revision on `Conflict`.
   Add focused regression cases for two successive stale snapshots before writeback and for
   a valid series of non-conflicting local saves. Do not change the phone merge rules.
2. **Track one copy per branch.** Parse and validate `SyncDraft` in `TextGrabItemMapper`; pass
   the checkpoint metadata separately from sync fields. In `SyncEngine`/`HubStore`, track
   the `(originalId, draftId)` route, accepted checkpoint, and destination base durably and
   transactionally. Once forked, route later snapshots of that branch to the copy and compare
   against the copy's accepted base, not the original. Ignore repeated or older checkpoints;
   never treat two different payloads with the same checkpoint identity as interchangeable.
   The route must survive restart and work whether the tagged copy or the stale original is
   observed first. A copy independently edited or tombstoned gets the existing safe
   conflict treatment, not an unconditional upsert. Expose the fork via existing `conflictOf`.
3. **Keep the existing ingestion and writeback.** `HistoryWatcher`/`TextGrabBridge` import
   atomic history saves and publish revisions; the existing long poll wakes phones. In
   `TextGrabPush`/`TextGrabWriteback`, retain H2's full-precision conditional writes, flush
   and scan reconciliation, and echo checks. Send `baseCheckpoint` only after capability
   negotiation and only for the exact accepted history base. Preserve the checkpoint marker
   only on the matching fork and make reconciliation safe across a lost reply. An applied
   remote update, repeated scan, or unmodified close must not emit a content revision.
   No extra poller, direct writes to Text Grab files, endpoint, or change to `/v1/sync`.
4. **Roll out hub first.** H1/H2-only Text Grab continues to work with the hub. An old hub
   ignores the private property and does not have the live-draft conflict guarantees.
   Keep the opt-in off by default; its setup instructions must say to update the hub before
   enabling it for a synced history. H3 support on both sides is a release prerequisite for
   the combined feature. Update the design with verified behavior when H3 ships.

## Tests and release gates

| Exercise | Pass condition |
|---|---|
| Fake clock: typing, paste, undo, remote load, IME | One checkpoint after five seconds idle; none during continuous typing, composition, or remote apply. |
| Save failures and lifecycle | H1 write failure retains dirty work; later success plus close makes no duplicate. Switching documents, disabling history, deleting, or clearing cannot let a late callback restore the old item. |
| Phone edit while ETW is open | Clean eligible window updates without focus steal or echo, including a continuing window whose exact checkpoint was accepted on the same item. A dirty editor or an unconfirmed autosave keeps its text and can review the new version. |
| `A` → phone `B`; PC `C`, `C2` | With `B` committed at the hub first, test whether Text Grab or the hub detects the conflict first, delayed writeback, a lost reply, and hub restart. Original stays `B`; one continuing PC copy reaches the phone via `conflictOf`. If the PC edit commits first, the existing merge rules decide the phone's result. |
| Two ETWs on the same ID | An in-process checked save cannot silently clobber the other window's checkpoint. Test the multi-process fallback separately. |
| Spreadsheet | A clean sheet shows a phone's cells and keeps its column widths, selection and scroll position. A changed cell and one being typed in are never replaced. Closing a stale sheet changes nothing, and closing an edited one makes a copy if the phone edited it too. |
| Eligibility and privacy | File-backed editors and history-off retain prior behavior. Never log item text, content-derived diagnostics, tokens, QR links or history paths; keep logs in English. |
| Hub unavailable | With compatible builds, an eligible save still gets to PC history. On hub restart, existing ingestion sends it to the phone without reopening the ETW. |

Use Text Grab's existing ETW test host and `HistoryServiceTests` with an isolated automation
profile. On the hub, extend `TextGrabBridgeTests`, `TextGrabWritebackTests`, and the server's sync
and long-poll tests, then run `dotnet test TextGrabSync.Tests/TextGrabSync.Tests.csproj`. Verify with
a packaged Windows run and a paired phone in both directions while the same ETW stays open.
