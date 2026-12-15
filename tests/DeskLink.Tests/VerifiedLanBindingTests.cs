using System.Net;
using System.Net.NetworkInformation;
using DesktopToolbox.DeskLink;

namespace DeskLink.Tests;

public sealed class VerifiedLanBindingTests
{
    [Fact]
    public void ReapprovalRejectsSyntheticOrAmbiguousNetworksAndReplacedAdapters()
    {
        var address = IPAddress.Parse("192.168.40.20");
        var adapter = new LanInterfaceSnapshot("wifi", "wireless", NetworkInterfaceType.Wireless80211,
            OperationalStatus.Up, [address], "original");
        var old = VerifiedLanBinding.FromSnapshots(address, true, [adapter]);
        Assert.Throws<InvalidOperationException>(() => old.ReapproveCurrentNetwork(true));
        Assert.Throws<InvalidOperationException>(() => old.ReapproveCurrentNetwork(false));
        Assert.True(old.MatchesDisplaySnapshot([adapter]));
        Assert.False(old.MatchesDisplaySnapshot([adapter with { Id = "other" }]));
        Assert.False(old.MatchesDisplaySnapshot([adapter, adapter with { Id = "other" }]));
        Assert.False(old.MatchesDisplaySnapshot([adapter with { Addresses = [IPAddress.Parse("192.168.40.21")] }]));
    }

    [Fact]
    public async Task DisplayProbeCannotReturnStaleSuccessAfterConcurrentRevocation()
    {
        var address = IPAddress.Parse("192.168.40.20");
        var wifi = new LanInterfaceSnapshot("wifi", "wireless", NetworkInterfaceType.Wireless80211, OperationalStatus.Up, [address], "original-id");
        var approved = VerifiedLanBinding.FromSnapshots(address, true, [wifi]);
        var captured = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var earlier = Task.Run(() => approved.EvaluateDisplaySnapshot(() =>
        {
            captured.TrySetResult();
            release.Task.Wait(TimeSpan.FromSeconds(3));
            return [wifi];
        }));
        await captured.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.False(approved.EvaluateDisplaySnapshot(() => [wifi with { Id = "replacement-id" }]));
        release.TrySetResult();
        Assert.False(await earlier.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.False(approved.EvaluateDisplaySnapshot(() => [wifi]));
    }
    [Fact]
    public void DisplayCandidateRejectsReplacedAdapterAndDuplicateAddress()
    {
        var address = IPAddress.Parse("192.168.40.20");
        var wifi = new LanInterfaceSnapshot("wifi", "wireless", NetworkInterfaceType.Wireless80211, OperationalStatus.Up, [address], "original-id");
        var approved = VerifiedLanBinding.FromSnapshots(address, true, [wifi]);
        Assert.True(approved.MatchesDisplaySnapshot([wifi]));
        Assert.False(approved.MatchesDisplaySnapshot([wifi with { Id = "replaced-id" }]));
        Assert.False(approved.MatchesDisplaySnapshot([wifi, wifi with { Name = "duplicate", Id = "other-id" }]));
        Assert.False(approved.MatchesDisplaySnapshot([wifi with { Status = OperationalStatus.Down }]));
        var withoutId = VerifiedLanBinding.FromSnapshots(address, true, [wifi with { Id = null }]);
        Assert.False(withoutId.MatchesDisplaySnapshot([wifi]));
    }
    [Fact]
    public void OnlyExplicitlyApprovedActivePhysicalPrivateIpv4IsAccepted()
    {
        var address = IPAddress.Parse("192.168.40.20");
        var good = new LanInterfaceSnapshot("wifi", "wireless", NetworkInterfaceType.Wireless80211, OperationalStatus.Up, [address]);
        Assert.Equal(address, VerifiedLanBinding.FromSnapshots(address, true, [good]).Address);
        Assert.Throws<InvalidOperationException>(() => VerifiedLanBinding.FromSnapshots(address, false, [good]));
        Assert.Throws<InvalidOperationException>(() => VerifiedLanBinding.FromSnapshots(address, true, [good with { Status = OperationalStatus.Down }]));
        Assert.Throws<InvalidOperationException>(() => VerifiedLanBinding.FromSnapshots(address, true, [good with { Description = "WireGuard VPN" }]));
        Assert.Throws<InvalidOperationException>(() => VerifiedLanBinding.FromSnapshots(IPAddress.Any, true, [good]));
        Assert.Throws<InvalidOperationException>(() => VerifiedLanBinding.FromSnapshots(IPAddress.Parse("8.8.8.8"), true, [good]));
    }
}
