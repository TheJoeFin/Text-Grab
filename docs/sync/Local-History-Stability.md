# Local history stability: release blockers and fixes

**Review baseline:** `sync/h3-open-editor-sync` at `6953830`, compared with `dev` at `ad2b9c6`, on 2026-12-19. **Disposition: do not merge that revision as-is.** Two reproduced failures can permanently remove local history. None of the five findings requires Text Grab Sync, a phone, or open-editor autosave.

The autosave switch defaults to off and is disabled in Settings at this revision. That prevents periodic editor checkpoints; it does **not** disable the new file writer, retry logic, or refresh of a window opened from history. Fix those paths rather than asking users to change a setting. This is a Text Grab worklist, not a dependency on a future companion release.

## Status and handoff

| ID | Priority | User-visible failure | Status | Fix commit / regression test |
|---|---|---|---|---|
| LH-01 | High | Restarting soon after an interrupted replace can lose a text or image history index | Verified | `3b13b0e`; `FreshInterruptedReplace_OldAndNewItemsSurviveTheNextSave` (both indexes), `SaveToHistory_RetriesTheLoadRatherThanSavingOverABlockedBackup` |
| LH-02 | High | Retrying one history file can overwrite another instance's successful save to the other file | Verified | `414a957`; `WriteHistory_RetryDoesNotOverwriteTheOtherIndex` (both directions), `ReleaseLoadedHistories_KeepsThePendingListWhenTheFlushFails` |
| LH-03 | Medium | Quick Lookup can open a grab and then show a different item's text | Verified | `65e66b5`; `OpeningAGrabWithATextCopy_KeepsTheGrabTextAndSavesUnderANewId` (new and reused windows) |
| LH-04 | Medium | Encoding a 4K capture for packaged history allocates about 63 MiB of managed memory | Verified | `44607a2`; `ImageSave_WithAContendedLease_SurvivesImmediateDisposal`, `ImageSave_GivesTheSameBytesAsTheOldSave`, `ImageSave_OfADisposedBitmap_LeavesTheDestinationUntouched` |
| LH-05 | Medium | Retrying a locked history file repeatedly blocks the WPF dispatcher | Verified | `8d1a279`; `SaveTimer_KeepsTheDispatcherResponsive_AndWritesTheNewerCheckpoint`, `WriteHistory_ExplicitFlushOrDispose_JoinsTheTimerAndWritesTheLatestEdit`, `DeleteHistory_DrainsTheTimerWithoutAcknowledgingOrResurrectingItsSnapshot` |

Use the IDs in fix commits or PRs. Change a row to **In progress** when picked up and **Verified** only when its regression test passes against the fix; record the commit and test name in the last column. All five items have automated verification; the manual release checks below remain.

## Post-H3 review findings

| ID | Priority | User-visible failure | Status | Fix commit / regression test |
|---|---|---|---|---|
| RH-01 | High | An external upsert or delete can use stale in-memory history and overwrite a newer disk version | Verified | Fix commit below; `ExternalMutation_RejectsAStaleVersion_AndKeepsBothProcessesChanges`, `ExternalMutation_UsesTheRefreshedListForAValidVersion`, `ExternalMutation_AConcurrentPublicationDoesNotOverwriteDisk` |
| RH-02 | Medium | Enabling open-editor autosave does not schedule an editor that was already dirty | Verified | Fix commit below; `TurningOnAutosave_SchedulesEditorsThatAreAlreadyDirty`, `TurningOffAutosave_CancelsThePendingTimer` |
| RH-03 | Medium | Adopting a newer history version can discard an empty or whitespace local draft | Verified | Fix commit below; `UsingTheNewerVersion_SavesTheDraftFirst`, `UsingTheNewerVersion_ReplacesNothing_WhenTheDraftCannotBeSaved` |
| RH-04 | Medium | The conflict notice opens the original item instead of the saved copy containing the user's edits | Verified | Fix commit below; `AnEditedWindow_KeepsItsText_AndSavesItAsACopy`, `ACopyTheHubMade_IsContinued_WithoutShowingItsOlderText` |

