# H1 — History files another app can read

| | |
|---|---|
| Track | Sync (Text Grab Sync, a separate tray app) |
| Size / risk | Small–medium / Medium (user data) |
| Recommended model | Sonnet |
| Depends on | — (does **not** depend on F6; do not start or resume F6) |
| Unblocks | [H2](H2-History-Sync-Pipe.md); the sync hub reading history |
| Branch | `sync/h1-history-files` |

**Release follow-up:** The [local history stability tracker](Local-History-Stability.md) records the verified fixes for the file writer and retry paths and the remaining manual release checks.

> **Where this file lives.** It is written in the `text-sync-service` repo, the sync app's repo. Copy it to `docs/sync/` in the Text Grab repo before handing it to an agent. The relative links below assume that location.

Read [`../v5/README.md`](../v5/README.md) first. Its *Rules for every phase*, *Build and test gates* and *Reporting* sections are binding here. This phase is not in the v5 phase index; do not add it there. For why this phase exists, see `D:\source\text-sync-service\DESIGN.md` §6.

## Why

Text Grab Sync is a separate app. It mirrors Text Grab's history to the user's phones and keeps a long-term archive. To do that it reads the history folder while Text Grab is running. Today that is unsafe and ambiguous in three ways:

1. **Partial files.** A reader can catch a history file half-written. The unpackaged save deletes the file and then creates it. The packaged save truncates and rewrites it in place.
2. **Deletions look like trims.** A user's deletion and a retention trim both just make an item disappear.
3. **No starting version.** A reader can't tell which version of an item an edit started from, so two edits made at once can't be told apart from one edit made after the other.

## Goal

Three changes, with nothing the user can see:

1. Every file Text Grab writes into the history folder appears whole or not at all.
2. User deletions and Clear History are recorded in `HistorySyncJournal.json`, beside the history folder. Trims are not recorded.
3. `HistoryInfo` gains `SyncRevision`: an opaque string that a window copies from the history item it opened to the item it saves.

## Current state (verify)

Line numbers were checked on 2026-12-16 on `feature/pdf-table-cells` @ `fd4ad4e`. Re-check them with a search. H1 was built on `dev` @ `ad2b9c6`, where only `GrabFrame.xaml.cs` differs among these files (`AsHistoryItem` is at :1535 there).

**Text saves.** `Text-Grab.Core.Windows/Utilities/FileUtilities.cs`:
- `SaveTextFile` (:135) dispatches to one of two methods.
- `SaveTextFilePackaged` (:333) uses `CreateFileAsync(ReplaceExisting)`, then a `DataWriter` into the same file. It writes UTF-8 with no BOM.
- `SaveTextFileUnpackaged` (:356) calls `File.Delete`, then `File.Create`. It also writes UTF-8 with no BOM: `AddText` (:237) uses `new UTF8Encoding(true).GetBytes`, and `GetBytes` never writes the preamble. (Corrected 2026-12-17; this said "*with* a BOM".)
- An automation profile always takes the unpackaged path.

**Image saves.** Same file:
- `SaveImageFile` (:124) dispatches to one of two methods.
- `SaveImagePackaged` (:318) calls `image.Save(path, ImageFormat.Bmp)`.
- `SaveImageFileUnpackaged` (:300) deletes the file, then calls `image.Save(path)` with no format. GDI+ then uses the image's raw format, or PNG when there's no encoder for it. A screen capture is probably PNG data in a `.bmp` name.
- `HistoryService` does not await `SaveImageFile` (`HistoryService.cs:443`, `:464`). Keep it that way.

**History JSON writes.** `HistoryFileUtilities.WriteHistoryFiles` (:143) calls `SaveHistoryTextFileBlocking` (:446), which calls `SaveTextFile(..., FileStorageKind.WithHistory)`. The word-border sidecars (`PersistWordBorderData`, :246) and `RecentFiles.json` (`HistoryService.RecordRecentFile`) go through the same call. So do three stores this list used to miss: `FileViewStateStore`, `FileWindowPlacementStore` and `ReadingPositionStore` (`Text-Grab/Services/`). They read back with `File.ReadAllText`, which accepts either form.

**Folders.**
- `GetPathToHistory` (:99) returns:
  - for a packaged install, `ApplicationData.Current.LocalFolder\history`;
  - for an unpackaged install, `<exe dir>\history`;
  - under an automation profile, `profile.HistoryDirectory`.
