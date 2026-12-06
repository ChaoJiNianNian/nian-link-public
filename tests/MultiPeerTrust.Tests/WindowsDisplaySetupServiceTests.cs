#if DISPLAY_LINK_CANDIDATE
using System.IO;
using System.Reflection;
using DesktopToolbox.DeskLink.Collaboration;
using DesktopToolbox.DeskLink.Coordination;

namespace MultiPeerTrust.Tests;

public sealed partial class DisplayCandidateTransportTests
{
    private static WindowsDisplaySetupPeerService NewPeer(CollaborationClient client, Func<bool> current,
        Func<WindowsDisplaySetupSelection, CancellationToken, Task<bool>> verify) => new(client, current, verify, () => false);

    [Fact]
    public async Task SetupServicesExchangeAndConfirmOneUserReviewedOfferOverTls()
    {
        await using var env = await Environment.CreateAsync(offerMode: true);
        await using var client = env.Client(env.TokenText);
        var host = new WindowsDisplaySetupHostService(env.OfferCandidate!, () => true);
        var peer = NewPeer(client, () => true,
            (_, _) => Task.FromResult(true));
        var invite = await host.BeginAsync("shared", true);
        var sent = await peer.PublishAsync(new("peer-monitor", 15, []), true);
        Assert.Equal(invite.Epoch, sent.Epoch);
        Assert.Equal("peer-monitor", (await host.InspectAsync())!.LocalMonitorId);
        await host.BeginChallengeAsync(sent.OfferId, true);
        Assert.True(await peer.RespondOnceAsync());
        var result = await host.ConfirmAsync(sent.OfferId, true);
        Assert.Equal((uint)15, result.SelectedInput);
        Assert.True(await peer.StopAsync());
    }

