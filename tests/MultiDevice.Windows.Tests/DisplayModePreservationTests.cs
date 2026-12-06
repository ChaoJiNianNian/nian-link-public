using DesktopToolbox.DeskLink.Collaboration;
using DesktopToolbox.DeskLink.Coordination;
using NianLink.MultiDevice;

namespace MultiDevice.Windows.Tests;

public sealed class DisplayModePreservationTests
{
    [Fact]
    public void UpdatingOnePeerPreservesOtherPeersAndTheirPreferences()
    {
        var old = new Dictionary<string, MultiPeerMonitorSettings> { ["B"] = new("screen", 17, 15), ["C"] = new("screen", 17, 18) };
        var edited = new Dictionary<string, MultiPeerMonitorSettings?> { ["B"] = new("screen", 17, 16) };
        var result = MultiPeerMonitorGroup.MergeSubset("A", old, edited);
        Assert.Equal(16u, result["B"].PeerInput);
        Assert.Equal(old["C"], result["C"]);
        var removed = MultiPeerMonitorGroup.MergeSubset("A", old, new Dictionary<string, MultiPeerMonitorSettings?> { ["B"] = null });
        Assert.False(removed.ContainsKey("B"));
        Assert.Equal(old["C"], removed["C"]);
    }

    [Fact]
    public void ConflictingEditedMappingIsRejectedRatherThanChangingUneditedPeer()
    {
        var old = new Dictionary<string, MultiPeerMonitorSettings> { ["C"] = new("screen", 17, 18) };
        Assert.Throws<ArgumentException>(() => MultiPeerMonitorGroup.MergeSubset("A", old,
            new Dictionary<string, MultiPeerMonitorSettings?> { ["B"] = new("screen", 17, 18) }));
        Assert.Equal(18u, old["C"].PeerInput);
    }

    [Fact]
    public void DisabledDraftKeepsUneditedPeerAndRejectsHostRewire()
    {
        var prior = new MultiScreenDefinition("screen", false, [new("A", "a", 17), new("B", "b", 15), new("C", "c", 18)]);
        var updated = new MultiScreenDefinition("screen", false, [new("A", "a", 17), new("B", null, 16)]);
        var merged = MultiDeviceDisplayTopologyDraft.MergeUnedited(prior, updated, "A", ["B"]);
        Assert.Contains(merged.Attachments, x => x.DeviceName == "C" && x.LocalMonitorId == "c" && x.Input == 18);
        Assert.Contains(merged.Attachments, x => x.DeviceName == "B" && x.LocalMonitorId is null && x.Input == 16);
        var hostChanged = updated with { Attachments = [new("A", "a", 19), new("B", null, 16)] };
        Assert.Throws<InvalidOperationException>(() => MultiDeviceDisplayTopologyDraft.MergeUnedited(prior, hostChanged, "A", ["B"]));
    }
}
