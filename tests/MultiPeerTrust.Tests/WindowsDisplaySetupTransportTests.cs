using System.IO;
using System.Reflection;
using DesktopToolbox.DeskLink.Coordination;

namespace MultiPeerTrust.Tests;

public sealed partial class DisplayCandidateTransportTests
{
    [Fact]
    public async Task WindowsSetupUsesHostInvitationAndAcceptsExplicitInputWithoutCapabilities()
    {
        await using var env = await Environment.CreateAsync(offerMode: true);
        var setup = await env.OfferCandidate!.BeginWindowsSetupAsync("shared", true);
        await using var peer = env.Client(env.TokenText);
        Assert.Equal(setup, await peer.GetWindowsDisplaySetupAsync());
        var proposal = new DisplayOfferRequest(Guid.NewGuid(), setup.Epoch, setup.ScreenId,
            "windows-monitor-id", 0, 0, []) { SetupNonce = setup.Nonce, SelectedInput = 15 };
        await peer.PublishDisplayOfferAsync(proposal);
        var challenge = await env.OfferCandidate.BeginChallengeAsync(proposal.OfferId, true);
        await peer.RespondDisplayOfferChallengeAsync(challenge);
        var result = await env.OfferCandidate.ConfirmOnceAsync(proposal.OfferId, true);
        Assert.Equal((uint)15, result.SelectedInput);
        Assert.Equal(setup.Nonce, result.SetupNonce);
        Assert.Equal("windows-monitor-id", result.LocalMonitorId);
        Assert.Null(await peer.GetWindowsDisplaySetupAsync());
    }

