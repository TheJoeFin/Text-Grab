using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using Text_Grab.Models;
using Text_Grab.Utilities;

namespace Text_Grab.Views;

/// <summary>
/// Auto-grab: while its button is on, text a live frame reads is added to the end of the linked Edit Text Window
/// without pressing Grab. The setting picks what is grabbed and when; every frame opens with the button off.
/// </summary>
public partial class GrabFrame
{
    internal const int MinimumAutoGrabSeconds = 1;
    internal const int MaximumAutoGrabSeconds = 3600;

    /// <summary>
    /// How many checks in a row the screen may keep changing before the text modes read it anyway. Waiting for
    /// it to settle, as the watcher otherwise does, would never read captions over a video.
    /// </summary>
    internal const int UnsettledChecksBeforeReading = 3;

    /// <summary>How often the text modes read the screen when no change was noticed.</summary>
    internal const int SecondsBetweenTextChecks = 5;

    private const string UpdateEditTextHeader = "Auto Update Content in Edit Text Window";

    private readonly AutoGrabTracker autoGrabTracker = new();

    /// <summary>
    /// The still image a frame placed by Fullscreen Grab opens with. It lies over the place on the screen it came
    /// from, so unlike an opened file it can go live.
    /// </summary>
    private ImageSource? screenCaptureImage;

    /// <summary>Text waiting for the linked window to be left, as adding it would disturb the editing there.</summary>
    private readonly List<(string Text, bool IsTable)> heldAutoGrabs = [];

    private bool isAutoGrabRunning;

    /// <summary>
    /// Goes up whenever auto-grab starts over or stops, so a Grab Template still running from before can tell that
    /// its text is no longer wanted.
    /// </summary>
    private int autoGrabSession;

    /// <summary>A fresh read completed; its text is grabbed once <see cref="UpdateFrameText"/> has put it together.</summary>
    private bool isAutoGrabPending;

    /// <summary>In timer mode, the next read is the timer's own rather than one made because something changed.</summary>
    private bool isTimedReadDue;
    private bool isResolvingAutoGrab;

    /// <summary>A read completed while a Grab Template was running; it is grabbed once that is done.</summary>
    private bool isAutoGrabSkipped;
    private long lastTimedReadTimestamp;
    private int unsettledChecks;

    /// <summary>The last read wasn't grabbed, as the linked window is behind the frame.</summary>
    private bool isAutoGrabWaiting;

    /// <summary>Read from the settings each time, so a change on the Settings page reaches open frames.</summary>
    private static GrabFrameAutoGrabMode AutoGrabMode => ParseAutoGrabMode(DefaultSettings.GrabFrameAutoGrabMode);

    private static int AutoGrabSeconds => ClampAutoGrabSeconds(DefaultSettings.GrabFrameAutoGrabSeconds);

    internal static GrabFrameAutoGrabMode ParseAutoGrabMode(string? value) =>
        Enum.TryParse(value, out GrabFrameAutoGrabMode mode) && Enum.IsDefined(mode)
            ? mode
            : GrabFrameAutoGrabMode.GrabButton;

    internal static int ClampAutoGrabSeconds(int seconds) =>
        Math.Clamp(seconds, MinimumAutoGrabSeconds, MaximumAutoGrabSeconds);

    /// <summary>
    /// Whether to read the screen now even though the watcher saw no change. The timer mode does so at the
    /// user's interval. The text modes do so every few seconds, because the watcher ignores changes as small as
    /// a digit or two, and misses ones made while the previous read was being drawn. Text already grabbed isn't
    /// grabbed again, so the extra reads add nothing.
    /// </summary>
    internal static bool IsTimedReadDue(GrabFrameAutoGrabMode mode, TimeSpan sinceLastRead, int intervalSeconds)
    {
        int? seconds = mode switch
        {
            GrabFrameAutoGrabMode.Timer => ClampAutoGrabSeconds(intervalSeconds),
            GrabFrameAutoGrabMode.TextChanged or GrabFrameAutoGrabMode.NewText => SecondsBetweenTextChecks,
            _ => null,
        };

        // The watcher ticks about once a second, so a read due within half a tick is taken now rather than a
        // whole tick late.
        return seconds is int interval && sinceLastRead >= TimeSpan.FromSeconds(interval - 0.5);
    }