- `FileStorageKind.WithExe` is LocalState when packaged, the exe folder when unpackaged, and `profile.DataDirectory` under a profile. In the first two cases it is the parent of the history folder.

**Deletions.** All of them go through `Text-Grab/Services/HistoryService.cs`:
- `RemoveTextHistoryItem` (:540) and `RemoveImageHistoryItem` (:549):
  - are called from `QuickSimpleLookup.xaml.cs:944` and `:946`;
  - `RemoveImageHistoryItem` is also called from `RemoveRecentFile` (:223), for PDF entries.
- `DeleteHistory` (:86):
  - is called from `DangerSettings.xaml.cs:96` (Reset all settings) and `:113` (Delete history);
  - calls `FileUtilities.TryDeleteHistoryDirectory` (:376), which is `async void`, is not awaited, and deletes the whole `history` folder.

**Trims, which are not deletions:**
- `WriteHistoryFiles` keeps only the newest N items (`TakeLast`).
- `ClearOldImages` calls `GetExcessVisualHistoryItems`, then `DeleteHistoryArtifacts`.
- `DeleteUnusedWordBorderFiles` removes sidecars that no item uses.
- In `SaveToHistory(EditTextWindow)`, a new item whose text matches an existing one takes over that item's ID (:495-503). That replaces the item; it does not delete one.

**Windows that save history.**
- `EditTextWindow`:
  - keeps `historyId` (`EditTextWindow.xaml.cs:101`);
  - sets it from the history item it opens (:215, and `EditTextWindow.Menus.cs:492`);
  - makes a fresh GUID in `ReadingPosition.cs:35` and in `AsHistoryItem` (:596-599);
  - `AsHistoryItem` (:578) builds a **new** `HistoryInfo` on every save, with `CaptureDateTime = DateTimeOffset.Now`.
- `GrabFrame.AsHistoryItem` (`GrabFrame.xaml.cs:1579`) takes the ID from the `historyItem` field (:1612-1614).

**Tests.**
- `Tests/HistoryServiceTests.cs` isolates its files with `AutomationProfile.TryCreate(...)` and `AutomationProfile.OverrideCurrentForTests(profile)`. Use the same pattern.
- `Tests.Core.Windows/HistoryFileRoundTripTests.cs` holds the round-trip tests from F6 step 1.
- Five tests set `HistoryService`'s private fields by reflection (see F6). Don't rename those fields.

**Existing lock pattern.** `HistoryService.WithRecentFilesLock` (:227) names a mutex `Local\TextGrabRecentFiles-{hash}`, where `hash` is `Convert.ToHexString(SHA256.HashData(UTF8(Path.GetFullPath(historyPath).ToUpperInvariant())))`.

## Design

### 1. Safe saves for the history folder

**Scope.** Only saves with `FileStorageKind.WithHistory`, in packaged, unpackaged and automation-profile modes alike. Every other storage kind keeps its current code. This is a deliberate behavior change under rule 4 of the README; name it in your report.

**The writer.** Add `SafeFileWriter` in `Text-Grab.Core.Windows/Utilities/` (namespace `Text_Grab.Utilities`, `internal static`):

```csharp
internal static Task<bool> WriteAsync(
    string folderPath, string fileName, Func<string, Task> writeToPath, CancellationToken ct = default);
```

1. Create `folderPath` if it is missing.
2. Pick one random 8-hex-digit `{id}`. In the same folder, so every step below is a rename on one volume:
   - the temp path is `{fileName}.{id}.tmp`;
   - the backup path is `{fileName}.{id}.bak.tmp`. It ends in `.tmp` so the sync hub ignores it (DESIGN §6.2).