    [Fact]
    public async Task EditedSelectionCannotRespondAndStopWithdrawsOffer()
    {
        await using var env = await Environment.CreateAsync(offerMode: true);
        await using var client = env.Client(env.TokenText);
        var current = true;
        var host = new WindowsDisplaySetupHostService(env.OfferCandidate!, () => true);
        var peer = NewPeer(client, () => current,
            (_, _) => Task.FromResult(true));
        await host.BeginAsync("shared", true);
        var sent = await peer.PublishAsync(new("peer-monitor", 15, []), true);
        await host.BeginChallengeAsync(sent.OfferId, true);
        current = false;
        await Assert.ThrowsAsync<InvalidOperationException>(() => peer.RespondOnceAsync());
        Assert.True(await peer.StopAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(() => host.ConfirmAsync(sent.OfferId, true));
    }

    [Fact]
    public async Task PublishedOfferMustStillMatchRedetectedMonitorBeforeAnswer()
    {
        await using var env = await Environment.CreateAsync(offerMode: true);
        await using var client = env.Client(env.TokenText);
        var detected = true;
        var host = new WindowsDisplaySetupHostService(env.OfferCandidate!, () => true);
        var peer = NewPeer(client, () => true,
            (_, _) => Task.FromResult(detected));
        await host.BeginAsync("shared", true);
        var sent = await peer.PublishAsync(new("peer-monitor", 15, []), true);
        await host.BeginChallengeAsync(sent.OfferId, true);
        detected = false;
        await Assert.ThrowsAsync<InvalidOperationException>(() => peer.RespondOnceAsync());
        Assert.True(await peer.StopAsync());
    }

    [Fact]
    public async Task HostSessionInvalidationRejectsLateConfirmation()
    {
        await using var env = await Environment.CreateAsync(offerMode: true);
        await using var client = env.Client(env.TokenText);
        var hostCurrent = true;
        var host = new WindowsDisplaySetupHostService(env.OfferCandidate!, () => hostCurrent);
        var peer = NewPeer(client, () => true, (_, _) => Task.FromResult(true));
        await host.BeginAsync("shared", true);
        var sent = await peer.PublishAsync(new("peer-monitor", 15, []), true);
        await host.BeginChallengeAsync(sent.OfferId, true);
        Assert.True(await peer.RespondOnceAsync());
        hostCurrent = false;
        await Assert.ThrowsAsync<InvalidOperationException>(() => host.ConfirmAsync(sent.OfferId, true));
        Assert.True(await peer.StopAsync());
    }

    [Fact]
    public async Task LostPublishResponseCanBeWithdrawnWithoutRepublishing()
    {
        await using var env = await Environment.CreateAsync(offerMode: true);
        await using var client = env.Client(env.TokenText);
        var host = new WindowsDisplaySetupHostService(env.OfferCandidate!, () => true);
        var peer = NewPeer(client, () => true, (_, _) => Task.FromResult(true));
        await host.BeginAsync("shared", true);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        env.Server.DisplayCandidateAfterOfferForTest = async () => { entered.TrySetResult(); await release.Task; };
        var publish = peer.PublishAsync(new("peer-monitor", 15, []), true);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await Assert.ThrowsAnyAsync<Exception>(() => publish);
        var received = await host.InspectAsync();
        Assert.NotNull(received);
        await host.BeginChallengeAsync(received.OfferId, true);
        await Assert.ThrowsAsync<InvalidOperationException>(() => peer.RespondOnceAsync());
        Assert.True(await peer.StopAsync());
        release.TrySetResult();
        Assert.Null(await host.InspectAsync());
    }

    [Fact]
    public async Task StopDuringPublicationInvalidatesBeforeLateResponseAndWithdraws()
    {
        await using var env = await Environment.CreateAsync(offerMode: true);
        await using var client = env.Client(env.TokenText);
        var host = new WindowsDisplaySetupHostService(env.OfferCandidate!, () => true);
        var peer = NewPeer(client, () => true, (_, _) => Task.FromResult(true));
        await host.BeginAsync("shared", true);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        env.Server.DisplayCandidateAfterOfferForTest = async () => { entered.TrySetResult(); await release.Task; };
        var publish = peer.PublishAsync(new("peer-monitor", 15, []), true);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var stop = peer.StopAsync();
        release.TrySetResult();
        var error = await Record.ExceptionAsync(() => publish);
        Assert.True(error is InvalidOperationException or OperationCanceledException);
        Assert.True(await stop);
        Assert.Null(await host.InspectAsync());
    }

    [Fact]
    public async Task StoppedHostTransportCannotConfirmOrClaimPeerWithdrawal()
    {
        await using var env = await Environment.CreateAsync(offerMode: true);
        await using var client = env.Client(env.TokenText);
        var host = new WindowsDisplaySetupHostService(env.OfferCandidate!, () => true);
        var peer = NewPeer(client, () => true, (_, _) => Task.FromResult(true));
        await host.BeginAsync("shared", true);
        var sent = await peer.PublishAsync(new("peer-monitor", 15, []), true);
        await host.BeginChallengeAsync(sent.OfferId, true);
        Assert.True(await peer.RespondOnceAsync());
        await env.Server.StopAsync();
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => host.ConfirmAsync(sent.OfferId, true));
        Assert.False(await peer.StopAsync());
    }