    internal static bool ShouldReadUnsettledScreen(bool isAutoGrabRunning, GrabFrameAutoGrabMode mode, int unsettledChecks) =>
        isAutoGrabRunning
        && mode is GrabFrameAutoGrabMode.TextChanged or GrabFrameAutoGrabMode.NewText
        && unsettledChecks >= UnsettledChecksBeforeReading;

    /// <summary>The freeze setting is set aside while auto-grab runs: freezing on its own would stop it.</summary>
    internal static GrabFrameFreezeBehavior GetEffectiveFreezeBehavior(GrabFrameFreezeBehavior behavior, bool isAutoGrabRunning) =>
        isAutoGrabRunning ? GrabFrameFreezeBehavior.Never : behavior;

    /// <summary>
    /// New lines are told apart line by line, so wrapped lines must not be joined: a paragraph that gained a
    /// line would be a different line altogether.
    /// </summary>
    internal static GrabFrameWordGroupingMode GetEffectiveWordGrouping(
        GrabFrameWordGroupingMode grouping,
        bool isAutoGrabRunning,
        GrabFrameAutoGrabMode mode) =>
        isAutoGrabRunning && mode == GrabFrameAutoGrabMode.NewText && grouping != GrabFrameWordGroupingMode.Word
            ? GrabFrameWordGroupingMode.Line
            : grouping;

    private GrabFrameFreezeBehavior EffectiveFreezeBehavior => GetEffectiveFreezeBehavior(FreezeBehavior, isAutoGrabRunning);

    private GrabFrameWordGroupingMode EffectiveWordGrouping =>
        GetEffectiveWordGrouping(wordGroupingMode, isAutoGrabRunning, AutoGrabMode);

    /// <summary>Auto-grab needs the frame read by itself, whatever the Auto OCR setting is.</summary>
    private bool IsReadAutomatically => AutoOcrCheckBox.IsChecked is true || isAutoGrabRunning;

    /// <summary>
    /// Text the frame reads replaces the selection in the linked window. Auto-grab adds to the end instead, so
    /// the two never run together.
    /// </summary>
    private bool IsMirroringToEditText => AlwaysUpdateEtwCheckBox.IsChecked is true && !isAutoGrabRunning;

    internal static string GetAutoGrabToolTip(bool isRunning, bool isFrozen, bool isWaiting) => (isRunning, isFrozen, isWaiting) switch
    {
        (false, _, _) => "Start auto-grab: add text to the end of the Edit Text Window as it is read",
        (true, true, _) => "Auto-grab is paused while the frame is frozen. Unfreeze to continue, or click to stop",
        (true, false, true) => "Auto-grab is waiting: the Edit Text Window is behind this frame. Move it out to continue, or click to stop",
        _ => "Auto-grab is running. Click to stop",
    };

    private async void AutoGrabToggleButton_Click(object sender, RoutedEventArgs e)
    {
        if (AutoGrabToggleButton.IsChecked is true)
            await StartAutoGrabAsync();
        else
            StopAutoGrab();
    }

    private async Task StartAutoGrabAsync()
    {
        bool hasStarted = await TryStartAutoGrabAsync();
        if (_isCleanedUp)
            return;

        AutoGrabToggleButton.IsChecked = hasStarted;
        ShowAutoGrabState();
    }

    /// <summary>
    /// Shows on the button whether auto-grab is adding text, and in its tooltip why not. Nothing is written over the
    /// content: there it can't be told from the app underneath. The mirroring item shows that it is suspended, so the
    /// two don't look as if both were on.
    /// </summary>
    private void ShowAutoGrabState()
    {
        bool isHeldUp = isAutoGrabRunning && (IsFreezeMode || isAutoGrabWaiting);
        AutoGrabToggleButton.Opacity = isHeldUp ? 0.5 : 1;
        AutoGrabToggleButton.ToolTip = GetAutoGrabToolTip(isAutoGrabRunning, IsFreezeMode, isAutoGrabWaiting);

        AlwaysUpdateEtwCheckBox.IsEnabled = !isAutoGrabRunning;
        AlwaysUpdateEtwCheckBox.Header = isAutoGrabRunning
            ? $"{UpdateEditTextHeader} (suspended by Auto-Grab)"
            : UpdateEditTextHeader;
    }

