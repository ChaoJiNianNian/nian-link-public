using System.Net;
using NianLink.MultiDevice;

namespace MultiDevice.Windows.Tests;

public sealed class PeerDiscoveryNetworkPolicyTests
{
    private static readonly IPAddress A = IPAddress.Parse("192.168.3.10");
    private static readonly IPAddress B = IPAddress.Parse("192.168.8.10");

    [Fact]
    public void SelectsOnlyUnambiguousNetworkAutomatically()
    {
        Assert.Equal(A, PeerDiscoveryNetworkPolicy.Select(null, [A]));
        Assert.Null(PeerDiscoveryNetworkPolicy.Select(null, []));
        Assert.Null(PeerDiscoveryNetworkPolicy.Select(null, [A, B]));
    }

    [Fact]
    public void RetainsAStillEligibleExplicitSelection()
    {
        Assert.Equal(B, PeerDiscoveryNetworkPolicy.Select(B, [A, B]));
        Assert.Null(PeerDiscoveryNetworkPolicy.Select(B, [A]));
    }

    [Fact]
    public async Task PendingResponderIsRejectedAfterPageLeaveAndQuickReturnOrMinimize()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        long visit = 1;
        var captured = visit;
        var pending = Task.Run(async () => { await release.Task; return PeerDiscoveryNetworkPolicy.CanContinue(captured, Volatile.Read(ref visit), true, false, false, true, false); });
        Interlocked.Increment(ref visit); // leave, then come straight back
        release.SetResult();
        Assert.False(await pending);
        Assert.False(PeerDiscoveryNetworkPolicy.CanContinue(visit, visit, true, true, false, true, false));
        Assert.False(PeerDiscoveryNetworkPolicy.CanContinue(visit, visit, true, false, true, true, false));
        Assert.False(PeerDiscoveryNetworkPolicy.CanContinue(visit, visit, true, false, false, false, false));
        Assert.False(PeerDiscoveryNetworkPolicy.CanContinue(visit, visit, true, false, false, true, true));
        Assert.True(PeerDiscoveryNetworkPolicy.CanContinue(visit, visit, true, false, false, true, false));
    }
}