These findings came from the `sync/h3-open-editor-sync` PR review completed on 2026-12-19. All four now have permanent regression coverage. The manual release checks below remain pending.

**Fix commit:** `Fix local history stability regressions (RH-01 to RH-04)`.

### RH-01: Reload history before external pipe mutations

**What failed.** `HistoryService.ApplyExternalUpsert` and `ApplyExternalDelete` find existing items through `LoadedList` without checking whether the history file changed after that list was loaded. `LoadedList` loads a list only when `_textHistoryLoaded` or `_imageHistoryLoaded` is false; it does not recheck `_textFileStamp` or `_imageFileStamp` for external mutations. A stale in-memory list can therefore accept a conditional request against an old version, replace or delete state that another process just changed, and a later snapshot can publish stale data over the newer disk version.

**Reproduce.**

1. Use a shared temporary automation profile with two `HistoryService` instances.
2. In process A, load the text list and leave it cached.
3. In process B, add or replace a text item and flush it to `HistoryTextOnly.json`.
4. Send process A a pipe upsert or delete using a stale `ifUnchangedSince` value from its cached list.
5. Verify whether A replaces the file state from stale memory instead of returning `changed` or using the disk's current version.

The result must be a conditional mismatch or a safe disk refresh, never an unconditional in-memory mutation based on stale state. Preserve pending dirty snapshots and do not overwrite unrelated newer file state.

**Required fix.**

- Reload text and image history from disk before an external conditional upsert or delete.
- Preserve each destination's dirty-generation state and merge or retry pending local snapshots safely.
- Return `changed` using the current on-disk `CaptureDateTime` after a stale conditional request.
- Add the reload behavior to `ApplyExternalUpsert`, `ApplyExternalDelete`, or a shared `LoadedList` path used by both.

**Regression coverage.** Add tests in `Tests\HistoryServiceSyncTests.cs` or `Tests\HistorySyncPipeHostTests.cs` that cover stale text and image lists, stale conditional upserts/deletes, external changes followed by a pending local snapshot, and a history file that changed while the list remains loaded.

**Fix.** Both pipe mutations refresh the affected index when its disk stamp changes. Non-overlapping pending edits are merged into the refreshed list without resetting its dirty generation. When both writers changed the same row, a stale request still gets `changed` with the disk version; the pending snapshot stays in memory for retry rather than overwriting the disk or acknowledging a checkpoint that wasn't saved. The writer rechecks the stamp under the publication lease, and a pipe delete does not remove image files until its index write succeeds.

### RH-02: Notify open editors when autosave is enabled

**What failed.** `EditTextWindowSettings.EtwAutosaveToHistoryCheckBox_Click` changes and saves `EtwAutosaveToHistory`, but it does not notify open Edit Text windows. `RestartHistoryAutosave` is invoked by edits and window lifecycle paths, not by settings changes. If autosave is turned on while a window already has an unsaved edit, the existing edit can remain unsaved until another edit or window close.

**Reproduce.**

1. Open an untitled Edit Text window.
2. Start with `Save open text to history while you work` off.
3. Edit the document.
4. Open settings and enable the option.
5. Leave the document unchanged for five seconds.

Expected: the existing dirty document starts a five-second autosave timer. Observed: no timer is restarted and the edit can remain unsaved.

**Required fix.** Add a settings-change notification or another existing app-level mechanism that reaches open Edit Text windows. When autosave is enabled, restart autosave for windows that are eligible and dirty; when it is disabled, cancel timers rather than waiting for their callbacks.

**Regression coverage.** Extend `Tests\HistoryServiceOpenEditorTests.cs` to enable autosave after the window is already dirty, advance the fake clock five seconds, and assert that a history checkpoint is created. Also cover disabling autosave while an existing timer is pending.

