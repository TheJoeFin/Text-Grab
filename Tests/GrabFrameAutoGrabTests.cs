using System.Configuration;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using Text_Grab;
using Text_Grab.Models;
using Text_Grab.Properties;
using Text_Grab.Utilities;
using Text_Grab.Views;

namespace Tests;

public class GrabFrameAutoGrabTests
{
    [Theory]
    [InlineData("GrabButton", GrabFrameAutoGrabMode.GrabButton)]
    [InlineData("Timer", GrabFrameAutoGrabMode.Timer)]
    [InlineData("ImageChanged", GrabFrameAutoGrabMode.ImageChanged)]
    [InlineData("TextChanged", GrabFrameAutoGrabMode.TextChanged)]
    [InlineData("NewText", GrabFrameAutoGrabMode.NewText)]
    [InlineData("", GrabFrameAutoGrabMode.GrabButton)]
    [InlineData(null, GrabFrameAutoGrabMode.GrabButton)]
    [InlineData("SomethingNewer", GrabFrameAutoGrabMode.GrabButton)]
    [InlineData("42", GrabFrameAutoGrabMode.GrabButton)]
    public void ParseAutoGrabMode_FallsBackToTheGrabButton(string? value, GrabFrameAutoGrabMode expected)
        => Assert.Equal(expected, GrabFrame.ParseAutoGrabMode(value));

    [Theory]
    [InlineData(nameof(Settings.GrabFrameAutoGrabMode), "GrabButton")]
    [InlineData(nameof(Settings.GrabFrameAutoGrabSeconds), "5")]
    public void Defaults_KeepTheExistingBehavior(string settingName, string expected)
    {
        PropertyInfo property = typeof(Settings).GetProperty(settingName)!;

        Assert.Equal(expected, property.GetCustomAttribute<DefaultSettingValueAttribute>()!.Value);
    }

    [Theory]
    [InlineData(GrabFrameAutoGrabMode.Timer, 4.4, 5, false)]
    [InlineData(GrabFrameAutoGrabMode.Timer, 4.98, 5, true)]
    [InlineData(GrabFrameAutoGrabMode.Timer, 0.98, 1, true)]
    [InlineData(GrabFrameAutoGrabMode.Timer, 0.2, 0, false)]
    [InlineData(GrabFrameAutoGrabMode.NewText, 4.4, 1, false)]
    [InlineData(GrabFrameAutoGrabMode.NewText, 4.98, 60, true)]
    [InlineData(GrabFrameAutoGrabMode.TextChanged, 4.98, 60, true)]
    [InlineData(GrabFrameAutoGrabMode.ImageChanged, 100, 5, false)]
    [InlineData(GrabFrameAutoGrabMode.GrabButton, 100, 5, false)]
    public void IsTimedReadDue_AtTheUsersIntervalOrTheTextModesOwn(
        GrabFrameAutoGrabMode mode, double secondsSinceLastRead, int interval, bool expected)
        => Assert.Equal(expected, GrabFrame.IsTimedReadDue(mode, TimeSpan.FromSeconds(secondsSinceLastRead), interval));

    [Theory]
    [InlineData(true, GrabFrameAutoGrabMode.NewText, 3, true)]
    [InlineData(true, GrabFrameAutoGrabMode.TextChanged, 3, true)]
    [InlineData(true, GrabFrameAutoGrabMode.NewText, 2, false)]
    [InlineData(true, GrabFrameAutoGrabMode.ImageChanged, 9, false)]
    [InlineData(false, GrabFrameAutoGrabMode.NewText, 9, false)]
    public void ShouldReadUnsettledScreen_OnlyInTheTextModes(
        bool isRunning, GrabFrameAutoGrabMode mode, int unsettledChecks, bool expected)
        => Assert.Equal(expected, GrabFrame.ShouldReadUnsettledScreen(isRunning, mode, unsettledChecks));