3. Call `writeToPath(tempPath)`. For streams, open them with `FileMode.CreateNew`, and call `Flush(flushToDisk: true)` before closing.
4. Put the temp file in place:
   - **if the destination exists:** `File.Replace(tempPath, destination, backupPath)`, then delete `backupPath`. If that delete fails, leave the backup for `DeleteStaleTempFiles`;
   - **if it doesn't:** `File.Move(tempPath, destination)`, without overwrite. If the destination appeared in the meantime, that throws `IOException`; retry, which then takes the `File.Replace` branch.

   On `IOException` or `UnauthorizedAccessException` (an antivirus or indexer holding the file), recover (step 5), then retry after 50, 100 and 200 ms.

   **Don't use `File.Move(..., overwrite: true)`.** It can't replace a file that another process has open, even when that process allows delete sharing: it fails with `UnauthorizedAccessException`. The sync hub reads these files that way (DESIGN §6.2), so every save would fail for as long as the read lasts. `File.Replace` succeeds in the same situation, with or without a backup name, and the reader keeps the old contents. This was measured on Windows 11 build 26300, and the hub's tests pin it (`RenamingOverAFileTheHubHasOpenFails`).

   **Always pass the backup name.** Without one, a `ReplaceFile` failure can leave the destination deleted and the new contents only at the temp path (`ERROR_UNABLE_TO_MOVE_REPLACEMENT`, 1176). With one, the worst case is `ERROR_UNABLE_TO_MOVE_REPLACEMENT_2` (1177): the destination is missing, the old contents are at the backup path, and the new contents are at the temp path. Step 5 handles that.
5. **After any failed attempt, look at the destination before deleting anything.** Put this in an `internal static bool Recover(string destination, string tempPath, string backupPath)` so tests can call it directly:
   - **The destination exists:** it's whole, holding either the old or the new contents. Delete `backupPath` if it exists. Keep `tempPath` for the next retry, and delete it only after the last retry fails.
   - **The destination is missing:** a replace stopped halfway. Restore it first. If `tempPath` exists, move it to `destination`; that completes the save, so return `true` from `WriteAsync`. Otherwise move `backupPath` to `destination`, which puts the old contents back. Then delete whichever is left.
   - **Never delete the temp or the backup while the destination is missing.** Between them they hold the only copy.

   Return `false` when the last retry fails. If recovery was blocked and the destination is still missing, keep any remaining copies for the next load.

**Text.** `SaveTextFile` with `WithHistory`:
- resolves the folder with `GetPathToHistory()`;
- writes `Encoding.UTF8.GetBytes(textContent)` through `SafeFileWriter`, in every mode. That's UTF-8 with no BOM.

That's what both saves already wrote (see *Current state*; an earlier version of this plan said unpackaged files had a BOM). The history index reader uses `StreamReader` in both packaged and unpackaged builds, so it also accepts files with a BOM.

**Images.** `SaveImageFile` with `WithHistory`:

1. **Encodes the bitmap into a `MemoryStream` synchronously, before its first `await`.** Keep today's encoder choice:
   - packaged: `ImageFormat.Bmp`;
   - unpackaged and automation profile: whatever `image.Save(path)` picks today. That's `image.RawFormat`, or PNG when the raw format has no encoder (no entry in `ImageCodecInfo.GetImageEncoders()` whose `FormatID` equals `image.RawFormat.Guid`; a screen capture's `MemoryBmp` has none). Write that choice out explicitly; don't rely on the stream overload of `Save` falling back to PNG by itself.
2. Then writes the bytes through `SafeFileWriter`.

Why synchronous: `SaveToHistory(HistoryInfo)` calls `SaveImageFile` without awaiting it (:464), then `DisposeCachedBitmap()` (:473). The unpackaged path already finishes encoding before it returns, because its `async` method has no `await`. Encoding first makes the packaged path safe too. Check whether the bitmap at :464 can be the cached one, and say in your report what you found.

This is a behavior change for the packaged path's timing; name it in your report. The call sites in `HistoryService` stay fire-and-forget.

**A history save that fails is retried.** Today `WriteHistoryFiles` ignores a failed save (:151-158), and `WriteHistory` clears `_hasPendingWrite` anyway, so that save is lost until the next change. A replace can now fail when another process holds the file without delete sharing.
- `HistoryFileUtilities.WriteHistoryFiles` returns `bool`.
- In `HistoryService.WriteHistory`, if either list's save fails:
  - leave `_hasPendingWrite = true`;
  - restart `saveTimer` (the same 500 ms);
  - after 10 failures in a row, stop restarting it, and `Debug.WriteLine` once. The next change, or exit, tries again.
- A success resets the count. This is a behavior change; name it in your report.

**Leftover temp files.** `HistoryFileUtilities.DeleteStaleTempFiles()` runs once per process on the first history load. It looks at:
- `*.tmp` files more than 1 hour old in the history folder;
- `HistorySyncJournal.json.*.tmp` files more than 1 hour old in the journal's folder. Nothing else there, because the exe folder of an unpackaged install isn't ours alone.

