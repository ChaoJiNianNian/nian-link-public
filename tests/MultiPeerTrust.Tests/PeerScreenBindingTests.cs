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
    public async Task ConfirmedOfferCanOnlyBindAnUnchangedDisabledDraftOnce()
    {
        var address = VerifiedLanBinding.GetEligibleAddresses().FirstOrDefault();
        if (address is null) throw Xunit.Sdk.SkipException.ForSkip("需要可核验的私网物理网卡。");
        var binding = VerifiedLanBinding.VerifyCurrentNetwork(address, true);
        using var folder = new Fixture();
        await using var vault = await MultiDeviceCredentialVault.OpenAsync(folder.Path, new WindowsCredentialProtector());
        var token = await vault.AddConfirmedAsync("one", new string('1', 64));
        DisplayOfferCandidate? offer = null;
        await using var settings = await MultiPeerSettingsStore.OpenAsync(Path.Combine(folder.Path, "settings"), new WindowsCredentialProtector());
        await using var runtime = MultiPeerRuntime.CreateForLanDisplaySetupCandidate(vault, Path.Combine(folder.Path, "runtime"), "host", binding,
            _ => new StatefulKeyboard(), peer => offer = DisplayOfferCandidate.Create(vault, peer.Name), settings);
        await runtime.StartAsync(vault.GetTrustedDevices(), default);
        var screen = new MultiScreenDefinition("shared", false, [new("host", "host-monitor", 17), new("one", null, 15)]);
        var other = new MultiScreenDefinition("built-in", true, [new("host", "host-built-in", null)]);
        await runtime.CreateScreenTopologyIfAbsentAsync([screen, other], default);
        var original = (await runtime.GetScreenTopologyAsync(default))!;
        await using var client = MultiPeerCollaborationClient.Open(new MultiPeerInvitation
        { Host = address.ToString(), Port = runtime.ControlPort, DataPort = Assert.Single(runtime.Devices).DataPort, HostName = "host", PeerName = "one",
            CertificateSha256 = runtime.CertificateSha256!, Token = token }, true);
        var host = new WindowsDisplaySetupHostService(offer!, () => true);
        var peer = new WindowsDisplaySetupPeerService(client, () => true, (_, _) => Task.FromResult(true), () => false);
        await host.BeginAsync("shared", true);
        var sent = await peer.PublishAsync(new("peer-monitor", 15, []), true);
        await host.BeginChallengeAsync(sent.OfferId, true);
        Assert.True(await peer.RespondOnceAsync());
        var receipt = await host.ConfirmDraftAsync(sent.OfferId, true);
        await runtime.BindDisabledPeerScreenDraftAsync(original, receipt, "host-monitor", 17, true, default);
        var updated = (await runtime.GetScreenTopologyAsync(default))!;
        var saved = updated.Screens.Single(item => item.ScreenId == "shared");
        Assert.False(saved.AutoSwitchEnabled);
        Assert.Equal("peer-monitor", saved.Attachments.Single(item => item.DeviceName == "one").LocalMonitorId);
        Assert.True(MultiPeerSettingsStore.SameScreen(other, updated.Screens.Single(item => item.ScreenId == "built-in")));
        await Assert.ThrowsAnyAsync<Exception>(() => runtime.BindDisabledPeerScreenDraftAsync(original, receipt, "host-monitor", 17, true, default));
        Assert.True(await peer.StopAsync());
        await runtime.StopAsync(default);
    }

    [Theory]
    [InlineData("withdraw")]
    [InlineData("revoke")]
    [InlineData("host-edited")]
    [InlineData("new-invitation")]
    [InlineData("wrong-input")]
    [InlineData("unapproved")]
    [InlineData("stale-layout")]
    public async Task InvalidatedOrIncorrectConfirmationDoesNotChangeDraft(string scenario)
    {
        var address = VerifiedLanBinding.GetEligibleAddresses().FirstOrDefault();
        if (address is null) throw Xunit.Sdk.SkipException.ForSkip("需要可核验的私网物理网卡。");
        var binding = VerifiedLanBinding.VerifyCurrentNetwork(address, true);
        using var folder = new Fixture();
        await using var vault = await MultiDeviceCredentialVault.OpenAsync(folder.Path, new WindowsCredentialProtector());
        var token = await vault.AddConfirmedAsync("one", new string('1', 64));
        DisplayOfferCandidate? candidate = null;
        await using var settings = await MultiPeerSettingsStore.OpenAsync(Path.Combine(folder.Path, "settings"), new WindowsCredentialProtector());
        await using var runtime = MultiPeerRuntime.CreateForLanDisplaySetupCandidate(vault, Path.Combine(folder.Path, "runtime"), "host", binding,
            _ => new StatefulKeyboard(), peer => candidate = DisplayOfferCandidate.Create(vault, peer.Name), settings);
        await runtime.StartAsync(vault.GetTrustedDevices(), default);
        await runtime.CreateScreenTopologyIfAbsentAsync([new("shared", false, [new("host", "host-monitor", 17), new("one", null, 15)])], default);
        var original = (await runtime.GetScreenTopologyAsync(default))!;
        await using var client = MultiPeerCollaborationClient.Open(new MultiPeerInvitation
        { Host = address.ToString(), Port = runtime.ControlPort, DataPort = Assert.Single(runtime.Devices).DataPort, HostName = "host", PeerName = "one",
            CertificateSha256 = runtime.CertificateSha256!, Token = token }, true);
        var current = true;
        var host = new WindowsDisplaySetupHostService(candidate!, () => current);
        var peer = new WindowsDisplaySetupPeerService(client, () => true, (_, _) => Task.FromResult(true), () => false);
        await host.BeginAsync("shared", true);
        var sent = await peer.PublishAsync(new("peer-monitor", 15, []), true);
        await host.BeginChallengeAsync(sent.OfferId, true);
        Assert.True(await peer.RespondOnceAsync());
        var receipt = await host.ConfirmDraftAsync(sent.OfferId, true);
        if (scenario == "withdraw") Assert.True(await peer.StopAsync());
        if (scenario == "revoke") await vault.RevokeAsync("one");
        if (scenario == "host-edited") current = false;
        if (scenario == "new-invitation") await candidate!.BeginWindowsSetupAsync("shared", true);
        if (scenario == "stale-layout")
        {
            var old = Assert.Single(original.Screens);
            await runtime.UpdateDisabledScreenDraftAsync(old, old with { Attachments = [new("host", "host-monitor", 17), new("one", null, 16)] }, default);
        }
        await Assert.ThrowsAnyAsync<Exception>(() => runtime.BindDisabledPeerScreenDraftAsync(original, receipt,
            "host-monitor", scenario == "wrong-input" ? 16u : 17u, scenario != "unapproved", default));
        var layout = await runtime.GetScreenTopologyAsync(default);
        if (scenario == "revoke")
        {
            Assert.DoesNotContain("one", layout!.Peers);
            Assert.DoesNotContain(layout.Screens.SelectMany(screen => screen.Attachments), item => item.DeviceName == "one");
        }
        else
        {
            var screen = Assert.Single(layout!.Screens);
            Assert.False(screen.AutoSwitchEnabled);
            Assert.Null(screen.Attachments.Single(item => item.DeviceName == "one").LocalMonitorId);
        }
    }

    [Fact]
    public async Task RevocationWhileWritingLeavesOnlyAnUnboundDisabledDraft()
    {
        var address = VerifiedLanBinding.GetEligibleAddresses().FirstOrDefault();
        if (address is null) throw Xunit.Sdk.SkipException.ForSkip("需要可核验的私网物理网卡。");
        var binding = VerifiedLanBinding.VerifyCurrentNetwork(address, true);
        using var folder = new Fixture();
        await using var vault = await MultiDeviceCredentialVault.OpenAsync(folder.Path, new WindowsCredentialProtector());
        var token = await vault.AddConfirmedAsync("one", new string('1', 64));
        var protector = new BlockingScreenProtector();
        DisplayOfferCandidate? candidate = null;
        await using var settings = await MultiPeerSettingsStore.OpenAsync(Path.Combine(folder.Path, "settings"), protector);
        await using var runtime = MultiPeerRuntime.CreateForLanDisplaySetupCandidate(vault, Path.Combine(folder.Path, "runtime"), "host", binding,
            _ => new StatefulKeyboard(), peer => candidate = DisplayOfferCandidate.Create(vault, peer.Name), settings);
        await runtime.StartAsync(vault.GetTrustedDevices(), default);
        await runtime.CreateScreenTopologyIfAbsentAsync([new("shared", false, [new("host", "host-monitor", 17), new("one", null, 15)])], default);
        var original = (await runtime.GetScreenTopologyAsync(default))!;
        await using var client = MultiPeerCollaborationClient.Open(new MultiPeerInvitation
        { Host = address.ToString(), Port = runtime.ControlPort, DataPort = Assert.Single(runtime.Devices).DataPort, HostName = "host", PeerName = "one",
            CertificateSha256 = runtime.CertificateSha256!, Token = token }, true);
        var host = new WindowsDisplaySetupHostService(candidate!, () => true);
        var peer = new WindowsDisplaySetupPeerService(client, () => true, (_, _) => Task.FromResult(true), () => false);
        await host.BeginAsync("shared", true);
        var sent = await peer.PublishAsync(new("peer-monitor", 15, []), true);
        await host.BeginChallengeAsync(sent.OfferId, true);
        Assert.True(await peer.RespondOnceAsync());
        var receipt = await host.ConfirmDraftAsync(sent.OfferId, true);
        protector.BlockNext = true;
        var save = Task.Run(() => runtime.BindDisabledPeerScreenDraftAsync(original, receipt, "host-monitor", 17, true, default));
        try
        {
            await protector.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await vault.RevokeAsync("one");
        }
        finally { protector.Release.Set(); }
        await Assert.ThrowsAnyAsync<Exception>(() => save);
        var safe = await runtime.GetScreenTopologyAsync(default);
        Assert.DoesNotContain("one", safe!.Peers);
        Assert.DoesNotContain(safe.Screens.SelectMany(screen => screen.Attachments), item => item.DeviceName == "one");
        var persisted = settings.GetScreenConfiguration();
        Assert.NotNull(persisted);
        Assert.False(Assert.Single(persisted!.Screens).AutoSwitchEnabled);
    }
}
#endif
