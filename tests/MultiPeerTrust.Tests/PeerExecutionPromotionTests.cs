#if DISPLAY_LINK_CANDIDATE
using System.Reflection;
using DesktopToolbox.DeskLink;
using DesktopToolbox.DeskLink.Collaboration;
using DesktopToolbox.DeskLink.Coordination;

namespace MultiPeerTrust.Tests;

public sealed partial class VaultTests
{
    [Fact]
    public async Task RegisteredOfferRequiresOriginalGuardAndCurrentPeerService()
    {
        await using var env = await TransitionFixture.CreateAsync();
        var offer = await env.Runtime.BeginCandidateGuardRegistrationAsync(env.Receipt, env.Handoff, default);
        var guard = Assert.IsType<MultiPeerDisplayCommandGuard>(await env.Peer.RegisterGuardAsync((_, _) => Task.FromResult(true)));
        var other = new MultiPeerDisplayCommandGuard(offer.ScreenId, [offer.HostInput, offer.PeerInput]);
        Assert.Null(await env.Peer.GetRegisteredExecutionOfferAsync(other, default));
        Assert.Equal(offer, await env.Peer.GetRegisteredExecutionOfferAsync(guard, default));
        Assert.True(await env.Peer.StopAsync());
        Assert.Null(await env.Peer.GetRegisteredExecutionOfferAsync(guard, default));
    }

