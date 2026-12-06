#if DISPLAY_LINK_CANDIDATE
using DesktopToolbox.DeskLink.Coordination;

namespace MultiPeerTrust.Tests;

public sealed partial class VaultTests
{
    [Fact]
    public async Task GuardEpochIsReturnedOverPairedTlsAndBoundToConfirmedInputs()
    {
        await using var env = await TransitionFixture.CreateAsync();
        var proposal = await env.Runtime.BeginCandidateGuardRegistrationAsync(env.Receipt, env.Handoff, default);
        var guard = await env.Peer.RegisterGuardAsync((offer, _) => Task.FromResult(
            offer.HostInput == 17 && offer.PeerInput == 15 && offer.MonitorId == "peer-monitor"));
        Assert.NotNull(guard);
        var registration = await env.Runtime.GetCandidateGuardRegistrationAsync(env.Receipt, env.Handoff, proposal, default);
        Assert.Equal(guard!.Epoch, registration.Epoch);
        Assert.Equal("shared", registration.ScreenId);
        Assert.Equal((uint)17, registration.HostInput);
        Assert.Equal((uint)15, registration.PeerInput);
        Assert.Null(await env.Peer.RegisterGuardAsync((_, _) => Task.FromResult(true)));
    }

    [Fact]
    public async Task GuardRegistrationRequiresConfirmationAndStopsOnRevocation()
    {
        await using var env = await TransitionFixture.CreateAsync();
        var proposal = await env.Runtime.BeginCandidateGuardRegistrationAsync(env.Receipt, env.Handoff, default);
        Assert.Null(await env.Peer.RegisterGuardAsync((_, _) => Task.FromResult(false)));
        await Assert.ThrowsAnyAsync<Exception>(() => env.Runtime.GetCandidateGuardRegistrationAsync(env.Receipt, env.Handoff, proposal, default));
        await env.Vault.RevokeAsync("one");
        Assert.Null(await env.Peer.RegisterGuardAsync((_, _) => Task.FromResult(true)));
        await Assert.ThrowsAnyAsync<Exception>(() => env.Runtime.GetCandidateGuardRegistrationAsync(env.Receipt, env.Handoff, proposal, default));
    }

    [Fact]
    public async Task GuardRegistrationCannotBeReusedAfterStopOrWithChangedProposal()
    {
        await using var env = await TransitionFixture.CreateAsync();
        var proposal = await env.Runtime.BeginCandidateGuardRegistrationAsync(env.Receipt, env.Handoff, default);
        Assert.NotNull(await env.Peer.RegisterGuardAsync((_, _) => Task.FromResult(true)));
        await Assert.ThrowsAnyAsync<Exception>(() => env.Runtime.GetCandidateGuardRegistrationAsync(env.Receipt, env.Handoff,
            proposal with { HostInput = 18 }, default));
        Assert.True(await env.Peer.StopAsync());
        await Assert.ThrowsAnyAsync<Exception>(() => env.Runtime.GetCandidateGuardRegistrationAsync(env.Receipt, env.Handoff, proposal, default));
    }

    [Fact]
    public async Task DuplicateHandoffDoesNotInvalidateExistingGuardOffer()
    {
        await using var env = await TransitionFixture.CreateAsync();
        var proposal = await env.Runtime.BeginCandidateGuardRegistrationAsync(env.Receipt, env.Handoff, default);
        await Assert.ThrowsAnyAsync<Exception>(() => env.Receipt.Candidate.BeginHandoffAsync(env.Receipt.Offer, () => true, default));
        Assert.NotNull(await env.Peer.RegisterGuardAsync((_, _) => Task.FromResult(true)));
        Assert.NotNull(await env.Runtime.GetCandidateGuardRegistrationAsync(env.Receipt, env.Handoff, proposal, default));
    }
}

public sealed partial class DisplayCandidateTransportTests
{
    [Fact]
    public async Task SlowUserConfirmationAndSlowDetectionHaveSeparateDeadlines()
    {
        await using var env = await Environment.CreateAsync(offerMode: true);
        await using var client = env.Client(env.TokenText);
        bool slow = false;
        var host = new WindowsDisplaySetupHostService(env.OfferCandidate!, () => true);
        var peer = new WindowsDisplaySetupPeerService(client, () => true, async (_, ct) =>
        { if (slow) await Task.Delay(3200, ct); return true; }, () => false);
        await host.BeginAsync("shared", true);
        var sent = await peer.PublishAsync(new("peer-monitor", 15, []), true);
        await host.BeginChallengeAsync(sent.OfferId, true); Assert.True(await peer.RespondOnceAsync());
        var receipt = await host.ConfirmDraftAsync(sent.OfferId, true);
        var handoff = await host.BeginHandoffAsync(receipt); Assert.True(await peer.PrepareHandoffAsync());
        await env.OfferCandidate!.BeginGuardOfferAsync(handoff, "host", "mac", 17, default);
        slow = true;
        var guard = await peer.RegisterGuardAsync(async (_, ct) => { await Task.Delay(3200, ct); return true; });
        Assert.NotNull(guard);
    }

