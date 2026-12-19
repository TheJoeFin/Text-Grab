# H2 — History sync pipe

| | |
|---|---|
| Track | Sync (Text Grab Sync, a separate tray app) |
| Size / risk | Medium / High (another process changes user data) |
| Recommended model | Opus |
| Depends on | [H1](H1-History-Files-For-Sync.md) |
| Unblocks | Two-way sync: phones create, edit and delete Text Grab history |
| Branch | `sync/h2-history-pipe` |

> **Where this file lives.** It is written in the `text-sync-service` repo, the sync app's repo. Copy it to `docs/sync/` in the Text Grab repo, next to H1, before handing it to an agent.

Read [`../v5/README.md`](../v5/README.md) first. Its *Rules for every phase*, *Build and test gates* and *Reporting* sections are binding here. Then read H1, because this phase uses its safe writer, its journal and `SyncRevision`. For why, see `D:\source\text-sync-service\DESIGN.md` §6.5.

**Check prerequisites first:** H1 must be merged. If it isn't, stop and say so.

## Why

Text Grab Sync (the "hub") is a separate tray app. When a phone creates, edits or deletes a history item, the hub has to get that change into Text Grab.

It can't write the history files itself. Text Grab keeps history in memory and rewrites each whole file 500 ms after a change, so anything the hub wrote would be overwritten.

So in this phase Text Grab stays the only writer. It accepts changes over a local named pipe and applies them through `HistoryService`, exactly as if they came from its own windows.

## Goal

A running Text Grab hosts a named pipe that only the signed-in user can open. Over it, the hub can:

- ask where the history lives (`hello`);
- add or replace an item (`upsert`);
- delete an item (`delete`);
- have pending writes saved now (`flush`).

Text Grab applies every change on the UI thread, through new `HistoryService` methods. It writes its files exactly as it does today.

## Current state (verify)

Line numbers were checked on 2026-12-16 on `feature/pdf-table-cells` @ `fd4ad4e`. Re-check them with a search. H2 was built on `sync/h1-history-files`, which comes off `dev`. There, Grab Frame's `LoadContentFromHistory` is at :390-478.

- **Threading.** All history state is UI-thread-affine (F6, *Corrections*):
  - both timers are `DispatcherTimer`s;
  - every caller is on the UI thread;
  - windows hold live `HistoryInfo` objects and change them in place (`GrabFrame(historyInfo)` keeps its `historyItem`).
- **The service.** `Text-Grab/Services/HistoryService.cs`:
  - `EnsureTextHistoryLoaded` (:668), `EnsureImageHistoryLoaded` (:649), `TouchHistoryCache` (:724), `MarkHistoryDirty` (:698), `WriteHistory` (:511);
  - `RemoveTextHistoryItem` and `RemoveImageHistoryItem` (:540, :549; journaled by H1);
  - `_hasPendingWrite` and `saveTimer`.
  - It's reached through `Singleton<HistoryService>.Instance`.
- **Internals.** The app already calls `internal` members of `HistoryFileUtilities` (for example `LoadHistoryAsync`), so internals are visible to it. Find where that's declared; don't add a second declaration.
- **The serializer.** `HistoryFileUtilities.HistoryJsonOptions` (:48) is private. It writes enums as strings and includes the tolerant `LanguageKind` converter.
- **The history path.** `FileUtilities.GetPathToHistory()`. H1 adds `HistoryFileUtilities.GetHistoryPathHash(path)`.
- **Startup.** `App.appStartup` (`App.xaml.cs:671`):
  - it handles share targets and arguments, then calls `WatchTheme()` (:712);
  - then it may `return` early (:714-722) or show the first-run or default window;
  - `HandleNotifyIcon` (:747) shows how automation profiles opt out of system integration (`_automationProfile is { AllowsSystemIntegration: false }`).
- **Exit.** `App.appExit` (:656) calls `WriteHistory()` and then `Dispose()` on the history service.
- **More than one process.** Text Grab can run several processes at once (`NumberOfRunningInstances`, :680). Today none of them uses a named pipe.
- **Images.** `FileUtilities.GetImageFileAsync` loads a history image with `new Bitmap(path)`, which reads the format from the bytes, so a `.jpg` loads fine. `.bmp` appears only where history images are created (`HistoryService.cs:424, 429, 464, 466`).
- **Grab Frame with no word boxes.** `GrabFrame` opens a history item (:401-428). It loads word boxes from the sidecar (:423); with none, it calls `NotifyIfUiAutomationNeedsLiveSource` (:426). Find out what the user then sees (see Verification).

