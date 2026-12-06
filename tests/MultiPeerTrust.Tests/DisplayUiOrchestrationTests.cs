#if DISPLAY_LINK_CANDIDATE
using System.IO;
using DesktopToolbox.DeskLink;
using DesktopToolbox.DeskLink.Collaboration;
using DesktopToolbox.DeskLink.Coordination;
using NianLink.Windows;

namespace MultiPeerTrust.Tests;

public sealed partial class VaultTests
{
    [Fact]
    public async Task PreparedDisplayStatusExpiresWithTheOriginalSetup()
    {
        var clock = new TransitionClock();
        await using var env = await TransitionFixture.CreateAsync(clock);
        var offer = await env.Runtime.BeginCandidateGuardRegistrationAsync(env.Receipt, env.Handoff, default);
        Assert.NotNull(await env.Peer.RegisterGuardAsync((_, _) => Task.FromResult(true)));
        var registration = await env.Runtime.GetCandidateGuardRegistrationAsync(env.Receipt, env.Handoff, offer, default);
        Assert.True(await env.Peer.IsExecutionPreparationCurrentAsync(default));
        clock.Now = clock.Now.AddSeconds(31);
        Assert.False(await env.Peer.IsExecutionPreparationCurrentAsync(default));
        await Assert.ThrowsAnyAsync<Exception>(() => env.Runtime.GetCandidateGuardRegistrationAsync(env.Receipt, env.Handoff, registration.Offer, default));
    }

    [Fact]
    public async Task PreparedDisplayStatusStopsWhenPeerAuthorizationIsRevoked()
    {
        await using var env = await TransitionFixture.CreateAsync();
        await env.Runtime.BeginCandidateGuardRegistrationAsync(env.Receipt, env.Handoff, default);
        Assert.NotNull(await env.Peer.RegisterGuardAsync((_, _) => Task.FromResult(true)));
        Assert.True(await env.Peer.IsExecutionPreparationCurrentAsync(default));
        await env.Vault.RevokeAsync("one");
        Assert.False(await env.Peer.IsExecutionPreparationCurrentAsync(default));
    }

    [Fact]
    public async Task WindowOrchestrationCompletesHandoffAndRegistersThePeerGuard()
    {
        using var folder = new Fixture();
        await using var vault = await MultiDeviceCredentialVault.OpenAsync(folder.Path, new WindowsCredentialProtector());
        var token = await vault.AddConfirmedAsync("one", new string('1', 64));
        DisplayOfferCandidate? offer = null;
        await using var settings = await MultiPeerSettingsStore.OpenDisplayCandidateAsync(Path.Combine(folder.Path, "settings"), new WindowsCredentialProtector());
        await using var runtime = MultiPeerRuntime.CreateForLoopbackDisplaySetupCandidate(vault, Path.Combine(folder.Path, "runtime"), "host",
            _ => new StatefulKeyboard(), peer => offer = DisplayOfferCandidate.Create(vault, peer.Name), settings);
        await runtime.StartAsync(vault.GetTrustedDevices(), default);
        await runtime.CreateScreenTopologyIfAbsentAsync([new("shared", false, [new("host", "host-monitor", 17), new("one", null, 15)])], default);
        var draft = (await runtime.GetScreenTopologyAsync(default))!;
        await using var client = MultiPeerCollaborationClient.Open(new MultiPeerInvitation
        { Host = "127.0.0.1", Port = runtime.ControlPort, DataPort = Assert.Single(runtime.Devices).DataPort, HostName = "host", PeerName = "one",
          CertificateSha256 = runtime.CertificateSha256!, Token = token }, true);
        var host = new WindowsDisplaySetupHostService(offer!, () => true);
        var peer = new WindowsDisplaySetupPeerService(client, () => true, (_, _) => Task.FromResult(true), () => false);
        await host.BeginAsync("shared", true);
        var sent = await peer.PublishAsync(new("peer-monitor", 15, []), true);
        await host.BeginChallengeAsync(sent.OfferId, true);
        Assert.True(await peer.RespondOnceAsync());
        var receipt = await host.ConfirmDraftAsync(sent.OfferId, true);
        await runtime.BindDisabledPeerScreenDraftAsync(draft, receipt, "host-monitor", 17, true, default);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var pending = host.PrepareRegisteredExecutionAsync(runtime, receipt, timeout.Token);
        MultiPeerDisplayCommandGuard? guard = null;
        while (guard is null && !pending.IsCompleted)
        {
            guard = await peer.AdvanceExecutionPreparationAsync((_, _) => Task.FromResult(true), timeout.Token);
            if (guard is null) await Task.Delay(50, timeout.Token);
        }
        var result = await pending;
        Assert.NotNull(guard);
        Assert.Equal(guard!.Epoch, result.Registration.Epoch);
        Assert.False(Assert.Single(settings.GetScreenConfiguration()!.Screens).AutoSwitchEnabled);
    }
}

public sealed partial class DisplayCandidateTransportTests
{
    [Fact]
    public async Task PeerPollingBeforeHostProposalDoesNotConsumeItsSetup()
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
        Assert.Null(await peer.AdvanceExecutionPreparationAsync((_, _) => Task.FromResult(true), default));
        var handoff = await host.BeginHandoffAsync(receipt);
        Assert.Null(await peer.AdvanceExecutionPreparationAsync((_, _) => Task.FromResult(true), default));
        Assert.True(await host.IsHandoffReadyAsync(handoff));
        var proposal = await env.OfferCandidate!.BeginGuardOfferAsync(handoff, "host", "mac", 17, default);
        var guard = await peer.AdvanceExecutionPreparationAsync((offer, _) => Task.FromResult(offer == proposal), default);
        Assert.NotNull(guard);
        Assert.Equal(guard!.Epoch, (await env.OfferCandidate.InspectGuardRegistrationAsync(proposal, default))!.Epoch);
    }
}
#endif
