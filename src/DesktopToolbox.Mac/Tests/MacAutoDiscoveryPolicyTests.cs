using System.Net;
using DesktopToolbox.DeskLink;
using NianLink.MacDiscoveryCandidate;

namespace DesktopToolbox.Mac.Tests;

public sealed class MacAutoDiscoveryPolicyTests
{
    [Fact]
    public void SingleNetworkIsSelectedButMultipleNetworksRequireChoice()
    {
        var first = IPAddress.Parse("192.168.50.2");
        var second = IPAddress.Parse("10.2.0.2");
        Assert.Equal(first, MacAutoDiscoveryPolicy.OnlyNetwork([first]));
        Assert.Null(MacAutoDiscoveryPolicy.OnlyNetwork([first, second]));
        Assert.Null(MacAutoDiscoveryPolicy.OnlyNetwork([]));
    }

    [Fact]
    public void StopOrContextChangeInvalidatesTheInFlightStart()
    {
        var policy = new MacAutoDiscoveryPolicy();
        var first = policy.Begin();
        Assert.True(policy.IsCurrent(first));
        policy.StopDiscoveryByUser();
        Assert.False(policy.IsCurrent(first));
        Assert.False(policy.CanDiscover);
        policy.AllowDiscoveryByUser();
        var second = policy.Begin();
        policy.Invalidate();
        Assert.False(policy.IsCurrent(second));
        Assert.True(policy.CanDiscover);
    }

    [Fact]
    public void SavedPairingOnlyAutoConnectsOnceUntilNewPairingOrManualRestart()
    {
        var policy = new MacAutoDiscoveryPolicy();
        Assert.False(policy.TryAutoConnect(false, false));
        Assert.False(policy.TryAutoConnect(true, true));
        Assert.True(policy.TryAutoConnect(true, false));
        Assert.False(policy.TryAutoConnect(true, false));
        policy.StopConnectionByUser();
        policy.PairingCompleted();
        Assert.False(policy.TryAutoConnect(true, false));
        policy.AllowConnectionByUser();
        Assert.False(policy.TryAutoConnect(true, false)); // The user's explicit start is already in progress.
    }

    [Fact]
    public void RemovingPairingResetsStopStateSoNextPairingCanAutoConnect()
    {
        var policy = new MacAutoDiscoveryPolicy();
        policy.StopConnectionByUser();
        var pendingDiscovery = policy.Begin();
        policy.PairingRemoved();
        Assert.False(policy.IsCurrent(pendingDiscovery));
        Assert.True(policy.TryAutoConnect(true, false));
    }

    [Fact]
    public void StoppingPublicDiscoveryDoesNotBlockAnAlreadyApprovedConnection()
    {
        var policy = new MacAutoDiscoveryPolicy();
        policy.StopDiscoveryByUser();
        Assert.False(policy.CanDiscover);
        Assert.True(policy.TryAutoConnect(true, false));
        Assert.False(policy.CanDiscover);
    }

    [Theory]
    [InlineData(PairingRecoveryPhase.Unsent)]
    [InlineData(PairingRecoveryPhase.AwaitingPeer)]
    [InlineData(PairingRecoveryPhase.CommittedAwaitingPeer)]
    [InlineData(PairingRecoveryPhase.AppliedCleanup)]
    [InlineData(PairingRecoveryPhase.AbortedCleanup)]
    [InlineData(PairingRecoveryPhase.CompletedAwaitingHost)]
    public void UnfinishedPairingNeverLooksUnpairedOrStartsDiscovery(PairingRecoveryPhase phase)
    {
        var availability = MacAutoDiscoveryPolicy.ClassifyPairing(phase, false);
        Assert.Equal(MacAutoPairingState.RecoveryRequired, availability);
        Assert.False(MacAutoDiscoveryPolicy.ShouldDiscover(availability));
    }

    [Fact]
    public void FreshInstallCanDiscoverButDamagedEvidenceCannot()
    {
        Assert.True(MacAutoDiscoveryPolicy.ShouldDiscover(MacAutoDiscoveryPolicy.ClassifyPairing(PairingRecoveryPhase.None, false)));
        Assert.False(MacAutoDiscoveryPolicy.ShouldDiscover(MacAutoDiscoveryPolicy.ClassifyPairing(PairingRecoveryPhase.EvidenceProblem, false)));
        Assert.False(MacAutoDiscoveryPolicy.ShouldDiscover(MacAutoPairingState.EvidenceProblem));
    }
}