## Design

### Pipe

- **Name:** `TextGrab.HistorySync.{hash}`, where `{hash}` is `HistoryFileUtilities.GetHistoryPathHash(await FileUtilities.GetPathToHistory())`.
  - Test vector: `C:\Users\Test\AppData\Local\Packages\Example\LocalState\history` →
    `TextGrab.HistorySync.1AF553A680740D29B08FC3F141B08DE98CD839E1826888840D8DFCDC350DF691`.
  - The hub computes the same name from the folder it watches. Two installs, or an automation profile, therefore never answer for each other.
- **Server:**

  ```csharp
  new NamedPipeServerStream(name, PipeDirection.InOut, maxNumberOfServerInstances: 1,
      PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly)
  ```

  - If creating it throws `IOException` or `UnauthorizedAccessException`, another Text Grab process is already hosting. Log it with `Debug.WriteLine`, wait 30 seconds, and try again, until the app exits.
  - One client at a time. When it disconnects, dispose the stream and create a new one.
- **Framing:**
  - UTF-8 with no BOM, one JSON object per line, ending in `\n`.
  - Requests are handled one at a time, in order. Each gets exactly one response line.
  - **The maximum line is 64 MiB.** Read with your own bounded reader (`StreamReader.ReadLineAsync` has no limit). A longer line gets a `tooLarge` response, then the connection is closed.
  - A connection with no request for 2 minutes is closed.

### Messages

Every request has `v` (always `1`), `rid` (a string of at most 64 characters, echoed back) and `op`. Every response has `v`, `rid` (`null` when the request couldn't be read) and `ok`.

```text
→ {"v":1,"rid":"1","op":"hello"}
← {"v":1,"rid":"1","ok":true,"result":{"protocol":1,"appVersion":"4.17.0","historyPath":"C:\\Users\\…\\LocalState\\history","journalPath":"C:\\Users\\…\\LocalState\\HistorySyncJournal.json","useHistory":true,"packaged":true}}

→ {"v":1,"rid":"2","op":"upsert","list":"text","ifUnchangedSince":null,
   "item":{"ID":"0b9f4c2e-7d1a-4f3e-9c55-1e2d3f4a5b6c","CaptureDateTime":"2026-12-16T21:30:00.000+00:00",
           "TextContent":"Hello from the pipe","SourceMode":"EditText","EditorMode":"Text",
           "LanguageTag":"","LanguageKind":"Global","SyncRevision":"1907"}}
← {"v":1,"rid":"2","ok":true,"result":{"created":true}}

→ {"v":1,"rid":"3","op":"upsert","list":"image","ifUnchangedSince":null,
   "item":{"ID":"…","CaptureDateTime":"…","TextContent":"…","SourceMode":"GrabFrame","SourceContentKind":"Image","SyncRevision":"1911"},
   "image":{"ext":"jpg","base64":"/9j/4AAQSkZJRgABAQ…"}}
← {"v":1,"rid":"3","ok":true,"result":{"created":true}}

→ {"v":1,"rid":"4","op":"delete","list":"text","id":"0b9f4c2e-…","ifUnchangedSince":"2026-12-16T21:30:00.000+00:00"}
← {"v":1,"rid":"4","ok":true,"result":{"found":true}}

→ {"v":1,"rid":"5","op":"flush"}
← {"v":1,"rid":"5","ok":true,"result":{}}

← {"v":1,"rid":"2","ok":false,"error":"changed","current":"2026-12-16T21:41:07.5512345+00:00"}
```

- **`item`** has the same shape as one element of `HistoryTextOnly.json` or `HistoryWithImage.json`: the property names as written today, and enums as strings or numbers. Deserialize it with the history options. To do that, add `internal static HistoryInfo? DeserializeHistoryItem(JsonElement element)` to `HistoryFileUtilities`, using `HistoryJsonOptions`. Unknown properties are ignored.
- **`ifUnchangedSince`:**
  - It must be present on every `upsert` and `delete`, even when it is `null`. A missing one is `badRequest`, so a hub bug can't turn into an unchecked change. (Added while building; the table's "a field is missing" rule covers it.)
  - `null` on an `upsert` means "create": the item must not exist.
  - A value means the item must exist, with a `CaptureDateTime` equal to it (compare instants with `DateTimeOffset.Equals`).
  - On a `delete`, `null` means "delete without checking".
  - Any mismatch, including a missing item, gets `changed`, with `current` set to the existing `CaptureDateTime` or `null`. Write `current` in the same format the history file uses.
  - **Parsing.** The hub sends back the exact string it read from the history file, with up to 7 fractional digits. Parse it with `DateTimeOffset.Parse(s, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind)`. Never truncate it to milliseconds, on either side.