**Fix.** Open editors listen to changes in the existing settings object. Enabling autosave starts a five-second timer for eligible dirty editors; disabling it cancels pending timers, including callbacks already queued to the dispatcher.

### RH-03: Preserve blank drafts before adopting a newer version

**What failed.** `UseNewerHistoryVersion` preserves a local draft only when `Session.Text` is not blank or whitespace. A cleared document or whitespace-only edit bypasses `SaveHistoryCheckpoint` and immediately calls `ShowHistoryItem(newer)`, so the local draft is lost.

**Reproduce.**

1. Open a bound text-history item containing `A`.
2. Clear the window or replace it with whitespace.
3. Apply a newer external history version.
4. Choose **Use** for the newer version.

Expected: the local blank or whitespace edit is preserved in its own copy before the newer version replaces the buffer. Observed: the blank or whitespace draft disappears.

**Required fix.** Preserve a bound document when `HistoryBinding.HasLocalEdits(GetHistoryContentHash)` is true before adopting another version, regardless of text whitespace. Keep a cleared document in the existing autosave and close behavior consistent with this adoption path.

**Regression coverage.** Add coverage to `Tests\HistoryServiceOpenEditorTests.cs` for empty text and whitespace-only text, including a save failure/cancellation case so the newer version is not shown before the local draft is safely retained.

**Fix.** **Use** treats blank or whitespace text as a valid draft of a bound item. The editor waits for the draft to reach disk and leaves the buffer alone if the save fails. Closing a cleared editor with autosave off still leaves the history item unchanged.

### RH-04: Open the conflict copy from the conflict notice

**What failed.** After `SaveCheckpoint` saves a conflict as a copy, `SaveHistoryCheckpoint` captures `itemId` before the save, then passes that original ID to `ShowHistoryNotice(HistoryNotice.SavedAsCopy, itemId)`. `HistoryBinding.Id` has moved to the conflict-copy ID, but the notice's Open button looks up `historyNoticeItemId`, opening the original item rather than the copy containing the user's work.

**Reproduce.**

1. Open a text-history item.
2. Change the item externally or in another Text Grab process.
3. Edit text in the open window and save it as a conflict copy.
4. Choose **Open** in the `SavedAsCopy` notice.

Expected: open the newly saved conflict copy. Observed: open the original or external item.

**Required fix.** Store `historyBinding.Id` or the actual copy ID returned by the checkpoint plan in `historyNoticeItemId` for `SavedAsCopy`. Keep the original ID only for notices that are intended to open the newer original version.

**Regression coverage.** Add coverage to `Tests\HistoryServiceOpenEditorTests.cs` or the existing conflict-copy tests that asserts the saved-copy notice ID and the row opened by the notice action.

**Fix.** **Open in new window** uses the saved copy's ID, whether the desktop or the sync hub made the copy. **Use the newer version** still targets the original item.

## LH-01: Recover a missing index before loading empty history

**What failed.** `SafeFileWriter` can be interrupted with the destination missing, the previous complete file at `*.bak.tmp`, and the replacement at `*.tmp`. At the review baseline, `HistoryFileUtilities.DeleteStaleTempFiles` filtered by age **before** checking whether the destination existed. Its once-per-process sweep skipped fresh copies, so the loader saw no index. The next local save created a valid but incomplete index; a later startup could delete the now-old backup because the destination existed.

**Reproduce without crashing a process.** In an isolated profile, leave `HistoryTextOnly.json` absent. Write `HistoryTextOnly.json.1a2b3c4d.bak.tmp` containing a valid array with a recognizable history ID; write the matching `.tmp` and give both current timestamps. Run startup cleanup, load history, save a new capture, and flush. Age the leftovers past one hour and run cleanup again. At the reviewed revision only the new capture remains. The important assertion is **both IDs survive a fresh load**, not merely that the index exists or parses.