    [Fact]
    public async Task LostRegistrationResponseQueriesOriginalEpochWithoutRepeatingWrite()
    {
        await using var env = await Environment.CreateAsync(offerMode: true);
        await using var client = env.Client(env.TokenText);
        var host = new WindowsDisplaySetupHostService(env.OfferCandidate!, () => true);
        var peer = NewPeer(client, () => true, (_, _) => Task.FromResult(true));
        await host.BeginAsync("shared", true);
        var sent = await peer.PublishAsync(new("peer-monitor", 15, []), true);
        await host.BeginChallengeAsync(sent.OfferId, true); Assert.True(await peer.RespondOnceAsync());
        var receipt = await host.ConfirmDraftAsync(sent.OfferId, true);
        var handoff = await host.BeginHandoffAsync(receipt); Assert.True(await peer.PrepareHandoffAsync());
        var offer = await env.OfferCandidate!.BeginGuardOfferAsync(handoff, "host", "mac", 17, default);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        env.Server.DisplayCandidateAfterGuardRegistrationForTest = async () =>
        { Interlocked.Increment(ref calls); entered.TrySetResult(); await release.Task; };
        try
        {
            var task = peer.RegisterGuardAsync((_, _) => Task.FromResult(true));
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            var guard = await task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.NotNull(guard);
            var actual = await env.OfferCandidate.InspectGuardRegistrationAsync(offer, default);
            Assert.Equal(guard!.Epoch, actual!.Epoch);
            Assert.Equal(1, Volatile.Read(ref calls));
            Assert.Null(await peer.RegisterGuardAsync((_, _) => Task.FromResult(true)));
        }
        finally { release.TrySetResult(); }
    }

    [Fact]
    public async Task StopDuringLostRegistrationDoesNotReturnOrReuseGuard()
    {
        await using var env = await Environment.CreateAsync(offerMode: true);
        await using var client = env.Client(env.TokenText);
        var host = new WindowsDisplaySetupHostService(env.OfferCandidate!, () => true);
        var peer = NewPeer(client, () => true, (_, _) => Task.FromResult(true));
        await host.BeginAsync("shared", true);
        var sent = await peer.PublishAsync(new("peer-monitor", 15, []), true);
        await host.BeginChallengeAsync(sent.OfferId, true); Assert.True(await peer.RespondOnceAsync());
        var receipt = await host.ConfirmDraftAsync(sent.OfferId, true);
        var handoff = await host.BeginHandoffAsync(receipt); Assert.True(await peer.PrepareHandoffAsync());
        var offer = await env.OfferCandidate!.BeginGuardOfferAsync(handoff, "host", "mac", 17, default);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        env.Server.DisplayCandidateAfterGuardRegistrationForTest = async () => { entered.TrySetResult(); await release.Task; };
        try
        {
            var task = peer.RegisterGuardAsync((_, _) => Task.FromResult(true));
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            var stop = peer.StopAsync();
            Assert.Null(await task.WaitAsync(TimeSpan.FromSeconds(3)));
            Assert.True(await stop.WaitAsync(TimeSpan.FromSeconds(3)));
            Assert.Null(await peer.RegisterGuardAsync((_, _) => Task.FromResult(true)));
            Assert.Null(await env.OfferCandidate.InspectGuardRegistrationAsync(offer, default));
        }
        finally { release.TrySetResult(); }
    }

    [Fact]
    public async Task GuardRegistrationRejectsWrongPeerModifiedMappingAndConflictingEpoch()
    {
        await using var env = await Environment.CreateAsync(offerMode: true);
        await using var client = env.Client(env.TokenText);
        var host = new WindowsDisplaySetupHostService(env.OfferCandidate!, () => true);
        var peer = NewPeer(client, () => true, (_, _) => Task.FromResult(true));
        await host.BeginAsync("shared", true);
        var sent = await peer.PublishAsync(new("peer-monitor", 15, []), true);
        await host.BeginChallengeAsync(sent.OfferId, true);
        Assert.True(await peer.RespondOnceAsync());
        var receipt = await host.ConfirmDraftAsync(sent.OfferId, true);
        var handoff = await host.BeginHandoffAsync(receipt);
        Assert.True(await peer.PrepareHandoffAsync());
        var offer = await env.OfferCandidate!.BeginGuardOfferAsync(handoff, "host", "mac", 17, default);
        Assert.Equal(offer, await client.GetDisplayGuardOfferAsync());
        var proof = new DisplayGuardRegistration(offer, Guid.NewGuid());
        await using var wrong = env.Client(Convert.ToBase64String(new byte[32]));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => wrong.CompleteDisplayGuardRegistrationAsync(proof));
        await Assert.ThrowsAnyAsync<Exception>(() => client.CompleteDisplayGuardRegistrationAsync(proof with { Offer = offer with { HostInput = 18 } }));
        Assert.True(await client.CompleteDisplayGuardRegistrationAsync(proof));
        Assert.True(await client.CompleteDisplayGuardRegistrationAsync(proof));
        await Assert.ThrowsAnyAsync<Exception>(() => client.CompleteDisplayGuardRegistrationAsync(proof with { Epoch = Guid.NewGuid() }));
        Assert.True(await peer.StopAsync());
        await Assert.ThrowsAnyAsync<Exception>(() => client.CompleteDisplayGuardRegistrationAsync(proof));
    }
}
#endif