The sweep strips the `.{id}.tmp` or `.{id}.bak.tmp` suffix to identify the destination. It skips active writers and logs cleanup errors without failing the load. When the destination exists, it deletes only stale leftovers. When a text or image index or the sync journal is missing, it leaves the copies for the corresponding loader. For other missing destinations, the sweep still restores the newest stale backup or parseable JSON temp before cleaning up; if neither qualifies, it deletes the stale leftovers.

**Missing history indexes (LH-01).** `SafeFileWriter` holds a named lease per destination from temp creation through publication, including retries. The loader takes the same lease after a missing-file read and checks whether a writer has already published the index. If it is still missing, the loader examines matching leftovers regardless of age: it prefers the newest complete backup, then the newest temp that deserializes as a complete history list. It excludes leftovers that predate the Clear History journal timestamp. If it cannot acquire the lease or recover a blocked backup, the load fails without discarding the copies, and a later load can retry. Once the loader has restored the index or determined that no leftover is recoverable, it removes only abandoned leftovers older than one hour.

### 2. The journal

**File:** `HistorySyncJournal.json`, written with `SafeFileWriter`. Its folder:
- `FileStorageKind.WithExe`'s folder: LocalState when packaged, the exe folder when unpackaged, `profile.DataDirectory` under an automation profile;
- **never** inside `history`, because Clear History deletes that folder.

**Format** (exact; the sync hub parses it):

```json
{
  "version": 1,
  "clearedBefore": null,
  "deleted": [
    { "id": "5f0c6e2a-0b7e-4d0e-9a51-2a9c3e1f7b10", "at": "2026-12-16T21:10:00.1234567+00:00", "list": "text" }
  ]
}
```

- `clearedBefore` is `null` or the UTC time of the last Clear History.
- `list` is `"text"` (`HistoryTextOnly`) or `"image"` (`HistoryWithImage`).
- Times are `DateTimeOffset.UtcNow`, as `System.Text.Json` writes them.

**Code** in `Text-Grab.Core.Windows`:
- `Models/HistorySyncJournal.cs`: records `HistorySyncJournal(int Version, DateTimeOffset? ClearedBefore, List<HistoryDeletion> Deleted)` and `HistoryDeletion(string Id, DateTimeOffset At, string List)`, with explicit `[JsonPropertyName]` attributes matching the JSON above.
- `Utilities/HistorySyncJournalUtilities.cs` (`internal static`), with three methods:
  - `RecordDeletion(string id, string list)`
  - `RecordCleared()`
  - `Load()`, to read the current journal, recovering it if missing.

**Every write is a read-modify-write** under a named mutex `Local\TextGrabHistoryJournal-{hash}`. Copy the `WithRecentFilesLock` pattern: 10-second timeout, and treat `AbandonedMutexException` as acquired.
- **The hash.** Add `internal static string HistoryFileUtilities.GetHistoryPathHash(string historyPath)`, which returns the same value `WithRecentFilesLock` computes. H2 uses it for the pipe name.
  - Test vector: `C:\Users\Test\AppData\Local\Packages\Example\LocalState\history` → `1AF553A680740D29B08FC3F141B08DE98CD839E1826888840D8DFCDC350DF691`.
  - Leave `WithRecentFilesLock` itself unchanged.
- **Blocking.** Writes block the caller, with the same `Task.Run(...).GetAwaiter().GetResult()` style the history code already uses. The file is small.
- **Missing journal (RH-11).** Reads and updates take the publication lease under the journal mutex after a missing-file read and recheck the destination. If it is still missing, they prefer the newest valid backup, then a valid temp, regardless of age. If I/O blocks recovery, an update fails without replacing the journal with an empty one.
- **Pruning on every write:** drop entries older than 180 days, then keep only the newest 5,000.
- **A journal that doesn't parse** is renamed `HistorySyncJournal.corrupt-<yyyyMMddHHmmss>.json`, and a new one is started. A deletion that gets lost this way is harmless: the hub treats it as a trim and keeps the item in its archive.
- **`RecordCleared`** sets `clearedBefore` to now and empties `deleted`, since the marker covers them.

**Hooks.** All inside `HistoryService`; change no call sites:
- `RemoveTextHistoryItem`:
  `if (HistoryTextOnly.Remove(historyItem) && !string.IsNullOrWhiteSpace(historyItem.ID)) HistorySyncJournalUtilities.RecordDeletion(historyItem.ID, "text");`
  then the existing `MarkHistoryDirty()`.