    [Theory]
    [InlineData(GrabFrameFreezeBehavior.FocusLost, true, GrabFrameFreezeBehavior.Never)]
    [InlineData(GrabFrameFreezeBehavior.FrameLoaded, true, GrabFrameFreezeBehavior.Never)]
    [InlineData(GrabFrameFreezeBehavior.FocusLost, false, GrabFrameFreezeBehavior.FocusLost)]
    public void FreezeSetting_IsSetAsideWhileRunning(
        GrabFrameFreezeBehavior behavior, bool isRunning, GrabFrameFreezeBehavior expected)
        => Assert.Equal(expected, GrabFrame.GetEffectiveFreezeBehavior(behavior, isRunning));

    [Theory]
    [InlineData(GrabFrameWordGroupingMode.Paragraph, true, GrabFrameAutoGrabMode.NewText, GrabFrameWordGroupingMode.Line)]
    [InlineData(GrabFrameWordGroupingMode.Window, true, GrabFrameAutoGrabMode.NewText, GrabFrameWordGroupingMode.Line)]
    [InlineData(GrabFrameWordGroupingMode.Word, true, GrabFrameAutoGrabMode.NewText, GrabFrameWordGroupingMode.Word)]
    [InlineData(GrabFrameWordGroupingMode.Paragraph, true, GrabFrameAutoGrabMode.TextChanged, GrabFrameWordGroupingMode.Paragraph)]
    [InlineData(GrabFrameWordGroupingMode.Paragraph, false, GrabFrameAutoGrabMode.NewText, GrabFrameWordGroupingMode.Paragraph)]
    public void WordGrouping_IsByLineOnlyWhileLookingForNewText(
        GrabFrameWordGroupingMode grouping, bool isRunning, GrabFrameAutoGrabMode mode, GrabFrameWordGroupingMode expected)
        => Assert.Equal(expected, GrabFrame.GetEffectiveWordGrouping(grouping, isRunning, mode));

    [WpfTheory]
    [InlineData("", 0, 0, "new\r\n", 5, 0)]                               // empty: the caret stays at the end
    [InlineData("notes\r\n", 7, 0, "notes\r\nnew\r\n", 12, 0)]            // waiting on the empty last line
    [InlineData("typing", 6, 0, "typing\r\nnew\r\n", 6, 0)]               // in the middle of the last line
    [InlineData("one two\r\n", 4, 3, "one two\r\nnew\r\n", 4, 3)]         // a selection
    [InlineData("one\r\n", 0, 5, "one\r\nnew\r\n", 0, 5)]                 // everything selected
    public void AppendOnOwnLines_LeavesTheCaretAndSelectionAlone(
        string text, int start, int length, string expectedText, int expectedStart, int expectedLength)
    {
        TextBox textBox = new() { AcceptsReturn = true, Text = text };
        textBox.Select(start, length);

        GrabFrame.AppendOnOwnLines(textBox, "new\r\n");

        Assert.Equal(expectedText, textBox.Text);
        Assert.Equal((expectedStart, expectedLength), (textBox.SelectionStart, textBox.SelectionLength));
    }

    [Fact]
    public void IsAnyPartUncovered_LooksAtWhatTheWindowsOnTopHideTogether()
    {
        Rect area = new(100, 100, 400, 200);

        Assert.True(WindowSelectionUtilities.IsAnyPartUncovered(area, []));
        Assert.True(WindowSelectionUtilities.IsAnyPartUncovered(area, [new Rect(0, 0, 300, 500)]));
        Assert.False(WindowSelectionUtilities.IsAnyPartUncovered(area, [new Rect(0, 0, 300, 500), new Rect(290, 0, 500, 500)]));
        Assert.False(WindowSelectionUtilities.IsAnyPartUncovered(area, [new Rect(0, 0, 1000, 1000)]));
    }

    [Theory]
    [InlineData(false, true, false, "Start")]
    [InlineData(true, false, false, "running")]
    [InlineData(true, true, true, "frozen")]
    [InlineData(true, false, true, "behind this frame")]
    public void GetAutoGrabToolTip_SaysWhyNothingIsGrabbed(bool isRunning, bool isFrozen, bool isWaiting, string expected)
        => Assert.Contains(expected, GrabFrame.GetAutoGrabToolTip(isRunning, isFrozen, isWaiting));
}
