using System.Configuration;
using System.Reflection;
using System.Windows;
using Text_Grab;
using Text_Grab.Properties;
using Text_Grab.Views;

namespace Tests;

public class GrabFrameFreezeBehaviorTests
{
    [Theory]
    [InlineData("Never", GrabFrameFreezeBehavior.Never)]
    [InlineData("FocusLost", GrabFrameFreezeBehavior.FocusLost)]
    [InlineData("FrameLoaded", GrabFrameFreezeBehavior.FrameLoaded)]
    [InlineData("", GrabFrameFreezeBehavior.FocusLost)]
    [InlineData(null, GrabFrameFreezeBehavior.FocusLost)]
    [InlineData("SomethingNewer", GrabFrameFreezeBehavior.FocusLost)]
    [InlineData("42", GrabFrameFreezeBehavior.FocusLost)]
    public void ParseFreezeBehavior_FallsBackToFocusLost(string? value, GrabFrameFreezeBehavior expected)
        => Assert.Equal(expected, GrabFrame.ParseFreezeBehavior(value));

    [Theory]
    [InlineData(nameof(Settings.GrabFrameFreezeBehavior), "FocusLost")]
    [InlineData(nameof(Settings.GrabFrameUnfreezeOnMove), "False")]
    public void Defaults_KeepTheExistingBehavior(string settingName, string expected)
    {
        PropertyInfo property = typeof(Settings).GetProperty(settingName)!;

        Assert.Equal(expected, property.GetCustomAttribute<DefaultSettingValueAttribute>()!.Value);
    }

    [Theory]
    [InlineData(GrabFrameFreezeBehavior.FocusLost, true, false, true)]
    [InlineData(GrabFrameFreezeBehavior.FocusLost, false, false, false)]
    [InlineData(GrabFrameFreezeBehavior.FocusLost, true, true, false)]
    [InlineData(GrabFrameFreezeBehavior.Never, true, false, false)]
    [InlineData(GrabFrameFreezeBehavior.FrameLoaded, true, false, false)]
    public void ShouldFreezeOnFocusLost_OnlyInFocusLostMode(
        GrabFrameFreezeBehavior behavior, bool isAutoOcr, bool isFrozen, bool expected)
        => Assert.Equal(expected, GrabFrame.ShouldFreezeOnFocusLost(behavior, isAutoOcr, isFrozen));

    [Theory]
    [InlineData(GrabFrameFreezeBehavior.FrameLoaded, false, false, true)]
    [InlineData(GrabFrameFreezeBehavior.FrameLoaded, true, false, false)]
    [InlineData(GrabFrameFreezeBehavior.FrameLoaded, false, true, false)]
    [InlineData(GrabFrameFreezeBehavior.Never, false, false, false)]
    [InlineData(GrabFrameFreezeBehavior.FocusLost, false, false, false)]
    public void ShouldFreezeOnFirstCapture_OnlyOnceInFrameLoadedMode(
        GrabFrameFreezeBehavior behavior, bool hasCompletedFirstCapture, bool isFrozen, bool expected)
        => Assert.Equal(expected, GrabFrame.ShouldFreezeOnFirstCapture(behavior, hasCompletedFirstCapture, isFrozen));

    [Theory]
    [InlineData(GrabFrameFreezeBehavior.Never, false, false)]
    [InlineData(GrabFrameFreezeBehavior.FocusLost, false, true)]
    [InlineData(GrabFrameFreezeBehavior.FrameLoaded, false, true)]
    [InlineData(GrabFrameFreezeBehavior.FocusLost, true, false)]
    public void ShouldFreezeOnManualOcr_ExceptInNeverMode(
        GrabFrameFreezeBehavior behavior, bool isAutoOcr, bool expected)
        => Assert.Equal(expected, GrabFrame.ShouldFreezeOnManualOcr(behavior, isAutoOcr));

    [Theory]
    [InlineData(true, true, true, false, "Unfreeze")]
    [InlineData(true, true, true, true, "KeepFrozenForEdits")]
    [InlineData(false, true, true, false, "None")]
    [InlineData(false, true, true, true, "None")]
    [InlineData(true, false, true, false, "None")]
    [InlineData(true, true, false, false, "None")]
    [InlineData(true, true, false, true, "None")]
    public void GetFrozenMoveAction_UnfreezesOnlyUneditedScreenFreezes(
        bool isEnabled, bool isFrozen, bool isLiveScreenFreeze, bool hasEdits, string expected)
        => Assert.Equal(expected, GrabFrame.GetFrozenMoveAction(isEnabled, isFrozen, isLiveScreenFreeze, hasEdits).ToString());

    [Theory]
    [InlineData(0, 0, false)]
    [InlineData(3, -3, false)]
    [InlineData(4, 0, true)]
    [InlineData(0, -4, true)]
    public void HasMovedEnoughToUnfreeze_IgnoresJitter(double x, double y, bool expected)
        => Assert.Equal(expected, GrabFrame.HasMovedEnoughToUnfreeze(new Point(100, 100), new Point(100 + x, 100 + y)));
}
