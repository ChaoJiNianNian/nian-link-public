#if DISPLAY_LINK_CANDIDATE
using System.IO;
using DesktopToolbox.DeskLink.Coordination;

namespace MultiPeerTrust.Tests;

public sealed partial class DisplayCandidateTransportTests
{
    [Fact]
    public async Task PairedPeerDrainsHelperBeforeOneIdempotentReadyOverLoopbackTls()
    {
        await using var env = await Environment.CreateAsync(offerMode: true);
        await using var client = env.Client(env.TokenText);
        var host = new WindowsDisplaySetupHostService(env.OfferCandidate!, () => true);
        var peer = NewPeer(client, () => true, (_, _) => Task.FromResult(true));
        await host.BeginAsync("shared", true);
        var sent = await peer.PublishAsync(new("peer-monitor", 15, []), true);
        await host.BeginChallengeAsync(sent.OfferId, true); Assert.True(await peer.RespondOnceAsync());
        var receipt = await host.ConfirmDraftAsync(sent.OfferId, true);
        var handoff = await host.BeginHandoffAsync(receipt);
        Assert.True(await peer.PrepareHandoffAsync());
        Assert.True(await host.IsHandoffReadyAsync(handoff));
        Assert.True(await client.CompleteDisplayHandoffAsync(handoff));
        var changed = handoff with { Nonce = Guid.NewGuid() };
        await Assert.ThrowsAsync<IOException>(() => client.CompleteDisplayHandoffAsync(changed));
        await using var wrong = env.Client(Convert.ToBase64String(new byte[32]));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => wrong.CompleteDisplayHandoffAsync(handoff));
        Assert.True(await peer.StopAsync());
        Assert.False(await host.IsHandoffReadyAsync(handoff));
    }

    [Theory]
    [InlineData("helper")]
    [InlineData("invalidated")]
    [InlineData("expired")]
    public async Task PeerCannotAcknowledgeHandoffWhenStopStateIsUnconfirmed(string scenario)
    {
        var clock = new OfferClock();
        await using var env = await Environment.CreateAsync(offerMode: true, offerClock: clock);
        await using var client = env.Client(env.TokenText);
        var current = true; var unfinished = false;
        var host = new WindowsDisplaySetupHostService(env.OfferCandidate!, () => true);
        var peer = new WindowsDisplaySetupPeerService(client, () => current, (_, _) => Task.FromResult(true), () => unfinished);
        await host.BeginAsync("shared", true);
        var sent = await peer.PublishAsync(new("peer-monitor", 15, []), true);
        await host.BeginChallengeAsync(sent.OfferId, true); Assert.True(await peer.RespondOnceAsync());
        var receipt = await host.ConfirmDraftAsync(sent.OfferId, true);
        var handoff = await host.BeginHandoffAsync(receipt);
        if (scenario == "helper") unfinished = true;
        if (scenario == "invalidated") current = false;
        if (scenario == "expired") clock.Utc = clock.Utc.AddSeconds(31);
        Assert.False(await peer.PrepareHandoffAsync());
        Assert.False(await host.IsHandoffReadyAsync(handoff));
    }

    [Fact]
    public async Task StoppedPeerAndInvalidatedHostCannotContinueOrReviveHandoff()
    {
        await using var env = await Environment.CreateAsync(offerMode: true);
        await using var client = env.Client(env.TokenText);
        var hostCurrent = true;
        var host = new WindowsDisplaySetupHostService(env.OfferCandidate!, () => hostCurrent);
        var peer = NewPeer(client, () => true, (_, _) => Task.FromResult(true));
        await host.BeginAsync("shared", true);
        var sent = await peer.PublishAsync(new("peer-monitor", 15, []), true);
        await host.BeginChallengeAsync(sent.OfferId, true); Assert.True(await peer.RespondOnceAsync());
        var receipt = await host.ConfirmDraftAsync(sent.OfferId, true);
        var handoff = await host.BeginHandoffAsync(receipt);
        hostCurrent = false;
        Assert.False(await peer.PrepareHandoffAsync());
        Assert.False(await host.IsHandoffReadyAsync(handoff));
        hostCurrent = true;
        Assert.False(await host.IsHandoffReadyAsync(handoff));
        Assert.True(await peer.StopAsync());
        Assert.False(await peer.PrepareHandoffAsync());
        Assert.False(await host.IsHandoffReadyAsync(handoff));
    }

    [Fact]
    public async Task BlockedHelperProbeCannotAcknowledgeHandoff()
    {
        await using var env = await Environment.CreateAsync(offerMode: true);
        await using var client = env.Client(env.TokenText);
        using var release = new ManualResetEventSlim(false);
        var blockProbe = false;
        var host = new WindowsDisplaySetupHostService(env.OfferCandidate!, () => true);
        var peer = new WindowsDisplaySetupPeerService(client, () => true, (_, _) => Task.FromResult(true), () =>
        { if (blockProbe) release.Wait(); return false; });
        await host.BeginAsync("shared", true);
        var sent = await peer.PublishAsync(new("peer-monitor", 15, []), true);
        await host.BeginChallengeAsync(sent.OfferId, true); Assert.True(await peer.RespondOnceAsync());
        var receipt = await host.ConfirmDraftAsync(sent.OfferId, true);
        var handoff = await host.BeginHandoffAsync(receipt);
        blockProbe = true;
        try
        {
            Assert.False(await peer.PrepareHandoffAsync().WaitAsync(TimeSpan.FromSeconds(3)));
            Assert.True(peer.HasUnfinishedHelperProbe);
            Assert.False(await host.IsHandoffReadyAsync(handoff));
        }
        finally { release.Set(); await peer.WaitForHelperProbeAsync(); }
    }

    [Fact]
    public async Task LostReadyResponseIsQueriedWithoutSendingAnotherReady()
    {
        await using var env = await Environment.CreateAsync(offerMode: true);
        await using var client = env.Client(env.TokenText);
        var host = new WindowsDisplaySetupHostService(env.OfferCandidate!, () => true);
        var peer = NewPeer(client, () => true, (_, _) => Task.FromResult(true));
        await host.BeginAsync("shared", true);
        var sent = await peer.PublishAsync(new("peer-monitor", 15, []), true);
        await host.BeginChallengeAsync(sent.OfferId, true); Assert.True(await peer.RespondOnceAsync());
        var receipt = await host.ConfirmDraftAsync(sent.OfferId, true);
        var handoff = await host.BeginHandoffAsync(receipt);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var count = 0;
        env.Server.DisplayCandidateAfterHandoffForTest = async () => { Interlocked.Increment(ref count); await release.Task; };
        try
        {
            Assert.True(await peer.PrepareHandoffAsync().WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(1, Volatile.Read(ref count));
            Assert.True(await host.IsHandoffReadyAsync(handoff));
        }
        finally { release.TrySetResult(); }
    }

    [Fact]
    public async Task PeerInvalidatedWhileReadyResponseIsPendingMustNotReportSuccess()
    {
        await using var env = await Environment.CreateAsync(offerMode: true);
        await using var client = env.Client(env.TokenText);
        var current = true;
        var host = new WindowsDisplaySetupHostService(env.OfferCandidate!, () => true);
        var peer = NewPeer(client, () => current, (_, _) => Task.FromResult(true));
        await host.BeginAsync("shared", true);
        var sent = await peer.PublishAsync(new("peer-monitor", 15, []), true);
        await host.BeginChallengeAsync(sent.OfferId, true); Assert.True(await peer.RespondOnceAsync());
        var receipt = await host.ConfirmDraftAsync(sent.OfferId, true);
        _ = await host.BeginHandoffAsync(receipt);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        env.Server.DisplayCandidateAfterHandoffForTest = async () => { entered.TrySetResult(); await release.Task; };
        var preparing = peer.PrepareHandoffAsync();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        try { current = false; }
        finally { release.TrySetResult(); }
        Assert.False(await preparing.WaitAsync(TimeSpan.FromSeconds(3)));
    }

    [Fact]
    public async Task AnotherHostSetupServiceCannotReuseConfirmedReceipt()
    {
        await using var env = await Environment.CreateAsync(offerMode: true);
        await using var client = env.Client(env.TokenText);
        var original = new WindowsDisplaySetupHostService(env.OfferCandidate!, () => true);
        var other = new WindowsDisplaySetupHostService(env.OfferCandidate!, () => true);
        var peer = NewPeer(client, () => true, (_, _) => Task.FromResult(true));
        await original.BeginAsync("shared", true);
        var sent = await peer.PublishAsync(new("peer-monitor", 15, []), true);
        await original.BeginChallengeAsync(sent.OfferId, true); Assert.True(await peer.RespondOnceAsync());
        var receipt = await original.ConfirmDraftAsync(sent.OfferId, true);
        await Assert.ThrowsAsync<InvalidOperationException>(() => other.BeginHandoffAsync(receipt));
    }

    [Fact]
    public async Task StopDuringPendingReadyCancelsPeerWaitAndWithdrawsBeforeLateDelivery()
    {
        await using var env = await Environment.CreateAsync(offerMode: true);
        await using var client = env.Client(env.TokenText);
        var host = new WindowsDisplaySetupHostService(env.OfferCandidate!, () => true);
        var peer = NewPeer(client, () => true, (_, _) => Task.FromResult(true));
        await host.BeginAsync("shared", true);
        var sent = await peer.PublishAsync(new("peer-monitor", 15, []), true);
        await host.BeginChallengeAsync(sent.OfferId, true); Assert.True(await peer.RespondOnceAsync());
        var receipt = await host.ConfirmDraftAsync(sent.OfferId, true);
        var handoff = await host.BeginHandoffAsync(receipt);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        env.Server.DisplayCandidateBeforeDispatchForTest = async action =>
        { if (action == "display-handoff-ready") { entered.TrySetResult(); await release.Task; } };
        var preparing = peer.PrepareHandoffAsync();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var stop = peer.StopAsync();
        try
        {
            Assert.False(await preparing.WaitAsync(TimeSpan.FromSeconds(1)));
            Assert.True(await stop.WaitAsync(TimeSpan.FromSeconds(3)));
        }
        finally { release.TrySetResult(); }
        Assert.False(await host.IsHandoffReadyAsync(handoff));
    }

    [Fact]
    public async Task DisplayUnpluggedAfterSetupCannotBeAcknowledgedAsReady()
    {
        await using var env = await Environment.CreateAsync(offerMode: true);
        await using var client = env.Client(env.TokenText);
        var detected = true;
        var host = new WindowsDisplaySetupHostService(env.OfferCandidate!, () => true);
        var peer = NewPeer(client, () => true, (_, _) => Task.FromResult(detected));
        await host.BeginAsync("shared", true);
        var sent = await peer.PublishAsync(new("peer-monitor", 15, []), true);
        await host.BeginChallengeAsync(sent.OfferId, true); Assert.True(await peer.RespondOnceAsync());
        var receipt = await host.ConfirmDraftAsync(sent.OfferId, true);
        var handoff = await host.BeginHandoffAsync(receipt);
        detected = false;
        Assert.False(await peer.PrepareHandoffAsync());
        Assert.False(await host.IsHandoffReadyAsync(handoff));
    }

    [Theory]
    [InlineData("revoke")]
    [InlineData("cancel")]
    public async Task RevocationWhileReadyIsInFlightCannotProduceReady(string reason)
    {
        await using var env = await Environment.CreateAsync(offerMode: true);
        await using var client = env.Client(env.TokenText);
        var host = new WindowsDisplaySetupHostService(env.OfferCandidate!, () => true);
        var peer = NewPeer(client, () => true, (_, _) => Task.FromResult(true));
        await host.BeginAsync("shared", true);
        var sent = await peer.PublishAsync(new("peer-monitor", 15, []), true);
        await host.BeginChallengeAsync(sent.OfferId, true); Assert.True(await peer.RespondOnceAsync());
        var receipt = await host.ConfirmDraftAsync(sent.OfferId, true);
        var handoff = await host.BeginHandoffAsync(receipt);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        env.Server.DisplayCandidateBeforeDispatchForTest = async action =>
        { if (action == "display-handoff-ready") { entered.TrySetResult(); await release.Task; } };
        var preparing = peer.PrepareHandoffAsync();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        try
        {
            if (reason == "revoke") await env.Vault.RevokeAsync("mac");
            else Assert.True(await host.CancelAsync());
        }
        finally { release.TrySetResult(); }
        Assert.False(await preparing.WaitAsync(TimeSpan.FromSeconds(4)));
        Assert.False(await host.IsHandoffReadyAsync(handoff));
    }
}
#endif
