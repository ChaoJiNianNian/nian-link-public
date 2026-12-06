using NianLink.MultiDevice;

namespace MultiDevice.Windows.Tests;

public sealed class DisplayModePolicyTests
{
    [Theory]
    [InlineData(false, false, false, false)]
    [InlineData(false, true, false, false)]
    [InlineData(true, false, true, false)]
    [InlineData(true, true, true, true)]
    public void SharedScreenControlsRequireConnectionAndExplicitChoice(bool connected, bool shared, bool showChoice, bool showShared)
    {
        var state = DisplayModePolicy.For(connected, shared);
        Assert.Equal(showChoice, state.ShowModeChoice);
        Assert.Equal(showShared, state.ShowSharedScreenControls);
    }

    [Fact]
    public void FailureToReadInterfacesSuggestsSeparateScreens()
    {
        Assert.Contains("各自显示器", DisplayModePolicy.NoInputsMessage);
    }

    [Fact]
    public void ObservationCannotConfirmAfterMonitorSelectionChangesOrReturns()
    {
        Assert.True(DisplayModePolicy.ObservationSelectionMatches("monitor-a", "monitor-a", 8, 8));
        Assert.False(DisplayModePolicy.ObservationSelectionMatches("monitor-b", "monitor-a", 8, 8));
        Assert.False(DisplayModePolicy.ObservationSelectionMatches("monitor-a", "monitor-a", 10, 8));
        Assert.False(DisplayModePolicy.ObservationSelectionMatches(null, "monitor-a", 8, 8));
    }

    [Fact]
    public void RecoveryRequiresOneIdentifiableScreenEvenWhenOnlyOneCommandRemains()
    {
        Assert.Null(DisplayModePolicy.RecoveryScreenLabel("screen-a", []));
        Assert.Null(DisplayModePolicy.RecoveryScreenLabel("screen-a", [("screen-b", "外接屏")]));
        Assert.Null(DisplayModePolicy.RecoveryScreenLabel("screen-a", [("screen-a", "外接屏"), ("screen-a", "外接屏")]));
        Assert.Null(DisplayModePolicy.RecoveryScreenLabel("screen-a", [("screen-a", "外接屏"), ("screen-b", "外接屏")]));
        Assert.Null(DisplayModePolicy.RecoveryScreenLabel("screen-a", [("screen-a", " ")]));
        Assert.Equal("外接屏 A", DisplayModePolicy.RecoveryScreenLabel("screen-a", [("screen-a", "外接屏 A"), ("screen-b", "外接屏 B")]));
    }

    [Fact]
    public void EachDeviceKeepsItsOwnModeWithinTheSameHostSession()
    {
        var choices = new DisplayModeSelections();
        var host = new object();
        choices.SetHost(host);
        choices.Set("B", "fingerprint-b", true);
        choices.Set("C", "fingerprint-c", false);
        Assert.True(choices.IsShared("B", "fingerprint-b"));
        Assert.False(choices.IsShared("C", "fingerprint-c"));
        Assert.False(choices.IsShared("B", "different-fingerprint"));
        choices.SetHost(host);
        Assert.True(choices.IsShared("B", "fingerprint-b"));
    }

    [Fact]
    public void RePairOrNewHostDoesNotInheritAnOldMode()
    {
        var choices = new DisplayModeSelections();
        choices.SetHost(new object());
        choices.Set("B", "fingerprint-b", true);
        choices.Set("C", "fingerprint-c", true);
        choices.Forget("B");
        Assert.False(choices.IsShared("B", "fingerprint-b"));
        Assert.True(choices.IsShared("C", "fingerprint-c"));
        choices.SetHost(new object());
        Assert.False(choices.IsShared("C", "fingerprint-c"));
    }

    [Fact]
    public void OnlyConnectedExplicitlySharedDevicesAreShown()
    {
        var choices = new DisplayModeSelections();
        choices.SetHost(new object());
        choices.Set("B", "b", true);
        choices.Set("C", "c", false);
        choices.Set("D", "d", true);
        var visible = choices.SharedConnectedNames([("B", "b", true), ("C", "c", true), ("D", "d", false)]);
        Assert.Equal(new[] { "B" }, visible);
    }

    [Fact]
    public void OnlyAnExplicitSeparateChoiceForTheSameIdentityRemovesSavedWiring()
    {
        var choices = new DisplayModeSelections();
        choices.SetHost(new object());
        choices.Set("B", "b", true);
        choices.Set("C", "c", false);
        Assert.False(choices.IsExplicitlySeparate("B", "b")); // Also when B is temporarily offline.
        Assert.True(choices.IsExplicitlySeparate("C", "c"));
        Assert.False(choices.IsExplicitlySeparate("C", "new-identity"));
        Assert.False(choices.IsExplicitlySeparate("D", "d"));
    }

    [Fact]
    public void SharedModeSnapshotCannotReviveAfterChangingAwayAndBack()
    {
        var choices = new DisplayModeSelections();
        choices.SetHost(new object());
        choices.Set("B", "b", true);
        var original = choices.CaptureSharedMode("B", "b");
        var revision = original();
        choices.Set("B", "b", false);
        choices.Set("B", "b", true);
        Assert.NotEqual(revision, original());
        Assert.Equal(0, choices.CaptureSharedMode("B", "b")());
    }

    [Fact]
    public void SnapshotIsPerDeviceAndEndsOnRePairOrHostChange()
    {
        var choices = new DisplayModeSelections();
        choices.SetHost(new object());
        choices.Set("B", "b", true);
        choices.Set("C", "c", true);
        var b = choices.CaptureSharedMode("B", "b");
        var c = choices.CaptureSharedMode("C", "c");
        var br = b(); var cr = c();
        choices.Set("C", "c", false);
        Assert.Equal(br, b());
        Assert.NotEqual(cr, c());
        choices.Forget("B");
        Assert.NotEqual(br, b());
        choices.Set("B", "new", true);
        var next = choices.CaptureSharedMode("B", "new");
        var nextRevision = next();
        choices.SetHost(new object());
        Assert.NotEqual(nextRevision, next());
        Assert.Throws<InvalidOperationException>(() => choices.CaptureSharedMode("B", "new"));
    }
}