- **`image`** may appear only on an `upsert` that creates an item in the `image` list. `ext` must be `jpg`, `jpeg` or `png`. The decoded bytes must be at most 16 MiB and must start with that format's signature (JPEG `FF D8 FF`, PNG `89 50 4E 47 0D 0A 1A 0A`).
  - The parser already answers `invalid`, before writing any file, when `image` comes with the `text` list or with a non-null `ifUnchangedSince`. It can't know whether the item exists; when it does exist, `ApplyExternalUpsert` refuses and the host deletes the file. `ext` is compared case-insensitively. A missing `ext` or `base64` is `badRequest`. Bad base64, a bad signature or an unknown `ext` is `invalid`.
- **`hello`** reports:
  - `historyPath`, from `await FileUtilities.GetPathToHistory()`;
  - `journalPath`, the full path H1's journal is written to. Under an automation profile it isn't next to `history`, so the hub must not guess it;
  - `useHistory`, from `DefaultSettings.UseHistory`;
  - `packaged`, from `PackageIdentity.IsPackaged()`;
  - `appVersion`, from `AppUtilities.GetAppVersion()`.
  - The plan never defined `HistorySyncHello`. It is `record HistorySyncHello(string HistoryPath, string JournalPath, bool UseHistory, bool Packaged, string AppVersion)`, next to the protocol. The host calls the `hello` function through `runOnUi`, so the setting is read on the UI thread. `historyPath` is the one resolved at startup, the same path the pipe name comes from.

| `error` | When |
|---|---|
| `badRequest` | The line isn't JSON, a field is missing or has the wrong type, or `op` is unknown |
| `unsupportedVersion` | `v` isn't 1. The response also has `"protocol": 1` |
| `invalid` | Validation failed (see `ApplyExternalUpsert`) |
| `historyOff` | `upsert` while `UseHistory` is off. Deletes are still applied |
| `changed` | The `ifUnchangedSince` check failed |
| `tooLarge` | The line is over 64 MiB, or the image is over 16 MiB |
| `failed` | An I/O error, such as the image file not being written. Details go to `Debug.WriteLine`, never into the response |

### `HistoryService`: new methods only

Add these public methods. Change no existing signatures.

```csharp
public HistorySyncResult ApplyExternalUpsert(HistoryInfo item, HistorySyncList list,
    DateTimeOffset? ifUnchangedSince, string? newImageFileName);
public HistorySyncResult ApplyExternalDelete(string id, HistorySyncList list, DateTimeOffset? ifUnchangedSince);
public void FlushPendingWrites();
```

`HistorySyncList` is an enum (`Text`, `Image`). `HistorySyncResult` is a record (`bool Ok`, `string? Error`, `DateTimeOffset? Current`, `bool Created`, `bool Found`). Put both in `Text-Grab/Services/HistorySync/`, namespace `Text_Grab.Services`.

**`ApplyExternalUpsert`**, in order:
1. If `!DefaultSettings.UseHistory`, return `historyOff`.
2. **Validate**, returning `invalid` on any failure:
   - `item.ID` parses as a `Guid`. Store it as `guid.ToString()` (lowercase, `D` format).
   - For `Text`: `SourceMode == TextGrabMode.EditText`.
   - For `Image`: `SourceMode` is `GrabFrame` or `Fullscreen`.
   - `TextContent` is at most 4,194,304 characters.
   - For `Image`, `newImageFileName` is present if and only if the item is new. **Correction:** this needs the lookup in step 3, so it runs after step 4. A create of an item that already exists then answers `changed`, which tells the hub more than `invalid` would. `newImageFileName` must also be a bare file name, and a `Text` upsert must not have one.
   - A null `TextContent` is `invalid`.
