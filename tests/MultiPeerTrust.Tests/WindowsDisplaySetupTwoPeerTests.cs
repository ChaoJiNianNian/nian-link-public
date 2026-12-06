using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using DesktopToolbox.DeskLink;
using DesktopToolbox.DeskLink.Collaboration;
using DesktopToolbox.DeskLink.Coordination;
using NianLink.Windows;

namespace MultiPeerTrust.Tests;

public sealed partial class VaultTests
{
    [Fact]
    public async Task TwoPeersHaveIndependentLanOffersTokensAndSharedDirectories()
    {
        var address = VerifiedLanBinding.GetEligibleAddresses().FirstOrDefault();
        if (address is null) throw Xunit.Sdk.SkipException.ForSkip("需要可核验的私网物理网卡。");
        var binding = VerifiedLanBinding.VerifyCurrentNetwork(address, true);
        using var folder = new Fixture();
        await using var vault = await MultiDeviceCredentialVault.OpenAsync(folder.Path, new WindowsCredentialProtector());
        var oneToken = await vault.AddConfirmedAsync("one", new string('1', 64));
        var twoToken = await vault.AddConfirmedAsync("two", new string('2', 64));
        static string Grant(string encoded)
        {
            var bytes = Convert.FromBase64String(encoded);
            try { return Convert.ToHexString(SHA256.HashData(bytes)); }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }
        var oneShare = Path.Combine(folder.Path, "share-one");
        var twoShare = Path.Combine(folder.Path, "share-two");
        Directory.CreateDirectory(oneShare); Directory.CreateDirectory(twoShare);
        await File.WriteAllTextAsync(Path.Combine(oneShare, "one.txt"), "one");
        await File.WriteAllTextAsync(Path.Combine(twoShare, "two.txt"), "two");
        await using var settings = await MultiPeerSettingsStore.OpenAsync(Path.Combine(folder.Path, "settings"), new WindowsCredentialProtector());
        await settings.SetAsync(Grant(oneToken), new MultiPeerFileSettings(Shares: [new("one-share", "one-share", oneShare)]));
        await settings.SetAsync(Grant(twoToken), new MultiPeerFileSettings(Shares: [new("two-share", "two-share", twoShare)]));
        var offers = new Dictionary<string, DisplayOfferCandidate>(StringComparer.Ordinal);
        await using var runtime = MultiPeerRuntime.CreateForLanDisplaySetupCandidate(vault, Path.Combine(folder.Path, "runtime"), "host", binding,
            _ => new StatefulKeyboard(), peer => offers[peer.Name] = DisplayOfferCandidate.Create(vault, peer.Name), settings);
        await runtime.StartAsync(vault.GetTrustedDevices(), default);
        CollaborationClient Client(string peer, string token) => MultiPeerCollaborationClient.Open(new MultiPeerInvitation
        { Host = address.ToString(), Port = runtime.ControlPort, DataPort = runtime.Devices.Single(x => x.Name == peer).DataPort,
          HostName = "host", PeerName = peer, CertificateSha256 = runtime.CertificateSha256!, Token = token }, true);
        await using var one = Client("one", oneToken);
        await using var two = Client("two", twoToken);
        await using var wrongOne = Client("one", twoToken);
        await using var wrongTwo = Client("two", oneToken);
        var invitations = await Task.WhenAll(offers["one"].BeginWindowsSetupAsync("screen-one", true), offers["two"].BeginWindowsSetupAsync("screen-two", true));
        var observed = await Task.WhenAll(one.GetWindowsDisplaySetupAsync(), two.GetWindowsDisplaySetupAsync());
        Assert.Equal(invitations[0], observed[0]); Assert.Equal(invitations[1], observed[1]);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => wrongOne.GetWindowsDisplaySetupAsync());
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => wrongTwo.GetWindowsDisplaySetupAsync());
        Assert.Equal("one.txt", Assert.Single((await one.ListSharedAsync("one-share")).Items).Name);
        Assert.Equal("two.txt", Assert.Single((await two.ListSharedAsync("two-share")).Items).Name);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => one.ListSharedAsync("two-share"));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => two.ListSharedAsync("one-share"));
        DisplayOfferRequest Proposal(WindowsDisplaySetupInvitation invitation, string monitor, uint input) =>
            new(Guid.NewGuid(), invitation.Epoch, invitation.ScreenId, monitor, 0, 0, [])
                { SetupNonce = invitation.Nonce, SelectedInput = input };
        var first = Proposal(invitations[0], "one-screen", 15);
        var second = Proposal(invitations[1], "two-screen", 17);
        await Assert.ThrowsAsync<IOException>(() => one.PublishDisplayOfferAsync(second));
        await Assert.ThrowsAsync<IOException>(() => two.PublishDisplayOfferAsync(first));
        await Task.WhenAll(one.PublishDisplayOfferAsync(first), two.PublishDisplayOfferAsync(second));
        Assert.Equal(first.OfferId, (await offers["one"].InspectAsync())!.OfferId);
        Assert.Equal(second.OfferId, (await offers["two"].InspectAsync())!.OfferId);
        var challenges = await Task.WhenAll(offers["one"].BeginChallengeAsync(first.OfferId, true), offers["two"].BeginChallengeAsync(second.OfferId, true));
        await Assert.ThrowsAsync<IOException>(() => one.RespondDisplayOfferChallengeAsync(challenges[1]));
        await Assert.ThrowsAsync<IOException>(() => two.RespondDisplayOfferChallengeAsync(challenges[0]));
        await Task.WhenAll(one.RespondDisplayOfferChallengeAsync(challenges[0]), two.RespondDisplayOfferChallengeAsync(challenges[1]));
        var confirmed = await Task.WhenAll(offers["one"].ConfirmOnceAsync(first.OfferId, true), offers["two"].ConfirmOnceAsync(second.OfferId, true));
        Assert.Equal("one-screen", confirmed[0].LocalMonitorId); Assert.Equal("two-screen", confirmed[1].LocalMonitorId);
        await runtime.StopAsync(default);

    }

    [Fact]
    public async Task StopInvalidatesARequestPausedBeforePublicationOnOnePeer()
    {
        var address = VerifiedLanBinding.GetEligibleAddresses().FirstOrDefault();
        if (address is null) throw Xunit.Sdk.SkipException.ForSkip("需要可核验的私网物理网卡。");
        var binding = VerifiedLanBinding.VerifyCurrentNetwork(address, true);
        using var folder = new Fixture();
        await using var vault = await MultiDeviceCredentialVault.OpenAsync(folder.Path, new WindowsCredentialProtector());
        await vault.AddConfirmedAsync("one", new string('1', 64));
        var token = await vault.AddConfirmedAsync("two", new string('2', 64));
        var offers = new Dictionary<string, DisplayOfferCandidate>(StringComparer.Ordinal);
        await using var runtime = MultiPeerRuntime.CreateForLanDisplaySetupCandidate(vault, Path.Combine(folder.Path, "runtime"), "host", binding,
            _ => new StatefulKeyboard(), peer => offers[peer.Name] = DisplayOfferCandidate.Create(vault, peer.Name));
        await runtime.StartAsync(vault.GetTrustedDevices(), default);
        await using var client = MultiPeerCollaborationClient.Open(new MultiPeerInvitation
        { Host = address.ToString(), Port = runtime.ControlPort, DataPort = runtime.Devices.Single(x => x.Name == "two").DataPort,
          HostName = "host", PeerName = "two", CertificateSha256 = runtime.CertificateSha256!, Token = token }, true);
        var setup = await offers["two"].BeginWindowsSetupAsync("screen-two", true);
        var proposal = new DisplayOfferRequest(Guid.NewGuid(), setup.Epoch, setup.ScreenId, "two-screen", 0, 0, [])
            { SetupNonce = setup.Nonce, SelectedInput = 17 };
        var field = typeof(MultiPeerRuntime).GetField("data", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var endpoints = (List<(MultiPeerDeviceEndpoint Endpoint, CollaborationServer Server)>)field.GetValue(runtime)!;
        var endpoint = endpoints.Single(x => x.Endpoint.Name == "two").Server;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        endpoint.DisplayCandidateBeforeDispatchForTest = async action =>
        { if (action == "display-offer") { entered.TrySetResult(); await release.Task; } };
        var publish = client.PublishDisplayOfferAsync(proposal);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var stop = runtime.StopAsync(default);
        try
        {
            var closed = typeof(DisplayOfferCandidate).GetField("closeRequested", BindingFlags.NonPublic | BindingFlags.Instance)!;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while ((int)closed.GetValue(offers["two"])! == 0) await Task.Delay(10, timeout.Token);
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => offers["two"].InspectAsync());
        }
        finally { release.TrySetResult(); }
        await Assert.ThrowsAnyAsync<Exception>(() => publish);
        await stop.WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => offers["two"].ConfirmOnceAsync(proposal.OfferId, true));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => offers["one"].BeginWindowsSetupAsync("screen-one", true));
    }

    [Fact]
    public async Task RuntimeStopMustInvalidateBothPeersBeforeWaitingForOneEndpoint()
    {
        var address = VerifiedLanBinding.GetEligibleAddresses().FirstOrDefault();
        if (address is null) throw Xunit.Sdk.SkipException.ForSkip("需要可核验的私网物理网卡。");
        var binding = VerifiedLanBinding.VerifyCurrentNetwork(address, true);
        using var folder = new Fixture();
        await using var vault = await MultiDeviceCredentialVault.OpenAsync(folder.Path, new WindowsCredentialProtector());
        var oneToken = await vault.AddConfirmedAsync("one", new string('1', 64));
        await vault.AddConfirmedAsync("two", new string('2', 64));
        var offers = new Dictionary<string, DisplayOfferCandidate>(StringComparer.Ordinal);
        await using var runtime = MultiPeerRuntime.CreateForLanDisplaySetupCandidate(vault, Path.Combine(folder.Path, "runtime"), "host", binding,
            _ => new StatefulKeyboard(), peer => offers[peer.Name] = DisplayOfferCandidate.Create(vault, peer.Name));
        await runtime.StartAsync(vault.GetTrustedDevices(), default);
        await using var one = MultiPeerCollaborationClient.Open(new MultiPeerInvitation
        { Host = address.ToString(), Port = runtime.ControlPort, DataPort = runtime.Devices.Single(x => x.Name == "one").DataPort,
          HostName = "host", PeerName = "one", CertificateSha256 = runtime.CertificateSha256!, Token = oneToken }, true);
        var setup = await offers["one"].BeginWindowsSetupAsync("screen-one", true);
        var proposal = new DisplayOfferRequest(Guid.NewGuid(), setup.Epoch, setup.ScreenId, "one-screen", 0, 0, [])
            { SetupNonce = setup.Nonce, SelectedInput = 15 };
        var data = (List<(MultiPeerDeviceEndpoint Endpoint, CollaborationServer Server)>)typeof(MultiPeerRuntime)
            .GetField("data", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(runtime)!;
        var second = data[^1].Server;
        var lifecycle = (SemaphoreSlim)typeof(CollaborationServer).GetField("displayCandidateLifecycle", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(second)!;
        await lifecycle.WaitAsync();
        var stop = runtime.StopAsync(default);
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (runtime.Devices.Count != 0) await Task.Delay(10, timeout.Token);
            await Assert.ThrowsAnyAsync<Exception>(() => one.PublishDisplayOfferAsync(proposal));
        }
        finally { lifecycle.Release(); await stop.WaitAsync(TimeSpan.FromSeconds(5)); }
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => offers["one"].InspectAsync());
    }

    [Fact]
    public async Task CanceledStopBeforeRuntimeGateDoesNotInvalidateActiveOffer()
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
        { Host = address.ToString(), Port = runtime.ControlPort, DataPort = Assert.Single(runtime.Devices).DataPort,
          HostName = "host", PeerName = "one", CertificateSha256 = runtime.CertificateSha256!, Token = token }, true);
        var setup = await offer.BeginWindowsSetupAsync("screen-one", true);
        var gate = (SemaphoreSlim)typeof(MultiPeerRuntime).GetField("gate", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(runtime)!;
        await gate.WaitAsync();
        try
        {
            using var canceled = new CancellationTokenSource(); canceled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runtime.StopAsync(canceled.Token));
        }
        finally { gate.Release(); }
        Assert.Equal(setup, await client.GetWindowsDisplaySetupAsync());
        await runtime.StopAsync(default);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => offer.InspectAsync());
    }
}
