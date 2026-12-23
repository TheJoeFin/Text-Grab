# Grab Frame auto-grab (continuous mode)

Status: built. Follows the freeze behavior options from
[issue #665](https://github.com/TheJoeFin/Text-Grab/issues/665).

Freeze behavior decides when the frame *reads* the screen. Auto-grab decides when the text it read is
*sent* to the Edit Text Window. It needs a live frame: a frozen one has nothing new to grab.

## Modes

One setting (`GrabFrameAutoGrabMode`), in the frame's View > Auto-Grab menu and on the settings page:

- **Grab button only** (default): the existing behavior. The Auto-Grab button is hidden.
- **On a timer:** grabs everything every `GrabFrameAutoGrabSeconds` (1 to 3600, default 5), with a fresh read
  each time.
- **When the image changes:** grabs everything once the change has settled.
- **When any text changes:** grabs everything if the text differs from what was last grabbed.
- **New text only:** grabs only lines not grabbed yet. Reads line by line whatever the word grouping is, except
  that Word stays Word.

## How it behaves

1. **Destination:** always the end of the linked Edit Text Window, opening one if none is linked. Never the
   clipboard.
2. **Starting and stopping:** the Auto-Grab button on the frame, or picking a mode from the frame's menu. Every
   frame opens with it off. Starting unfreezes the frame, after asking if there are edits to lose, and works on a
   frame placed by Fullscreen Grab but not on an opened file. Closing or unlinking the window stops it.
3. **Freezing:** the freeze setting is set aside while it runs. Freezing by hand, editing or zooming still freezes
   the frame, which pauses auto-grab until it is unfrozen.
4. **"Auto Update Content in Edit Text Window":** suspended while auto-grab runs, and the menu
   item says so. The setting itself isn't changed.
5. **Working in the linked window:** the caret and selection stay put. The Spreadsheet and Markdown editors are
   rebuilt when text is added, so while one of those is active the text waits until the window is left.
6. **"Close Grab Frame after grabbing text":** ignored while it runs. The Grab button adds to the end too.
7. **Linked window behind the frame:** nothing is grabbed until it is moved. The frame is see-through, so it
   would read back its own output.
8. **Search:** with something in the search box, only matches are grabbed.
9. **Showing its state:** on the Auto-Grab button, which is dimmed while paused or waiting, with the reason in its
   tooltip. Messages from the rest of the frame use the status strip joined to the toolbar, not a box floating over the
   content, where they can't be told from the app underneath. A dialog is used
   only when auto-grab can't start or a Grab Template fails.

## Where the code is

- `Text-Grab/Views/GrabFrame.AutoGrab.cs`: everything on the frame, with the decisions as small static methods
  tested in `Tests/GrabFrameAutoGrabTests.cs`.
- `AutoGrabTracker` in `Text-Grab.Core`: what each read adds. New lines are found by lining the read up with the
  lines already grabbed, in order, so a repeated "ok" counts and scrolling back doesn't. It also adds only the new
  words of a growing bottom line, for live captions.
- `OcrTextComparer` in `Text-Grab.Core`: what counts as a small OCR difference. Case, spacing, punctuation,
  look-alike letters and one letter in 15 are forgiven. A changed number never is.
- `ContentChangeTimer_Tick` in `GrabFrame.xaml.cs`: the 1-second watcher, which also runs the timer mode. The text
  modes also read every 5 seconds, as the watcher ignores changes as small as a digit, and after 3 checks if the
  screen never settles, so that captions over video get read.
- `OnFreshReadCompleted`: marks a read to be grabbed. `UpdateFrameText` then does it, as it also runs for
  selections and edits and so isn't by itself a sign of new text.

## Known limits

- A line cut in half by the edge of the frame is read as garbage, and "New text only" takes it for a new line.
- Content that scrolls out of the frame between two reads is missed.
- "When the image changes" misses changes as small as a digit, and ones made while a read is being drawn.
- "When the image changes" may never trigger over content that keeps moving, such as video.
- On a very small frame the Auto-Grab button doesn't fit. Stop it from the View menu or enlarge the frame.
- A longer line identical to one grabbed earlier is taken for the earlier one after a jump with no lines in common.
- Long lines that differ by about one letter in 15 are taken to be the same, such as "can" and "can't" in an
  otherwise identical sentence.
