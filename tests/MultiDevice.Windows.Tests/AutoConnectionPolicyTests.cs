using System.Net.Sockets;
using NianLink.MultiDevice;

namespace MultiDevice.Windows.Tests;

public sealed class AutoConnectionPolicyTests
{
    [Fact]
    public void OnlyPackagedPeerMayRetryInBackgroundWithoutAnUnresolvedHandoff()
    {
        Assert.True(AutoConnectionPolicy.MayConnectSaved(AutomaticPackageRole.Peer, true, false, false));
        Assert.False(AutoConnectionPolicy.MayConnectSaved(AutomaticPackageRole.Peer, true, false, true));
        Assert.False(AutoConnectionPolicy.MayConnectSaved(AutomaticPackageRole.Host, false, true, false));
        Assert.False(AutoConnectionPolicy.MayConnectSaved(AutomaticPackageRole.Unknown, true, false, false));
    }

    private static readonly string Digest = new('A', 64);

    [Fact]
    public void OnlyCompleteRecognizedPackageMetadataSelectsAnAutomaticRole()
    {
        Assert.Equal(AutomaticPackageRole.Host, AutoConnectionPolicy.Role(Digest, "Host"));
        Assert.Equal(AutomaticPackageRole.Peer, AutoConnectionPolicy.Role(Digest, "Peer"));
        Assert.Equal(AutomaticPackageRole.Unknown, AutoConnectionPolicy.Role(null, "Peer"));
        Assert.Equal(AutomaticPackageRole.Unknown, AutoConnectionPolicy.Role(Digest, null));
        Assert.Equal(AutomaticPackageRole.Unknown, AutoConnectionPolicy.Role(Digest, "Other"));
    }

    [Fact]
    public void AutomaticHostRequiresExactlyOneNetworkAndExistingSettledTrust()
    {
        Assert.True(AutoConnectionPolicy.CanPrepareHost(isHost: true, networkCount: 1));
        Assert.False(AutoConnectionPolicy.CanPrepareHost(isHost: true, networkCount: 2));
        Assert.False(AutoConnectionPolicy.CanPrepareHost(isHost: false, networkCount: 1));
        Assert.True(AutoConnectionPolicy.CanStartHost(trustedCount: 1, settled: true));
        Assert.False(AutoConnectionPolicy.CanStartHost(trustedCount: 0, settled: true));
        Assert.False(AutoConnectionPolicy.CanStartHost(trustedCount: 1, settled: false));
    }

    [Fact]
    public void OnlyExplicitNetworkFailuresAreEligibleForBoundedRetry()
    {
        Assert.True(AutoConnectionPolicy.IsTransientNetworkFailure(new SocketException((int)SocketError.NetworkUnreachable)));
        Assert.True(AutoConnectionPolicy.IsTransientNetworkFailure(new SocketException((int)SocketError.ConnectionRefused)));
        Assert.False(AutoConnectionPolicy.IsTransientNetworkFailure(new InvalidOperationException("unknown fingerprint")));
        Assert.False(AutoConnectionPolicy.IsTransientNetworkFailure(new UnauthorizedAccessException()));
        Assert.False(AutoConnectionPolicy.IsTransientNetworkFailure(new SocketException((int)SocketError.AccessDenied)));
    }

    [Fact]
    public void TransientRetriesAreDelayedBoundedAndExplicitStopWins()
    {
        var gate = new AutoPeerConnectionGate();
        var now = DateTimeOffset.UnixEpoch;
        Assert.True(gate.TryBegin(true, true, now));
        gate.TransientFailure(now);
        Assert.False(gate.TryBegin(true, true, now));
        Assert.True(gate.TryBegin(true, true, now.AddSeconds(2)));
        gate.TransientFailure(now.AddSeconds(2));
        gate.StoppedByUser();
        Assert.False(gate.TryBegin(true, true, now.AddHours(1)));
        gate.NewPairingConfirmed();
        for (var i = 0; i < 5; i++)
        {
            now = now.AddHours(1);
            Assert.True(gate.TryBegin(true, true, now));
            gate.TransientFailure(now);
        }
        Assert.False(gate.TryBegin(true, true, now.AddHours(1)));
    }

    [Fact]
    public void AbortedAutomaticAttemptCanRetryButCannotUndoAStopOrNewPairing()
    {
        var gate = new AutoPeerConnectionGate();
        Assert.True(gate.CanBegin(true, true));
        Assert.True(gate.TryBegin(true, true));
        Assert.False(gate.CanBegin(true, true));
        var first = gate.AttemptGeneration;
        gate.CancelAttempt(first);
        Assert.True(gate.CanBegin(true, true));
        Assert.True(gate.TryBegin(true, true));
        var second = gate.AttemptGeneration;
        gate.StoppedByUser();
        gate.CancelAttempt(second);
        Assert.False(gate.CanBegin(true, true));
        Assert.False(gate.TryBegin(true, true));
        gate.NewPairingConfirmed();
        Assert.True(gate.TryBegin(true, true));
        Assert.False(gate.TransientFailure(second, DateTimeOffset.UtcNow));
        gate.CancelAttempt(second);
        Assert.False(gate.TryBegin(true, true));
    }
}
