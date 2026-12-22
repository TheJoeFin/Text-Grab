# Grab Frame auto-grab (continuous mode)

Status: notes for a future change, nothing built yet. Follows the freeze behavior options from
[issue #665](https://github.com/TheJoeFin/Text-Grab/issues/665).

Freeze behavior decides when the frame *reads* the screen. Auto-grab decides when the text it read is
*sent* somewhere. It needs a live frame: a frozen one has nothing new to grab.

## Requested modes

One setting, defaulting to the current behavior:

- **Grab button only** (default): current behavior.
- **On a timer:** always grab everything. Needs an interval setting, and must force a fresh read each time,
  because the frame otherwise re-reads only when something changes.
- **When the image changes:** grab everything.
- **When any text changes:** grab everything if the text differs from the last read, ignoring small OCR
  differences so flicker doesn't count.
- **New text only:** grab only lines not already grabbed. The hardest mode: it has to match overlapping lines
  between reads as content scrolls (captions, chat, logs). Most of the testing belongs here.

## Decisions to make first

These are proposals, not yet agreed.

1. **Destination:** append to a linked Edit Text Window. Make the clipboard opt-in, since overwriting it every few
   seconds is disruptive.
2. **"Auto Update Content in Edit Text Window":** that replaces text while auto-grab would append, so allow only
   one at a time.
3. **Typing in the linked window:** append at the end without touching the caret or selection.
4. **Stopping it:** a visible on/off button on the frame. Freezing pauses it. Ignore "Close Grab Frame after
   grabbing text" while it runs.

## Where the code is

- `Text-Grab/Views/GrabFrame.Freeze.cs`: freeze settings, with the decisions as small static methods that are
  unit tested in `Tests/GrabFrameFreezeBehaviorTests.cs`.
- `ContentChangeTimer_Tick` in `GrabFrame.xaml.cs`: the 1-second watcher that re-reads a live frame. It runs only
  with Auto OCR on.
- `ImageChangeDetector` in `Text-Grab.Core.Windows`: reports a change only once two checks in a row match, so
  constantly moving content such as video may never trigger it.
- `IsLinkedEditTextWindowActive`: pauses the watcher while the linked window is active, because
  `UpdateFrameText` replaces the selection there. Auto-grab must append safely before this can be relaxed.
- `GrabExecuted` and `DeliverGrabbedText`: what the Grab button does now.
- `DrawRectanglesAroundWords`: where a fresh read completes. `UpdateFrameText` also runs for selections and edits,
  so it is not by itself a sign of new text.
