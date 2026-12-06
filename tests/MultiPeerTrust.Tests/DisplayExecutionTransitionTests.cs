#if DISPLAY_LINK_CANDIDATE
using System.IO;
using System.Reflection;
using DesktopToolbox.DeskLink;
using DesktopToolbox.DeskLink.Collaboration;
using DesktopToolbox.DeskLink.Coordination;
using NianLink.Windows;

namespace MultiPeerTrust.Tests;

public sealed partial class VaultTests
{
    [Fact]
    public async Task ConfirmedCurrentSetupCanBecomeOneUseInMemoryExecutionConfiguration()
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
        var initial = (await runtime.GetScreenTopologyAsync(default))!;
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
        await runtime.BindDisabledPeerScreenDraftAsync(initial, receipt, "host-monitor", 17, true, default);
        var handoff = await host.BeginHandoffAsync(receipt);
        Assert.True(await peer.PrepareHandoffAsync());
        var review = await runtime.BeginCandidateExecutionReviewAsync(receipt, handoff, default);
        review.ConfirmVisible("host");
        var result = await review.StopAndTakeAsync(default);
        Assert.Equal("host", result.VisibleDevice);
        Assert.True(Assert.Single(result.Configuration.Screens).AutoSwitchEnabled);
        Assert.False(Assert.Single(settings.GetScreenConfiguration()!.Screens).AutoSwitchEnabled);
        await Assert.ThrowsAnyAsync<Exception>(() => review.StopAndTakeAsync(default));
    }

    [Fact]
    public async Task StoppedOrUnboundReceiptCannotProduceReview()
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
        await using var client = MultiPeerCollaborationClient.Open(new MultiPeerInvitation
        { Host = "127.0.0.1", Port = runtime.ControlPort, DataPort = Assert.Single(runtime.Devices).DataPort, HostName = "host", PeerName = "one",
            CertificateSha256 = runtime.CertificateSha256!, Token = token }, true);
        var host = new WindowsDisplaySetupHostService(offer!, () => true);
        var peer = new WindowsDisplaySetupPeerService(client, () => true, (_, _) => Task.FromResult(true), () => false);
        await host.BeginAsync("shared", true); var sent = await peer.PublishAsync(new("peer-monitor", 15, []), true);
        await host.BeginChallengeAsync(sent.OfferId, true); Assert.True(await peer.RespondOnceAsync());
        var receipt = await host.ConfirmDraftAsync(sent.OfferId, true);
        var handoff = await host.BeginHandoffAsync(receipt);
        Assert.True(await peer.PrepareHandoffAsync());
        await Assert.ThrowsAnyAsync<Exception>(() => runtime.BeginCandidateExecutionReviewAsync(receipt, handoff, default));
        await runtime.StopAsync(default);
        await Assert.ThrowsAnyAsync<Exception>(() => runtime.BeginCandidateExecutionReviewAsync(receipt, handoff, default));
    }

    [Theory]
    [InlineData("revoke")]
    [InlineData("edited")]
    [InlineData("withdraw")]
    [InlineData("host-stale")]
    [InlineData("no-confirmation")]
    public async Task ReviewRejectsChangedOrUnconfirmedSetup(string reason)
    {
        await using var env = await TransitionFixture.CreateAsync();
        var review = await env.Runtime.BeginCandidateExecutionReviewAsync(env.Receipt, env.Handoff, default);
        if (reason != "no-confirmation") review.ConfirmVisible("host");
        if (reason == "revoke") await env.Vault.RevokeAsync("one");
        if (reason == "host-stale") env.HostCurrent = false;
        if (reason == "withdraw") Assert.True(await env.Peer.StopAsync());
        if (reason == "edited")
        {
            var old = env.Settings.GetScreenConfiguration()!;
            var changed = old.Screens[0] with { Attachments = [new("host", "host-monitor", 18), new("one", "peer-monitor", 15)] };
            await env.Settings.SetScreenConfigurationAsync(old with { Screens = [changed] });
        }
        await Assert.ThrowsAnyAsync<Exception>(() => review.StopAndTakeAsync(default));
        Assert.False(Assert.Single(env.Settings.GetScreenConfiguration()!.Screens).AutoSwitchEnabled);
        await Assert.ThrowsAnyAsync<Exception>(() => review.StopAndTakeAsync(default));
    }

    [Fact]
    public async Task ReviewRejectsExpiredOrInvalidVisibleDevice()
    {
        await using var env = await TransitionFixture.CreateAsync();
        var clock = new TransitionClock();
        var review = await env.Runtime.BeginCandidateExecutionReviewAsync(env.Receipt, env.Handoff, default, clock);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Task.Run(() => review.ConfirmVisible("other")));
        review.ConfirmVisible("host");
        clock.Now = clock.Now.AddSeconds(16);
        await Assert.ThrowsAnyAsync<Exception>(() => review.StopAndTakeAsync(default));
        Assert.False(Assert.Single(env.Settings.GetScreenConfiguration()!.Screens).AutoSwitchEnabled);
    }

    [Fact]
    public async Task UnfinishedSetupStopCannotProduceExecutionConfiguration()
    {
        await using var env = await TransitionFixture.CreateAsync();
        var review = await env.Runtime.BeginCandidateExecutionReviewAsync(env.Receipt, env.Handoff, default);
        review.ConfirmVisible("host");
        var field = typeof(MultiPeerRuntime).GetField("data", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var data = (List<(MultiPeerDeviceEndpoint Endpoint, CollaborationServer Server)>)field.GetValue(env.Runtime)!;
        var lifecycle = (SemaphoreSlim)typeof(CollaborationServer).GetField("displayCandidateLifecycle", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(data[0].Server)!;
        await lifecycle.WaitAsync();
        try
        {
            await Assert.ThrowsAnyAsync<Exception>(() => review.StopAndTakeAsync(default));
            Assert.False(Assert.Single(env.Settings.GetScreenConfiguration()!.Screens).AutoSwitchEnabled);
            await Assert.ThrowsAnyAsync<Exception>(() => review.StopAndTakeAsync(default));
        }
        finally { lifecycle.Release(); }
    }

    [Fact]
    public async Task SetupExpiryDuringStopCannotProduceExecutionConfiguration()
    {
        var clock = new TransitionClock();
        await using var env = await TransitionFixture.CreateAsync(clock, 25);
        var review = await env.Runtime.BeginCandidateExecutionReviewAsync(env.Receipt, env.Handoff, default, clock);
        review.ConfirmVisible("host");
        var data = (List<(MultiPeerDeviceEndpoint Endpoint, CollaborationServer Server)>)typeof(MultiPeerRuntime)
            .GetField("data", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(env.Runtime)!;
        var lifecycle = (SemaphoreSlim)typeof(CollaborationServer).GetField("displayCandidateLifecycle", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(data[0].Server)!;
        await lifecycle.WaitAsync();
        var work = review.StopAndTakeAsync(default);
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            while (env.Runtime.Devices.Count != 0) await Task.Delay(10, timeout.Token);
            clock.Now = clock.Now.AddSeconds(6);
        }
        finally { lifecycle.Release(); }
        await Assert.ThrowsAnyAsync<Exception>(() => work);
        Assert.False(Assert.Single(env.Settings.GetScreenConfiguration()!.Screens).AutoSwitchEnabled);
    }

    [Fact]
    public async Task FailedClaimAfterSealingStillRetiresRuntime()
    {
        await using var env = await TransitionFixture.CreateAsync();
        var review = await env.Runtime.BeginCandidateExecutionReviewAsync(env.Receipt, env.Handoff, default);
        review.ConfirmVisible("host");
        env.InvalidateWhenCandidateSealed = true;
        await Assert.ThrowsAnyAsync<Exception>(() => review.StopAndTakeAsync(default));
        Assert.Empty(env.Runtime.Devices);
        await Assert.ThrowsAnyAsync<Exception>(() => review.StopAndTakeAsync(default));
        Assert.False(Assert.Single(env.Settings.GetScreenConfiguration()!.Screens).AutoSwitchEnabled);
    }

    [Theory]
    [InlineData("expires")]
    [InlineData("configuration")]
    public async Task FinalGrantWaitMustNotReturnStaleExecutionSnapshot(string reason)
    {
        var clock = new TransitionClock();
        await using var env = await TransitionFixture.CreateAsync(clock);
        var review = await env.Runtime.BeginCandidateExecutionReviewAsync(env.Receipt, env.Handoff, default, clock);
        review.ConfirmVisible("host");
        var vaultGate = (SemaphoreSlim)typeof(MultiDeviceCredentialVault).GetField("gate", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(env.Vault)!;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        env.Runtime.ExecutionReviewBeforeFinalGrantForTest = async () => { await vaultGate.WaitAsync(); entered.TrySetResult(); };
        var work = review.StopAndTakeAsync(default);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        try
        {
            if (reason == "expires") clock.Now = clock.Now.AddSeconds(16);
            else
            {
                var current = env.Settings.GetScreenConfiguration()!;
                var changed = current.Screens[0] with { Attachments = [new("host", "host-monitor", 18), new("one", "peer-monitor", 15)] };
                await env.Settings.SetScreenConfigurationAsync(current with { Screens = [changed] });
            }
        }
        finally { vaultGate.Release(); }
        await Assert.ThrowsAnyAsync<Exception>(() => work);
        Assert.False(Assert.Single(env.Settings.GetScreenConfiguration()!.Screens).AutoSwitchEnabled);
    }

    private sealed class TransitionClock : TimeProvider
    {
        internal DateTimeOffset Now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class TransitionFixture : IAsyncDisposable
    {
        private readonly Fixture folder;
        private readonly CollaborationClient client;
        internal readonly MultiDeviceCredentialVault Vault;
        internal readonly MultiPeerSettingsStore Settings;
        internal readonly MultiPeerRuntime Runtime;
        internal readonly WindowsDisplaySetupHostService.ConfirmedDraft Receipt;
        internal readonly DisplaySetupHandoff Handoff;
        internal readonly WindowsDisplaySetupPeerService Peer;
        internal bool HostCurrent = true;
        internal bool InvalidateWhenCandidateSealed;
        private TransitionFixture(Fixture folder, MultiDeviceCredentialVault vault, MultiPeerSettingsStore settings,
            MultiPeerRuntime runtime, CollaborationClient client, WindowsDisplaySetupPeerService peer,
            WindowsDisplaySetupHostService.ConfirmedDraft receipt, DisplaySetupHandoff handoff)
        { this.folder = folder; Vault = vault; Settings = settings; Runtime = runtime; this.client = client; Peer = peer; Receipt = receipt; Handoff = handoff; }

        internal static async Task<TransitionFixture> CreateAsync(TransitionClock? clock = null, int setupAgeSeconds = 0)
        {
            var folder = new Fixture();
            var vault = await MultiDeviceCredentialVault.OpenAsync(folder.Path, new WindowsCredentialProtector());
            var token = await vault.AddConfirmedAsync("one", new string('1', 64));
            var settings = await MultiPeerSettingsStore.OpenDisplayCandidateAsync(Path.Combine(folder.Path, "settings"), new WindowsCredentialProtector());
            DisplayOfferCandidate? offer = null;
            var runtime = MultiPeerRuntime.CreateForLoopbackDisplaySetupCandidate(vault, Path.Combine(folder.Path, "runtime"), "host",
                _ => new StatefulKeyboard(), item => offer = DisplayOfferCandidate.Create(vault, item.Name, clock), settings);
            await runtime.StartAsync(vault.GetTrustedDevices(), default);
            await runtime.CreateScreenTopologyIfAbsentAsync([new("shared", false, [new("host", "host-monitor", 17), new("one", null, 15)])], default);
            var layout = (await runtime.GetScreenTopologyAsync(default))!;
            var client = MultiPeerCollaborationClient.Open(new MultiPeerInvitation
            { Host = "127.0.0.1", Port = runtime.ControlPort, DataPort = Assert.Single(runtime.Devices).DataPort, HostName = "host", PeerName = "one",
                CertificateSha256 = runtime.CertificateSha256!, Token = token }, true);
            TransitionFixture? result = null;
            var closedField = typeof(DisplayOfferCandidate).GetField("closeRequested", BindingFlags.NonPublic | BindingFlags.Instance)!;
            var host = new WindowsDisplaySetupHostService(offer!, () => result?.HostCurrent != false &&
                !(result?.InvalidateWhenCandidateSealed == true && (int)closedField.GetValue(offer)! != 0));
            var peer = new WindowsDisplaySetupPeerService(client, () => true, (_, _) => Task.FromResult(true), () => false);
            await host.BeginAsync("shared", true);
            if (clock is not null) clock.Now = clock.Now.AddSeconds(setupAgeSeconds);
            var sent = await peer.PublishAsync(new("peer-monitor", 15, []), true);
            await host.BeginChallengeAsync(sent.OfferId, true); Assert.True(await peer.RespondOnceAsync());
            var receipt = await host.ConfirmDraftAsync(sent.OfferId, true);
            await runtime.BindDisabledPeerScreenDraftAsync(layout, receipt, "host-monitor", 17, true, default);
            var handoff = await host.BeginHandoffAsync(receipt); Assert.True(await peer.PrepareHandoffAsync());
            return result = new(folder, vault, settings, runtime, client, peer, receipt, handoff);
        }

        public async ValueTask DisposeAsync()
        {
            await client.DisposeAsync(); await Runtime.DisposeAsync(); await Settings.DisposeAsync(); await Vault.DisposeAsync(); folder.Dispose();
        }
    }
}
#endif