    [Fact]
    public async Task PeerWaitsForAuthenticatedPromotionAndRetainsItsRegisteredWorker()
    {
        await using var env = await TransitionFixture.CreateAsync();
        var offer = await env.Runtime.BeginCandidateGuardRegistrationAsync(env.Receipt, env.Handoff, default);
        var peerGuard = Assert.IsType<MultiPeerDisplayCommandGuard>(await env.Peer.RegisterGuardAsync((_, _) => Task.FromResult(true)));
        var registration = await env.Runtime.GetCandidateGuardRegistrationAsync(env.Receipt, env.Handoff, offer, default);
        var client = (CollaborationClient)typeof(TransitionFixture).GetField("client", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(env)!;
        var peerScreen = new PromotionScreen("peer-monitor", 15);
        Assert.Null(await env.Peer.TryEnterExecutionAsync(client, peerGuard, peerScreen, () => true, TimeSpan.FromMilliseconds(20), default));

        var review = await env.Runtime.BeginCandidateLinkedExecutionReviewAsync(env.Receipt, env.Handoff, registration, ["one"], () => 0, default);
        review.ConfirmVisible("host");
        var hostGuard = new MultiPeerDisplayCommandGuard("shared", [17u, 15u]);
        var hostScreen = new PromotionScreen("host-monitor", 17);
        await review.InstallOnCurrentRuntimeAsync(_ => new LocalScreenExecutor(hostGuard.Epoch, "host-monitor", new(hostGuard, hostScreen)), default);
        Assert.True(await env.Peer.IsExecutionPreparationCurrentAsync(default));
        var worker = Assert.IsType<CandidateDisplayWorkerSession>(await env.Peer.TryEnterExecutionAsync(client, peerGuard, peerScreen, () => true, TimeSpan.FromMilliseconds(20), default));
        Assert.Null(await env.Peer.TryEnterExecutionAsync(client, peerGuard, peerScreen, () => true, TimeSpan.FromMilliseconds(20), default));
        worker.Start();
        Assert.True(await env.Peer.StopAsync().WaitAsync(TimeSpan.FromSeconds(6)));
        Assert.Equal(0, peerScreen.Writes);
    }

    [Fact]
    public async Task PeerDoesNotEnterWhilePromotedEndpointIsAwaitingGraphCommit()
    {
        await using var env = await TransitionFixture.CreateAsync();
        var offer = await env.Runtime.BeginCandidateGuardRegistrationAsync(env.Receipt, env.Handoff, default);
        var guard = Assert.IsType<MultiPeerDisplayCommandGuard>(await env.Peer.RegisterGuardAsync((_, _) => Task.FromResult(true)));
        var registration = await env.Runtime.GetCandidateGuardRegistrationAsync(env.Receipt, env.Handoff, offer, default);
        var client = (CollaborationClient)typeof(TransitionFixture).GetField("client", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(env)!;
        var review = await env.Runtime.BeginCandidateLinkedExecutionReviewAsync(env.Receipt, env.Handoff, registration, ["one"], () => 0, default);
        review.ConfirmVisible("host");
        var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        env.Runtime.SameServiceAfterPromotionForTest = () => { arrived.TrySetResult(); return resume.Task; };
        var install = review.InstallOnCurrentRuntimeAsync(_ => null, default);
        try
        {
            await arrived.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Null(await env.Peer.TryEnterExecutionAsync(client, guard, new PromotionScreen("peer-monitor", 15), () => true, TimeSpan.FromMilliseconds(20), default));
            Assert.False(await client.IsDisplayExecutionReadyAsync(registration, default));
            Assert.True(await env.Peer.IsExecutionPreparationCurrentAsync(default));
        }
        finally { resume.TrySetResult(); }
        await install;
        await Assert.ThrowsAnyAsync<Exception>(() => client.IsDisplayExecutionReadyAsync(registration with { Epoch = Guid.NewGuid() }, default));
        await Assert.ThrowsAnyAsync<Exception>(() => client.IsDisplayExecutionReadyAsync(registration with { Offer = registration.Offer with { Peer = "other" } }, default));
        await Assert.ThrowsAnyAsync<Exception>(() => client.IsDisplayExecutionReadyAsync(registration with { Offer = registration.Offer with { ScreenId = "other" } }, default));
        await Assert.ThrowsAnyAsync<Exception>(() => client.IsDisplayExecutionReadyAsync(registration with { Offer = registration.Offer with { HostInput = 18 } }, default));
        Assert.True(await client.IsDisplayExecutionReadyAsync(registration, default));
    }

    [Fact]
    public async Task PeerStopWaitsForInFlightDisplayWriteAndReceipt()
    {
        await using var env = await TransitionFixture.CreateAsync();
        var offer = await env.Runtime.BeginCandidateGuardRegistrationAsync(env.Receipt, env.Handoff, default);
        var peerGuard = Assert.IsType<MultiPeerDisplayCommandGuard>(await env.Peer.RegisterGuardAsync((_, _) => Task.FromResult(true)));
        var registration = await env.Runtime.GetCandidateGuardRegistrationAsync(env.Receipt, env.Handoff, offer, default);
        var client = (CollaborationClient)typeof(TransitionFixture).GetField("client", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(env)!;
        var keyboard = (StatefulKeyboard)typeof(MultiPeerRuntime).GetField("keyboard", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(env.Runtime)!;
        var review = await env.Runtime.BeginCandidateLinkedExecutionReviewAsync(env.Receipt, env.Handoff, registration, ["one"], () => 0, default);
        review.ConfirmVisible("host");
        var hostScreen = new PromotionScreen("host-monitor", 17);
        var hostGuard = new MultiPeerDisplayCommandGuard("shared", [17u, 15u]);
        await review.InstallOnCurrentRuntimeAsync(_ => new LocalScreenExecutor(hostGuard.Epoch, "host-monitor", new(hostGuard, hostScreen)), default);
        keyboard.ExternalFocus("one");
        await hostScreen.Written.Task.WaitAsync(TimeSpan.FromSeconds(5));
        CandidateDisplaySession.Observation? observation = null;
        for (var i = 0; i < 250 && observation is null; i++)
        { observation = await env.Runtime.GetCandidateDisplayObservationAsync("shared", default); if (observation is null) await Task.Delay(20); }
        Assert.NotNull(observation);
        await env.Runtime.ConfirmCandidateDisplayObservationAsync(observation!.SessionId, "shared", observation.Command.Id, "one", default);
        var peerScreen = new PromotionScreen("peer-monitor", 15) { BlockWrite = true };
        var worker = Assert.IsType<CandidateDisplayWorkerSession>(await env.Peer.TryEnterExecutionAsync(client, peerGuard, peerScreen, () => true, TimeSpan.FromMilliseconds(20), default));
        worker.Start();
        keyboard.ExternalFocus("host");
        await peerScreen.Written.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var stop = env.Peer.StopAsync();
        try { Assert.False(stop.IsCompleted); }
        finally { peerScreen.Release.TrySetResult(); }
        Assert.True(await stop.WaitAsync(TimeSpan.FromSeconds(6)));
        Assert.Equal(1, peerScreen.Writes);
        observation = null;
        for (var i = 0; i < 250 && observation is null; i++)
        { observation = await env.Runtime.GetCandidateDisplayObservationAsync("shared", default); if (observation is null) await Task.Delay(20); }
        Assert.NotNull(observation);
        await env.Runtime.ConfirmCandidateDisplayObservationAsync(observation!.SessionId, "shared", observation.Command.Id, "host", default);
    }

    private sealed class PromotionScreen(string monitor, uint input) : IMultiPeerDisplayDevice
    {
        internal int Writes;
        internal bool BlockWrite;
        internal readonly TaskCompletionSource Written = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool IsBoundToLocalScreen(string screenId, string localMonitorId) => screenId == "shared" && localMonitorId == monitor;
        public Task<DisplayInputObservation> ReadAsync(string screenId, CancellationToken ct) => Task.FromResult(new DisplayInputObservation(input, true));
        public async Task<DisplaySwitchOutcome> WriteAsync(string screenId, uint target, CancellationToken ct)
        { Interlocked.Increment(ref Writes); Written.TrySetResult(); if (BlockWrite) await Release.Task; return new DisplaySwitchOutcome("acceptedUnverified"); }
    }
}
#endif
