#if DISPLAY_LINK_CANDIDATE
using System.IO;
using DesktopToolbox.DeskLink;
using DesktopToolbox.DeskLink.Collaboration;
using DesktopToolbox.DeskLink.Coordination;
using NianLink.Windows;

namespace MultiPeerTrust.Tests;

public sealed partial class VaultTests
{
    [Theory]
    [InlineData("same-screen")]
    [InlineData("new-screen")]
    public async Task FreshAuthenticatedConfirmationCanRebindPreviouslyConfirmedPeer(string scenario)
    {
        var address = VerifiedLanBinding.GetEligibleAddresses().FirstOrDefault();
        if (address is null) throw Xunit.Sdk.SkipException.ForSkip("需要可核验的私网物理网卡。");
        var binding = VerifiedLanBinding.VerifyCurrentNetwork(address, true);
        using var folder = new Fixture();
        await using var vault = await MultiDeviceCredentialVault.OpenAsync(folder.Path, new WindowsCredentialProtector());
        var token = await vault.AddConfirmedAsync("one", new string('1', 64));
        await vault.AddConfirmedAsync("two", new string('2', 64));
        DisplayOfferCandidate? one = null;
        await using var runtime = MultiPeerRuntime.CreateForLanDisplaySetupCandidate(vault, Path.Combine(folder.Path, "runtime"), "host", binding,
            _ => new StatefulKeyboard(), peer => peer.Name == "one" ? one = DisplayOfferCandidate.Create(vault, peer.Name) : DisplayOfferCandidate.Create(vault, peer.Name));
        await runtime.StartAsync(vault.GetTrustedDevices(), default);
        var screen = new MultiScreenDefinition("shared", false, [new("host", "host-monitor", 17), new("one", "old-monitor", 15), new("two", "two-monitor", 18)]);
        await runtime.SetScreenTopologyAsync([screen], default);
        var layout = (await runtime.GetScreenTopologyAsync(default))!;
        var endpoint = runtime.Devices.Single(device => device.Name == "one");
        await using var client = MultiPeerCollaborationClient.Open(new MultiPeerInvitation
        { Host = address.ToString(), Port = runtime.ControlPort, DataPort = endpoint.DataPort, HostName = "host", PeerName = "one", CertificateSha256 = runtime.CertificateSha256!, Token = token }, true);
        var host = new WindowsDisplaySetupHostService(one!, () => true);
        var peer = new WindowsDisplaySetupPeerService(client, () => true, (_, _) => Task.FromResult(true), () => false);
        await host.BeginAsync("shared", true);
        var offeredId = scenario == "same-screen" ? "old-monitor" : "replacement-monitor";
        var sent = await peer.PublishAsync(new(offeredId, 15, []), true);
        await host.BeginChallengeAsync(sent.OfferId, true);
        Assert.True(await peer.RespondOnceAsync());
        var receipt = await host.ConfirmDraftAsync(sent.OfferId, true);
        await runtime.BindDisabledPeerScreenDraftAsync(layout, receipt, "host-monitor", 17, true, default);
        var saved = Assert.Single((await runtime.GetScreenTopologyAsync(default))!.Screens);
        Assert.False(saved.AutoSwitchEnabled);
        Assert.Equal(offeredId, saved.Attachments.Single(item => item.DeviceName == "one").LocalMonitorId);
        Assert.Equal("two-monitor", saved.Attachments.Single(item => item.DeviceName == "two").LocalMonitorId);
        await Assert.ThrowsAnyAsync<Exception>(() => runtime.BindDisabledPeerScreenDraftAsync(layout, receipt, "host-monitor", 17, true, default));
        await peer.StopAsync();
    }

    [Theory]
    [InlineData("unchanged")]
    [InlineData("peer-input-changed")]
    [InlineData("host-input-changed")]
    [InlineData("malicious-peer-replacement")]
    [InlineData("retain-changed-peer")]
    [InlineData("retain-after-host-change")]
    public async Task UpdatingDisabledDraftCannotKeepInvalidOrReplaceUnconfirmedPeerIdentity(string scenario)
    {
        var address = VerifiedLanBinding.GetEligibleAddresses().FirstOrDefault();
        if (address is null) throw Xunit.Sdk.SkipException.ForSkip("需要可核验的私网物理网卡。");
        var binding = VerifiedLanBinding.VerifyCurrentNetwork(address, true);
        using var folder = new Fixture();
        await using var vault = await MultiDeviceCredentialVault.OpenAsync(folder.Path, new WindowsCredentialProtector());
        await vault.AddConfirmedAsync("one", new string('1', 64));
        await vault.AddConfirmedAsync("two", new string('2', 64));
        await using var runtime = MultiPeerRuntime.CreateForLanDisplaySetupCandidate(vault, Path.Combine(folder.Path, "runtime"), "host", binding,
            _ => new StatefulKeyboard(), peer => DisplayOfferCandidate.Create(vault, peer.Name));
        await runtime.StartAsync(vault.GetTrustedDevices(), default);
        var old = new MultiScreenDefinition("shared", false, [new("host", "host-monitor", 17), new("one", "one-monitor", 15), new("two", "two-monitor", 18)]);
        await runtime.SetScreenTopologyAsync([old], default);
        var attachments = scenario switch
        {
            "peer-input-changed" => new[] { new MultiScreenAttachment("host", "host-monitor", 17), new("one", null, 16), new("two", "two-monitor", 18) },
            "host-input-changed" => new[] { new MultiScreenAttachment("host", "host-monitor", 19), new("one", null, 15), new("two", null, 18) },
            "malicious-peer-replacement" => new[] { new MultiScreenAttachment("host", "host-monitor", 17), new("one", "different-monitor", 15), new("two", "two-monitor", 18) },
            "retain-changed-peer" => new[] { new MultiScreenAttachment("host", "host-monitor", 17), new("one", "one-monitor", 16), new("two", "two-monitor", 18) },
            "retain-after-host-change" => new[] { new MultiScreenAttachment("host", "host-monitor", 19), new("one", "one-monitor", 15), new("two", "two-monitor", 18) },
            _ => old.Attachments.ToArray()
        };
        var replacement = old with { Attachments = attachments };
        if (scenario is "malicious-peer-replacement" or "retain-changed-peer" or "retain-after-host-change")
        {
            await Assert.ThrowsAnyAsync<Exception>(() => runtime.UpdateDisabledScreenDraftAsync(old, replacement, default));
            Assert.Equal("one-monitor", Assert.Single((await runtime.GetScreenTopologyAsync(default))!.Screens).Attachments.Single(item => item.DeviceName == "one").LocalMonitorId);
        }
        else
        {
            await runtime.UpdateDisabledScreenDraftAsync(old, replacement, default);
            var saved = Assert.Single((await runtime.GetScreenTopologyAsync(default))!.Screens);
            Assert.False(saved.AutoSwitchEnabled);
            Assert.Equal(scenario == "unchanged" ? "one-monitor" : null, saved.Attachments.Single(item => item.DeviceName == "one").LocalMonitorId);
            Assert.Equal(scenario == "host-input-changed" ? null : "two-monitor", saved.Attachments.Single(item => item.DeviceName == "two").LocalMonitorId);
            if (scenario != "unchanged") await Assert.ThrowsAnyAsync<Exception>(() => runtime.UpdateDisabledScreenDraftAsync(old, replacement, default));
        }
    }
}
#endif
