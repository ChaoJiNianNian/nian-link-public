using System.Security.Cryptography;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using DesktopToolbox.DeskLink;
using DesktopToolbox.DeskLink.Collaboration;
using DesktopToolbox.DeskLink.Coordination;
using NianLink.Windows;

namespace MultiPeerTrust.Tests;

public sealed partial class DisplayCandidateTransportTests
{
    [Fact]
    public async Task WithdrawalBeforeLatePublicationRejectsThatOfferOverTls()
    {
        await using var env = await Environment.CreateAsync(offerMode: true);
        var offer = new DisplayOfferRequest(Guid.NewGuid(), Guid.NewGuid(), "shared", "mac-screen", 1, 2, [15u, 16u]);
        await using var peer = env.Client(env.TokenText);
        await peer.WithdrawDisplayOfferAsync(new(offer.OfferId, offer.Epoch));
        await Assert.ThrowsAsync<IOException>(() => peer.PublishDisplayOfferAsync(offer));
        Assert.Null(await env.OfferCandidate!.InspectAsync());
    }

    [Fact]
    public async Task WithdrawalRequiresPeerTokenAndCannotWithdrawAnotherEpoch()
    {
        await using var env = await Environment.CreateAsync(offerMode: true);
        var offer = new DisplayOfferRequest(Guid.NewGuid(), Guid.NewGuid(), "shared", "mac-screen", 1, 2, [15u, 16u]);
        await using var peer = env.Client(env.TokenText);
        await using var wrong = env.Client(Convert.ToBase64String(new byte[32]));
        await peer.PublishDisplayOfferAsync(offer);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => wrong.WithdrawDisplayOfferAsync(new(offer.OfferId, offer.Epoch)));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => peer.WithdrawDisplayOfferAsync(new(offer.OfferId, Guid.NewGuid())));
        Assert.Equal(offer.OfferId, (await env.OfferCandidate!.InspectAsync())!.OfferId);
        await peer.WithdrawDisplayOfferAsync(new(offer.OfferId, offer.Epoch));
        await peer.WithdrawDisplayOfferAsync(new(offer.OfferId, offer.Epoch));
        Assert.Null(await env.OfferCandidate.InspectAsync());
    }

    [Fact]
    public async Task AuthenticatedOfferNeedsHostConsentAndCanBeConfirmedOnlyOnce()
    {
        await using var env = await Environment.CreateAsync(offerMode: true);
        var offer = new DisplayOfferRequest(Guid.NewGuid(), Guid.NewGuid(), "shared", "mac-screen", 1, 2, [15u, 16u]);
        await using var wrong = env.Client(Convert.ToBase64String(new byte[32]));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => wrong.PublishDisplayOfferAsync(offer));
        Assert.Null(await env.OfferCandidate!.InspectAsync());
        await using var peer = env.Client(env.TokenText);
        await peer.PublishDisplayOfferAsync(offer);
        Assert.Equal(offer.OfferId, (await env.OfferCandidate.InspectAsync())!.OfferId);
        await Assert.ThrowsAsync<InvalidOperationException>(() => env.OfferCandidate.ConfirmOnceAsync(offer.OfferId, false));
        var challenge = await env.OfferCandidate.BeginChallengeAsync(offer.OfferId, true);
        var status = await peer.GetStatusAsync(displayEpoch: offer.Epoch);
        Assert.Equal(challenge.OfferId, status.DisplayOfferChallengeId);
        Assert.Equal(challenge.Epoch, status.DisplayOfferChallengeEpoch);
        Assert.Equal(challenge.Nonce, status.DisplayOfferChallengeNonce);
        await peer.RespondDisplayOfferChallengeAsync(challenge);
        Assert.Equal(offer.OfferId, (await env.OfferCandidate.ConfirmOnceAsync(offer.OfferId, true)).OfferId);
        await Assert.ThrowsAsync<InvalidOperationException>(() => env.OfferCandidate.ConfirmOnceAsync(offer.OfferId, true));
        await Assert.ThrowsAsync<IOException>(() => peer.PublishDisplayOfferAsync(offer));
        Assert.Null(env.Server.ExperimentalDisplayQueue);
        Assert.Null((await peer.GetStatusAsync(displayEpoch: offer.Epoch)).DisplayRequest);
    }

    [Fact]
    public async Task ReplacedOfferAndReplacedGrantCannotReuseOldConsent()
    {
        await using var env = await Environment.CreateAsync(offerMode: true);
        var old = new DisplayOfferRequest(Guid.NewGuid(), Guid.NewGuid(), "shared", "mac-screen", 1, 2, [15u, 16u]);
        var next = old with { OfferId = Guid.NewGuid(), Epoch = Guid.NewGuid() };
        await using var peer = env.Client(env.TokenText);
        await peer.PublishDisplayOfferAsync(old);
        await peer.PublishDisplayOfferAsync(next);
        await Assert.ThrowsAsync<InvalidOperationException>(() => env.OfferCandidate!.ConfirmOnceAsync(old.OfferId, true));
        await Assert.ThrowsAsync<IOException>(() => peer.PublishDisplayOfferAsync(old));
        await env.Vault.RevokeAsync("mac");
        await env.Vault.AddConfirmedAsync("mac", new string('2', 64));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => env.OfferCandidate!.ConfirmOnceAsync(next.OfferId, true));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => peer.PublishDisplayOfferAsync(next with { OfferId = Guid.NewGuid() }));
    }

    [Fact]
    public async Task OfferExpiresUsingHostClockAndCannotBeRevivedByClockRollback()
    {
        var clock = new OfferClock();
        await using var env = await Environment.CreateAsync(offerMode: true, offerClock: clock);
        var offer = new DisplayOfferRequest(Guid.NewGuid(), Guid.NewGuid(), "shared", "mac-screen", 1, 2, [15u, 16u]);
        await using var peer = env.Client(env.TokenText);
        await peer.PublishDisplayOfferAsync(offer);
        clock.Utc = clock.Utc.AddSeconds(31);
        await Assert.ThrowsAsync<InvalidOperationException>(() => env.OfferCandidate!.ConfirmOnceAsync(offer.OfferId, true));
        clock.Utc = clock.Utc.AddSeconds(-60);
        await Assert.ThrowsAsync<InvalidOperationException>(() => env.OfferCandidate!.ConfirmOnceAsync(offer.OfferId, true));
    }

    [Fact]
    public async Task OfferPausedAfterAuthenticationCannotCommitAfterSessionReset()
    {
        await using var env = await Environment.CreateAsync(offerMode: true);
        var offer = new DisplayOfferRequest(Guid.NewGuid(), Guid.NewGuid(), "shared", "mac-screen", 1, 2, [15u, 16u]);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        env.Server.DisplayCandidateBeforeDispatchForTest = async action =>
        { if (action == "display-offer") { entered.TrySetResult(); await release.Task; } };
        await using var peer = env.Client(env.TokenText);
        var publish = peer.PublishDisplayOfferAsync(offer);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(await env.Server.LivePreview.ResetAsync());
        }
        finally { release.TrySetResult(); }
        await Assert.ThrowsAsync<UnauthorizedAccessException>(async () => await publish);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => env.OfferCandidate!.ConfirmOnceAsync(offer.OfferId, true));
    }

    [Fact]
    public async Task CanceledResetMustNotLeaveAnEarlierOfferConfirmable()
    {
        await using var env = await Environment.CreateAsync(offerMode: true);
        var offer = new DisplayOfferRequest(Guid.NewGuid(), Guid.NewGuid(), "shared", "mac-screen", 1, 2, [15u, 16u]);
        await using var peer = env.Client(env.TokenText);
        await peer.PublishDisplayOfferAsync(offer);
        var field = typeof(DisplayOfferCandidate).GetField("gate", BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.NotNull(field);
        var gate = Assert.IsType<SemaphoreSlim>(field!.GetValue(env.OfferCandidate));
        await gate.WaitAsync();
        try
        {
            using var cancel = new CancellationTokenSource();
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => env.Server.LivePreview.ResetAsync(cancel.Token));
        }
        finally { gate.Release(); }
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => env.OfferCandidate!.ConfirmOnceAsync(offer.OfferId, true));
    }

    private sealed class OfferClock : TimeProvider
    {
        internal DateTimeOffset Utc = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Utc;
    }
    [Fact]
    public async Task LostAckResponseOnTlsCanBeInspectedByReconnectedClientWithoutReplay()
    {
        await using var env = await Environment.CreateAsync();
        var inspect = typeof(CollaborationClient).GetMethod("InspectDisplayReceiptAsync", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(inspect);
        var afterAck = typeof(CollaborationServer).GetProperty("DisplayCandidateAfterCompletionForTest", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(afterAck);
        var pending = await env.Candidate.EnqueueAsync(env.Candidate.SessionId, "desktop", "mac-screen", env.Request);
        await using var first = env.Client(env.TokenText);
        Assert.Equal(env.Request, (await first.GetStatusAsync(displayEpoch: env.Epoch)).DisplayRequest);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        afterAck.SetValue(env.Server, (Func<Task>)(async () => { entered.TrySetResult(); await release.Task; }));
        using var cancel = new CancellationTokenSource();
        try
        {
            var ack = first.CompleteDisplayRequestAsync(env.Request.Id, "acceptedUnverified", cancel.Token);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("acceptedUnverified", (await pending.Completion).Status);
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await ack);
        }
        finally { release.TrySetResult(); afterAck.SetValue(env.Server, null); }
        await using var reconnected = env.Client(env.TokenText);
        Assert.Equal("acknowledged", await (Task<string>)inspect.Invoke(reconnected, [env.Request.Id, CancellationToken.None])!);
        Assert.Equal("unknown", await (Task<string>)inspect.Invoke(reconnected, [Guid.NewGuid(), CancellationToken.None])!);
        Assert.False(await env.Candidate.TryRetireAsync(env.Candidate.SessionId));
        await Assert.ThrowsAsync<InvalidOperationException>(() => env.Candidate.EnqueueAsync(env.Candidate.SessionId, "desktop", "mac-screen", env.Request with { Id = Guid.NewGuid() }));
    }

    [Fact]
    public async Task ReceiptQueryRejectsWrongOrReplacedGrantOverTls()
    {
        await using var env = await Environment.CreateAsync();
        await env.Candidate.EnqueueAsync(env.Candidate.SessionId, "desktop", "mac-screen", env.Request);
        await using var wrong = env.Client(Convert.ToBase64String(new byte[32]));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => wrong.InspectDisplayReceiptAsync(env.Request.Id));
        await using var original = env.Client(env.TokenText);
        Assert.Equal("notDelivered", await original.InspectDisplayReceiptAsync(env.Request.Id));
        await env.Vault.RevokeAsync("mac");
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => original.InspectDisplayReceiptAsync(env.Request.Id));
        var replacement = await env.Vault.AddConfirmedAsync("mac", new string('2', 64));
        await using var newer = env.Client(replacement);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => newer.InspectDisplayReceiptAsync(env.Request.Id));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => original.InspectDisplayReceiptAsync(env.Request.Id));
    }

    [Fact]
    public async Task ReceiptQueryAfterResetRemainsDeniedAndDeliveredOperationUnresolved()
    {
        await using var env = await Environment.CreateAsync();
        var pending = await env.Candidate.EnqueueAsync(env.Candidate.SessionId, "desktop", "mac-screen", env.Request);
        await using var peer = env.Client(env.TokenText);
        Assert.Equal(env.Request, (await peer.GetStatusAsync(displayEpoch: env.Epoch)).DisplayRequest);
        Assert.Equal("deliveredUnknown", await peer.InspectDisplayReceiptAsync(env.Request.Id));
        Assert.False(await env.Server.LivePreview.ResetAsync());
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => peer.InspectDisplayReceiptAsync(env.Request.Id));
        Assert.False(pending.Completion.IsCompleted);
    }

    [Fact]
    public async Task ReceiptQueryRacingResetCannotUseRetiredSession()
    {
        await using var env = await Environment.CreateAsync();
        var pending = await env.Candidate.EnqueueAsync(env.Candidate.SessionId, "desktop", "mac-screen", env.Request);
        await using var peer = env.Client(env.TokenText);
        Assert.Equal(env.Request, (await peer.GetStatusAsync(displayEpoch: env.Epoch)).DisplayRequest);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        env.Server.DisplayCandidateBeforeDispatchForTest = async action =>
        { if (action == "display-receipt") { entered.TrySetResult(); await release.Task; } };
        var query = peer.InspectDisplayReceiptAsync(env.Request.Id);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(await env.Server.LivePreview.ResetAsync());
        }
        finally { release.TrySetResult(); }
        await Assert.ThrowsAsync<UnauthorizedAccessException>(async () => await query);
        Assert.False(pending.Completion.IsCompleted);
    }

    [Fact]
    public async Task StoppingWithDeliveredCommandDoesNotRestartThatCandidate()
    {
        await using var env = await Environment.CreateAsync();
        var pending = await env.Candidate.EnqueueAsync(env.Candidate.SessionId, "desktop", "mac-screen", env.Request);
        await using var peer = env.Client(env.TokenText);
        Assert.Equal(env.Request, (await peer.GetStatusAsync(displayEpoch: env.Epoch)).DisplayRequest);
        await Assert.ThrowsAsync<InvalidOperationException>(() => env.Server.StopAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(() => env.Server.StartAsync());
        Assert.False(pending.Completion.IsCompleted);
    }

    [Fact]
    public async Task ReceiptQueryRequiresCandidateNetworkAdmissionInsideGate()
    {
        await using var env = await Environment.CreateAsync();
        await env.Candidate.EnqueueAsync(env.Candidate.SessionId, "desktop", "mac-screen", env.Request);
        var token = Convert.FromBase64String(env.TokenText);
        try
        {
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => env.Candidate.InspectReceiptAsync(env.Candidate.SessionId, env.Request.Id, token, default, () => false));
            Assert.Equal("notDelivered", await env.Candidate.InspectReceiptAsync(env.Candidate.SessionId, env.Request.Id, token, default, () => true));
        }
        finally { CryptographicOperations.ZeroMemory(token); }
    }

    [Fact]
    public async Task VerifiedPrivateInterfaceCarriesAuthenticatedDisplayCandidate()
    {
        var address = VerifiedLanBinding.GetEligibleAddresses().FirstOrDefault();
        if (address is null) throw Xunit.Sdk.SkipException.ForSkip("需要可核验的私网物理网卡。");
        var binding = VerifiedLanBinding.VerifyCurrentNetwork(address, userApproved: true);
        await using var env = await Environment.CreateAsync(binding);
        var pending = await env.Candidate.EnqueueAsync(env.Candidate.SessionId, "desktop", "mac-screen", env.Request);
        await using var bad = env.Client(Convert.ToBase64String(new byte[32]));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => bad.GetStatusAsync(displayEpoch: env.Epoch));
        await using var good = env.Client(env.TokenText);
        Assert.Equal(env.Request, (await good.GetStatusAsync(displayEpoch: env.Epoch)).DisplayRequest);
        await good.CompleteDisplayRequestAsync(env.Request.Id, "acceptedUnverified");
        Assert.Equal("acceptedUnverified", (await pending.Completion).Status);
        Assert.Null(env.Server.ExperimentalDisplayQueue);
    }

    [Fact]
    public async Task SyntheticBindingCannotStartDisplayCandidateOrCreateProfile()
    {
        await using var env = await Environment.CreateAsync();
        var address = System.Net.IPAddress.Parse("192.168.123.45");
        var binding = VerifiedLanBinding.FromSnapshots(address, true,
            [new LanInterfaceSnapshot("fake", "fake", System.Net.NetworkInformation.NetworkInterfaceType.Ethernet,
                System.Net.NetworkInformation.OperationalStatus.Up, [address], "fake-id")]);
        var root = Path.Combine(env.path, "not-created");
        Assert.Throws<InvalidOperationException>(() => MultiPeerCollaborationEndpoint.CreateForLanDisplayCandidate(env.Vault, "mac",
            root, Path.Combine(env.path, "identity", "control", "multi-control.pem"), binding, 0, env.Candidate));
        Assert.False(Directory.Exists(root));
    }

    [Fact]
    public async Task LanDisplayCandidateStillRejectsAfterGrantRevocation()
    {
        var address = VerifiedLanBinding.GetEligibleAddresses().FirstOrDefault();
        if (address is null) throw Xunit.Sdk.SkipException.ForSkip("需要可核验的私网物理网卡。");
        var binding = VerifiedLanBinding.VerifyCurrentNetwork(address, userApproved: true);
        await using var env = await Environment.CreateAsync(binding);
        var pending = await env.Candidate.EnqueueAsync(env.Candidate.SessionId, "desktop", "mac-screen", env.Request);
        await env.Vault.RevokeAsync("mac");
        await using var old = env.Client(env.TokenText);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => old.GetStatusAsync(displayEpoch: env.Epoch));
        Assert.True(await env.Candidate.TryRetireAsync(env.Candidate.SessionId));
        Assert.Equal("notAttempted", (await pending.Completion).Status);
    }

    [Fact]
    public async Task LanResetAfterAuthenticationBeforeDeliveryRetiresOldCommand()
    {
        var address = VerifiedLanBinding.GetEligibleAddresses().FirstOrDefault();
        if (address is null) throw Xunit.Sdk.SkipException.ForSkip("需要可核验的私网物理网卡。");
        var binding = VerifiedLanBinding.VerifyCurrentNetwork(address, userApproved: true);
        await using var env = await Environment.CreateAsync(binding);
        var pending = await env.Candidate.EnqueueAsync(env.Candidate.SessionId, "desktop", "mac-screen", env.Request);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        env.Server.DisplayCandidateBeforeDispatchForTest = async action =>
        { if (action == "status") { entered.TrySetResult(); await release.Task; } };
        await using var good = env.Client(env.TokenText);
        var status = good.GetStatusAsync(displayEpoch: env.Epoch);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await env.Server.LivePreview.ResetAsync();
        release.TrySetResult();
        await Assert.ThrowsAsync<UnauthorizedAccessException>(async () => await status);
        Assert.Equal("notAttempted", (await pending.Completion).Status);
    }

    [Fact]
    public async Task LostInterfaceInsideCandidateAdmissionBlocksDeliveryAndAck()
    {
        await using var env = await Environment.CreateAsync();
        var token = Convert.FromBase64String(env.TokenText);
        try
        {
            var pending = await env.Candidate.EnqueueAsync(env.Candidate.SessionId, "desktop", "mac-screen", env.Request);
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => env.Candidate.DeliverAsync(env.Candidate.SessionId, env.Epoch, token, default, () => false));
            Assert.Equal(env.Request, await env.Candidate.DeliverAsync(env.Candidate.SessionId, env.Epoch, token, default, () => true));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => env.Candidate.CompleteAsync(env.Candidate.SessionId, env.Request.Id, "acceptedUnverified", token, default, () => false));
            Assert.False(pending.Completion.IsCompleted);
            await env.Candidate.CompleteAsync(env.Candidate.SessionId, env.Request.Id, "acceptedUnverified", token, default, () => true);
            Assert.Equal("acceptedUnverified", (await pending.Completion).Status);
        }
        finally { CryptographicOperations.ZeroMemory(token); }
    }

    [Fact]
    public async Task RealTlsDeliveryAndAckUseOnlyTheBoundCandidate()
    {
        await using var env = await Environment.CreateAsync();
        var pending = await env.Candidate.EnqueueAsync(env.Candidate.SessionId, "desktop", "mac-screen", env.Request);
        await using var bad = env.Client(Convert.ToBase64String(new byte[32]));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => bad.GetStatusAsync(displayEpoch: env.Epoch));
        await using var good = env.Client(env.TokenText);
        Assert.Equal(env.Request, (await good.GetStatusAsync(displayEpoch: env.Epoch)).DisplayRequest);
        Assert.Null((await good.GetStatusAsync(displayEpoch: env.Epoch)).DisplayRequest);
        await good.CompleteDisplayRequestAsync(env.Request.Id, "acceptedUnverified");
        await good.CompleteDisplayRequestAsync(env.Request.Id, "acceptedUnverified");
        Assert.Equal("acceptedUnverified", (await pending.Completion).Status);
        Assert.Null(env.Server.ExperimentalDisplayQueue);
        await Assert.ThrowsAsync<InvalidOperationException>(() => env.Candidate.EnqueueAsync(env.Candidate.SessionId, "desktop", "mac-screen", env.Request with { Id = Guid.NewGuid() }));
    }

    [Fact]
    public async Task ResetBetweenSessionCheckAndDeliveryCancelsOldRequest()
    {
        await using var env = await Environment.CreateAsync();
        var pending = await env.Candidate.EnqueueAsync(env.Candidate.SessionId, "desktop", "mac-screen", env.Request);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        env.Server.DisplayCandidateBeforeDispatchForTest = async action =>
        { if (action == "status") { entered.TrySetResult(); await release.Task; } };
        await using var good = env.Client(env.TokenText);
        var status = good.GetStatusAsync(displayEpoch: env.Epoch);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await env.Server.LivePreview.ResetAsync();
        release.TrySetResult();
        await Assert.ThrowsAsync<UnauthorizedAccessException>(async () => await status);
        Assert.Equal("notAttempted", (await pending.Completion).Status);
    }

    [Fact]
    public async Task ResetBetweenSessionCheckAndAckKeepsDeliveredCommandUnresolved()
    {
        await using var env = await Environment.CreateAsync();
        var pending = await env.Candidate.EnqueueAsync(env.Candidate.SessionId, "desktop", "mac-screen", env.Request);
        await using var good = env.Client(env.TokenText);
        Assert.Equal(env.Request, (await good.GetStatusAsync(displayEpoch: env.Epoch)).DisplayRequest);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        env.Server.DisplayCandidateBeforeDispatchForTest = async action =>
        { if (action == "display-complete") { entered.TrySetResult(); await release.Task; } };
        var ack = good.CompleteDisplayRequestAsync(env.Request.Id, "failed");
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.False(await env.Server.LivePreview.ResetAsync());
        release.TrySetResult();
        await Assert.ThrowsAsync<UnauthorizedAccessException>(async () => await ack);
        Assert.False(pending.Completion.IsCompleted);
        Assert.False(await env.Candidate.TryRetireAsync(env.Candidate.SessionId));
    }

    [Fact]
    public async Task RetiredTransportCannotRestartOrAttachCandidateAgain()
    {
        await using var env = await Environment.CreateAsync();
        Assert.Throws<InvalidOperationException>(() => MultiPeerCollaborationEndpoint.CreateForDisplayCandidate(env.Vault, "mac",
            Path.Combine(env.path, "second"), Path.Combine(env.path, "identity", "control", "multi-control.pem"), env.Candidate));
        Assert.Throws<InvalidOperationException>(() => env.Server.LivePreview.Reset()); // A synchronous reset cannot bypass candidate retirement.
        Assert.Throws<ArgumentException>(() => new CollaborationServer(new CollaborationServerOptions
        { ProfileDirectory = env.path, BindAddress = System.Net.IPAddress.Loopback, Port = 0, TokenProvider = _ => Task.FromResult(new byte[32]),
            EnableExperimentalDisplay = true, DisplayCandidate = env.Candidate }));
        Assert.Throws<ArgumentException>(() => new CollaborationServer(new CollaborationServerOptions
        { ProfileDirectory = env.path, BindAddress = System.Net.IPAddress.Parse("192.168.1.5"), Port = 0,
            TokenProvider = _ => Task.FromResult(new byte[32]), DisplayCandidate = env.Candidate }));
        await env.Server.StopAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => env.Server.StartAsync());
    }

    [Fact]
    public async Task RevocationAfterTlsSessionCheckStillPreventsDelivery()
    {
        await using var env = await Environment.CreateAsync();
        var pending = await env.Candidate.EnqueueAsync(env.Candidate.SessionId, "desktop", "mac-screen", env.Request);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        env.Server.DisplayCandidateBeforeDispatchForTest = async action =>
        { if (action == "status") { entered.TrySetResult(); await release.Task; } };
        await using var good = env.Client(env.TokenText);
        var status = good.GetStatusAsync(displayEpoch: env.Epoch);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await env.Vault.RevokeAsync("mac");
        await env.Vault.AddConfirmedAsync("mac", new string('2', 64));
        release.TrySetResult();
        await Assert.ThrowsAsync<UnauthorizedAccessException>(async () => await status);
        Assert.True(await env.Candidate.TryRetireAsync(env.Candidate.SessionId));
        Assert.Equal("notAttempted", (await pending.Completion).Status);
    }

    [Fact]
    public async Task RevocationAndRePairRejectOldAndNewTokenOnOldEndpoint()
    {
        await using var env = await Environment.CreateAsync();
        var pending = await env.Candidate.EnqueueAsync(env.Candidate.SessionId, "desktop", "mac-screen", env.Request);
        await env.Vault.RevokeAsync("mac");
        await using var old = env.Client(env.TokenText);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => old.GetStatusAsync(displayEpoch: env.Epoch));
        var replacement = await env.Vault.AddConfirmedAsync("mac", new string('2', 64));
        await using var newToken = env.Client(replacement);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => newToken.GetStatusAsync(displayEpoch: env.Epoch));
        Assert.True(await env.Candidate.TryRetireAsync(env.Candidate.SessionId));
        Assert.Equal("notAttempted", (await pending.Completion).Status);
    }

    private sealed class Environment : IAsyncDisposable
    {
        internal readonly string path;
        private readonly MultiPeerRuntime identity;
        public MultiDeviceCredentialVault Vault { get; }
        public CollaborationServer Server { get; }
        public GrantBoundDisplayCandidate Candidate { get; }
        public DisplayOfferCandidate? OfferCandidate { get; }
        public string TokenText { get; }
        public Guid Epoch { get; }
        public MultiPeerDisplayRequest Request { get; }
        private readonly string fingerprint;
        private readonly string host;
        private Environment(string path, MultiDeviceCredentialVault vault, MultiPeerRuntime identity, CollaborationServer server,
            GrantBoundDisplayCandidate candidate, DisplayOfferCandidate? offerCandidate, string tokenText, Guid epoch, MultiPeerDisplayRequest request, string fingerprint, string host)
        { this.path = path; Vault = vault; this.identity = identity; Server = server; Candidate = candidate; OfferCandidate = offerCandidate; TokenText = tokenText; Epoch = epoch; Request = request; this.fingerprint = fingerprint; this.host = host; }
        public static async Task<Environment> CreateAsync(VerifiedLanBinding? binding = null, bool offerMode = false, TimeProvider? offerClock = null)
        {
            var owner = Guid.NewGuid().ToString("N");
            var work = Path.GetFullPath("D:\\Projects\\nian-link\\tests\\.work");
            for (var current = work; current is not null; current = Path.GetDirectoryName(current))
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) throw new IOException("Linked test path is not allowed.");
            var path = Path.Combine(work, "tls-candidate-" + owner);
            if (!CreateDirectory(path, IntPtr.Zero)) throw new IOException("Could not create an exclusive test directory.");
            using (var marker = new FileStream(Path.Combine(path, ".tls-test-owner"), FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(marker)) writer.Write(owner);
            var vault = await MultiDeviceCredentialVault.OpenAsync(Path.Combine(path, "vault"), new WindowsCredentialProtector());
            var tokenText = await vault.AddConfirmedAsync("mac", new string('2', 64));
            var token = Convert.FromBase64String(tokenText);
            var config = new MultiScreenConfiguration("desktop", [new("mac", Convert.ToHexString(SHA256.HashData(token)))],
                [new("shared", false, [new("desktop", "desktop-screen", 15), new("mac", "mac-screen", 16)]) { AutoSwitchEnabled = true }]);
            CryptographicOperations.ZeroMemory(token);
            var epoch = Guid.NewGuid(); var candidate = GrantBoundDisplayCandidate.Create(vault, config, "shared", "mac", epoch);
            var root = Path.Combine(path, "identity");
            var identity = new MultiPeerRuntime(vault, root, "desktop", System.Net.IPAddress.Loopback, 0, 0, _ => throw new InvalidOperationException());
            var fingerprint = await identity.PrepareControlIdentityAsync(default);
            var offerCandidate = offerMode ? DisplayOfferCandidate.Create(vault, "mac", offerClock) : null;
            var server = offerMode
                ? binding is null
                    ? MultiPeerCollaborationEndpoint.CreateForDisplayOfferCandidate(vault, "mac", Path.Combine(path, "data"), Path.Combine(root, "control", "multi-control.pem"), offerCandidate!)
                    : MultiPeerCollaborationEndpoint.CreateForLanDisplayOfferCandidate(vault, "mac", Path.Combine(path, "data"), Path.Combine(root, "control", "multi-control.pem"), binding, 0, offerCandidate!)
                : binding is null
                ? MultiPeerCollaborationEndpoint.CreateForDisplayCandidate(vault, "mac", Path.Combine(path, "data"), Path.Combine(root, "control", "multi-control.pem"), candidate)
                : MultiPeerCollaborationEndpoint.CreateForLanDisplayCandidate(vault, "mac", Path.Combine(path, "data"), Path.Combine(root, "control", "multi-control.pem"), binding, 0, candidate);
            await server.StartAsync();
            return new(path, vault, identity, server, candidate, offerCandidate, tokenText, epoch,
                new(Guid.NewGuid(), epoch, "shared", 16, 15, 7, DateTimeOffset.UtcNow.AddSeconds(5)), fingerprint, binding?.Address.ToString() ?? "127.0.0.1");
        }
        public CollaborationClient Client(string token) => MultiPeerCollaborationClient.Open(new MultiPeerInvitation
        { Host = host, Port = 24801, DataPort = Server.Port, HostName = "desktop", PeerName = "mac", CertificateSha256 = fingerprint, Token = token }, true);

        [DllImport("kernel32.dll", EntryPoint = "CreateDirectoryW", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CreateDirectory(string path, IntPtr securityAttributes);

        public async ValueTask DisposeAsync()
        {
            try { await Server.DisposeAsync(); } catch (InvalidOperationException) { }
            await identity.DisposeAsync(); await Vault.DisposeAsync();
            var absolute = Path.GetFullPath(path);
            var work = Path.GetFullPath("D:\\Projects\\nian-link\\tests\\.work");
            var name = Path.GetFileName(absolute);
            if (!string.Equals(Path.GetDirectoryName(absolute), work, StringComparison.OrdinalIgnoreCase) ||
                !name.StartsWith("tls-candidate-", StringComparison.Ordinal) ||
                !Guid.TryParseExact(name["tls-candidate-".Length..], "N", out _))
                throw new IOException("Test directory is outside its designated workspace.");
            for (var current = absolute; current is not null; current = Path.GetDirectoryName(current))
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) throw new IOException("Linked test path is not allowed.");
            var markerPath = Path.Combine(absolute, ".tls-test-owner");
            if ((File.GetAttributes(markerPath) & FileAttributes.ReparsePoint) != 0 ||
                File.ReadAllText(markerPath) != name["tls-candidate-".Length..])
                throw new IOException("Test directory owner does not match.");
            var directories = new Stack<string>(); directories.Push(absolute);
            while (directories.TryPop(out var directory))
                foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
                {
                    var attributes = File.GetAttributes(entry);
                    if ((attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("Linked test data is retained.");
                    if ((attributes & FileAttributes.Directory) != 0) directories.Push(entry);
                }
            Directory.Delete(path, recursive: true);
        }
    }
}