    [Fact]
    public async Task RevokedPairingCannotCompleteChallengeOrConfirm()
    {
        await using var env = await Environment.CreateAsync(offerMode: true);
        await using var client = env.Client(env.TokenText);
        var host = new WindowsDisplaySetupHostService(env.OfferCandidate!, () => true);
        var peer = NewPeer(client, () => true, (_, _) => Task.FromResult(true));
        await host.BeginAsync("shared", true);
        var sent = await peer.PublishAsync(new("peer-monitor", 15, []), true);
        await host.BeginChallengeAsync(sent.OfferId, true);
        await env.Vault.RevokeAsync("mac");
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => peer.RespondOnceAsync());
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => host.ConfirmAsync(sent.OfferId, true));
        Assert.False(await peer.StopAsync());
    }

    [Fact]
    public async Task HostFacadeCannotAcceptOfferFromReplacedInvitation()
    {
        await using var env = await Environment.CreateAsync(offerMode: true);
        await using var client = env.Client(env.TokenText);
        var staleHost = new WindowsDisplaySetupHostService(env.OfferCandidate!, () => true);
        var newHost = new WindowsDisplaySetupHostService(env.OfferCandidate!, () => true);
        var peer = NewPeer(client, () => true, (_, _) => Task.FromResult(true));
        await staleHost.BeginAsync("shared", true);
        await newHost.BeginAsync("shared", true);
        var offer = await peer.PublishAsync(new("peer-monitor", 15, []), true);
        await Assert.ThrowsAsync<InvalidOperationException>(() => staleHost.BeginChallengeAsync(offer.OfferId, true));
        await newHost.BeginChallengeAsync(offer.OfferId, true);
        Assert.True(await peer.RespondOnceAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(() => staleHost.ConfirmAsync(offer.OfferId, true));
        Assert.Equal(offer.OfferId, (await newHost.ConfirmAsync(offer.OfferId, true)).OfferId);
        Assert.True(await peer.StopAsync());
    }

    [Fact]
    public async Task SlowScreenEnumerationHasSeparateTimeoutFromNetworkAndCanAnswerChallenge()
    {
        await using var env = await Environment.CreateAsync(offerMode: true);
        await using var client = env.Client(env.TokenText);
        var host = new WindowsDisplaySetupHostService(env.OfferCandidate!, () => true);
        var peer = NewPeer(client, () => true, async (_, token) =>
            { await Task.Delay(TimeSpan.FromSeconds(3.9), token); return true; });
        await host.BeginAsync("shared", true);
        var offer = await peer.PublishAsync(new("peer-monitor", 15, []), true);
        await host.BeginChallengeAsync(offer.OfferId, true);
        Assert.True(await peer.RespondOnceAsync());
        Assert.Equal(offer.OfferId, (await host.ConfirmAsync(offer.OfferId, true)).OfferId);
        Assert.True(await peer.StopAsync());
    }

    [Fact]
    public async Task StopDuringNonCooperativeEnumerationReturnsUnknownAndRetainsFence()
    {
        await using var env = await Environment.CreateAsync(offerMode: true);
        await using var client = env.Client(env.TokenText);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var peer = NewPeer(client, () => true,
            async (_, _) => { entered.TrySetResult(); return await release.Task; });
        var host = new WindowsDisplaySetupHostService(env.OfferCandidate!, () => true);
        await host.BeginAsync("shared", true);
        var publish = peer.PublishAsync(new("peer-monitor", 15, []), true);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var stop = peer.StopAsync();
        try
        {
            Assert.False(await stop.WaitAsync(TimeSpan.FromSeconds(3)));
            Assert.True(peer.HasUnfinishedVerification);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => publish);
            await Assert.ThrowsAsync<InvalidOperationException>(() => peer.PublishAsync(new("peer-monitor", 15, []), true));
        }
        finally { release.TrySetResult(true); }
        await peer.WaitForVerificationAsync().WaitAsync(TimeSpan.FromSeconds(3));
        Assert.True(await peer.StopAsync());
    }

    [Fact]
    public async Task StopDuringHungChallengeVerificationWithdrawsButReportsUnknownUntilFinished()
    {
        await using var env = await Environment.CreateAsync(offerMode: true);
        await using var client = env.Client(env.TokenText);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var peer = NewPeer(client, () => true, async (_, _) =>
        {
            if (Interlocked.Increment(ref calls) == 1) return true;
            entered.TrySetResult(); return await release.Task;
        });
        var host = new WindowsDisplaySetupHostService(env.OfferCandidate!, () => true);
        await host.BeginAsync("shared", true);
        var offer = await peer.PublishAsync(new("peer-monitor", 15, []), true);
        await host.BeginChallengeAsync(offer.OfferId, true);
        var respond = peer.RespondOnceAsync();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var stop = peer.StopAsync();
        try
        {
            Assert.False(await stop.WaitAsync(TimeSpan.FromSeconds(3)));
            Assert.True(peer.HasUnfinishedVerification);
            Assert.Null(await host.InspectAsync());
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => respond);
        }
        finally { release.TrySetResult(true); }
        await peer.WaitForVerificationAsync().WaitAsync(TimeSpan.FromSeconds(3));
        Assert.True(await peer.StopAsync());
    }

    [Fact]
    public async Task VerificationTimeoutRetainsFenceUntilDetectorActuallyFinishes()
    {
        await using var env = await Environment.CreateAsync(offerMode: true);
        await using var client = env.Client(env.TokenText);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var peer = NewPeer(client, () => true, (_, _) =>
        {
            entered.TrySetResult();
            // Deliberately blocks before returning a Task and ignores cancellation.
            return Task.FromResult(release.Task.GetAwaiter().GetResult());
        });
        var host = new WindowsDisplaySetupHostService(env.OfferCandidate!, () => true);
        await host.BeginAsync("shared", true);
        var publish = peer.PublishAsync(new("peer-monitor", 15, []), true);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        try
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => publish.WaitAsync(TimeSpan.FromSeconds(9)));
            Assert.True(peer.HasUnfinishedVerification);
            Assert.False(await peer.StopAsync().WaitAsync(TimeSpan.FromSeconds(3)));
        }
        finally { release.TrySetResult(true); }
        await peer.WaitForVerificationAsync().WaitAsync(TimeSpan.FromSeconds(3));
        Assert.True(await peer.StopAsync());
    }

    [Fact]
    public async Task CompletedEnumerationFailureDoesNotProveItsHelperExited()
    {
        await using var env = await Environment.CreateAsync(offerMode: true);
        await using var client = env.Client(env.TokenText);
        var helperUnfinished = false;
        var host = new WindowsDisplaySetupHostService(env.OfferCandidate!, () => true);
        var peer = new WindowsDisplaySetupPeerService(client, () => true, (_, _) =>
        {
            helperUnfinished = true;
            throw new IOException("模拟检测子进程退出未确认");
        }, () => helperUnfinished);
        await host.BeginAsync("shared", true);
        await Assert.ThrowsAsync<IOException>(() => peer.PublishAsync(new("peer-monitor", 15, []), true));
        Assert.False(peer.HasUnfinishedVerification);
        Assert.False(await peer.StopAsync());
        helperUnfinished = false;
        Assert.True(await peer.StopAsync());
    }

    [Fact]
    public async Task AbsentOrFailingHelperProbeDoesNotClaimSafeStop()
    {
        await using var env = await Environment.CreateAsync(offerMode: true);
        await using var client = env.Client(env.TokenText);
        var absent = new WindowsDisplaySetupPeerService(client, () => true, (_, _) => Task.FromResult(true));
        Assert.False(await absent.StopAsync());
        var broken = new WindowsDisplaySetupPeerService(client, () => true, (_, _) => Task.FromResult(true),
            () => throw new IOException("无法检查检测子进程"));
        Assert.False(await broken.StopAsync());
    }

    [Fact]
    public async Task VerificationCannotPublishWhenHelperExitIsUnconfirmedEvenIfDetectorReturnsSuccess()
    {
        await using var env = await Environment.CreateAsync(offerMode: true);
        await using var client = env.Client(env.TokenText);
        var helperUnfinished = false;
        var host = new WindowsDisplaySetupHostService(env.OfferCandidate!, () => true);
        var peer = new WindowsDisplaySetupPeerService(client, () => true, (_, _) =>
        {
            helperUnfinished = true;
            return Task.FromResult(true);
        }, () => helperUnfinished);
        await host.BeginAsync("shared", true);
        await Assert.ThrowsAsync<InvalidOperationException>(() => peer.PublishAsync(new("peer-monitor", 15, []), true));
        Assert.Null(await host.InspectAsync());
        Assert.False(await peer.StopAsync());
        helperUnfinished = false;
        Assert.True(await peer.StopAsync());
    }

    [Fact]
    public async Task HostCancellationWithdrawsInvitationAndMakesOldFacadeUnusable()
    {
        await using var env = await Environment.CreateAsync(offerMode: true);
        await using var client = env.Client(env.TokenText);
        var host = new WindowsDisplaySetupHostService(env.OfferCandidate!, () => true);
        var invitation = await host.BeginAsync("shared", true);
        Assert.NotNull(await client.GetWindowsDisplaySetupAsync());
        Assert.True(await host.CancelAsync());
        Assert.Null(await client.GetWindowsDisplaySetupAsync());
        var late = new DisplayOfferRequest(Guid.NewGuid(), invitation.Epoch, invitation.ScreenId, "peer-screen", 0, 0, [])
            { SetupNonce = invitation.Nonce, SelectedInput = 15 };
        await Assert.ThrowsAnyAsync<Exception>(() => client.PublishDisplayOfferAsync(late));
        await Assert.ThrowsAsync<InvalidOperationException>(() => host.BeginAsync("shared", true));
        var next = new WindowsDisplaySetupHostService(env.OfferCandidate!, () => true);
        Assert.NotEqual(invitation.Nonce, (await next.BeginAsync("shared", true)).Nonce);
    }

    [Fact]
    public async Task OldHostCancellationCannotClearReplacementInvitation()
    {
        await using var env = await Environment.CreateAsync(offerMode: true);
        await using var client = env.Client(env.TokenText);
        var oldHost = new WindowsDisplaySetupHostService(env.OfferCandidate!, () => true);
        var newHost = new WindowsDisplaySetupHostService(env.OfferCandidate!, () => true);
        await oldHost.BeginAsync("shared", true);
        var replacement = await newHost.BeginAsync("shared", true);
        Assert.True(await oldHost.CancelAsync());
        Assert.Equal(replacement, await client.GetWindowsDisplaySetupAsync());
        Assert.True(await oldHost.CancelAsync());
        Assert.Equal(replacement, await client.GetWindowsDisplaySetupAsync());
        Assert.True(await newHost.CancelAsync());
    }

    [Fact]
    public async Task PendingOrCanceledHostCancellationFencesNewInvitationsUntilRetry()
    {
        await using var env = await Environment.CreateAsync(offerMode: true);
        await using var client = env.Client(env.TokenText);
        var oldHost = new WindowsDisplaySetupHostService(env.OfferCandidate!, () => true);
        await oldHost.BeginAsync("shared", true);
        var candidateGate = Assert.IsType<SemaphoreSlim>(typeof(DisplayOfferCandidate)
            .GetField("gate", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(env.OfferCandidate));
        await candidateGate.WaitAsync();
        try
        {
            using var cancellation = new CancellationTokenSource();
            var cancel = oldHost.CancelAsync(cancellation.Token);
            cancellation.Cancel();
            Assert.False(await cancel);
            var newHost = new WindowsDisplaySetupHostService(env.OfferCandidate!, () => true);
            await Assert.ThrowsAsync<InvalidOperationException>(() => newHost.BeginAsync("shared", true));
        }
        finally { candidateGate.Release(); }
        Assert.True(await oldHost.CancelAsync());
        Assert.Null(await client.GetWindowsDisplaySetupAsync());
    }

    [Fact]
    public async Task HostCancelDuringBeginDiscardsInFlightInvitationEvenAfterUiInvalidates()
    {
        await using var env = await Environment.CreateAsync(offerMode: true);
        await using var client = env.Client(env.TokenText);
        var current = true;
        var host = new WindowsDisplaySetupHostService(env.OfferCandidate!, () => current);
        var vaultGate = Assert.IsType<SemaphoreSlim>(typeof(DesktopToolbox.DeskLink.MultiDeviceCredentialVault)
            .GetField("gate", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(env.Vault));
        var candidateGate = Assert.IsType<SemaphoreSlim>(typeof(DisplayOfferCandidate)
            .GetField("gate", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(env.OfferCandidate));
        await vaultGate.WaitAsync();
        Task<WindowsDisplaySetupInvitation>? begin = null;
        Task<bool>? cancel = null;
        try
        {
            begin = host.BeginAsync("shared", true);
            await Task.Run(async () => { while (candidateGate.CurrentCount != 0) await Task.Delay(5); }).WaitAsync(TimeSpan.FromSeconds(3));
            current = false;
            cancel = host.CancelAsync();
        }
        finally { vaultGate.Release(); }
        await Assert.ThrowsAsync<InvalidOperationException>(() => begin!);
        Assert.True(await cancel!);
        Assert.Null(await client.GetWindowsDisplaySetupAsync());
    }

    [Fact]
    public async Task StopDoesNotHangOnNonCooperativeHelperStatusProbe()
    {
        await using var env = await Environment.CreateAsync(offerMode: true);
        await using var client = env.Client(env.TokenText);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var peer = new WindowsDisplaySetupPeerService(client, () => true, (_, _) => Task.FromResult(true), () =>
        {
            if (Interlocked.Increment(ref calls) == 1) { entered.TrySetResult(); release.Task.GetAwaiter().GetResult(); }
            return false;
        });
        var stopping = Task.Run(() => peer.StopAsync());
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        try
        {
            Assert.False(await stopping.WaitAsync(TimeSpan.FromSeconds(3)));
            Assert.True(peer.HasUnfinishedHelperProbe);
        }
        finally { release.TrySetResult(); }
        await peer.WaitForHelperProbeAsync().WaitAsync(TimeSpan.FromSeconds(3));
        Assert.True(await peer.StopAsync());
    }

    [Fact]
    public async Task StopDoesNotHangWhenEnumerationIsWaitingForHelperStatusProbe()
    {
        await using var env = await Environment.CreateAsync(offerMode: true);
        await using var client = env.Client(env.TokenText);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var peer = new WindowsDisplaySetupPeerService(client, () => true, (_, _) => Task.FromResult(true), () =>
        {
            if (Interlocked.Increment(ref calls) == 1) { entered.TrySetResult(); release.Task.GetAwaiter().GetResult(); }
            return false;
        });
        var publish = Task.Run(() => peer.PublishAsync(new("peer-monitor", 15, []), true));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        try
        {
            Assert.False(await peer.StopAsync().WaitAsync(TimeSpan.FromSeconds(3)));
            Assert.True(peer.HasUnfinishedHelperProbe);
        }
        finally { release.TrySetResult(); }
        await peer.WaitForHelperProbeAsync().WaitAsync(TimeSpan.FromSeconds(3));
        try { await publish; } catch (Exception) { }
        Assert.True(await peer.StopAsync());
    }

    [Fact]
    public async Task HostCancellationTimesOutSafelyWhenBeginHoldsSessionGate()
    {
        await using var env = await Environment.CreateAsync(offerMode: true);
        var host = new WindowsDisplaySetupHostService(env.OfferCandidate!, () => true);
        var vaultGate = Assert.IsType<SemaphoreSlim>(typeof(DesktopToolbox.DeskLink.MultiDeviceCredentialVault)
            .GetField("gate", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(env.Vault));
        var candidateGate = Assert.IsType<SemaphoreSlim>(typeof(DisplayOfferCandidate)
            .GetField("gate", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(env.OfferCandidate));
        await vaultGate.WaitAsync();
        Task<WindowsDisplaySetupInvitation>? begin = null;
        Task<bool>? cancel = null;
        try
        {
            begin = host.BeginAsync("shared", true);
            await Task.Run(async () => { while (candidateGate.CurrentCount != 0) await Task.Delay(5); }).WaitAsync(TimeSpan.FromSeconds(3));
            cancel = host.CancelAsync();
            Assert.False(await cancel.WaitAsync(TimeSpan.FromSeconds(3)));
            var next = new WindowsDisplaySetupHostService(env.OfferCandidate!, () => true);
            await Assert.ThrowsAsync<InvalidOperationException>(() => next.BeginAsync("shared", true));
        }
        finally { vaultGate.Release(); }
        await Assert.ThrowsAsync<InvalidOperationException>(() => begin!);
        Assert.True(await host.CancelAsync());
    }
}
#endif