- `RemoveImageHistoryItem`: the same, with `"image"`, recorded right after `HistoryWithImage.Remove(historyItem)` succeeds. The artifact deletion and `MarkHistoryDirty()` stay as they are.
- `DeleteHistory`: call `HistorySyncJournalUtilities.RecordCleared()` **first**, before the timers stop and before `TryDeleteHistoryDirectory()`. Do not change `TryDeleteHistoryDirectory` or make it awaited.
- **Record nothing for trims:** `WriteHistoryFiles`, `ClearOldImages`, `DeleteUnusedWordBorderFiles`, `NormalizeHistoryIds`, and the same-text takeover in `SaveToHistory(EditTextWindow)`.
- A journal write that fails is logged with `Debug.WriteLine` and never stops the deletion itself.

### 3. `SyncRevision`

Add to `HistoryInfo`, after `LayoutId`:

```csharp
/// <summary>
/// Opaque version marker set by the sync pipe (H2). Text Grab never reads it. A window copies it
/// from the history item it opened to the item it saves, so the sync hub can tell which version an
/// edit started from. Omitted when null; older builds drop it, and the hub copes with that.
/// </summary>
[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
public string? SyncRevision { get; set; }
```

Carry it everywhere the ID is carried:

- **`EditTextWindow`:**
  - Add `private string? historySyncRevision;` next to `historyId`.
  - Search every `EditTextWindow*.cs` file for `historyId =`:
    - where it's set from a history item (`historyId = historyInfo.ID`, `historyId = history.ID`), also set `historySyncRevision = <same object>.SyncRevision`;
    - where it gets a fresh GUID or is cleared, set `historySyncRevision = null`.
  - In `AsHistoryItem`, add `SyncRevision = historySyncRevision,`.
- **`GrabFrame.AsHistoryItem`:** add `SyncRevision = historyItem?.SyncRevision,`. The ID comes from `historyItem`, so the revision must come from the same object.
- **`HistoryService.SaveToHistory(EditTextWindow)`:** in the `sameTextItem is not null` branch, after `historyInfo.ID = sameTextItem.ID;`, add `historyInfo.SyncRevision = sameTextItem.SyncRevision;`.
- Nothing else reads or sets it in this phase.

## Steps

Commit after each step that passes the gates.

1. **Characterization tests first,** against the old code, using an automation profile:
   - a history save and reload, in both the BOM and no-BOM forms;
   - an image save that loads back through `FileUtilities.GetImageFileAsync`;
   - removing a text item and an image item;
   - `DeleteHistory` emptying the folder.

   Extend `HistoryFileRoundTripTests` and `HistoryServiceTests` rather than starting new files, where they fit.
2. **`SafeFileWriter`, with tests:**
   - it writes a new file;
   - it replaces an existing file, and leaves no `.tmp` or `.bak.tmp` behind;
   - a failing `writeToPath` leaves the old file untouched and no `.tmp` behind;
   - `Recover` with the destination missing: with both temp and backup present, the temp's contents end up in place and both leftovers are gone; with only the backup, the backup's contents end up in place;
   - `Recover` with the destination present deletes the backup and keeps the temp;
   - a reader test: one task writes a 2 MB history file 200 times while another reads and parses it in a loop. Every read must parse, or find the previous whole file;
   - **a held file:** the same 200 rewrites while another handle holds the file open with `FileShare.ReadWrite | FileShare.Delete`. That's how the sync hub opens Text Grab's files (DESIGN §6.2), and every write must succeed. If it fails on this Windows build, stop and report, because the hub depends on it.
3. **Route `WithHistory` text and image saves through `SafeFileWriter`, and add the retry of a failed save.** Tests:
   - the image bytes' format signature matches the old code's output, for a screen-style bitmap and for a loaded PNG;
   - a history file held open with only `FileShare.Read` makes `WriteHistory` fail, leaves `_hasPendingWrite` true, and the retry writes it once the file is released.

   Run the gates.
4. **`DeleteStaleTempFiles` and missing-index recovery, with tests:**
   - old `.tmp` files whose destination exists are removed; new ones, and files that aren't `.tmp`, stay;
   - a missing text or image index is recovered on load even if the backup is fresh; both the recovered item and the next capture survive a reload;
   - a live writer's temp is left alone, a locked backup can be retried, and Clear History does not restore old leftovers;
   - for other missing destinations, a stale backup or parseable JSON temp is restored; stale untrustworthy temps are removed.