    /// <summary>The frame shows the screen behind it, or a still of it that can be swapped for the real thing.</summary>
    private bool CanGoLive => IsLiveScreenFreeze
        || (screenCaptureImage is not null
            && ReferenceEquals(frameContentImageSource, screenCaptureImage)
            && !IsPdfDocumentLoaded
            && _editingTemplate is null
            && TemplateSavePanel.Visibility != Visibility.Visible);

    private async Task<bool> TryStartAutoGrabAsync()
    {
        if (isAutoGrabRunning)
            return true;

        if (AutoGrabMode == GrabFrameAutoGrabMode.GrabButton)
            return false;

        if (!CanGoLive)
        {
            await ShowAutoGrabDialogAsync("Auto-grab reads the live screen, so it can't run on an opened file or a template.");
            return false;
        }

        if (!await ConfirmDiscardWordEditsAsync() || _isCleanedUp)
            return false;

        TakeBackMirroredText();

        // Before the window is opened: that takes the focus, which must not freeze the frame.
        isAutoGrabRunning = true;
        if (destinationTextBox is null)
            DestinationTextBox = WindowUtilities.OpenOrActivateEditTextWindow(TableToggleButton.IsChecked is true).GetMainTextBox();
        else
            EditTextToggleButton.IsChecked = true;

        if (IsFreezeMode)
            UnfreezeGrabFrame();

        RestartAutoGrab();
        return true;
    }

    /// <summary>
    /// Starts over with nothing grabbed yet. A live frame is read now; a frozen one, which may have edits, once
    /// it is unfrozen.
    /// </summary>
    private void RestartAutoGrab()
    {
        autoGrabSession++;
        autoGrabTracker.Reset();
        isAutoGrabPending = false;
        isAutoGrabSkipped = false;
        SetAutoGrabWaiting(false);
        isTimedReadDue = true;

        if (!IsFreezeMode)
            StartTimedRead();
    }

    private void StopAutoGrab()
    {
        if (!isAutoGrabRunning)
            return;

        autoGrabSession++;
        AddHeldAutoGrabs(evenIfActive: true);
        heldAutoGrabs.Clear();
        isAutoGrabRunning = false;
        isAutoGrabPending = false;
        isAutoGrabSkipped = false;
        isAutoGrabWaiting = false;
        AutoGrabToggleButton.IsChecked = false;
        ShowAutoGrabState();

        // Mirroring takes over again and replaces the selection there, which by now may be text the user
        // selected. Give it an empty spot after everything grabbed.
        if (IsMirroringToEditText && destinationTextBox is not null)
            destinationTextBox.Select(destinationTextBox.Text.Length, 0);
    }

    private void SetAutoGrabWaiting(bool isWaiting)
    {
        if (isAutoGrabWaiting == isWaiting)
            return;

        isAutoGrabWaiting = isWaiting;
        ShowAutoGrabState();
    }

    /// <summary>For the few things that need an answer to a click or an explanation; the rest shows on the button.</summary>
    private static Task ShowAutoGrabDialogAsync(string message) =>
        new Wpf.Ui.Controls.MessageBox
        {
            Title = "Text Grab",
            Content = message,
            CloseButtonText = "OK",
        }.ShowDialogAsync();

    /// <summary>
    /// Takes the text shown live, but never grabbed, back out of the linked window, as auto-grab is about to add
    /// the same text. If the selection is no longer that text the user has been working there, so it stays.
    /// </summary>
    private void TakeBackMirroredText()
    {
        if (GetLinkedSpreadsheetWindow() is EditTextWindow spreadsheetWindow)
            spreadsheetWindow.RemoveLiveGrabFromSpreadsheet(liveSpreadsheetBlock);
        else if (destinationTextBox is not null
            && !string.IsNullOrEmpty(mirroredDestinationText)
            && destinationTextBox.SelectedText == mirroredDestinationText)
            destinationTextBox.SelectedText = "";

        liveSpreadsheetBlock.Reset();
        mirroredDestinationText = null;
    }