3. **Load and find.** Call `EnsureTextHistoryLoaded()` or `EnsureImageHistoryLoaded()`, then `TouchHistoryCache()`. Find the existing item in that list with `string.Equals(h.ID, id, StringComparison.Ordinal)`.
4. **Check `ifUnchangedSince`** as specified above.
5. **Fill in the fields the incoming item may not choose.** Never trust its `ImagePath` or `WordBorderInfoFileName`; they would be a path-traversal hole.
   - For an existing item, copy `ImagePath`, `WordBorderInfoFileName` and `WordBorderInfoJson` from the existing object.
   - For a new `Image` item, set `ImagePath = newImageFileName`, and `WordBorderInfoFileName` and `WordBorderInfoJson` to `null`.
   - For a new `Text` item, set `ImagePath = ""` and both word-border fields to `null`.
   - Always set `ImageContent = null`.
6. **Match a spreadsheet's table to its text.** (Added after H3.) For an item in `Spreadsheet` mode, the text wins. If `EditTextTableDocumentJson` is missing, can't be read, or serializes to anything but `TextContent`, rebuild it with `EditTextTableDocument.CreateFromText`, then copy the column widths, row heights, wrapping and minimum grid size from the existing item's table. `RefreshSpreadsheetFromText` does the same in an open window. A table that matches its text is stored exactly as sent. H3's check of the `SyncDraft` marker comes after this step, because it compares the table too.
7. Call `HistoryFileUtilities.NormalizeHistoryCompatibilityData(item)`.
8. **Replace, don't mutate.** Remove the existing object from the list and add the new one. Never change the existing object in place: an open Grab Frame or Edit Text Window may hold it.
9. Call `MarkHistoryDirty()`. Record **nothing** in the journal: this isn't a deletion. Retention caps apply at the next `WriteHistory`, as for local saves.
10. Return `Ok`, with `Created` set to whether the item was new.

