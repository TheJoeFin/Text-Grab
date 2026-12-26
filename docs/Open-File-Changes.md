# When another app changes an open file

An Edit Text Window follows the file it has open. When another app, or an agent, changes the file, the
window takes the change in by itself if nothing is lost by it, and otherwise asks which version to keep.
There is no setting for it. It doesn't depend on history, or on Text Grab Sync.

It builds on [open editor sync](sync/H3-Open-Editor-Sync.md), which does the same for history items: both show
a newer version through `Views/EditTextWindow.ShowInPlace.cs`.

## What the window does

| In the file | No unsaved edits here | Unsaved edits here |
|---|---|---|
| Lines added, or some changed | Shown right away | Merged with the edits, which stay unsaved |
| The same lines changed as here | - | Asks |
| Cleared, or most of it changed | Asks | Asks |
| Deleted, moved or out of reach | Keeps the text, marks it unsaved, and offers to save the file again | The same |

- **Asking** is a bar above the editor, not a dialog. The text can still be edited. The choices are **Open in
  new window** (to compare), **Use the file's version** (unsaved edits go to history first, if history is on)
  and **Keep my version** (saving then replaces the file). Dismissing the bar decides nothing: it stays away
  until the file changes again or is saved.
- **Edits are only replaced once they are safe.** If they can't be written to history, **Use the file's version**
  leaves them in the window and says so. In the same way, **Save to History** in the prompt on closing keeps the
  window open.
- **Saving looks at the file first.** A change that nobody has seen here is merged, or asked about, before the
  file is written. A file that another app has locked, or keeps writing, isn't saved until it can be read. This
  also covers **Save** in the prompt on closing: the window then stays open.
- **The view stays put.** The line at the top of the view, the caret or selection, and the focus stay where they
  are, also when lines are added above. A view at the very top stays at the top.
- A change taken in is one undoable edit in Text, Code and Spreadsheet mode. The Markdown editor is rebuilt to
  show new text, which clears what it can undo.
- **Most of it changed** means that more than half of the lines with text are gone or different, and at least
  ten. Lines that only end differently (CRLF, LF) are not changed. The numbers are in `FileChangePlanner`.

## How it works

- `FolderWatcherService` reports the file once it has been left alone for 300 ms, or every two seconds while it is
  written all the time, as logs are. Activating the window also checks, since not every network drive reports
  changes. A missing file is given a second to come back: some apps save by deleting it first.
- Each check starts the watcher, if it isn't running, and then reads the file, both off the UI thread. On a network
  that doesn't answer, either one can take some 20 seconds. Starting first means no change is missed in between.
- `OpenedFileReader` never blocks the other app, and doesn't use a file that changed while it was read.
- `FileChangePlanner` decides, and `TextMerge` merges by line. Changes to neighboring lines merge. Lines added by
  both sides at the same place don't, because their order would be a guess.
- The version last loaded, saved or accepted is what both sides are compared with. **Keep my version** accepts
  the file's version as that base, so later changes are merged without bringing back what was turned down.
- The Markdown editor and the spreadsheet write an unedited document their own way. The file's new text is
  compared the way the current editor would write it, or every rewritten line would look like an edit.
- Nothing is changed while someone is typing (until a one-second pause), composing with an input method, editing a
  cell, or dragging a selection. The window tries again every second.

## Known limits

- Windows doesn't let the folders above a watched folder be renamed, nor a USB drive be ejected, while the
  file is open in a window.
- In a spreadsheet the selection and scroll position stay by position, so a row added above moves the cells
  under them.
- A file that is renamed counts as deleted. The window doesn't follow it to its new name.