5. **The journal model and utilities, plus `GetHistoryPathHash`.** Tests:
   - the exact JSON shape;
   - pruning by age and count;
   - a corrupt file being renamed and replaced;
   - the test vector above;
   - two threads recording at once losing nothing.
6. **The hooks in `HistoryService`.** Tests:
   - each remove adds exactly one entry with the right `list`;
   - a retention trim (write 101 text items, or 11 grabs) adds none;
   - the same-text takeover adds none;
   - `DeleteHistory` sets `clearedBefore`, empties `deleted`, and the journal survives the folder's deletion.
7. **`SyncRevision`.** Tests:
   - it serializes only when set and round-trips through `WriteHistoryFiles` and `LoadHistoryAsync`;
   - `SaveToHistory(EditTextWindow)` carries it through the same-text takeover.

   For `EditTextWindow` and `GrabFrame`, follow the existing window tests (`EditTextWindowCodeModeOpenFileTests` shows how a window is driven in tests). If a window test isn't practical, say so in the report and cover it by the manual check. (Found while building: `GrabFrame` can't be constructed in `Tests`, because its XAML needs App.xaml's `TitleBarButtonStyle`. A failed construction also left the next WPF test on another thread failing, so don't try.)
8. **Manual checks** (below), then the report.

## Out of scope

- F6, and moving the history lists out of `HistoryService`.
- The pipe and applying external changes (that's H2).
- Changing retention caps, dedup rules, file names, or image formats or extensions.
- Awaiting `SaveImageFile` at its call sites. Encoding becomes synchronous inside it; the file write stays fire-and-forget.
- Any UI.

## Verification

- All three test executables pass (see the README's gates).
- Manual, on a build from this branch (unpackaged), and in Visual Studio on the packaged project:
  - Make a fullscreen grab, a Grab Frame grab and an Edit Text Window save. Restart. All three appear in the Recent menus and the tray flyout, and *Previous region grab* still works.
  - Delete an item in Quick Simple Lookup. `HistorySyncJournal.json` gains one entry with the right `list`.
  - Make 12 grabs. The journal gains nothing.
  - *Delete history*: the history folder is gone, and the journal has `clearedBefore` set.
  - Open a history item in the Edit Text Window, type, and close it. The saved item keeps any `SyncRevision` it had. To check this, add `"SyncRevision": "test-1"` to an item in `HistoryTextOnly.json` by hand, with Text Grab closed.
  - No `*.tmp` files are left in the history folder after normal use.

## Done when

- A test reader never sees a partial history file across 200 rewrites.
- The journal records Quick Simple Lookup deletions and Clear History, and records no trims.
- `SyncRevision` survives open → edit → save in the Edit Text Window and the Grab Frame.

## Traps

- **This is user data.** If anything about loading, recovery or deletion looks ambiguous, stop and ask rather than guess.
- **The temp file must be in the same folder** as its destination. `File.Replace` works only within one volume.
- **`File.Replace`, never `File.Move(..., overwrite: true)`,** over an existing file (step 4 explains why).
- **`File.Replace` always gets a backup name.** If a history index is missing, don't delete potentially recoverable leftovers before the loader can inspect them. With a null backup, one documented replace failure leaves the only copy of the history at the temp path.
- **`TryDeleteHistoryDirectory` is `async void`** and not awaited. That's why the journal lives outside `history`, and why `RecordCleared` runs before it. Don't "fix" it here.
- **Don't change `SaveTextFile` for other storage kinds.** Settings and other files keep their current behavior.
- **Image encoders must not change.** Pin the format signature (the first bytes) of the old and new output with a test.
- **Encode before the first `await`.** The bitmap may be disposed right after `SaveImageFile` returns (`HistoryService.cs:473`).
- **All history state is UI-thread-affine** (see F6). The hooks run inside existing `HistoryService` methods, on the thread they already run on. Don't add timers or background writes.
- **Five `HistoryServiceTests` reflect on private fields.** Don't rename `HistoryTextOnly`, `HistoryWithImage`, `_textHistoryLoaded`, `_imageHistoryLoaded` or `_hasPendingWrite`.
- **`HistoryInfo` is user data on disk.** The new property must be omitted when null, so files written by this build stay identical for users who never sync.