**Spreadsheets edited on a phone.** The hub leaves `EditTextTableDocumentJson` out of an upsert whose text came from a phone. Without step 6 the item still opens with the phone's cells, but its formatting is lost. Accepted limits:
- **Formatting is kept by position.** If the phone adds or deletes a row or column in the middle, the formatting after it is off by one. No cell values are affected.
- **A window that is already open keeps showing the old table** (H3 doesn't refresh spreadsheets). Closing it saves that table over the item, even with no edits. The hub's stale window case then restores the phone's version, and makes a conflicted copy if the user had typed in the window.
- **The phone must quote a cell that contains a quote mark.** Until `feature/pdf-table-cells` is merged, an unquoted cell such as `5" pipe` makes the parser swallow the rest of the table.

**`ApplyExternalDelete`:**
- Lowercase the ID, ensure the list is loaded, and find the item.
- If it's missing: return `Ok` with `Found = false`. If `ifUnchangedSince` was given, return `changed` with `Current = null` instead.
- Check `ifUnchangedSince`.
- Then call the existing `RemoveTextHistoryItem` or `RemoveImageHistoryItem`. That deletes the artifacts and journals the deletion (H1); the hub ignores the echo.
- Allowed even when `UseHistory` is off.

**`FlushPendingWrites`:** `if (_hasPendingWrite) { saveTimer.Stop(); WriteHistory(); }`. Don't dispose the cached bitmap: its lifetime belongs to `SaveTimer_Tick` (F6 traps).
- It returns `void`, so `flush` answers `ok` even when the write failed. H1 keeps a failed write pending and retries it, but the hub can't tell from the response.

**Added while building:** after the service is disposed (app exit), both `ApplyExternal*` methods return `failed`. Nothing would write the change, so `ok` would be a lie. A delete with an empty ID is `invalid`.

### `HistorySyncPipeHost`

Put it in `Text-Grab/Services/HistorySync/HistorySyncPipeHost.cs`, namespace `Text_Grab.Services`, as `sealed`, `IDisposable`.

- **Constructor:** `HistorySyncPipeHost(string pipeName, IHistorySyncTarget target, Func<Func<HistorySyncResult>, Task<HistorySyncResult>> runOnUi, Func<HistorySyncHello> hello)`.
  - `IHistorySyncTarget` holds the three methods above. `HistoryService` implements it.
  - The app passes `f => Application.Current.Dispatcher.InvokeAsync(f).Task`. Tests pass `f => Task.FromResult(f())`.
- **`Start()`** runs the accept loop on a background task, with a `CancellationTokenSource`. **`Dispose()`** cancels it, disposes the current stream, and returns without waiting on a client.
- **Per request:**
  1. Read a line and parse the envelope.
  2. For an `upsert` with `image`:
     1. Base64-decode and validate **off** the UI thread.
     2. Write the file **off** the UI thread with H1's `SafeFileWriter`, to the history folder, as `{Guid.NewGuid()}.{ext}` (`jpeg` becomes `jpg`).
     3. Call the target through `runOnUi`, passing that file name.
     4. If the result isn't `Ok`, delete the file.
  3. Every other op: deserialize off the UI thread, then call the target through `runOnUi`.
  4. Write the response line and flush.
- **Never touch `HistoryService` from the pipe thread.** Every call to the target goes through `runOnUi`.

### App wiring (`App.xaml.cs`)

- **Start it in `appStartup`,** directly after `WatchTheme();` (:712), before the early returns, so it runs in every launch path.
  - Skip it when `_automationProfile is { AllowsSystemIntegration: false }`, as `HandleNotifyIcon` does.
  - Compute the pipe name from `await FileUtilities.GetPathToHistory()`.
  - Keep the host in a private field.
- **In `appExit`,** dispose the host **before** `historyService.WriteHistory()`.
- **Add no setting and no UI.** The pipe is current-user only, and it accepts nothing a same-user process couldn't already do to the files.

## Steps

Commit after each step that passes the gates.

1. **Characterization tests first,** with an automation profile:
   - a `.jpg` file in the history folder loads through `FileUtilities.GetImageFileAsync`;
   - `RemoveTextHistoryItem` on a missing item doesn't throw.
2. **`HistorySyncList`, `HistorySyncResult`, `IHistorySyncTarget`, and `HistoryFileUtilities.DeserializeHistoryItem`,** with a test that a history file element round-trips.
3. **`ApplyExternalUpsert`, `ApplyExternalDelete` and `FlushPendingWrites`,** with tests in `HistoryServiceTests` style. Cover:
   - creating a text item;
   - creating an image item: the `.jpg` is kept and `ImagePath` is set;
   - replacing an item: `ImagePath` and `WordBorderInfoFileName` come from the existing item, even when the request names others;
   - an incoming `ImagePath` of `..\..\evil.bmp` being ignored;
   - `changed` for a stale and for a missing `ifUnchangedSince`;
   - create-only failing when the item exists;
   - `historyOff` for an upsert, while a delete still works;
   - a delete journaling exactly one entry;
   - the old object not being mutated;
   - a spreadsheet sent without its table opening with the phone's cells;
   - a spreadsheet whose table is missing, unreadable or doesn't match its text: the table is rebuilt from the text, and its formatting is kept;
   - a table that matches its text being stored exactly as sent;
   - an item in another mode getting no table;
   - `FlushPendingWrites` writing the file at once;
   - a retention cap still applying after an external create.
4. **The protocol parser and bounded line reader, with tests:** every error in the table, a 64 MiB + 1 line, a missing `rid`, an unknown `op`, and bad base64 and bad image signatures.
5. **`HistorySyncPipeHost`, with round-trip tests** over a real pipe with a unique test name, using `NamedPipeClientStream`:
   - `hello`, `upsert`, `flush`, then the file contains the item;
   - the host accepts a new client after a disconnect;
   - a second host with the same name fails to start, and starts after the first is disposed;
   - `Dispose` returns while a client is still connected.
6. **App wiring.** Run the gates.
7. **Manual checks** (below), then the report.

## Out of scope

- Launching Text Grab from the hub, or a "headless" start mode.
- Word boxes sent with phone images. Images are only accepted on create.
- Notifying the hub of changes. The hub watches the files.
- A Text Grab setting or UI for sync.
- F6, and every H1 behavior.

## Verification

- All three test executables pass (see the README's gates).
- **Manual check from PowerShell 7** against a build from this branch. Do it unpackaged, and once on the packaged project deployed from Visual Studio. Set `$history` to the folder that build uses:

  ```powershell
  $history = "$env:LOCALAPPDATA\Packages\40087JoeFinApps.TextGrab_kdbpvth5scec4\LocalState\history"
  $hash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData(
      [Text.Encoding]::UTF8.GetBytes([IO.Path]::GetFullPath($history).ToUpperInvariant())))
  $pipe = [IO.Pipes.NamedPipeClientStream]::new('.', "TextGrab.HistorySync.$hash", 'InOut')
  $pipe.Connect(2000)
  $utf8 = [Text.UTF8Encoding]::new($false)
  $w = [IO.StreamWriter]::new($pipe, $utf8); $w.AutoFlush = $true; $w.NewLine = "`n"
  $r = [IO.StreamReader]::new($pipe, $utf8)
  function Send-Line($json) { $w.WriteLine($json); $r.ReadLine() }
  Send-Line '{"v":1,"rid":"1","op":"hello"}'
  $id = [guid]::NewGuid().ToString()
  $now = [DateTimeOffset]::UtcNow.ToString('o')
  Send-Line ('{"v":1,"rid":"2","op":"upsert","list":"text","ifUnchangedSince":null,"item":{"ID":"' + $id + '","CaptureDateTime":"' + $now + '","TextContent":"Hello from the pipe","SourceMode":"EditText","EditorMode":"Text","SyncRevision":"test-1"}}')
  Send-Line '{"v":1,"rid":"3","op":"flush"}'
  ```

  Then check all of the following:
  - `hello` reports the right `historyPath`.
  - The item appears in Quick Simple Lookup and in the Edit Text Window's recent items.
  - Opening, editing and closing the item keeps `"SyncRevision": "test-1"` in `HistoryTextOnly.json`.
  - Sending the same `upsert` again returns `changed`.
  - A `delete` with the item's current `CaptureDateTime` removes it and adds a journal entry.
- **A phone photo.** `upsert` an `image` item using a real phone JPEG (`[Convert]::ToBase64String([IO.File]::ReadAllBytes($jpg))`), then open it from Recent Grabs. **Write in your report exactly what Grab Frame shows for an item with no word boxes:** whether it re-reads the image, shows no words, or shows a message. The hub's design depends on the answer.
  - **Answer (2026-12-17, unpackaged, en-US).** Grab Frame shows the image and re-reads it with OCR about half a second later. The OCR words appear as word boxes, and no message is shown. A message appears only when the item's language is UI Automation.
  - It also sets `ShouldSaveOnClose`, so closing the frame saves the item even with no edit:
    - same ID; `SyncRevision` kept;
    - `CaptureDateTime` set to the close time;
    - `TextContent` replaced by the OCR text;
    - a `{id}.wordborders.json` sidecar added;
    - the `{guid}.jpg` file rewritten from the frame's bitmap: PNG bytes unpackaged, BMP bytes packaged (H1's encoder rule), under the same `.jpg` name.
  - The hub must expect a phone photo to come back changed after the user only looks at it in Grab Frame, and must read image files by content.
- **Several processes.** With two Text Grab processes running, only one hosts the pipe. Close it, and within 30 seconds the other takes over.
- **Exit.** Quitting Text Grab while the PowerShell client is still connected exits promptly, and still writes pending history.

## Done when

From PowerShell, against a packaged build:
- `hello` returns the history path;
- an upserted text item appears in Text Grab's history UI;
- `flush` writes it to `HistoryTextOnly.json`;
- `delete` removes it and journals it;
- a stale `ifUnchangedSince` gets `changed`.

## Traps

- **Never touch the history lists or `HistoryService` off the UI thread.** Base64 decoding and image I/O happen on the pipe thread; list changes happen only inside `runOnUi`.
- **Never mutate an existing `HistoryInfo`.** Windows hold those objects, and `GrabFrame` saves from its `historyItem`. Replace the object in the list instead.
- **Never take file names from the request.** Text Grab names image files itself. It keeps `ImagePath` and `WordBorderInfoFileName` from the existing item.
- **Don't decode the phone's JPEG into a `Bitmap` and re-save it as `.bmp`.** Keep the bytes as sent. `new Bitmap(path)` reads them by content.
- **Use a bounded reader.** `StreamReader.ReadLineAsync` reads until memory runs out.
- **Don't block exit on a client.** `Dispose` cancels and returns. `appExit` must still reach `WriteHistory()`.
- **The pipe name must match the hub's,** to the byte. Use `GetHistoryPathHash` from H1, and keep the test vector in a test.
- **Check the packaged build.** Confirm with the manual check that a packaged Text Grab's pipe can be opened by an ordinary process of the same user. If it can't, stop and report: the hub depends on it.
- **This is user data.** If anything about applying a change is ambiguous, stop and ask rather than guess.