**Fix in `3b13b0e`.** The loader now checks matching copies of a missing text or image index regardless of age. It takes the writer's per-destination lease, rechecks whether the index has appeared, then prefers the newest complete backup over any temporary replacement. Without a complete backup, it only promotes a readable array of history items. A blocked recovery leaves the copies intact and fails the load so a later attempt can retry rather than save an incomplete list. Clear History's journal timestamp prevents restoring older leftovers it could not delete. The one-hour rule still applies to garbage collection, and cleanup outside the history directory is still limited to the journal's leftovers.

**Regression coverage.** `Tests.Core.Windows\HistoryFileRoundTripTests.cs` exercises the load path with fresh leftovers and confirms that both IDs survive the next save in either index. It also covers a new profile, a valid published index with a fresh temp, invalid candidates, a locked backup, and a live writer. `Tests\HistoryServiceTests.cs` confirms that saving can retry once the backup is unlocked and that Clear History does not restore an undeletable backup.

## LH-02: Track pending writes per history file

**What failed.** `HistoryService.WriteHistory` writes every **loaded** list and combines the results into one `saved` flag (`Text-Grab\Services\HistoryService.cs:528-571`). Loaded does not mean dirty. If the text write succeeds and the image write fails, the retry republishes the in-memory text list even though this instance has no more text changes. Atomic replacement keeps the file well-formed; it does not keep its contents current.

**Reproduce with two service instances sharing one temporary profile.**

1. In A, load both lists. Hold `HistoryWithImage.json` open with `FileShare.Read` (no delete sharing), make a local image-history change, and flush. The image write cannot replace the file.
2. In B, save a new text item and flush. Read `HistoryTextOnly.json` from disk and confirm B's item is present.
3. Release the image lock and retry A. At the reviewed revision B's text item disappears from disk. B need not still be running.

**Fix.** Track dirty state per destination. Mark the appropriate list on local saves, removals, migrations/normalization, external mutations, and checkpoint/view-state saves. Write only dirty lists; clear the successful list immediately and leave only failed or newly edited lists pending. Update the text file stamp and acknowledge text checkpoints only for the text snapshot that actually reached disk. Do not release a failed list from cache while it is the only copy of a pending change. Check `LoadHistories`, cache release, Clear History, and exit explicitly when changing the shared flag.

**Regression coverage.** Add the sequence above to `Tests\HistoryServiceTests.cs`, asserting on a disk reload after the retry. Repeat with the text file locked and another instance saving image history. A read-only load or unrelated retry must not rewrite the clean file. Keep `Checkpoint_IsWrittenOnlyWhenTheFileIs_AndLeavesNoDuplicate` passing. This fixes **cross-file retries**; it is not a claim that two simultaneous real edits to the *same* index are merged.

**Fix in `414a957`.** Each index is marked dirty and cleared independently. A successful text write updates its stamp and acknowledges its checkpoints even if the image index fails. Failed writes stay cached; settings import invalidates pending changes only for the indexes it replaces. Clear History cancels both pending writes, and exit makes a final attempt for the indexes still dirty.

## LH-03: Bind an editor to the selected kind of history item

**What failed.** Quick Lookup's **Open in Edit Text** passes a grab's `HistoryInfo` to the editor (`Text-Grab\Views\QuickSimpleLookup.xaml.cs:1245-1250`). On `dev`, a text copy made from a grab could retain its ID, so a valid profile can contain an image row and a differently edited text row with the same ID. The new constructor binds every `HistoryInfo` as a text item (`EditTextWindow.xaml.cs:214`). The queued refresh looks up only the ID in the **text** list and silently replaces the grab text (`EditTextWindow.HistorySync.cs:372-389`).

**Reproduce.** Seed an image row with text `original grab` and a text row with the same ID and text `edited copy`. With autosave off, open the **grab** in Edit Text and let the dispatcher process its queued refresh. Expected: `original grab` stays visible. Observed: `edited copy`. A test that checks only the constructor's immediate result misses the swap.

