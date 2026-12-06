using DesktopToolbox.Windows.DeskSwitch;
using DesktopToolbox.DeskLink.Coordination;
using NianLink.MultiDevice;

public sealed class MultiDeviceDisplayTopologyDraftTests
{
    private static readonly DisplayMonitorInfo Monitor = new("local-id", "共享屏", 15,
        [new(15, "DP"), new(16, "HDMI"), new(17, "HDMI 2")], true, "");

    [Theory]
    [InlineData("unchanged", "one-id", "two-id")]
    [InlineData("peer-input", null, "two-id")]
    [InlineData("host-input", null, null)]
    public void EditingDraftPreservesOnlyBindingsWhoseConnectionsHaveNotChanged(string scenario, string? oneId, string? twoId)
    {
        var prior = new MultiScreenDefinition("shared", false, [new("host", "local-id", 15), new("one", "one-id", 16), new("two", "two-id", 17)]);
        var revised = new MultiScreenDefinition("shared", false, [new("host", "local-id", scenario == "host-input" ? 19u : 15u),
            new("one", null, scenario == "peer-input" ? 18u : 16u), new("two", null, 17)]);
        var result = MultiDeviceDisplayTopologyDraft.PreserveUnchangedBindings(prior, revised, "host");
        Assert.False(result.AutoSwitchEnabled);
        Assert.Equal(oneId, Assert.Single(result.Attachments, item => item.DeviceName == "one").LocalMonitorId);
        Assert.Equal(twoId, Assert.Single(result.Attachments, item => item.DeviceName == "two").LocalMonitorId);
    }

    [Fact]
    public void ConfirmedSelectionStoresOnlyKnownLocalIdentityAndNeverEnablesSwitching()
    {
        var result = MultiDeviceDisplayTopologyDraft.Create(Monitor, "host", ["mac", "laptop"],
            new Dictionary<string, uint> { ["host"] = 15, ["mac"] = 16 }, true);
        Assert.False(result.AutoSwitchEnabled);
        Assert.False(result.IsBuiltIn);
        Assert.Equal("local-id", Assert.Single(result.Attachments, item => item.DeviceName == "host").LocalMonitorId);
        Assert.Null(Assert.Single(result.Attachments, item => item.DeviceName == "mac").LocalMonitorId);
        Assert.DoesNotContain(result.Attachments, item => item.DeviceName == "laptop");
        Assert.Equal(result.ScreenId, MultiDeviceDisplayTopologyDraft.Create(Monitor, "host", ["mac"],
            new Dictionary<string, uint> { ["host"] = 15, ["mac"] = 16 }, true).ScreenId);
    }

    [Fact]
    public void RejectsUnconfirmedOrInvalidMappings()
    {
        var inputs = new Dictionary<string, uint> { ["host"] = 15, ["mac"] = 16 };
        Assert.Throws<InvalidOperationException>(() => MultiDeviceDisplayTopologyDraft.Create(Monitor, "host", ["mac"], inputs, false));
        Assert.Throws<InvalidOperationException>(() => MultiDeviceDisplayTopologyDraft.Create(Monitor, "host", ["mac"],
            new Dictionary<string, uint> { ["host"] = 15, ["mac"] = 15 }, true));
        Assert.Throws<InvalidOperationException>(() => MultiDeviceDisplayTopologyDraft.Create(Monitor, "host", ["mac"],
            new Dictionary<string, uint> { ["host"] = 15, ["unknown"] = 16 }, true));
    }

    [Fact]
    public void ManualMappingDoesNotDependOnReadbackAndCannotEnableSwitching()
    {
        var unreadable = new DisplayMonitorInfo("portable-id", "便携屏", null, [], false, "读取失败");
        var inputs = new Dictionary<string, uint> { ["host"] = 27, ["mac"] = 28 };
        var result = MultiDeviceDisplayTopologyDraft.CreateManual(unreadable, "host", ["mac"], inputs, true);
        Assert.False(result.AutoSwitchEnabled);
        Assert.Equal(27u, Assert.Single(result.Attachments, item => item.DeviceName == "host").Input);
        Assert.Equal(28u, Assert.Single(result.Attachments, item => item.DeviceName == "mac").Input);
        Assert.Null(Assert.Single(result.Attachments, item => item.DeviceName == "mac").LocalMonitorId);
        Assert.Throws<InvalidOperationException>(() => MultiDeviceDisplayTopologyDraft.CreateManual(unreadable, "host", ["mac"], inputs, false));
    }

    [Fact]
    public void ManualMappingRejectsUnknownDevicesDuplicateOrInvalidCodes()
    {
        var monitor = new DisplayMonitorInfo("id", "screen", null, [], false, "");
        foreach (var inputs in new[] {
            new Dictionary<string, uint> { ["host"] = 27, ["mac"] = 27 },
            new Dictionary<string, uint> { ["host"] = 0, ["mac"] = 28 },
            new Dictionary<string, uint> { ["host"] = 256, ["mac"] = 28 },
            new Dictionary<string, uint> { ["host"] = 27, ["unknown"] = 28 },
            new Dictionary<string, uint> { ["host"] = 27 }
        }) Assert.Throws<InvalidOperationException>(() => MultiDeviceDisplayTopologyDraft.CreateManual(monitor, "host", ["mac"], inputs, true));
    }

    [Fact]
    public void ManualInputAcceptsOnlyByteSizedDecimalOrExplicitHexadecimal()
    {
        Assert.Equal(27u, MultiDeviceDisplayTopologyDraft.ParseManualInput("27"));
        Assert.Equal(27u, MultiDeviceDisplayTopologyDraft.ParseManualInput(" 0x1B "));
        foreach (var text in new[] { "", "0", "256", "0x100", "-1", "1b", "0x", "+1" })
            Assert.Throws<InvalidOperationException>(() => MultiDeviceDisplayTopologyDraft.ParseManualInput(text));
    }
}
