using NianLink.MultiDevice;

public sealed class DevicePackagePresentationTests
{
    [Fact]
    public void OlderMacPackageRemainsClearlyLabeledWhenCurrentPackageMissing()
    {
        var state = DevicePackagePresentation.Describe(windows: false, mac: false, legacyMacAvailable: true);
        Assert.True(state.ShowLegacyMac);
        Assert.Contains("旧版", state.LegacyMacLabel);
        Assert.Contains("旧版", state.LegacyMacStatus);
        Assert.Contains("尚未附带", state.Status);
    }

    [Fact]
    public void VerifiedCurrentMacPackageReplacesTheOlderEntry()
    {
        var state = DevicePackagePresentation.Describe(windows: true, mac: true, legacyMacAvailable: true);
        Assert.False(state.ShowLegacyMac);
        Assert.Contains("Mac", state.Status);
        Assert.DoesNotContain("尚未附带", state.Status);
    }

    [Fact]
    public void MissingPackagesDoNotCreateAnEnabledLegacyExport()
    {
        var state = DevicePackagePresentation.Describe(windows: false, mac: false, legacyMacAvailable: false);
        Assert.True(state.ShowLegacyMac);
        Assert.Null(state.LegacyMacStatus);
    }
}