    [Fact]
    public async Task WindowsSetupRejectsGuessedOrReplacedInvitationsAndWrongToken()
    {
        await using var env = await Environment.CreateAsync(offerMode: true);
        var old = await env.OfferCandidate!.BeginWindowsSetupAsync("shared", true);
        var current = await env.OfferCandidate.BeginWindowsSetupAsync("shared", true);
        await using var peer = env.Client(env.TokenText);
        await using var wrong = env.Client(Convert.ToBase64String(new byte[32]));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => wrong.GetWindowsDisplaySetupAsync());
        var proposal = new DisplayOfferRequest(Guid.NewGuid(), old.Epoch, old.ScreenId,
            "windows-monitor-id", 0, 0, []) { SetupNonce = old.Nonce, SelectedInput = 15 };
        await Assert.ThrowsAsync<IOException>(() => peer.PublishDisplayOfferAsync(proposal));
        await Assert.ThrowsAsync<IOException>(() => peer.PublishDisplayOfferAsync(proposal with { SetupNonce = current.Nonce }));
        Assert.Null(await env.OfferCandidate.InspectAsync());
    }

    [Fact]
    public async Task WindowsWithdrawalInvalidatesInvitationAndLatePublication()
    {
        await using var env = await Environment.CreateAsync(offerMode: true);
        var setup = await env.OfferCandidate!.BeginWindowsSetupAsync("shared", true);
        await using var peer = env.Client(env.TokenText);
        var proposal = new DisplayOfferRequest(Guid.NewGuid(), setup.Epoch, setup.ScreenId,
            "windows-monitor-id", 0, 0, []) { SetupNonce = setup.Nonce, SelectedInput = 15 };
        await peer.WithdrawDisplayOfferAsync(new(proposal.OfferId, setup.Epoch));
        await Assert.ThrowsAsync<IOException>(() => peer.PublishDisplayOfferAsync(proposal));
        Assert.Null(await peer.GetWindowsDisplaySetupAsync());
    }

    [Fact]
    public async Task WindowsInvitationExpiryWhileConfirmWaitsForGrantCannotCommit()
    {
        var clock = new OfferClock();
        await using var env = await Environment.CreateAsync(offerMode: true, offerClock: clock);
        var setup = await env.OfferCandidate!.BeginWindowsSetupAsync("shared", true);
        await using var peer = env.Client(env.TokenText);
        clock.Utc = clock.Utc.AddSeconds(25);
        var proposal = new DisplayOfferRequest(Guid.NewGuid(), setup.Epoch, setup.ScreenId,
            "windows-monitor-id", 0, 0, []) { SetupNonce = setup.Nonce, SelectedInput = 15 };
        await peer.PublishDisplayOfferAsync(proposal);
        var challenge = await env.OfferCandidate.BeginChallengeAsync(proposal.OfferId, true);
        await peer.RespondDisplayOfferChallengeAsync(challenge);
        var grantGate = Assert.IsType<SemaphoreSlim>(typeof(DesktopToolbox.DeskLink.MultiDeviceCredentialVault)
            .GetField("gate", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(env.Vault));
        await grantGate.WaitAsync();
        Task<DisplayOfferSnapshot> confirmation;
        try
        {
            confirmation = env.OfferCandidate.ConfirmOnceAsync(proposal.OfferId, true);
            Assert.False(confirmation.IsCompleted);
            clock.Utc = clock.Utc.AddSeconds(6);
        }
        finally { grantGate.Release(); }
        await Assert.ThrowsAsync<InvalidOperationException>(() => confirmation);
        Assert.Null(await env.OfferCandidate.InspectAsync());
    }

    [Fact]
    public async Task WindowsSetupRejectsUnstableIdentityAndDoesNotOverrideHostScreen()
    {
        await using var env = await Environment.CreateAsync(offerMode: true);
        var setup = await env.OfferCandidate!.BeginWindowsSetupAsync("shared", true);
        await using var peer = env.Client(env.TokenText);
        var proposal = new DisplayOfferRequest(Guid.NewGuid(), setup.Epoch, setup.ScreenId,
            @"\\.\DISPLAY1", 0, 0, []) { SetupNonce = setup.Nonce, SelectedInput = 15 };
        await Assert.ThrowsAsync<IOException>(() => peer.PublishDisplayOfferAsync(proposal));
        await Assert.ThrowsAsync<IOException>(() => peer.PublishDisplayOfferAsync(proposal with { LocalMonitorId = "valid", ScreenId = "other" }));
        await Assert.ThrowsAsync<InvalidOperationException>(() => env.OfferCandidate.BeginWindowsSetupAsync("shared", false));
        Assert.Null(await env.OfferCandidate.InspectAsync());
    }

    [Fact]
    public async Task WindowsSetupInviteAndConfirmRejectRevokedPairingAndClosedSession()
    {
        await using var env = await Environment.CreateAsync(offerMode: true);
        var setup = await env.OfferCandidate!.BeginWindowsSetupAsync("shared", true);
        await using var peer = env.Client(env.TokenText);
        var proposal = new DisplayOfferRequest(Guid.NewGuid(), setup.Epoch, setup.ScreenId,
            "windows-monitor-id", 0, 0, []) { SetupNonce = setup.Nonce, SelectedInput = 15 };
        await peer.PublishDisplayOfferAsync(proposal);
        var challenge = await env.OfferCandidate.BeginChallengeAsync(proposal.OfferId, true);
        await peer.RespondDisplayOfferChallengeAsync(challenge);
        await env.Vault.RevokeAsync("mac");
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => peer.GetWindowsDisplaySetupAsync());
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => env.OfferCandidate.ConfirmOnceAsync(proposal.OfferId, true));
        Assert.True(await env.Server.LivePreview.ResetAsync());
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => env.OfferCandidate.BeginWindowsSetupAsync("shared", true));
    }

    [Fact]
    public async Task SyntheticLanBindingCannotCreateOfferEndpointOrProfile()
    {
        await using var env = await Environment.CreateAsync(offerMode: true);
        var address = System.Net.IPAddress.Parse("192.168.123.45");
        var binding = DesktopToolbox.DeskLink.VerifiedLanBinding.FromSnapshots(address, true,
            [new DesktopToolbox.DeskLink.LanInterfaceSnapshot("fake", "fake", System.Net.NetworkInformation.NetworkInterfaceType.Ethernet,
                System.Net.NetworkInformation.OperationalStatus.Up, [address], "fake-id")]);
        var root = Path.Combine(env.path, "not-created-offer");
        Assert.Throws<InvalidOperationException>(() => DesktopToolbox.DeskLink.Collaboration.MultiPeerCollaborationEndpoint.CreateForLanDisplayOfferCandidate(env.Vault, "mac",
            root, Path.Combine(env.path, "identity", "control", "multi-control.pem"), binding, 0, env.OfferCandidate!));
        Assert.False(Directory.Exists(root));
    }

    [Fact]
    public async Task WindowsSetupUsesApprovedPrivateLanAndRejectsRevokedGrant()
    {
        var address = DesktopToolbox.DeskLink.VerifiedLanBinding.GetEligibleAddresses().FirstOrDefault();
        if (address is null) throw Xunit.Sdk.SkipException.ForSkip("需要可核验的私网物理网卡。");
        var binding = DesktopToolbox.DeskLink.VerifiedLanBinding.VerifyCurrentNetwork(address, userApproved: true);
        await using var env = await Environment.CreateAsync(binding, offerMode: true);
        var setup = await env.OfferCandidate!.BeginWindowsSetupAsync("shared", true);
        await using var peer = env.Client(env.TokenText);
        Assert.Equal(setup, await peer.GetWindowsDisplaySetupAsync());
        await env.Vault.RevokeAsync("mac");
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => peer.GetWindowsDisplaySetupAsync());
    }
}