    private void StartTimedRead()
    {
        isTimedReadDue = true;
        lastTimedReadTimestamp = Stopwatch.GetTimestamp();
        ReadScreenAgain();
    }

    /// <summary>Clears the results and lets the redraw timer capture and read the screen, as moving the window does.</summary>
    private void ReadScreenAgain()
    {
        // The freshly drawn word borders become the next baseline instead of triggering another read.
        contentChangeDetector.Reset();
        unsettledChecks = 0;
        ResetGrabFrame();
        reDrawTimer.Stop();
        reDrawTimer.Start();
    }

    /// <summary>A read of the screen completed. Selections and edits don't come through here.</summary>
    private void OnFreshReadCompleted()
    {
        if (!isAutoGrabRunning || IsFreezeMode || !IsLiveScreenFreeze)
            return;

        isAutoGrabPending = AutoGrabMode != GrabFrameAutoGrabMode.Timer || isTimedReadDue;
        isTimedReadDue = false;
    }

    /// <summary>The results are being cleared; a read not grabbed yet has to be made again.</summary>
    private void OnReadDiscarded()
    {
        if (!isAutoGrabPending && !isAutoGrabSkipped)
            return;

        isAutoGrabPending = false;
        isAutoGrabSkipped = false;
        isTimedReadDue = true;
    }

    private async Task AutoGrabFrameTextAsync()
    {
        isAutoGrabPending = false;

        // Running a Grab Template takes a while, and a second one has to wait for it, even one from before a
        // restart: grabs must not overtake each other, and each screen capture disposes the one before, which the
        // other template may still be reading.
        if (isResolvingAutoGrab)
        {
            isAutoGrabSkipped = true;
            return;
        }

        if (IsSearchWithoutMatches)
            return;

        SetAutoGrabWaiting(IsLinkedWindowBehindFrame());
        if (isAutoGrabWaiting)
            return;

        bool isTable = IsGrabbedTextATable;
        int session = autoGrabSession;
        string text = "";
        isResolvingAutoGrab = true;
        try
        {
            text = await ResolveGrabOutputTextAsync(recordTemplateUse: false);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Auto-grab failed: {ex.Message}");
            if (session == autoGrabSession)
            {
                StopAutoGrab();
                await ShowAutoGrabDialogAsync("Auto-grab stopped because the Grab Template could not be run.");
                return;
            }
        }
        finally
        {
            isResolvingAutoGrab = false;
        }

        if (!isAutoGrabRunning || IsFreezeMode || _isCleanedUp)
            return;

        if (session == autoGrabSession
            && autoGrabTracker.GetTextToGrab(AutoGrabMode, text) is string newText)
            AddToLinkedWindow(newText, isTable);

        if (!isAutoGrabSkipped)
            return;

        // "When the image changes" may never read again if the screen stays as it is.
        isAutoGrabSkipped = false;
        _ = AutoGrabFrameTextAsync();
    }

    /// <summary>With something typed in the search box only the matches are grabbed, which here is nothing.</summary>
    private bool IsSearchWithoutMatches =>
        currentSearchMatches.Count == 0
        && (SearchBar.SelectedPattern is not null || TextSearchUtilities.HasSearchText(SearchBar.SearchText));

    /// <summary>
    /// The frame is see-through, so with the linked window behind it auto-grab would read back what it just
    /// wrote, over and over.
    /// </summary>
    private bool IsLinkedWindowBehindFrame()
    {
        if (destinationTextBox is null || GetWindow(destinationTextBox) is not Window linkedWindow)
            return false;

        System.Drawing.Rectangle content = GetContentAreaScreenRect();
        return content.Width > 0
            && content.Height > 0
            && WindowSelectionUtilities.IsWindowVisibleInRegion(
                new WindowInteropHelper(linkedWindow).Handle,
                new Rect(content.X, content.Y, content.Width, content.Height),
                excludedHandle: new WindowInteropHelper(this).Handle);
    }

    private void AddToLinkedWindow(string text, bool isTable)
    {
        heldAutoGrabs.Add((text, isTable));
        AddHeldAutoGrabs();
    }