**Fix.** Preserve the origin when initializing an editor. Bind to a text-history version only for an Edit Text history row. A grab opened for its text should start as a document seeded with that text, not as the owner of the equal-ID text row. Preserve applicable display preferences independently of the sync binding. When the user edits and saves that document, the shared source ID must not redirect the save over the pre-existing text copy. Apply the distinction both to new windows and to any path that shows an item in an existing window.

**Regression coverage.** In `Tests\HistoryServiceOpenEditorTests.cs`, drain the dispatcher, edit the grab's text, close, and verify that the pre-existing text row and source grab are unchanged and the new edit is saved. Open the **text** row separately and verify it still binds and refreshes normally. Do not globally disable incoming refresh to fix wrong-row selection.

**Fix in `65e66b5`.** Both editor loading paths now bind only rows whose source mode is Edit Text. Loading a grab clears any previous binding without affecting display preferences, so the save no longer targets an existing text row by the grab's ID.

## LH-04: Encode captures directly into the atomic writer's temp file

**What failed.** `FileUtilities.EncodeHistoryImage` saves the bitmap to a `MemoryStream`, then calls `ToArray()` (`Text-Grab.Core.Windows\Utilities\FileUtilities.cs:188-192`). For one 3840 x 2160, 32-bit capture, the packaged BMP encoder produced **33,177,654 bytes**. The buffered path allocated **66,362,280 managed bytes** on the calling thread, versus **2,872** for encoding the same bitmap directly to a file. These are encoder allocations, not total process memory or a claim that a crash was observed.

**Fix.** Use `SafeFileWriter.WriteAsync`'s temp-path callback (or a narrow equivalent) to encode straight to a new file, flush it, and publish it atomically. Preserve the encoder choice: BMP when packaged; the raw-format encoder, or PNG fallback, when unpackaged or under an automation profile. **Preserve bitmap ownership:** current callers may dispose the bitmap immediately after `SaveImageFile` returns, and packaged folder lookup can suspend before encoding starts. Resolve the destination before handing off a borrowed bitmap, or explicitly transfer ownership through completion. Moving the existing encode behind an `await` without changing that contract is not a fix. Preserve ordinary unpackaged save timing and keep the old destination intact on encode failure.

**Regression coverage.** Extend the existing format, round-trip, immediate-disposal, and disposed-bitmap tests in `Tests.Core.Windows\HistoryFileRoundTripTests.cs`. Exercise the production save path, including a delayed folder lookup or equivalent ownership test. Repeat the 4K allocation comparison: the fixed path should not allocate an encoded-image-sized managed buffer on any thread. Keep the measured numbers as before/after evidence, not a machine-specific byte threshold in a unit test.

**Fix in `44607a2`.** Image saves resolve the history directory synchronously, then encode into the atomic writer's new temp file and flush it before publication. The usual path encodes the caller's bitmap before returning; a busy destination lease takes a private bitmap copy before waiting. Both encoder modes keep their existing output, and an encode failure leaves the previous file intact.

## LH-05: Do not wait out file locks on the dispatcher

**What failed.** The 500 ms WPF save timer calls `WriteHistory` synchronously. `HistoryFileUtilities.SaveHistoryTextFileBlocking` waits with `GetResult()` while `SafeFileWriter` retries after 50, 100, and 200 ms. Although the delays themselves are asynchronous, the dispatcher waits for all of them. With one index held open using `FileShare.Read`, **one dispatcher tick blocked for 428 ms** in the review. The timer can repeat the stall for up to ten consecutive failed writes.

**Fix.** Keep history lists and editor callbacks on the dispatcher, but do not block it during retry delays. One approach is to snapshot a dirty file and its generation on the dispatcher, serialize/write an immutable snapshot off-thread, then post the result back. Another is to return after a failed attempt and schedule its retry rather than waiting inside the timer tick. In either design, serialize writes per destination, bound retries, and never let completion of an older save clear a newer edit. Coordinate pending work with explicit flush, Clear History, and shutdown: an old write must not recreate cleared history, and exit must not dispose state that the final write still needs.

