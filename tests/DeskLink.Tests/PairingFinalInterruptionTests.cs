using System.Net;
using System.Net.Sockets;
using DesktopToolbox.DeskLink;

namespace DeskLink.Tests;

public sealed class PairingFinalInterruptionTests
{
    [Theory]
    [InlineData("disconnect")]
    [InlineData("cancel")]
    [InlineData("revoke")]
    [InlineData("revoke_cleanup")]
    [InlineData("revoke_partial")]
    [InlineData("revoke_tamper")]
    [InlineData("revoke_pending_tamper")]
    [InlineData("revoke_foreign_review")]
    [InlineData("revoke_cancel")]
    [InlineData("revoke_marker_locked")]
    [InlineData("revoke_pending_locked")]
    [InlineData("revoke_vault_rollback")]
    [InlineData("finished")]
    [InlineData("retired_ack_lost")]
    [InlineData("retired_ack_lost_replaced")]
    [InlineData("revoke_committed")]
    [InlineData("revoked_after_finished")]
    public async Task LostOrUnauthorizedFinalPreservesBothSidesEvidenceAndOldAuthorization(string scenario)
    {
        using var folder = new TestFolder();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await PrivateFiles.EnsureCertificateAsync(Path.Combine(folder.Path, "host.pem"), timeout.Token);
        await PrivateFiles.EnsureCertificateAsync(Path.Combine(folder.Path, "peer.pem"), timeout.Token);
        using var hostCert = PrivateFiles.LoadTlsCertificate(Path.Combine(folder.Path, "host.pem"));
        using var peerCert = PrivateFiles.LoadTlsCertificate(Path.Combine(folder.Path, "peer.pem"));
        var now = DateTimeOffset.UtcNow;
        var offer = new PeerIdentityOffer { Name = "peer", Platform = "windows", KeyboardFingerprint = DeskLinkFingerprint.OfCertificate(peerCert),
            Nonce = Guid.NewGuid().ToString("N"), ExpiresAtUtc = now.AddMinutes(2) };
        var identity = new PairingSessionIdentity(Guid.NewGuid(), Guid.ParseExact(offer.Nonce, "N"), Guid.NewGuid(),
            "host", offer.Name, DeskLinkFingerprint.OfCertificate(hostCert), offer.KeyboardFingerprint, now.AddMinutes(1));
        using var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start(1);
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        var connecting = socket.ConnectAsync((IPEndPoint)listener.LocalEndpoint, timeout.Token);
        using var accepted = await listener.AcceptSocketAsync(timeout.Token); await connecting;
        var hostTask = PairingAuthenticatedChannel.StartHostAsync(accepted, hostCert, identity, offer, timeout.Token);
        var peerTask = PairingAuthenticatedChannel.StartPeerAsync(socket, peerCert, identity, offer, timeout.Token);
        await Task.WhenAll(hostTask, peerTask);
        await using var host = await hostTask; await using var peer = await peerTask;
        await Task.WhenAll(host.ConfirmLocalAsync(timeout.Token), peer.ReceiveRemoteConfirmationAsync(timeout.Token));
        await Task.WhenAll(peer.ConfirmLocalAsync(timeout.Token), host.ReceiveRemoteConfirmationAsync(timeout.Token));
        using var hostDelivery = host.BeginDelivery(); using var peerDelivery = peer.BeginDelivery();
        var protector = new TestProtector();
        var vaultPath = Path.Combine(folder.Path, "vault"); var peerPath = Path.Combine(folder.Path, "peer");
        await using var vault = await MultiDeviceCredentialVault.OpenAsync(vaultPath, protector);
        await using var store = await PeerInvitationStore.OpenAsync(peerPath, protector);
        var oldToken = await vault.AddConfirmedAsync("oldpeer", new string('A', 64), timeout.Token);
        await hostDelivery.StageHostGrantAsync(vault, timeout.Token);
        await hostDelivery.FreezeHostInvitationForLoopbackTestAsync(24821, 24800, 24822, timeout.Token);
        await Task.WhenAll(hostDelivery.SendPrepareAndAwaitReadyAsync(timeout.Token), peerDelivery.ReceivePrepareAndStageAsync(store, timeout.Token));
        await hostDelivery.CommitVerifiedReadyAsync(timeout.Token);
        if (scenario == "revoke_committed")
        {
            var tokenBytes = vault.ReadTokenForEndpoint("peer");
            var token = Convert.ToBase64String(tokenBytes);
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(tokenBytes);
            Assert.True(await vault.RevokeAsync("peer", timeout.Token));
            var revoked = await vault.GetPairingRecoveryStatusAsync(timeout.Token);
            Assert.Equal(PairingRecoveryPhase.RevokedCleanup, revoked.Phase);
            Assert.True(await vault.CleanupRevokedPairingAsync(revoked, timeout.Token));
            Assert.False(vault.IsAuthorized("peer", token));
            Assert.True(vault.IsAuthorized("oldpeer", oldToken));
            await Assert.ThrowsAnyAsync<Exception>(() => hostDelivery.SendCommittedAsync(timeout.Token));
            return;
        }
        await Task.WhenAll(hostDelivery.SendCommittedAsync(timeout.Token), peerDelivery.ReceiveCommittedAsync(store, timeout.Token));
        await Task.WhenAll(hostDelivery.ReceiveAppliedAsync(timeout.Token), peerDelivery.PromoteAndSendAppliedAsync(store, timeout.Token));
        var peerTokenBytes = vault.ReadTokenForEndpoint("peer");
        var peerToken = Convert.ToBase64String(peerTokenBytes);
        System.Security.Cryptography.CryptographicOperations.ZeroMemory(peerTokenBytes);
        var vaultBeforeRevoke = await File.ReadAllBytesAsync(Path.Combine(vaultPath, "multi-device-trust.bin"), timeout.Token);
        await Assert.ThrowsAsync<InvalidOperationException>(() => hostDelivery.CleanupFinishedDeliveryAsync(timeout.Token));
        Assert.True(File.Exists(Path.Combine(vaultPath, "pending-prepare.bin")));
        Assert.True(File.Exists(Path.Combine(vaultPath, "pending-grant.bin")));

        if (scenario is "retired_ack_lost" or "retired_ack_lost_replaced" or "revoked_after_finished")
        {
            // The peer has durably retired its receipt, but fails before writing ACK.
            store.RetirementCheckpointForTesting = point => { if (point == "source-deleted") throw new IOException("simulated lost retirement acknowledgement"); };
            await Assert.ThrowsAnyAsync<Exception>(() => Task.WhenAll(hostDelivery.SendFinalAndAwaitAckAsync(timeout.Token),
                peerDelivery.ReceiveFinalAndFinalizeAsync(store, timeout.Token)).WaitAsync(TimeSpan.FromSeconds(8)));
            store.RetirementCheckpointForTesting = null;
            Assert.Equal(PairingRecoveryPhase.CommittedAwaitingPeer, (await vault.GetPairingRecoveryStatusAsync(timeout.Token)).Phase);
            Assert.True(File.Exists(Path.Combine(vaultPath, "pending-prepare.bin")));
            Assert.True(File.Exists(Path.Combine(vaultPath, "pending-grant.bin")));
            Assert.True(File.Exists(Path.Combine(peerPath, "peer-retired.bin")));
            if (scenario == "revoked_after_finished")
            {
                Assert.True(await vault.RevokeAsync("peer", timeout.Token));
                var revoked = await vault.GetPairingRecoveryStatusAsync(timeout.Token);
                Assert.Equal(PairingRecoveryPhase.RevokedCleanup, revoked.Phase);
                Assert.True(await vault.CleanupRevokedPairingAsync(revoked, timeout.Token));
                Assert.False(vault.IsAuthorized("peer", peerToken));
                Assert.True(vault.IsAuthorized("oldpeer", oldToken));
                Assert.True(File.Exists(Path.Combine(peerPath, "peer-retired.bin")));
                return;
            }
            await store.DisposeAsync(); await vault.DisposeAsync();
            await using var reopenedStore = await PeerInvitationStore.OpenAsync(peerPath, protector, timeout.Token);
            await using var reopenedVault = await MultiDeviceCredentialVault.OpenAsync(vaultPath, protector, timeout.Token);
            MultiPeerInvitation? replacement = null;
            if (scenario == "retired_ack_lost_replaced")
            {
                replacement = reopenedStore.Get()! with { HostName = "newhost", CertificateSha256 = new string('D', 64),
                    Token = Convert.ToBase64String(Enumerable.Repeat((byte)8, 32).ToArray()) };
                await reopenedStore.SaveConfirmedAsync(replacement, replacement.CertificateSha256, timeout.Token);
            }
            var freshNow = DateTimeOffset.UtcNow;
            var freshOffer = new PeerIdentityOffer { Name = "peer", Platform = "windows", KeyboardFingerprint = DeskLinkFingerprint.OfCertificate(peerCert),
                Nonce = Guid.NewGuid().ToString("N"), ExpiresAtUtc = freshNow.AddMinutes(2) };
            var freshIdentity = new PairingSessionIdentity(Guid.NewGuid(), Guid.ParseExact(freshOffer.Nonce, "N"), Guid.NewGuid(),
                "host", freshOffer.Name, DeskLinkFingerprint.OfCertificate(hostCert), freshOffer.KeyboardFingerprint, freshNow.AddMinutes(1));
            using var freshListener = new TcpListener(IPAddress.Loopback, 0); freshListener.Start(1);
            using var freshSocket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            var connectingFresh = freshSocket.ConnectAsync((IPEndPoint)freshListener.LocalEndpoint, timeout.Token);
            using var acceptedFresh = await freshListener.AcceptSocketAsync(timeout.Token); await connectingFresh;
            var freshHostTask = PairingAuthenticatedChannel.StartHostAsync(acceptedFresh, hostCert, freshIdentity, freshOffer, timeout.Token);
            var freshPeerTask = PairingAuthenticatedChannel.StartPeerAsync(freshSocket, peerCert, freshIdentity, freshOffer, timeout.Token);
            await Task.WhenAll(freshHostTask, freshPeerTask);
            await using var freshHost = await freshHostTask; await using var freshPeer = await freshPeerTask;
            await Task.WhenAll(freshHost.ConfirmLocalAsync(timeout.Token), freshPeer.ReceiveRemoteConfirmationAsync(timeout.Token));
            await Task.WhenAll(freshPeer.ConfirmLocalAsync(timeout.Token), freshHost.ReceiveRemoteConfirmationAsync(timeout.Token));
            using var freshHostDelivery = freshHost.BeginDelivery(); using var freshPeerDelivery = freshPeer.BeginDelivery();
            var results = await Task.WhenAll(freshHostDelivery.ResumeHistoricalCommittedAsync(reopenedVault, timeout.Token),
                freshPeerDelivery.AnswerHistoricalCommittedAsync(reopenedStore, timeout.Token)).WaitAsync(TimeSpan.FromSeconds(8));
            Assert.All(results, Assert.True);
            Assert.Equal(PairingRecoveryPhase.AppliedCleanup, (await reopenedVault.GetPairingRecoveryStatusAsync(timeout.Token)).Phase);
            await freshHostDelivery.CleanupHistoricalFinishedDeliveryAsync(timeout.Token);
            Assert.Equal(PairingRecoveryPhase.None, (await reopenedVault.GetPairingRecoveryStatusAsync(timeout.Token)).Phase);
            Assert.True(reopenedVault.IsAuthorized("oldpeer", oldToken));
            if (replacement is null) Assert.Equal("peer", reopenedStore.Get()!.PeerName);
            else Assert.Equal(replacement, reopenedStore.Get());
            return;
        }

        if (scenario == "finished")
        {
            await Task.WhenAll(hostDelivery.SendFinalAndAwaitAckAsync(timeout.Token),
                peerDelivery.ReceiveFinalAndFinalizeAsync(store, timeout.Token));
            await hostDelivery.CleanupFinishedDeliveryAsync(timeout.Token);
            Assert.Equal(PairingRecoveryPhase.None, (await vault.GetPairingRecoveryStatusAsync(timeout.Token)).Phase);
            Assert.False(File.Exists(Path.Combine(vaultPath, "pending-prepare.bin")));
            Assert.False(File.Exists(Path.Combine(vaultPath, "pending-grant.bin")));
            Assert.True(vault.IsAuthorized("oldpeer", oldToken));
            await store.DisposeAsync();
            await using var finalPeer = await PeerInvitationStore.OpenAsync(peerPath, protector, timeout.Token);
            Assert.Equal("peer", finalPeer.Get()!.PeerName);
            return;
        }

        if (scenario == "cancel")
        {
            using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => hostDelivery.SendFinalAndAwaitAckAsync(cancelled.Token));
        }
        else if (scenario == "disconnect")
        {
            // Break the transport while its delivery lease is still held;
            // disposing the channel itself waits for that lease to finish.
            socket.Dispose();
            await Assert.ThrowsAnyAsync<Exception>(() => hostDelivery.SendFinalAndAwaitAckAsync(timeout.Token).WaitAsync(TimeSpan.FromSeconds(5)));
        }
        else
        {
            Assert.True(await vault.RevokeAsync("peer", timeout.Token));
            await Assert.ThrowsAnyAsync<Exception>(() => hostDelivery.SendFinalAndAwaitAckAsync(timeout.Token));
        }
        var state = await vault.GetPairingRecoveryStatusAsync(timeout.Token);
        Assert.Equal(scenario.StartsWith("revoke", StringComparison.Ordinal) ? PairingRecoveryPhase.RevokedCleanup : PairingRecoveryPhase.CommittedAwaitingPeer, state.Phase);
        Assert.False(await vault.CleanupAppliedPairingAsync(state, timeout.Token));
        Assert.True(File.Exists(Path.Combine(vaultPath, "pending-prepare.bin")));
        Assert.True(File.Exists(Path.Combine(vaultPath, "pending-grant.bin")));
        Assert.True(vault.IsAuthorized("oldpeer", oldToken));
        if (!scenario.StartsWith("revoke", StringComparison.Ordinal))
            Assert.False(await vault.CleanupRevokedPairingAsync(state, timeout.Token));
        else
            Assert.False(vault.IsAuthorized("peer", peerToken));
        if (scenario == "revoke_cleanup")
        {
            Assert.True(await vault.CleanupRevokedPairingAsync(state, timeout.Token));
            Assert.False(await vault.CleanupRevokedPairingAsync(state, timeout.Token));
            Assert.False(File.Exists(Path.Combine(vaultPath, "pending-prepare.bin")));
            Assert.False(File.Exists(Path.Combine(vaultPath, "pending-grant.bin")));
            Assert.Equal(PairingRecoveryPhase.None, (await vault.GetPairingRecoveryStatusAsync(timeout.Token)).Phase);
            Assert.True(vault.IsAuthorized("oldpeer", oldToken));
            Assert.False(vault.IsAuthorized("peer", peerToken));
            Assert.DoesNotContain(vault.GetTrustedDevices(), device => device.Name == "peer");
            await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await vault.StagePendingGrantAsync(identity, offer, DateTimeOffset.UtcNow, timeout.Token));
            await vault.DisposeAsync();
            await using var reopenedVault = await MultiDeviceCredentialVault.OpenAsync(vaultPath, protector, timeout.Token);
            Assert.False(reopenedVault.IsAuthorized("peer", peerToken));
            await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await reopenedVault.StagePendingGrantAsync(identity, offer, DateTimeOffset.UtcNow, timeout.Token));
            await VerifyNewPairingAsync(folder.Path, reopenedVault, protector, hostCert, peerCert, oldToken, peerToken, timeout.Token);
        }
        else if (scenario == "revoke_partial")
        {
            // Simulate interruption after the first cleanup deletion, before reopening.
            File.Delete(Path.Combine(vaultPath, "pending-prepare.bin"));
            await vault.DisposeAsync();
            await using var recovered = await MultiDeviceCredentialVault.OpenAsync(vaultPath, protector, timeout.Token);
            var retry = await recovered.GetPairingRecoveryStatusAsync(timeout.Token);
            Assert.Equal(PairingRecoveryPhase.RevokedCleanup, retry.Phase);
            Assert.True(await recovered.CleanupRevokedPairingAsync(retry, timeout.Token));
            Assert.Equal(PairingRecoveryPhase.None, (await recovered.GetPairingRecoveryStatusAsync(timeout.Token)).Phase);
            Assert.True(recovered.IsAuthorized("oldpeer", oldToken));
            Assert.False(recovered.IsAuthorized("peer", peerToken));
            Assert.DoesNotContain(recovered.GetTrustedDevices(), device => device.Name == "peer");
        }
        else if (scenario == "revoke_tamper")
        {
            await File.WriteAllTextAsync(Path.Combine(vaultPath, "pending-prepare.bin"), "damaged marker", timeout.Token);
            Assert.False(await vault.CleanupRevokedPairingAsync(state, timeout.Token));
            Assert.Equal(PairingRecoveryPhase.EvidenceProblem, (await vault.GetPairingRecoveryStatusAsync(timeout.Token)).Phase);
            Assert.True(File.Exists(Path.Combine(vaultPath, "pending-prepare.bin")));
            Assert.True(File.Exists(Path.Combine(vaultPath, "pending-grant.bin")));
        }
        else if (scenario == "revoke_pending_tamper")
        {
            await File.WriteAllTextAsync(Path.Combine(vaultPath, "pending-grant.bin"), "damaged pending", timeout.Token);
            Assert.False(await vault.CleanupRevokedPairingAsync(state, timeout.Token));
            Assert.Equal(PairingRecoveryPhase.EvidenceProblem, (await vault.GetPairingRecoveryStatusAsync(timeout.Token)).Phase);
            Assert.True(File.Exists(Path.Combine(vaultPath, "pending-prepare.bin")));
            Assert.True(File.Exists(Path.Combine(vaultPath, "pending-grant.bin")));
        }
        else if (scenario == "revoke_foreign_review")
        {
            var otherPath = Path.Combine(folder.Path, "other-vault");
            Directory.CreateDirectory(otherPath);
            foreach (var name in new[] { "multi-device-trust.bin", "pending-grant.bin", "pending-prepare.bin" })
                File.Copy(Path.Combine(vaultPath, name), Path.Combine(otherPath, name));
            await using var other = await MultiDeviceCredentialVault.OpenAsync(otherPath, protector, timeout.Token);
            var foreign = await other.GetPairingRecoveryStatusAsync(timeout.Token);
            Assert.Equal(PairingRecoveryPhase.RevokedCleanup, foreign.Phase);
            Assert.False(await vault.CleanupRevokedPairingAsync(foreign, timeout.Token));
            Assert.True(File.Exists(Path.Combine(vaultPath, "pending-prepare.bin")));
            Assert.True(File.Exists(Path.Combine(vaultPath, "pending-grant.bin")));
        }
        else if (scenario == "revoke_cancel")
        {
            using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => vault.CleanupRevokedPairingAsync(state, cancelled.Token));
            Assert.True(File.Exists(Path.Combine(vaultPath, "pending-prepare.bin")));
            Assert.True(File.Exists(Path.Combine(vaultPath, "pending-grant.bin")));
            Assert.True(await vault.CleanupRevokedPairingAsync(state, timeout.Token));
        }
        else if (scenario is "revoke_marker_locked" or "revoke_pending_locked")
        {
            var locked = Path.Combine(vaultPath, scenario == "revoke_marker_locked" ? "pending-prepare.bin" : "pending-grant.bin");
            using (var blocker = new FileStream(locked, FileMode.Open, FileAccess.Read, FileShare.Read))
                await Assert.ThrowsAnyAsync<IOException>(() => vault.CleanupRevokedPairingAsync(state, timeout.Token));
            await vault.DisposeAsync();
            await using var reopenedVault = await MultiDeviceCredentialVault.OpenAsync(vaultPath, protector, timeout.Token);
            var retry = await reopenedVault.GetPairingRecoveryStatusAsync(timeout.Token);
            Assert.Equal(PairingRecoveryPhase.RevokedCleanup, retry.Phase);
            Assert.True(await reopenedVault.CleanupRevokedPairingAsync(retry, timeout.Token));
            Assert.False(reopenedVault.IsAuthorized("peer", peerToken));
            Assert.True(reopenedVault.IsAuthorized("oldpeer", oldToken));
        }
        else if (scenario == "revoke_vault_rollback")
        {
            await File.WriteAllBytesAsync(Path.Combine(vaultPath, "multi-device-trust.bin"), vaultBeforeRevoke, timeout.Token);
            Assert.False(await vault.CleanupRevokedPairingAsync(state, timeout.Token));
            Assert.Equal(PairingRecoveryPhase.EvidenceProblem, (await vault.GetPairingRecoveryStatusAsync(timeout.Token)).Phase);
            Assert.True(File.Exists(Path.Combine(vaultPath, "pending-prepare.bin")));
            Assert.True(File.Exists(Path.Combine(vaultPath, "pending-grant.bin")));
        }
        await store.DisposeAsync();
        await using var reopened = await PeerInvitationStore.OpenAsync(peerPath, protector, timeout.Token);
        Assert.Throws<PairingRecoveryRequiredException>(() => reopened.Get());
        Assert.NotEqual(PairingRecoveryPhase.None, (await reopened.GetPairingRecoveryStatusAsync(timeout.Token)).Phase);
    }

    private static async Task VerifyNewPairingAsync(string folder, MultiDeviceCredentialVault vault,
        IMultiDeviceSecretProtector protector, System.Security.Cryptography.X509Certificates.X509Certificate2 hostCertificate,
        System.Security.Cryptography.X509Certificates.X509Certificate2 peerCertificate, string oldToken, string revokedToken, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var offer = new PeerIdentityOffer { Name = "peer", Platform = "windows", KeyboardFingerprint = DeskLinkFingerprint.OfCertificate(peerCertificate),
            Nonce = Guid.NewGuid().ToString("N"), ExpiresAtUtc = now.AddMinutes(2) };
        var identity = new PairingSessionIdentity(Guid.NewGuid(), Guid.ParseExact(offer.Nonce, "N"), Guid.NewGuid(),
            "host", offer.Name, DeskLinkFingerprint.OfCertificate(hostCertificate), offer.KeyboardFingerprint, now.AddMinutes(1));
        using var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start(1);
        using var peerSocket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        var connecting = peerSocket.ConnectAsync((IPEndPoint)listener.LocalEndpoint, ct);
        using var hostSocket = await listener.AcceptSocketAsync(ct); await connecting;
        var hostTask = PairingAuthenticatedChannel.StartHostAsync(hostSocket, hostCertificate, identity, offer, ct);
        var peerTask = PairingAuthenticatedChannel.StartPeerAsync(peerSocket, peerCertificate, identity, offer, ct);
        await Task.WhenAll(hostTask, peerTask);
        await using var host = await hostTask; await using var peer = await peerTask;
        await Task.WhenAll(host.ConfirmLocalAsync(ct), peer.ReceiveRemoteConfirmationAsync(ct));
        await Task.WhenAll(peer.ConfirmLocalAsync(ct), host.ReceiveRemoteConfirmationAsync(ct));
        using var hostDelivery = host.BeginDelivery(); using var peerDelivery = peer.BeginDelivery();
        await using var freshPeer = await PeerInvitationStore.OpenAsync(Path.Combine(folder, "fresh-peer"), protector, ct);
        await hostDelivery.StageHostGrantAsync(vault, ct);
        await hostDelivery.FreezeHostInvitationForLoopbackTestAsync(24821, 24800, 24822, ct);
        await Task.WhenAll(hostDelivery.SendPrepareAndAwaitReadyAsync(ct), peerDelivery.ReceivePrepareAndStageAsync(freshPeer, ct));
        await hostDelivery.CommitVerifiedReadyAsync(ct);
        await Task.WhenAll(hostDelivery.SendCommittedAsync(ct), peerDelivery.ReceiveCommittedAsync(freshPeer, ct));
        await Task.WhenAll(hostDelivery.ReceiveAppliedAsync(ct), peerDelivery.PromoteAndSendAppliedAsync(freshPeer, ct));
        await Task.WhenAll(hostDelivery.SendFinalAndAwaitAckAsync(ct), peerDelivery.ReceiveFinalAndFinalizeAsync(freshPeer, ct));
        await hostDelivery.CleanupFinishedDeliveryAsync(ct);
        Assert.Equal(PairingRecoveryPhase.None, (await vault.GetPairingRecoveryStatusAsync(ct)).Phase);
        Assert.True(vault.IsAuthorized("oldpeer", oldToken));
        Assert.False(vault.IsAuthorized("peer", revokedToken));
        Assert.NotNull(freshPeer.Get());
    }

    private sealed class TestProtector : IMultiDeviceSecretProtector
    {
        public byte[] Protect(byte[] value) => value.ToArray();
        public byte[] Unprotect(byte[] value) => value.ToArray();
    }
}