    private void AddHeldAutoGrabs(bool evenIfActive = false)
    {
        if (heldAutoGrabs.Count == 0 || destinationTextBox is null)
            return;

        EditTextWindow? linkedWindow = GetWindow(destinationTextBox) as EditTextWindow;
        if (!evenIfActive && linkedWindow is { IsActive: true, CanAppendWhileEditing: false })
            return;

        foreach ((string text, bool isTable) in heldAutoGrabs)
        {
            if (linkedWindow?.TryAppendRowsToSpreadsheet(text, isTable: isTable) is true)
                continue;

            // Read as a table, and sized to fit, when the window next switches to spreadsheet mode.
            if (isTable)
                linkedWindow?.RequestSpreadsheetAutoFit();

            AppendOnOwnLines(destinationTextBox, text);
        }

        heldAutoGrabs.Clear();
    }

    /// <summary>
    /// Adds <paramref name="text"/> to the end on lines of its own, leaving the caret and the selection where
    /// they are. A caret waiting on the empty last line stays on the last line, so typing there doesn't land in
    /// front of the text added.
    /// </summary>
    internal static void AppendOnOwnLines(TextBox textBox, string text)
    {
        int selectionStart = textBox.SelectionStart;
        int selectionLength = textBox.SelectionLength;
        string existingText = textBox.Text;
        bool endsWithEmptyLine = existingText.Length == 0 || existingText[^1] is '\n' or '\r';
        bool isCaretOnEmptyLastLine = endsWithEmptyLine && selectionLength == 0 && selectionStart == existingText.Length;
        bool isShowingEnd = textBox.VerticalOffset + textBox.ViewportHeight >= textBox.ExtentHeight - 1;

        textBox.AppendText($"{(endsWithEmptyLine ? "" : Environment.NewLine)}{text.TrimEnd('\r', '\n')}{Environment.NewLine}");

        if (isCaretOnEmptyLastLine)
            textBox.Select(textBox.Text.Length, 0);
        else
            textBox.Select(selectionStart, selectionLength);

        if (isShowingEnd)
            textBox.ScrollToEnd();
    }

    /// <summary>
    /// Picking a mode from a frame's own menu also starts it there: otherwise the menu shows auto-grab as chosen
    /// while text shown live goes on replacing itself in the linked window.
    /// </summary>
    private async void AutoGrabModeMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: string tag })
            return;

        GrabFrameAutoGrabMode mode = ParseAutoGrabMode(tag);
        bool isChanged = mode != AutoGrabMode;
        DefaultSettings.GrabFrameAutoGrabMode = mode.ToString();
        DefaultSettings.Save();
        ShowAutoGrabMode();

        if (mode == GrabFrameAutoGrabMode.GrabButton)
            return;

        // The button is where auto-grab is seen and stopped, so it has to be there.
        if (hiddenBottomBarTools.Remove("AutoGrab"))
        {
            SaveHiddenBottomBarTools();
            LoadHiddenBottomBarTools();
        }

        if (!isAutoGrabRunning)
            await StartAutoGrabAsync();
        else if (isChanged)
            RestartAutoGrab();
    }

    /// <summary>Brings the menu and the button in line with the setting. Without a mode there is nothing to start.</summary>
    private void ShowAutoGrabMode()
    {
        GrabFrameAutoGrabMode mode = AutoGrabMode;
        AutoGrabButtonOnlyMenuItem.IsChecked = mode == GrabFrameAutoGrabMode.GrabButton;
        AutoGrabTimerMenuItem.IsChecked = mode == GrabFrameAutoGrabMode.Timer;
        AutoGrabImageChangedMenuItem.IsChecked = mode == GrabFrameAutoGrabMode.ImageChanged;
        AutoGrabTextChangedMenuItem.IsChecked = mode == GrabFrameAutoGrabMode.TextChanged;
        AutoGrabNewTextMenuItem.IsChecked = mode == GrabFrameAutoGrabMode.NewText;

        int seconds = AutoGrabSeconds;
        AutoGrabTimerMenuItem.Header = seconds == 1 ? "On a timer (every second)" : $"On a timer (every {seconds} seconds)";

        SetToolButtonVisibility(AutoGrabToggleButton, "AutoGrab", mode != GrabFrameAutoGrabMode.GrabButton);

        if (mode == GrabFrameAutoGrabMode.GrabButton)
            StopAutoGrab();
    }
}