**Regression coverage.** In `Tests\HistoryServiceTests.cs`, hold the index open, trigger the production timer path, and use a controllable retry or write barrier. Assert a posted dispatcher callback runs **while the writer is still waiting**, not just after the file unlocks. Make another edit during that interval, release the lock, and reload to verify the newest edit survived. Keep the bounded-retry and explicit-flush tests. Prefer the ordering assertion over a CI timing cutoff of 428 ms.

**Fix in `8d1a279`.** The timer snapshots only dirty indexes on the dispatcher. A worker serializes and publishes the snapshots, including the atomic writer's retry delays. Completion clears only matching per-index generations and acknowledges only the checkpoints in the published text snapshot. Explicit flush and exit join the worker before saving newer edits; settings import joins it before replacing files, and Clear History drains it without acknowledging the discarded snapshot.

## Verification before merge

At the review baseline, **230 WPF/service tests and 83 Core.Windows tests passed** on Windows ARM64. Five additional isolated checks reproduced the findings above; those checks were temporary and are **not** in the existing suite. Each fix needs permanent coverage. Use a unique temporary automation profile in a nonparallel history collection; never lock, age, or delete files in a user's real history folder.

The focused baseline commands were:

```powershell
dotnet test --project Tests\Tests.csproj -r win-arm64 --no-restore --no-progress -v:q -- --filter-method 'Tests.HistoryServiceTests.*' --filter-method 'Tests.HistorySyncProtocolTests.*' --filter-method 'Tests.HistorySyncPipeHostTests.*' --filter-method 'Tests.HistoryCheckpointPlannerTests.*'
dotnet test --project Tests.Core.Windows\Tests.Core.Windows.csproj -r win-arm64 --no-restore --no-progress -v:q -- --filter-method '*.SafeFileWriterTests.*' --filter-method '*.HistoryFileRoundTripTests.*' --filter-method '*.HistorySyncJournalTests.*'
```

### Manual release checks

Run this checklist once with the packaged build and once with the unpackaged build in a disposable Windows VM **without Text Grab Sync installed**. Enable history but leave **Save open text to history while you work** off. Use ordinary launches, not `--automation-profile`: the override bypasses packaged history storage and its BMP encoder. The test history is `LocalState\history` for the package and `history` beside the unpackaged EXE. Never run the lock or seed steps against a real history folder.

For the ARM64 candidate, the framework-dependent EXE needs the .NET 11 Windows Desktop Runtime. Test-sign the unsigned MSIX or deploy the packaging project from Visual Studio in the disposable VM.

| Check | What to verify | Unpackaged | Packaged |
|---|---|---|---|
| Capture, save, and reopen | Capture recognizable text in Full-Screen Grab and Grab Frame. Close the frame and a separate untitled Edit Text document containing different text. Exit Text Grab, relaunch, and verify the grab images, recognized text, and saved document still open from history. | Pending | Pending |
| Quick Lookup opens the selected row | With the app stopped, give the saved text row in `HistoryTextOnly.json` the same `ID` as a grab row in `HistoryWithImage.json`, leaving their text distinct. In Quick Lookup, enable both history sources and use **Open in Edit Text Window** on each row. The grab must retain its own text after the window settles. Edit the grab's text and close the editor; after relaunch, verify the original grab and text row are unchanged and the edit appears as a separate text row. | Pending | Pending |
| Typing during a blocked save | Open two untitled Edit Text windows. Hold the existing `HistoryTextOnly.json` open for reading without delete sharing, then close one window with new text to queue its history save. Keep typing in the other window while the reader holds the file; typing should not pause. Release the file before retries are exhausted, then verify the first window's text survives a restart. | Pending | Pending |

