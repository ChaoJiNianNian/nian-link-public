using System.Security.Cryptography;
using System.IO;
using DesktopToolbox.DeskLink;
using DesktopToolbox.DeskLink.Collaboration;
using DesktopToolbox.DeskLink.Coordination;
using NianLink.Windows;

namespace MultiPeerTrust.Tests;

public sealed partial class VaultTests
{
    [Fact]
    public async Task WindowsSetupSharesExistingLanEndpointAndStopsWithRuntime()
    {
        var address = VerifiedLanBinding.GetEligibleAddresses().FirstOrDefault();
        if (address is null) throw Xunit.Sdk.SkipException.ForSkip("需要可核验的私网物理网卡。");
        var binding = VerifiedLanBinding.VerifyCurrentNetwork(address, true);
        using var folder = new Fixture();
        await using var vault = await MultiDeviceCredentialVault.OpenAsync(folder.Path, new WindowsCredentialProtector());
        var tokenText = await vault.AddConfirmedAsync("one", new string('1', 64));
        var token = Convert.FromBase64String(tokenText);
        var grant = Convert.ToHexString(SHA256.HashData(token));
        CryptographicOperations.ZeroMemory(token);
        var receive = Path.Combine(folder.Path, "receive");
        var shared = Path.Combine(folder.Path, "shared"); Directory.CreateDirectory(shared);
        await File.WriteAllTextAsync(Path.Combine(shared, "visible.txt"), "synthetic share");
        await using var settings = await MultiPeerSettingsStore.OpenAsync(Path.Combine(folder.Path, "settings"), new WindowsCredentialProtector());
        await settings.SetAsync(grant, new MultiPeerFileSettings(receive, [new("test-share", "test-share", shared)], ClipboardEnabled: true));
        DisplayOfferCandidate? offer = null;
        await using var runtime = MultiPeerRuntime.CreateForLanDisplaySetupCandidate(vault, Path.Combine(folder.Path, "runtime"), "host", binding,
            _ => new StatefulKeyboard(), peer => offer = DisplayOfferCandidate.Create(vault, peer.Name), settings);
        await runtime.StartAsync(vault.GetTrustedDevices(), default);
        await using var client = MultiPeerCollaborationClient.Open(new MultiPeerInvitation
        { Host = address.ToString(), Port = runtime.ControlPort, DataPort = Assert.Single(runtime.Devices).DataPort, HostName = "host", PeerName = "one",
            CertificateSha256 = runtime.CertificateSha256!, Token = tokenText }, true);
        Assert.Equal("visible.txt", Assert.Single((await client.ListSharedAsync("test-share")).Items).Name);
        var source = Path.Combine(folder.Path, "send.txt"); await File.WriteAllTextAsync(source, "synthetic received");
        Assert.Equal("synthetic received", await File.ReadAllTextAsync(Assert.Single((await client.SendFilesAsync([source])).SavedPaths)));
        await client.SetClipboardEnabledAsync(true);
        await client.PublishClipboardAsync(new(Guid.NewGuid().ToString("N"), "one", DateTimeOffset.UtcNow, "synthetic clipboard"));
        Assert.Equal("synthetic clipboard", (await runtime.GetClipboardAsync("one", default))?.Text);
        var first = Assert.IsType<DisplayOfferCandidate>(offer);
        var setup = await first.BeginWindowsSetupAsync("shared", true);
        Assert.Equal(setup, await client.GetWindowsDisplaySetupAsync());
        var proposal = new DisplayOfferRequest(Guid.NewGuid(), setup.Epoch, setup.ScreenId, "peer-screen", 0, 0, [])
            { SetupNonce = setup.Nonce, SelectedInput = 15 };
        await client.PublishDisplayOfferAsync(proposal);
        Assert.Equal(proposal.OfferId, (await first.InspectAsync())!.OfferId);
        var challenge = await first.BeginChallengeAsync(proposal.OfferId, true);
        await client.RespondDisplayOfferChallengeAsync(challenge);
        Assert.Equal(proposal.OfferId, (await first.ConfirmOnceAsync(proposal.OfferId, true)).OfferId);
        var nextSetup = await first.BeginWindowsSetupAsync("shared", true);
        var pending = proposal with { OfferId = Guid.NewGuid(), Epoch = nextSetup.Epoch, SetupNonce = nextSetup.Nonce };
        await client.PublishDisplayOfferAsync(pending);
        await runtime.StopAsync(default);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => first.ConfirmOnceAsync(pending.OfferId, true));
        await runtime.StartAsync(vault.GetTrustedDevices(), default);
        Assert.NotSame(first, offer);
        await using var next = MultiPeerCollaborationClient.Open(new MultiPeerInvitation
        { Host = address.ToString(), Port = runtime.ControlPort, DataPort = Assert.Single(runtime.Devices).DataPort, HostName = "host", PeerName = "one",
            CertificateSha256 = runtime.CertificateSha256!, Token = tokenText }, true);
        Assert.Null(await next.GetWindowsDisplaySetupAsync());
        await runtime.StopAsync(default);
    }

    [Fact]
    public async Task RuntimeSetupRejectsOfferBoundToAnotherPeerOrVault()
    {
        var address = VerifiedLanBinding.GetEligibleAddresses().FirstOrDefault();
        if (address is null) throw Xunit.Sdk.SkipException.ForSkip("需要可核验的私网物理网卡。");
        var binding = VerifiedLanBinding.VerifyCurrentNetwork(address, true);
        using var folder = new Fixture();
        await using var vault = await MultiDeviceCredentialVault.OpenAsync(folder.Path, new WindowsCredentialProtector());
        await vault.AddConfirmedAsync("one", new string('1', 64));
        await vault.AddConfirmedAsync("two", new string('2', 64));
        var wrong = DisplayOfferCandidate.Create(vault, "two");
        await using var runtime = MultiPeerRuntime.CreateForLanDisplaySetupCandidate(vault, Path.Combine(folder.Path, "runtime"), "host", binding,
            _ => new StatefulKeyboard(), _ => wrong);
        await Assert.ThrowsAnyAsync<Exception>(() => runtime.StartAsync(vault.GetTrustedDevices(), default));
        Assert.Empty(runtime.Devices);
    }

    [Fact]
    public async Task RuntimeSetupInvalidatesPendingOfferWhenApprovedInterfaceIsLost()
    {
        var address = VerifiedLanBinding.GetEligibleAddresses().FirstOrDefault();
        if (address is null) throw Xunit.Sdk.SkipException.ForSkip("需要可核验的私网物理网卡。");
        var binding = VerifiedLanBinding.VerifyCurrentNetwork(address, true);
        using var folder = new Fixture();
        await using var vault = await MultiDeviceCredentialVault.OpenAsync(folder.Path, new WindowsCredentialProtector());
        var token = await vault.AddConfirmedAsync("one", new string('1', 64));
        var offer = DisplayOfferCandidate.Create(vault, "one");
        await using var runtime = MultiPeerRuntime.CreateForLanDisplaySetupCandidate(vault, Path.Combine(folder.Path, "runtime"), "host", binding,
            _ => new StatefulKeyboard(), _ => offer);
        await runtime.StartAsync(vault.GetTrustedDevices(), default);
        await using var client = MultiPeerCollaborationClient.Open(new MultiPeerInvitation
        { Host = address.ToString(), Port = runtime.ControlPort, DataPort = Assert.Single(runtime.Devices).DataPort, HostName = "host", PeerName = "one",
            CertificateSha256 = runtime.CertificateSha256!, Token = token }, true);
        var setup = await offer.BeginWindowsSetupAsync("shared", true);
        var proposal = new DisplayOfferRequest(Guid.NewGuid(), setup.Epoch, setup.ScreenId, "peer-screen", 0, 0, [])
            { SetupNonce = setup.Nonce, SelectedInput = 15 };
        await client.PublishDisplayOfferAsync(proposal);
        Assert.False(binding.EvaluateDisplaySnapshot(() => []));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => offer.InspectAsync());
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => offer.BeginWindowsSetupAsync("shared", true));
        await Assert.ThrowsAnyAsync<Exception>(() => client.GetWindowsDisplaySetupAsync());
    }
}