For the last check, set `$index` to the absolute path of the existing `HistoryTextOnly.json` in the disposable VM, then run this in a separate PowerShell window:

```powershell
$reader = [IO.File]::Open($index, 'Open', 'Read', 'Read')
try { Read-Host 'Press Enter to release the test history index' }
finally { $reader.Dispose() }
```

Record the tested revision, Windows environment, and any unverified check in this document. Automated sync tests are a separate gate: local fixes must preserve the on-disk formats, checkpoint acknowledgements, and named-pipe protocol.

### Verification results

**LH-01 verification (2026-12-19):** Fix at `3b13b0e`, Windows ARM64, .NET SDK 11.0.101. The fresh-interruption regression failed for both indexes before the fix and passed afterward. All 94 focused Core.Windows tests and 235 WPF/service and OCR tests passed, and the ARM64 Release build succeeded. Manual packaged and unpackaged app checks were not run.

**LH-02 verification (2026-12-19):** Fix at `414a957`, Windows ARM64, .NET SDK 11.0.101. All four cross-index retry cases (either index locked, with one or both dirty) and the failed cache-release test reproduced the loss before the fix and passed afterward. All 243 focused WPF/service and OCR tests and 90 focused Core.Windows tests passed, and the ARM64 Release build succeeded. Manual packaged and unpackaged app checks were not run.

**LH-03 verification (2026-12-19):** Fix at `65e66b5`, Windows ARM64, .NET SDK 11.0.101. With autosave off, both regression cases displayed the wrong text before the fix and passed afterward. The test reloads both indexes after the close-save and also checks that the text row still refreshes in its own editor. All 306 focused WPF/service and OCR tests and 90 focused Core.Windows tests passed, and the ARM64 Release build succeeded. Manual packaged and unpackaged app checks were not run.

**LH-04 verification (2026-12-19):** Fix at `44607a2`, Windows ARM64, .NET SDK 11.0.101. Both contended-writer cases failed when the private copy was disabled and passed with it restored. The 4K BMP remained **33,177,654 bytes**. Across three warmed runs, process-wide managed allocations (median) were **66,358,368 bytes** for buffered encoding, **9,528 bytes** for direct encoding and publication, and **11,568 bytes** when a busy lease deferred encoding. The last figure excludes native bitmap storage. All 95 focused Core.Windows tests and 274 focused WPF/service, file I/O, and OCR tests passed (one existing OCR skip); the ARM64 Release build succeeded. Manual packaged and unpackaged app checks were not run.

**LH-05 verification (2026-12-19):** Fix at `8d1a279`, Windows ARM64, .NET SDK 11.0.101. The dispatcher-ordering regression failed when the timer waited synchronously and, separately, when an older successful save was allowed to clear a newer edit. It passed with both protections in place. The flush, shutdown, Clear History, retry-limit, and checkpoint tests passed, along with the rest of the 256 focused WPF/service and OCR tests and 99 focused Core.Windows tests. The ARM64 Release build succeeded. Manual packaged and unpackaged app checks were not run.

**Release candidate verification (2026-12-19):** At `7eec75b` on Windows ARM64 (build 26300), .NET SDK 11.0.101, 278 history/service, OCR, and file I/O tests, 132 Windows core history, atomic-write, and OCR tests, and 29 core table-document tests passed. Four existing Tesseract tests skipped. The ARM64 Release unpackaged publish and unsigned MSIX build both succeeded. Neither build was installed or launched. **Release sign-off remains pending** on both columns above.

**RH-01 through RH-04 verification (2026-12-19):** All four bugs reproduced before the fixes. On Windows ARM64 (build 26300), .NET SDK 11.0.101, the fixed worktree passed 268 history, pipe, editor, and OCR tests and 98 Windows core atomic-write, history, journal, and tier-boundary tests. The ARM64 Release build succeeded with no warnings or errors. Neither packaged nor unpackaged manual release checks were run.
