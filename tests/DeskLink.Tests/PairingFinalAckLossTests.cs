using System.Net;
using System.Net.Sockets;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using DesktopToolbox.DeskLink;

namespace DeskLink.Tests;

public sealed class PairingFinalAckLossTests
{
    [Theory]
    [InlineData("resume")]
    [InlineData("revoked")]
    [InlineData("damaged")]
    [InlineData("changed_peer_identity")]
    [InlineData("replaced_invitation")]
    [InlineData("manual_replace_blocked")]
#if PEER_LOCAL_REVOCATION_RESEARCH
    [InlineData("local_marker")]
    [InlineData("local_marker_before_publish")]
    [InlineData("local_marker_after_publish")]
    [InlineData("local_marker_protector_failure")]
    [InlineData("local_marker_retired_fast")]
    [InlineData("archive_then_marker_interrupted_before")]
    [InlineData("archive_then_marker_interrupted_after")]
    [InlineData("profile_review")]
    [InlineData("profile_lock_is_directory")]
    [InlineData("profile_owner_changed")]
    [InlineData("profile_owner_commit")]
    [InlineData("profile_owner_stop_during_commit")]
    [InlineData("local_marker_commit_rejected")]
    [InlineData("history_normal")]
    [InlineData("history_before_publish")]
    [InlineData("history_after_publish")]
    [InlineData("history_damaged")]
    [InlineData("history_full")]
    [InlineData("history_locked")]
    [InlineData("history_directory")]
    [InlineData("history_retired_fast")]
    [InlineData("history_ready_midflight")]
    [InlineData("history_pending_abort")]
    [InlineData("history_source_changed")]
    [InlineData("history_marker_changed")]
    [InlineData("history_cleanup_review")]
    [InlineData("history_logical_before")]
    [InlineData("history_logical_after")]
    [InlineData("history_logical_after_active")]
    [InlineData("history_logical_after_completion")]
#endif
    public async Task LostFinalAckRequiresFreshAuthenticatedRecovery(string scenario)
    {
        using var folder = new TestFolder();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        await PrivateFiles.EnsureCertificateAsync(Path.Combine(folder.Path, "host.pem"), timeout.Token);
        await PrivateFiles.EnsureCertificateAsync(Path.Combine(folder.Path, "peer.pem"), timeout.Token);
        using var hostCert = PrivateFiles.LoadTlsCertificate(Path.Combine(folder.Path, "host.pem"));
        using var peerCert = PrivateFiles.LoadTlsCertificate(Path.Combine(folder.Path, "peer.pem"));
        var now = DateTimeOffset.UtcNow;
        var offer = new PeerIdentityOffer { Name = "peer", Platform = "windows", KeyboardFingerprint = DeskLinkFingerprint.OfCertificate(peerCert),
            Nonce = Guid.NewGuid().ToString("N"), ExpiresAtUtc = now.AddMinutes(2) };
        var identity = new PairingSessionIdentity(Guid.NewGuid(), Guid.ParseExact(offer.Nonce, "N"), Guid.NewGuid(),
            "host", offer.Name, DeskLinkFingerprint.OfCertificate(hostCert), offer.KeyboardFingerprint, now.AddMinutes(1));
        using var hostListener = new TcpListener(IPAddress.Loopback, 0); hostListener.Start(1);
        using var proxyListener = new TcpListener(IPAddress.Loopback, 0); proxyListener.Start(1);
        using var peerSocket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        var peerConnecting = peerSocket.ConnectAsync((IPEndPoint)proxyListener.LocalEndpoint, timeout.Token);
        using var proxyPeer = await proxyListener.AcceptSocketAsync(timeout.Token); await peerConnecting;
        using var proxyHost = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        var proxyConnecting = proxyHost.ConnectAsync((IPEndPoint)hostListener.LocalEndpoint, timeout.Token);
        using var hostSocket = await hostListener.AcceptSocketAsync(timeout.Token); await proxyConnecting;
        using var proxyPeerStream = new NetworkStream(proxyPeer);
        using var proxyHostStream = new NetworkStream(proxyHost);
        using var relayStop = new CancellationTokenSource();
        var dropPeerWrites = 0;
        var dropped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var up = ForwardAsync(proxyPeerStream, proxyHostStream, () => Volatile.Read(ref dropPeerWrites) != 0, dropped, relayStop.Token);
        var down = ForwardAsync(proxyHostStream, proxyPeerStream, () => false, dropped, relayStop.Token);
        var hostTask = PairingAuthenticatedChannel.StartHostAsync(hostSocket, hostCert, identity, offer, timeout.Token);
        var peerTask = PairingAuthenticatedChannel.StartPeerAsync(peerSocket, peerCert, identity, offer, timeout.Token);
        await Task.WhenAll(hostTask, peerTask);
        await using var host = await hostTask; await using var peer = await peerTask;
        await Task.WhenAll(host.ConfirmLocalAsync(timeout.Token), peer.ReceiveRemoteConfirmationAsync(timeout.Token));
        await Task.WhenAll(peer.ConfirmLocalAsync(timeout.Token), host.ReceiveRemoteConfirmationAsync(timeout.Token));
        using var hostDelivery = host.BeginDelivery(); using var peerDelivery = peer.BeginDelivery();
        var protector = new TestProtector();
        var vaultPath = Path.Combine(folder.Path, "vault");
#if PEER_LOCAL_REVOCATION_RESEARCH
        var peerPath = scenario is "profile_review" or "profile_lock_is_directory" or "profile_owner_changed" or "profile_owner_commit" or "profile_owner_stop_during_commit" ? Path.Combine(folder.Path, "client", "trust") : Path.Combine(folder.Path, "peer");
#else
        var peerPath = Path.Combine(folder.Path, "peer");
#endif
        await using var vault = await MultiDeviceCredentialVault.OpenAsync(vaultPath, protector);
        await using var store = await PeerInvitationStore.OpenAsync(peerPath, protector);
#if PEER_LOCAL_REVOCATION_RESEARCH
        Assert.True(store.HasResearchDirectoryLeaseForTesting);
        Assert.Null(await store.CaptureLocalRevocationReviewAsync(timeout.Token));
#endif
        var oldToken = await vault.AddConfirmedAsync("oldpeer", new string('A', 64), timeout.Token);
#if PEER_LOCAL_REVOCATION_RESEARCH
        if (scenario == "history_pending_abort")
        {
            var invitation = new MultiPeerInvitation { Host = "127.0.0.1", Port = 24821, KeyboardPort = 24800, DataPort = 24822,
                HostName = identity.HostName, PeerName = identity.PeerName, CertificateSha256 = identity.HostFingerprint,
                Token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)) };
            var digest = PeerInvitationStore.ComputePendingDigest(invitation);
            await store.StagePendingAsync(identity, invitation, identity.PeerName, identity.HostFingerprint, digest, DateTimeOffset.UtcNow, timeout.Token);
            var status = await store.GetPairingRecoveryStatusAsync(timeout.Token);
            var pendingPath = Path.Combine(peerPath, "peer-pending-invitation.bin");
            var before = await File.ReadAllBytesAsync(pendingPath, timeout.Token);
            var record = new PeerInvitationStore.LocalRevocationRecord(identity.TransactionId, identity.SessionId, identity.OfferNonce, Guid.NewGuid(),
                new string('A', 64), PeerInvitationStore.HashLocalRevocationToken(invitation.Token), new string('C', 64), new string('D', 64), null);
            await File.WriteAllBytesAsync(Path.Combine(peerPath, "peer-local-revocation-history.bin"), PeerInvitationStore.EncodeLocalRevocationHistoryForResearch([record]), timeout.Token);
            await Assert.ThrowsAsync<PairingRecoveryRequiredException>(() => store.AbortPendingAsync(identity, digest, timeout.Token));
            await Assert.ThrowsAsync<PairingRecoveryRequiredException>(() => store.AbandonUnsentPairingAsync(status, timeout.Token));
            Assert.Equal(before, await File.ReadAllBytesAsync(pendingPath, timeout.Token));
            relayStop.Cancel(); proxyPeer.Dispose(); await Task.WhenAll(up, down);
            return;
        }
#endif
        await hostDelivery.StageHostGrantAsync(vault, timeout.Token);
        await hostDelivery.FreezeHostInvitationForLoopbackTestAsync(24821, 24800, 24822, timeout.Token);
        var prepared = await Task.WhenAll(hostDelivery.SendPrepareAndAwaitReadyAsync(timeout.Token), peerDelivery.ReceivePrepareAndStageAsync(store, timeout.Token));
        await hostDelivery.CommitVerifiedReadyAsync(timeout.Token);
#if PEER_LOCAL_REVOCATION_RESEARCH
        if (scenario == "history_ready_midflight")
        {
            var record = new PeerInvitationStore.LocalRevocationRecord(identity.TransactionId, identity.SessionId, identity.OfferNonce,
                prepared[0].StageId, new string('A', 64), new string('B', 64), new string('C', 64), new string('D', 64), null);
            await File.WriteAllBytesAsync(Path.Combine(peerPath, "peer-local-revocation-history.bin"),
                PeerInvitationStore.EncodeLocalRevocationHistoryForResearch([record]), timeout.Token);
            var received = peerDelivery.ReceiveCommittedAsync(store, timeout.Token);
            var sent = hostDelivery.SendCommittedAsync(timeout.Token);
            await Assert.ThrowsAsync<PairingRecoveryRequiredException>(() => received.WaitAsync(TimeSpan.FromSeconds(5), timeout.Token));
            await sent.WaitAsync(TimeSpan.FromSeconds(5), timeout.Token);
            Assert.False(File.Exists(Path.Combine(peerPath, "peer-promotion.bin")));
            relayStop.Cancel(); proxyPeer.Dispose(); await Task.WhenAll(up, down);
            return;
        }
#endif
        await Task.WhenAll(hostDelivery.SendCommittedAsync(timeout.Token), peerDelivery.ReceiveCommittedAsync(store, timeout.Token));
        await Task.WhenAll(hostDelivery.ReceiveAppliedAsync(timeout.Token), peerDelivery.PromoteAndSendAppliedAsync(store, timeout.Token));

        // The proxy drops peer-to-host TLS records only after APPLIED has arrived.
        // Thus FINAL reaches the peer, but its encrypted FINAL_ACK cannot reach host.
        Volatile.Write(ref dropPeerWrites, 1);
        var waitingAck = hostDelivery.SendFinalAndAwaitAckAsync(timeout.Token);
        var peerFinishing = peerDelivery.ReceiveFinalAndFinalizeAsync(store, timeout.Token);
        await dropped.Task.WaitAsync(TimeSpan.FromSeconds(5));
        proxyHost.Dispose(); proxyPeer.Dispose();
        await Assert.ThrowsAnyAsync<Exception>(() => waitingAck.WaitAsync(TimeSpan.FromSeconds(5)));
        await Assert.ThrowsAnyAsync<Exception>(() => peerFinishing.WaitAsync(TimeSpan.FromSeconds(5)));

        var recovery = await vault.GetPairingRecoveryStatusAsync(timeout.Token);
        Assert.Equal(PairingRecoveryPhase.CommittedAwaitingPeer, recovery.Phase);
        Assert.False(await vault.CleanupAppliedPairingAsync(recovery, timeout.Token));
        Assert.True(File.Exists(Path.Combine(vaultPath, "pending-prepare.bin")));
        Assert.True(File.Exists(Path.Combine(vaultPath, "pending-grant.bin")));
        Assert.True(vault.IsAuthorized("oldpeer", oldToken));
        await store.DisposeAsync();
#if PEER_LOCAL_REVOCATION_RESEARCH
        Assert.False(store.HasResearchDirectoryLeaseForTesting);
#endif
        await using var reopened = await PeerInvitationStore.OpenAsync(peerPath, protector, timeout.Token);
        Assert.Equal("peer", reopened.Get()!.PeerName);
        var completedFile = Path.Combine(peerPath, $"peer-completed-{identity.TransactionId:N}.bin");
        Assert.True(File.Exists(completedFile));
        Assert.Equal(PairingRecoveryPhase.CompletedAwaitingHost, (await reopened.GetPairingRecoveryStatusAsync(timeout.Token)).Phase);
#if PEER_LOCAL_REVOCATION_RESEARCH
        var review = await reopened.CaptureLocalRevocationReviewAsync(timeout.Token);
        Assert.NotNull(review);
        if (scenario.StartsWith("history_", StringComparison.Ordinal) && scenario != "history_retired_fast")
        {
            var prior = reopened.Get()!;
            var active = await File.ReadAllBytesAsync(Path.Combine(peerPath, "peer-invitation.bin"), timeout.Token);
            var receipt = await File.ReadAllBytesAsync(completedFile, timeout.Token);
            Assert.True(await reopened.PublishLocalRevocationMarkerForResearchAsync(review, timeout.Token));
            var historyPath = Path.Combine(peerPath, "peer-local-revocation-history.bin");
            byte[]? beforeChangedHistory = null;
            byte[]? beforeChangedMarker = null;
            if (scenario == "history_source_changed")
            {
                beforeChangedHistory = PeerInvitationStore.EncodeLocalRevocationHistoryForResearch([]);
                await File.WriteAllBytesAsync(historyPath, beforeChangedHistory, timeout.Token);
                reopened.LocalRevocationHistoryCheckpointForTesting = step =>
                { if (step == "before-publish") File.WriteAllText(historyPath, "changed before publication"); };
            }
            if (scenario == "history_marker_changed")
            {
                var markerPath = Path.Combine(peerPath, "peer-local-revocation.bin");
                beforeChangedMarker = await File.ReadAllBytesAsync(markerPath, timeout.Token);
                reopened.LocalRevocationHistoryCheckpointForTesting = step =>
                { if (step == "before-publish") File.WriteAllText(markerPath, "changed before publication"); };
            }
            if (scenario == "history_damaged") await File.WriteAllTextAsync(historyPath, "damaged history", timeout.Token);
            if (scenario == "history_directory") Directory.CreateDirectory(historyPath);
            if (scenario == "history_locked")
            {
                await File.WriteAllBytesAsync(historyPath, PeerInvitationStore.EncodeLocalRevocationHistoryForResearch([]), timeout.Token);
                using var occupied = new FileStream(historyPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                await Assert.ThrowsAsync<IOException>(() => reopened.PersistLocalRevocationHistoryForResearchAsync(timeout.Token));
                Assert.Throws<PairingRecoveryRequiredException>(() => reopened.Get());
                Assert.Equal(active, await File.ReadAllBytesAsync(Path.Combine(peerPath, "peer-invitation.bin"), timeout.Token));
                Assert.Equal(receipt, await File.ReadAllBytesAsync(completedFile, timeout.Token));
                relayStop.Cancel(); proxyPeer.Dispose(); await Task.WhenAll(up, down);
                return;
            }
            if (scenario == "history_full")
            {
                var full = Enumerable.Range(0, 128).Select(_ => PeerInvitationStore.LocalRevocationRecord.FromReview(review) with
                {
                    TransactionId = Guid.NewGuid(), SessionId = Guid.NewGuid(), OfferNonce = Guid.NewGuid(), StageId = Guid.NewGuid(),
                    TokenHash = Convert.ToHexString(RandomNumberGenerator.GetBytes(32))
                }).ToArray();
                await File.WriteAllBytesAsync(historyPath, PeerInvitationStore.EncodeLocalRevocationHistoryForResearch(full), timeout.Token);
            }
            if (scenario is "history_before_publish" or "history_after_publish")
                reopened.LocalRevocationHistoryCheckpointForTesting = step =>
                { if (step == (scenario == "history_before_publish" ? "before-publish" : "published")) throw new IOException("synthetic interruption"); };
            try
            {
                if (scenario is "history_before_publish" or "history_after_publish")
                    await Assert.ThrowsAsync<IOException>(() => reopened.PersistLocalRevocationHistoryForResearchAsync(timeout.Token));
                else if (scenario is "history_source_changed" or "history_marker_changed")
                    await Assert.ThrowsAsync<InvalidOperationException>(() => reopened.PersistLocalRevocationHistoryForResearchAsync(timeout.Token));
                else if (scenario is "history_damaged" or "history_full" or "history_directory")
                    await Assert.ThrowsAsync<InvalidDataException>(() => reopened.PersistLocalRevocationHistoryForResearchAsync(timeout.Token));
                else Assert.True(await reopened.PersistLocalRevocationHistoryForResearchAsync(timeout.Token));
            }
            finally
            {
                reopened.LocalRevocationHistoryCheckpointForTesting = null;
                if (beforeChangedHistory is not null) await File.WriteAllBytesAsync(historyPath, beforeChangedHistory, timeout.Token);
                if (beforeChangedMarker is not null) await File.WriteAllBytesAsync(Path.Combine(peerPath, "peer-local-revocation.bin"), beforeChangedMarker, timeout.Token);
            }
            if (scenario == "history_normal")
            {
                var beforeHistory = await File.ReadAllBytesAsync(historyPath, timeout.Token);
                reopened.LocalRevocationHistoryCheckpointForTesting = step =>
                { if (step == "already-present") File.WriteAllText(historyPath, "changed during retry"); };
                try { await Assert.ThrowsAsync<InvalidOperationException>(() => reopened.PersistLocalRevocationHistoryForResearchAsync(timeout.Token)); }
                finally { reopened.LocalRevocationHistoryCheckpointForTesting = null; await File.WriteAllBytesAsync(historyPath, beforeHistory, timeout.Token); }
                var markerPath = Path.Combine(peerPath, "peer-local-revocation.bin");
                var beforeMarker = await File.ReadAllBytesAsync(markerPath, timeout.Token);
                reopened.LocalRevocationHistoryCheckpointForTesting = step =>
                { if (step == "already-present") File.WriteAllText(markerPath, "changed marker during retry"); };
                try { await Assert.ThrowsAsync<InvalidOperationException>(() => reopened.PersistLocalRevocationHistoryForResearchAsync(timeout.Token)); }
                finally { reopened.LocalRevocationHistoryCheckpointForTesting = null; await File.WriteAllBytesAsync(markerPath, beforeMarker, timeout.Token); }
            }
            Assert.Equal(active, await File.ReadAllBytesAsync(Path.Combine(peerPath, "peer-invitation.bin"), timeout.Token));
            Assert.Equal(receipt, await File.ReadAllBytesAsync(completedFile, timeout.Token));
            relayStop.Cancel(); proxyPeer.Dispose(); await Task.WhenAll(up, down);
            await reopened.DisposeAsync();
            await using var restarted = await PeerInvitationStore.OpenAsync(peerPath, protector, timeout.Token);
            Assert.Throws<PairingRecoveryRequiredException>(() => restarted.Get());
            if (scenario is "history_damaged" or "history_full" or "history_directory")
            {
                if (scenario is "history_damaged" or "history_directory") await Assert.ThrowsAsync<InvalidDataException>(() => restarted.ReadLocalRevocationHistoryForResearchAsync(timeout.Token));
                else Assert.Equal(128, (await restarted.ReadLocalRevocationHistoryForResearchAsync(timeout.Token)).Count);
                return;
            }
            Assert.True(await restarted.PersistLocalRevocationHistoryForResearchAsync(timeout.Token));
            var history = await restarted.ReadLocalRevocationHistoryForResearchAsync(timeout.Token);
            var record = Assert.Single(history);
            Assert.True(record.DeniesToken(" \n" + prior.Token + "\t"));
            Assert.True(record.Conflicts(identity, review.StageId));
            if (scenario is "history_cleanup_review" or "history_logical_before" or "history_logical_after" or "history_logical_after_active" or "history_logical_after_completion")
            {
                var plan = await restarted.CaptureLocalCleanupPlanForResearchAsync(timeout.Token);
                Assert.NotNull(plan);
                Assert.DoesNotContain(prior.Token, plan.ToString());
                Assert.True(await restarted.IsCurrentLocalCleanupPlanForResearchAsync(plan, timeout.Token));
                await using (var other = await PeerInvitationStore.OpenAsync(Path.Combine(folder.Path, "other-cleanup"), protector, timeout.Token))
                    Assert.False(await other.IsCurrentLocalCleanupPlanForResearchAsync(plan, timeout.Token));
                var activePath = Path.Combine(peerPath, "peer-invitation.bin");
                await File.WriteAllTextAsync(activePath, "changed active evidence", timeout.Token);
                try { Assert.False(await restarted.IsCurrentLocalCleanupPlanForResearchAsync(plan, timeout.Token)); }
                finally { await File.WriteAllBytesAsync(activePath, active, timeout.Token); }
                await File.WriteAllTextAsync(completedFile, "changed completion", timeout.Token);
                try { Assert.False(await restarted.IsCurrentLocalCleanupPlanForResearchAsync(plan, timeout.Token)); }
                finally { await File.WriteAllBytesAsync(completedFile, receipt, timeout.Token); }
                Assert.True(await restarted.IsCurrentLocalCleanupPlanForResearchAsync(plan, timeout.Token));
                if (scenario != "history_cleanup_review")
                    restarted.LocalLogicalRevocationCheckpointForTesting = step =>
                    { if (step == (scenario switch { "history_logical_before" => "before-publish", "history_logical_after" => "published", "history_logical_after_active" => "active-archived", _ => "completion-archived" })) throw new IOException("synthetic interruption"); };
                try
                {
                    if (scenario != "history_cleanup_review")
                        await Assert.ThrowsAsync<IOException>(() => restarted.CompleteLogicalRevocationForResearchAsync(plan, timeout.Token));
                    else Assert.True(await restarted.CompleteLogicalRevocationForResearchAsync(plan, timeout.Token));
                }
                finally { restarted.LocalLogicalRevocationCheckpointForTesting = null; }
                await restarted.DisposeAsync();
                await using var logicalRestart = await PeerInvitationStore.OpenAsync(peerPath, protector, timeout.Token);
                if (scenario is "history_logical_before" or "history_logical_after_active" or "history_logical_after_completion")
                {
                    Assert.Throws<PairingRecoveryRequiredException>(() => logicalRestart.Get());
                    Assert.True(await logicalRestart.ResumeLogicalRevocationForResearchAsync(timeout.Token));
                }
                Assert.Null(logicalRestart.Get());
                Assert.Equal(PairingRecoveryPhase.None, (await logicalRestart.GetPairingRecoveryStatusAsync(timeout.Token)).Phase);
                Assert.Equal(active, await File.ReadAllBytesAsync(Path.Combine(peerPath, $"peer-revoked-{identity.TransactionId:N}-invitation.bin"), timeout.Token));
                Assert.Equal(receipt, await File.ReadAllBytesAsync(Path.Combine(peerPath, $"peer-revoked-{identity.TransactionId:N}-completion.bin"), timeout.Token));
                await Assert.ThrowsAsync<PairingRecoveryRequiredException>(() => logicalRestart.SaveConfirmedAsync(prior, prior.CertificateSha256, timeout.Token));
                if (scenario == "history_cleanup_review")
                {
                    await AssertFreshConfirmedPairingAfterLogicalRevocationAsync(logicalRestart, Path.Combine(folder.Path, "new-vault"), protector, prior, hostCert, peerCert, timeout.Token);
                    await logicalRestart.DisposeAsync();
                    await using var afterNewPair = await PeerInvitationStore.OpenAsync(peerPath, protector, timeout.Token);
                    Assert.NotNull(afterNewPair.Get());
                    Assert.NotEqual(prior.Token, afterNewPair.Get()!.Token);
                    await AssertNoHistoricalAbsenceReplyAsync(afterNewPair, review.Binding, hostCert, peerCert, timeout.Token);
                    return;
                }
                var logicalReplacement = prior with { Token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)) };
                await logicalRestart.SaveConfirmedAsync(logicalReplacement, logicalReplacement.CertificateSha256, timeout.Token);
                Assert.Equal(logicalReplacement, logicalRestart.Get());
                await logicalRestart.DisposeAsync();
                await using var afterReplacement = await PeerInvitationStore.OpenAsync(peerPath, protector, timeout.Token);
                Assert.Equal(logicalReplacement, afterReplacement.Get());
                Assert.True(await afterReplacement.ResumeLogicalRevocationForResearchAsync(timeout.Token));
                Assert.Equal(logicalReplacement, afterReplacement.Get());
                await AssertNoHistoricalAbsenceReplyAsync(afterReplacement, review.Binding, hostCert, peerCert, timeout.Token);
                return;
            }
            Assert.Equal(active, await File.ReadAllBytesAsync(Path.Combine(peerPath, "peer-invitation.bin"), timeout.Token));
            Assert.Equal(receipt, await File.ReadAllBytesAsync(completedFile, timeout.Token));
            await AssertNoHistoricalAbsenceReplyAsync(restarted, review.Binding, hostCert, peerCert, timeout.Token);
            if (scenario == "history_normal")
            {
                var stalePath = Path.Combine(folder.Path, "history-stale-active"); Directory.CreateDirectory(stalePath);
                await File.WriteAllBytesAsync(Path.Combine(stalePath, "peer-local-revocation-history.bin"), await File.ReadAllBytesAsync(historyPath, timeout.Token), timeout.Token);
                await File.WriteAllBytesAsync(Path.Combine(stalePath, "peer-invitation.bin"), active, timeout.Token);
                await using (var stale = await PeerInvitationStore.OpenAsync(stalePath, protector, timeout.Token))
                    Assert.Throws<PairingRecoveryRequiredException>(() => stale.Get());
                Assert.Equal(active, await File.ReadAllBytesAsync(Path.Combine(stalePath, "peer-invitation.bin"), timeout.Token));
                var removePath = Path.Combine(folder.Path, "history-before-remove"); Directory.CreateDirectory(removePath);
                await File.WriteAllBytesAsync(Path.Combine(removePath, "peer-invitation.bin"), active, timeout.Token);
                await using (var removeStore = await PeerInvitationStore.OpenAsync(removePath, protector, timeout.Token))
                {
                    await File.WriteAllBytesAsync(Path.Combine(removePath, "peer-local-revocation-history.bin"), await File.ReadAllBytesAsync(historyPath, timeout.Token), timeout.Token);
                    await Assert.ThrowsAsync<PairingRecoveryRequiredException>(() => removeStore.RemoveConfirmedAsync(prior, timeout.Token));
                    Assert.Equal(active, await File.ReadAllBytesAsync(Path.Combine(removePath, "peer-invitation.bin"), timeout.Token));
                }
                var interruptedPath = Path.Combine(folder.Path, "history-with-finalizing"); Directory.CreateDirectory(interruptedPath);
                await File.WriteAllBytesAsync(Path.Combine(interruptedPath, "peer-local-revocation-history.bin"), await File.ReadAllBytesAsync(historyPath, timeout.Token), timeout.Token);
                var finalizingPath = Path.Combine(interruptedPath, "peer-finalizing.bin");
                var finalizingBytes = new byte[] { 1, 2, 3 };
                await File.WriteAllBytesAsync(finalizingPath, finalizingBytes, timeout.Token);
                await using (var interrupted = await PeerInvitationStore.OpenAsync(interruptedPath, protector, timeout.Token))
                    Assert.Throws<PairingRecoveryRequiredException>(() => interrupted.Get());
                Assert.Equal(finalizingBytes, await File.ReadAllBytesAsync(finalizingPath, timeout.Token));
                var corruptedPath = Path.Combine(folder.Path, "history-corrupted"); Directory.CreateDirectory(corruptedPath);
                await File.WriteAllTextAsync(Path.Combine(corruptedPath, "peer-local-revocation-history.bin"), "damaged", timeout.Token);
                await using (var corrupted = await PeerInvitationStore.OpenAsync(corruptedPath, protector, timeout.Token))
                    Assert.Throws<PairingRecoveryRequiredException>(() => corrupted.Get());
                // An independent synthetic store models only the history guard;
                // the original marker and all source evidence remain untouched.
                var historyOnlyPath = Path.Combine(folder.Path, "history-only"); Directory.CreateDirectory(historyOnlyPath);
                await File.WriteAllBytesAsync(Path.Combine(historyOnlyPath, "peer-local-revocation-history.bin"),
                    await File.ReadAllBytesAsync(historyPath, timeout.Token), timeout.Token);
                await using var historyOnly = await PeerInvitationStore.OpenAsync(historyOnlyPath, protector, timeout.Token);
                var changedAddress = prior with { Host = "127.0.0.2", Token = " \n" + prior.Token + "\t" };
                await Assert.ThrowsAsync<PairingRecoveryRequiredException>(() => historyOnly.SaveConfirmedAsync(changedAddress, changedAddress.CertificateSha256, timeout.Token));
                await Assert.ThrowsAsync<PairingRecoveryRequiredException>(() => historyOnly.StagePendingAsync(identity, prior, prior.PeerName,
                    prior.CertificateSha256, PeerInvitationStore.ComputePendingDigest(prior), DateTimeOffset.UtcNow, timeout.Token));
                var historyFreshIdentity = identity with { TransactionId = Guid.NewGuid(), SessionId = Guid.NewGuid(), OfferNonce = Guid.NewGuid() };
                await Assert.ThrowsAsync<PairingRecoveryRequiredException>(() => historyOnly.StagePendingAsync(historyFreshIdentity, prior, prior.PeerName,
                    prior.CertificateSha256, PeerInvitationStore.ComputePendingDigest(prior), DateTimeOffset.UtcNow, timeout.Token));
                var freshInvitation = prior with { Token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)) };
                foreach (var conflict in new[] { historyFreshIdentity with { TransactionId = identity.TransactionId }, historyFreshIdentity with { SessionId = identity.SessionId }, historyFreshIdentity with { OfferNonce = identity.OfferNonce } })
                    await Assert.ThrowsAsync<PairingRecoveryRequiredException>(() => historyOnly.StagePendingAsync(conflict, freshInvitation, freshInvitation.PeerName,
                        freshInvitation.CertificateSha256, PeerInvitationStore.ComputePendingDigest(freshInvitation), DateTimeOffset.UtcNow, timeout.Token));
                await AssertNoHistoricalAbsenceReplyAsync(historyOnly, review.Binding, hostCert, peerCert, timeout.Token);
                await historyOnly.SaveConfirmedAsync(freshInvitation, freshInvitation.CertificateSha256, timeout.Token);
                Assert.Equal(freshInvitation, historyOnly.Get());
                await AssertReservationFastPathBlockedAsync(historyOnly, historyOnlyPath, review.Binding, identity, offer, hostCert, peerCert, timeout.Token);
            }
            return;
        }
        if (scenario is "profile_review" or "profile_lock_is_directory" or "profile_owner_changed" or "profile_owner_commit" or "profile_owner_stop_during_commit")
        {
            var keyboard = Path.Combine(folder.Path, "client", "keyboard");
            Assert.False(await reopened.IsCurrentWindowsProfileReviewForResearchAsync(folder.Path, review, timeout.Token));
            Directory.CreateDirectory(keyboard);
            Assert.True(await reopened.IsCurrentWindowsProfileReviewForResearchAsync(folder.Path, review, timeout.Token));
            Assert.False(await reopened.IsCurrentWindowsProfileReviewForResearchAsync(Path.Combine(folder.Path, "unrelated"), review, timeout.Token));
            await using (var otherStore = await PeerInvitationStore.OpenAsync(Path.Combine(folder.Path, "other", "client", "trust"), protector, timeout.Token))
                Assert.False(await otherStore.IsCurrentWindowsProfileReviewForResearchAsync(folder.Path, review, timeout.Token));
            var active = Path.Combine(peerPath, "peer-invitation.bin");
            var before = await File.ReadAllBytesAsync(active, timeout.Token);
            await File.WriteAllTextAsync(active, "changed since review", timeout.Token);
            Assert.False(await reopened.IsCurrentWindowsProfileReviewForResearchAsync(folder.Path, review, timeout.Token));
            Assert.Equal("changed since review", await File.ReadAllTextAsync(active, timeout.Token));
            await File.WriteAllBytesAsync(active, before, timeout.Token);
            Assert.True(await reopened.IsCurrentWindowsProfileReviewForResearchAsync(folder.Path, review, timeout.Token));
            Assert.Empty(Directory.GetFiles(keyboard));
            var lockPath = Path.Combine(keyboard, ".session.lock");
            if (scenario == "profile_lock_is_directory")
            {
                Directory.CreateDirectory(lockPath);
                await Assert.ThrowsAsync<IOException>(() => NianLink.MultiDevice.PeerLocalRevocationResearch.PublishWithLeasesAsync(folder.Path, reopened, review, new NianLink.MultiDevice.PeerConnectionLifecycle(), timeout.Token));
                Assert.False(File.Exists(Path.Combine(peerPath, "peer-local-revocation.bin")));
                relayStop.Cancel(); proxyPeer.Dispose(); await Task.WhenAll(up, down);
                return;
            }
            await File.WriteAllTextAsync(lockPath, "", timeout.Token);
            var markerPath = Path.Combine(peerPath, "peer-local-revocation.bin");
            var lifecycle = new NianLink.MultiDevice.PeerConnectionLifecycle();
            if (scenario is "profile_owner_changed" or "profile_owner_commit" or "profile_owner_stop_during_commit")
            {
                var process = new ResearchFakeOwnedProcess();
                var dependencies = new DeskflowSessionDependencies
                {
                    HasConflictingCore = _ => false,
                    StartProcessAsync = (_, _) => Task.FromResult<IDeskflowOwnedProcess>(process),
                    ConnectCoreIpcAsync = (_, _) => Task.FromException<Stream>(new IOException("synthetic absent IPC"))
                };
                await using var owner = new WindowsPeerLink(keyboard, Path.Combine(folder.Path, "engine.exe"), reopened.Get()!, true, dependencies);
                await using var replacementOwner = new WindowsPeerLink(keyboard, Path.Combine(folder.Path, "engine.exe"), reopened.Get()!, true, dependencies);
                await owner.StartAsync(timeout.Token);
                WindowsPeerLink? currentOwner = owner;
                Task? competingStop = null;
                if (scenario == "profile_owner_changed")
                    reopened.LocalRevocationMarkerCheckpointForTesting = step => { if (step == "before-publish") currentOwner = replacementOwner; };
                if (scenario == "profile_owner_stop_during_commit")
                    reopened.LocalRevocationMarkerCheckpointForTesting = step => { if (step == "before-publish") competingStop = lifecycle.StopAsync(() => Task.CompletedTask); };
                bool published;
                try { published = await NianLink.MultiDevice.PeerLocalRevocationResearch.PublishWithOwnerForResearchAsync(folder.Path, reopened, review, lifecycle, () => currentOwner, timeout.Token); }
                finally { reopened.LocalRevocationMarkerCheckpointForTesting = null; }
                Assert.True(process.HasExited);
                Assert.Equal(scenario == "profile_owner_commit", published);
                Assert.Equal(published, File.Exists(markerPath));
                if (scenario == "profile_owner_stop_during_commit") { Assert.NotNull(competingStop); await competingStop.WaitAsync(TimeSpan.FromSeconds(5), timeout.Token); }
                relayStop.Cancel(); proxyPeer.Dispose(); await Task.WhenAll(up, down);
                return;
            }
            Assert.False(await NianLink.MultiDevice.PeerLocalRevocationResearch.PublishWithLeasesAsync(Path.Combine(folder.Path, "unrelated"), reopened, review, lifecycle, timeout.Token));
            Assert.False(File.Exists(markerPath));
            using (var occupied = new FileStream(lockPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                await Assert.ThrowsAsync<IOException>(() => NianLink.MultiDevice.PeerLocalRevocationResearch.PublishWithLeasesAsync(folder.Path, reopened, review, lifecycle, timeout.Token));
            Assert.False(File.Exists(markerPath));
            await File.WriteAllTextAsync(active, "stale request", timeout.Token);
            Assert.False(await NianLink.MultiDevice.PeerLocalRevocationResearch.PublishWithLeasesAsync(folder.Path, reopened, review, lifecycle, timeout.Token));
            Assert.False(File.Exists(markerPath));
            await File.WriteAllBytesAsync(active, before, timeout.Token);
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var finishStart = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var pending = lifecycle.StartWithResultAsync(async current => { started.SetResult(); await finishStart.Task; return current(); });
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5), timeout.Token);
            Assert.False(await NianLink.MultiDevice.PeerLocalRevocationResearch.PublishWithLeasesAsync(folder.Path, reopened, review, lifecycle, timeout.Token));
            Assert.False(File.Exists(markerPath));
            finishStart.SetResult(); await pending;
            // A completed start does not establish that its owned session stopped.
            // No real stopped capability exists yet, so even otherwise valid state
            // must remain blocked and never publish the marker.
            Assert.False(await NianLink.MultiDevice.PeerLocalRevocationResearch.PublishWithLeasesAsync(folder.Path, reopened, review, lifecycle, timeout.Token));
            Assert.False(File.Exists(markerPath));
            relayStop.Cancel(); proxyPeer.Dispose(); await Task.WhenAll(up, down);
            return;
        }
        if (scenario is "archive_then_marker_interrupted_before" or "archive_then_marker_interrupted_after")
        {
            var keyboard = Path.Combine(folder.Path, "synthetic-keyboard");
            var tls = Path.Combine(keyboard, "tls"); Directory.CreateDirectory(tls);
            var trust = Path.Combine(tls, "trusted-servers");
            var certificate = Path.Combine(tls, "deskflow.pem");
            await File.WriteAllTextAsync(trust, "synthetic trust", timeout.Token);
            await File.WriteAllTextAsync(certificate, "synthetic certificate", timeout.Token);
            var activeBefore = await File.ReadAllBytesAsync(Path.Combine(peerPath, "peer-invitation.bin"), timeout.Token);
            var receiptBefore = await File.ReadAllBytesAsync(completedFile, timeout.Token);
            using (PeerKeyboardTrustArchive.AcquireAndArchive(keyboard))
            {
                Assert.Throws<IOException>(() => new FileStream(Path.Combine(keyboard, ".session.lock"), FileMode.Open, FileAccess.ReadWrite, FileShare.None));
                reopened.LocalRevocationMarkerCheckpointForTesting = step =>
                {
                    if (step == (scenario == "archive_then_marker_interrupted_before" ? "before-publish" : "published"))
                        throw new IOException("synthetic interruption");
                };
                try { await Assert.ThrowsAsync<IOException>(() => reopened.PublishLocalRevocationMarkerForResearchAsync(review, timeout.Token)); }
                finally { reopened.LocalRevocationMarkerCheckpointForTesting = null; }
            }
            Assert.False(File.Exists(trust));
            Assert.Equal("synthetic trust", await File.ReadAllTextAsync(Assert.Single(Directory.GetFiles(tls, "trusted-servers.unpaired-*")), timeout.Token));
            Assert.Equal("synthetic certificate", await File.ReadAllTextAsync(certificate, timeout.Token));
            Assert.Equal(activeBefore, await File.ReadAllBytesAsync(Path.Combine(peerPath, "peer-invitation.bin"), timeout.Token));
            Assert.Equal(receiptBefore, await File.ReadAllBytesAsync(completedFile, timeout.Token));
            await reopened.DisposeAsync();
            await using var afterInterruptedArchive = await PeerInvitationStore.OpenAsync(peerPath, protector, timeout.Token);
            if (scenario == "archive_then_marker_interrupted_before") Assert.NotNull(afterInterruptedArchive.Get());
            else Assert.Throws<PairingRecoveryRequiredException>(() => afterInterruptedArchive.Get());
            relayStop.Cancel(); proxyPeer.Dispose(); await Task.WhenAll(up, down);
            return;
        }
        Assert.Equal(identity.TransactionId, review.TransactionId);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(Convert.FromBase64String(reopened.Get()!.Token))), review.TokenHash);
        Assert.Equal(review.TokenHash, PeerInvitationStore.HashLocalRevocationToken(" \n" + reopened.Get()!.Token + "\t"));
        Assert.Throws<ArgumentException>(() => PeerInvitationStore.HashLocalRevocationToken(Convert.ToBase64String(new byte[31])));
        Assert.DoesNotContain(reopened.Get()!.Token, review.ToString());
        var localRevoked = PeerInvitationStore.LocalRevocationRecord.FromReview(review);
        Assert.Throws<InvalidDataException>(() => PeerInvitationStore.LocalRevocationRecord.FromReview(review with { StageId = Guid.NewGuid() }));
        Assert.Throws<InvalidDataException>(() => PeerInvitationStore.LocalRevocationRecord.FromReview(review with { TransactionId = Guid.NewGuid() }));
        var encodedRecord = localRevoked.Encode();
        var decodedRecord = PeerInvitationStore.LocalRevocationRecord.Decode(encodedRecord);
        Assert.Equal(localRevoked, decodedRecord);
        var independentIdentity = identity with { TransactionId = Guid.NewGuid(), SessionId = Guid.NewGuid(), OfferNonce = Guid.NewGuid() };
        Assert.False(decodedRecord.Conflicts(independentIdentity, Guid.NewGuid()));
        Assert.True(decodedRecord.Conflicts(independentIdentity with { TransactionId = identity.TransactionId }, Guid.NewGuid()));
        Assert.True(decodedRecord.Conflicts(independentIdentity with { SessionId = identity.SessionId }, Guid.NewGuid()));
        Assert.True(decodedRecord.Conflicts(independentIdentity with { OfferNonce = identity.OfferNonce }, Guid.NewGuid()));
        Assert.True(decodedRecord.Conflicts(independentIdentity, review.StageId));
        Assert.True(decodedRecord.Conflicts(independentIdentity with { OfferNonce = Guid.Empty }, Guid.NewGuid()));
        Assert.True(decodedRecord.DeniesToken(" \n" + reopened.Get()!.Token + "\t"));
        Assert.False(decodedRecord.DeniesToken(Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))));
        Assert.DoesNotContain(reopened.Get()!.Token, decodedRecord.ToString());
        Assert.Throws<InvalidDataException>(() => PeerInvitationStore.LocalRevocationRecord.Decode(encodedRecord[..^1]));
        var invalidMarker = encodedRecord.ToArray(); invalidMarker[0] ^= 0x01;
        Assert.Throws<InvalidDataException>(() => PeerInvitationStore.LocalRevocationRecord.Decode(invalidMarker));
        invalidMarker = encodedRecord.ToArray(); invalidMarker[200] = 2;
        Assert.Throws<InvalidDataException>(() => PeerInvitationStore.LocalRevocationRecord.Decode(invalidMarker));
        Assert.True(await reopened.IsCurrentLocalRevocationReviewAsync(review, timeout.Token));
        await using (var otherStore = await PeerInvitationStore.OpenAsync(Path.Combine(folder.Path, "unrelated-peer"), protector, timeout.Token))
            Assert.False(await otherStore.IsCurrentLocalRevocationReviewAsync(review, timeout.Token));
        if (scenario == "resume")
        {
            var activeFile = Path.Combine(peerPath, "peer-invitation.bin");
            var activeBytes = await File.ReadAllBytesAsync(activeFile, timeout.Token);
            reopened.LocalRevocationReviewCheckpointForTesting = () => File.WriteAllText(activeFile, "changed during review");
            try { Assert.Null(await reopened.CaptureLocalRevocationReviewAsync(timeout.Token)); }
            finally { reopened.LocalRevocationReviewCheckpointForTesting = null; await File.WriteAllBytesAsync(activeFile, activeBytes, timeout.Token); }
            Assert.True(await reopened.IsCurrentLocalRevocationReviewAsync(review, timeout.Token));
            await File.WriteAllTextAsync(activeFile, "changed after confirmation", timeout.Token);
            try { Assert.False(await reopened.PublishLocalRevocationMarkerForResearchAsync(review, timeout.Token)); }
            finally { await File.WriteAllBytesAsync(activeFile, activeBytes, timeout.Token); }
            Assert.False(File.Exists(Path.Combine(peerPath, "peer-local-revocation.bin")));
            Assert.True(await reopened.IsCurrentLocalRevocationReviewAsync(review, timeout.Token));

            var retiredPath = Path.Combine(peerPath, "peer-retired.bin");
            Assert.False(File.Exists(retiredPath));
            var completionBeforeCoexist = await File.ReadAllBytesAsync(completedFile, timeout.Token);
            // Interruption after publishing RetiredCompleted can legally leave
            // both the index entry and the original completion record present.
            var coexist = new byte[12 + 81]; "NLRIDX02"u8.CopyTo(coexist);
            BinaryPrimitives.WriteInt32LittleEndian(coexist.AsSpan(8), 1);
            identity.TransactionId.TryWriteBytes(coexist.AsSpan(12, 16));
            identity.SessionId.TryWriteBytes(coexist.AsSpan(28, 16));
            identity.OfferNonce.TryWriteBytes(coexist.AsSpan(44, 16));
            coexist[60] = 2;
            Convert.FromHexString(review.Binding.Commitment()).CopyTo(coexist, 61);
            await File.WriteAllBytesAsync(retiredPath, coexist, timeout.Token);
            try
            {
                Assert.False(await reopened.IsCurrentLocalRevocationReviewAsync(review, timeout.Token));
                var coexistReview = await reopened.CaptureLocalRevocationReviewAsync(timeout.Token);
                Assert.NotNull(coexistReview);
                Assert.True(await reopened.IsCurrentLocalRevocationReviewAsync(coexistReview, timeout.Token));
                Assert.Equal(completionBeforeCoexist, await File.ReadAllBytesAsync(completedFile, timeout.Token));
            }
            finally { File.Delete(retiredPath); }
            await File.WriteAllTextAsync(retiredPath, "invalid retirement evidence", timeout.Token);
            try { Assert.False(await reopened.IsCurrentLocalRevocationReviewAsync(review, timeout.Token)); }
            finally { File.Delete(retiredPath); }
            Assert.True(await reopened.IsCurrentLocalRevocationReviewAsync(review, timeout.Token));

            // An index changed A→B→A during review must never let B's semantics
            // authorize a snapshot whose recorded ciphertext is A.
            var conflicting = new byte[12 + 81];
            "NLRIDX02"u8.CopyTo(conflicting);
            BinaryPrimitives.WriteInt32LittleEndian(conflicting.AsSpan(8), 1);
            identity.TransactionId.TryWriteBytes(conflicting.AsSpan(12, 16));
            Guid.NewGuid().TryWriteBytes(conflicting.AsSpan(28, 16));
            Guid.NewGuid().TryWriteBytes(conflicting.AsSpan(44, 16));
            conflicting[60] = 2; // A conflicting completed binding.
            var empty = new byte[12]; "NLRIDX02"u8.CopyTo(empty);
            await File.WriteAllBytesAsync(retiredPath, conflicting, timeout.Token);
            reopened.LocalRevocationRetiredCheckpointForTesting = step =>
                File.WriteAllBytes(retiredPath, step == "read" ? empty : conflicting);
            try { Assert.Null(await reopened.CaptureLocalRevocationReviewAsync(timeout.Token)); }
            finally { reopened.LocalRevocationRetiredCheckpointForTesting = null; File.Delete(retiredPath); }
        }
        if (scenario is "local_marker" or "local_marker_before_publish" or "local_marker_after_publish" or "local_marker_protector_failure" or "local_marker_commit_rejected")
        {
            var activeFile = Path.Combine(peerPath, "peer-invitation.bin");
            var markerFile = Path.Combine(peerPath, "peer-local-revocation.bin");
            var beforeActive = await File.ReadAllBytesAsync(activeFile, timeout.Token);
            var beforeCompletion = await File.ReadAllBytesAsync(completedFile, timeout.Token);
            var prior = reopened.Get()!;
            if (scenario == "local_marker_commit_rejected")
            {
                await Assert.ThrowsAsync<InvalidOperationException>(() => reopened.PublishLocalRevocationMarkerWithCommitForResearchAsync(review, _ => true, timeout.Token));
                Action? delayed = null;
                Assert.False(await reopened.PublishLocalRevocationMarkerWithCommitForResearchAsync(review, action => { delayed = action; return false; }, timeout.Token));
                Assert.Throws<InvalidOperationException>(() => delayed!());
                Assert.False(await reopened.PublishLocalRevocationMarkerWithCommitForResearchAsync(review, _ => false, timeout.Token));
                Assert.False(File.Exists(markerFile));
                Assert.Equal(prior, reopened.Get());
                Assert.Equal(beforeActive, await File.ReadAllBytesAsync(activeFile, timeout.Token));
                Assert.Equal(beforeCompletion, await File.ReadAllBytesAsync(completedFile, timeout.Token));
                relayStop.Cancel(); proxyPeer.Dispose(); await Task.WhenAll(up, down);
                return;
            }
            if (scenario is "local_marker_before_publish" or "local_marker_protector_failure")
            {
                if (scenario == "local_marker_before_publish")
                    reopened.LocalRevocationMarkerCheckpointForTesting = step => { if (step == "before-publish") throw new IOException("synthetic interruption"); };
                else protector.FailNextProtect = true;
                try
                {
                    if (scenario == "local_marker_before_publish")
                        await Assert.ThrowsAsync<IOException>(() => reopened.PublishLocalRevocationMarkerForResearchAsync(review, timeout.Token));
                    else await Assert.ThrowsAsync<CryptographicException>(() => reopened.PublishLocalRevocationMarkerForResearchAsync(review, timeout.Token));
                }
                finally { reopened.LocalRevocationMarkerCheckpointForTesting = null; }
                Assert.False(File.Exists(markerFile));
                Assert.Equal(prior, reopened.Get());
                Assert.True(await reopened.IsCurrentLocalRevocationReviewAsync(review, timeout.Token));
                Assert.Equal(beforeActive, await File.ReadAllBytesAsync(activeFile, timeout.Token));
                Assert.Equal(beforeCompletion, await File.ReadAllBytesAsync(completedFile, timeout.Token));
                relayStop.Cancel(); proxyPeer.Dispose(); await Task.WhenAll(up, down);
                return;
            }
            using var readStarted = new ManualResetEventSlim();
            using var releaseRead = new ManualResetEventSlim();
            reopened.InvitationReadCheckpointForTesting = () => { readStarted.Set(); releaseRead.Wait(TimeSpan.FromSeconds(5)); };
            var racingRead = Task.Run(() => reopened.Get(), timeout.Token);
            Assert.True(readStarted.Wait(TimeSpan.FromSeconds(5)));
            if (scenario == "local_marker_after_publish")
                reopened.LocalRevocationMarkerCheckpointForTesting = step => { if (step == "published") throw new IOException("synthetic interruption"); };
            try
            {
                if (scenario == "local_marker_after_publish")
                    await Assert.ThrowsAsync<IOException>(() => reopened.PublishLocalRevocationMarkerForResearchAsync(review, timeout.Token));
                else Assert.True(await reopened.PublishLocalRevocationMarkerForResearchAsync(review, timeout.Token));
            }
            finally { reopened.LocalRevocationMarkerCheckpointForTesting = null; releaseRead.Set(); }
            await Assert.ThrowsAsync<PairingRecoveryRequiredException>(async () => await racingRead);
            reopened.InvitationReadCheckpointForTesting = null;
            Assert.Throws<PairingRecoveryRequiredException>(() => reopened.Get());
            Assert.Equal(beforeActive, await File.ReadAllBytesAsync(activeFile, timeout.Token));
            Assert.Equal(beforeCompletion, await File.ReadAllBytesAsync(completedFile, timeout.Token));
            var changedAddress = prior with { Host = "127.0.0.2", Token = " \n" + prior.Token + "\t" };
            await Assert.ThrowsAsync<PairingRecoveryRequiredException>(() => reopened.SaveConfirmedAsync(changedAddress, changedAddress.CertificateSha256, timeout.Token));
            await Assert.ThrowsAsync<PairingRecoveryRequiredException>(() => reopened.StagePendingAsync(identity, prior, prior.PeerName,
                prior.CertificateSha256, PeerInvitationStore.ComputePendingDigest(prior), DateTimeOffset.UtcNow, timeout.Token));
            var marker = await reopened.ReadLocalRevocationMarkerForResearchAsync(timeout.Token);
            Assert.NotNull(marker);
            Assert.True(marker.DeniesToken(changedAddress.Token));
            Assert.True(marker.Conflicts(identity, review.StageId));
            relayStop.Cancel(); proxyPeer.Dispose(); await Task.WhenAll(up, down);
            await reopened.DisposeAsync();
            await using var afterRestart = await PeerInvitationStore.OpenAsync(peerPath, protector, timeout.Token);
            Assert.Throws<PairingRecoveryRequiredException>(() => afterRestart.Get());
            Assert.Equal(PairingRecoveryPhase.EvidenceProblem, (await afterRestart.GetPairingRecoveryStatusAsync(timeout.Token)).Phase);
            Assert.Equal(marker, await afterRestart.ReadLocalRevocationMarkerForResearchAsync(timeout.Token));
            Assert.Equal(beforeActive, await File.ReadAllBytesAsync(activeFile, timeout.Token));
            Assert.Equal(beforeCompletion, await File.ReadAllBytesAsync(completedFile, timeout.Token));
            await AssertNoHistoricalAbsenceReplyAsync(afterRestart, review.Binding, hostCert, peerCert, timeout.Token);
            if (scenario == "local_marker")
            {
                await AssertReservationFastPathBlockedAsync(afterRestart, peerPath, review.Binding, identity, offer, hostCert, peerCert, timeout.Token);
                await using var heldMarker = new FileStream(markerFile, FileMode.Open, FileAccess.Read, FileShare.None);
                Assert.Throws<PairingRecoveryRequiredException>(() => afterRestart.Get());
                await Assert.ThrowsAsync<IOException>(() => afterRestart.ReadLocalRevocationMarkerForResearchAsync(timeout.Token));
            }
            var beforeMarker = await File.ReadAllBytesAsync(markerFile, timeout.Token);
            Assert.DoesNotContain(prior.Token, System.Text.Encoding.ASCII.GetString(beforeMarker));
            await File.WriteAllTextAsync(markerFile, "damaged local marker", timeout.Token);
            try
            {
                Assert.Throws<PairingRecoveryRequiredException>(() => afterRestart.Get());
                await Assert.ThrowsAsync<InvalidDataException>(() => afterRestart.ReadLocalRevocationMarkerForResearchAsync(timeout.Token));
                Assert.Equal(PairingRecoveryPhase.EvidenceProblem, (await afterRestart.GetPairingRecoveryStatusAsync(timeout.Token)).Phase);
            }
            finally { await File.WriteAllBytesAsync(markerFile, beforeMarker, timeout.Token); }
            return;
        }
        if (scenario is "local_marker_retired_fast" or "history_retired_fast")
        {
            var retired = new byte[12 + 81]; "NLRIDX02"u8.CopyTo(retired);
            BinaryPrimitives.WriteInt32LittleEndian(retired.AsSpan(8), 1);
            identity.TransactionId.TryWriteBytes(retired.AsSpan(12, 16));
            identity.SessionId.TryWriteBytes(retired.AsSpan(28, 16));
            identity.OfferNonce.TryWriteBytes(retired.AsSpan(44, 16));
            retired[60] = 2; Convert.FromHexString(review.Binding.Commitment()).CopyTo(retired, 61);
            await File.WriteAllBytesAsync(Path.Combine(peerPath, "peer-retired.bin"), retired, timeout.Token);
            var coexistReview = await reopened.CaptureLocalRevocationReviewAsync(timeout.Token);
            Assert.NotNull(coexistReview);
            relayStop.Cancel(); proxyPeer.Dispose(); await Task.WhenAll(up, down);
            await AssertRetiredFastPathBlockedAsync(reopened, vault, coexistReview, completedFile, hostCert, peerCert, timeout.Token, scenario == "history_retired_fast");
            return;
        }
#endif
        var evidenceBeforeRemoval = await File.ReadAllBytesAsync(completedFile, timeout.Token);
        var activeBeforeRemoval = reopened.Get()!;
        await Assert.ThrowsAsync<InvalidOperationException>(() => reopened.RemoveConfirmedAsync(activeBeforeRemoval, timeout.Token));
        Assert.Equal(activeBeforeRemoval, reopened.Get());
        Assert.Equal(evidenceBeforeRemoval, await File.ReadAllBytesAsync(completedFile, timeout.Token));
        relayStop.Cancel(); proxyPeer.Dispose();
        await Task.WhenAll(up, down);

        await vault.DisposeAsync();
        await using var reopenedVault = await MultiDeviceCredentialVault.OpenAsync(vaultPath, protector, timeout.Token);
        if (scenario == "revoked") Assert.True(await reopenedVault.RevokeAsync("peer", timeout.Token));
        if (scenario == "damaged") await File.WriteAllTextAsync(completedFile, "damaged completion evidence", timeout.Token);
        MultiPeerInvitation? replacement = null;
        if (scenario is "replaced_invitation" or "manual_replace_blocked")
        {
            replacement = reopened.Get()! with { Token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)) };
            if (scenario == "manual_replace_blocked")
                await Assert.ThrowsAsync<InvalidOperationException>(() => reopened.SaveConfirmedAsync(replacement, replacement.CertificateSha256, timeout.Token));
            else
                await File.WriteAllTextAsync(Path.Combine(peerPath, "peer-invitation.bin"), replacement.ToJson(), timeout.Token);
        }
#if PEER_LOCAL_REVOCATION_RESEARCH
        if (scenario is "damaged" or "replaced_invitation")
            Assert.False(await reopened.IsCurrentLocalRevocationReviewAsync(review, timeout.Token));
#endif
        await PrivateFiles.EnsureCertificateAsync(Path.Combine(folder.Path, "other-peer.pem"), timeout.Token);
        using var otherPeerCert = PrivateFiles.LoadTlsCertificate(Path.Combine(folder.Path, "other-peer.pem"));
        var freshPeerCert = scenario == "changed_peer_identity" ? otherPeerCert : peerCert;
        var freshNow = DateTimeOffset.UtcNow;
        var freshOffer = new PeerIdentityOffer { Name = "peer", Platform = "windows", KeyboardFingerprint = DeskLinkFingerprint.OfCertificate(freshPeerCert),
            Nonce = Guid.NewGuid().ToString("N"), ExpiresAtUtc = freshNow.AddMinutes(2) };
        var freshIdentity = new PairingSessionIdentity(Guid.NewGuid(), Guid.ParseExact(freshOffer.Nonce, "N"), Guid.NewGuid(),
            "host", freshOffer.Name, DeskLinkFingerprint.OfCertificate(hostCert), freshOffer.KeyboardFingerprint, freshNow.AddMinutes(1));
        using var freshListener = new TcpListener(IPAddress.Loopback, 0); freshListener.Start(1);
        using var freshPeerSocket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        var freshConnecting = freshPeerSocket.ConnectAsync((IPEndPoint)freshListener.LocalEndpoint, timeout.Token);
        using var freshHostSocket = await freshListener.AcceptSocketAsync(timeout.Token); await freshConnecting;
        var freshHostTask = PairingAuthenticatedChannel.StartHostAsync(freshHostSocket, hostCert, freshIdentity, freshOffer, timeout.Token);
        var freshPeerTask = PairingAuthenticatedChannel.StartPeerAsync(freshPeerSocket, freshPeerCert, freshIdentity, freshOffer, timeout.Token);
        await Task.WhenAll(freshHostTask, freshPeerTask);
        await using var freshHost = await freshHostTask; await using var freshPeer = await freshPeerTask;
        await Task.WhenAll(freshHost.ConfirmLocalAsync(timeout.Token), freshPeer.ReceiveRemoteConfirmationAsync(timeout.Token));
        await Task.WhenAll(freshPeer.ConfirmLocalAsync(timeout.Token), freshHost.ReceiveRemoteConfirmationAsync(timeout.Token));
        using var freshHostDelivery = freshHost.BeginDelivery(); using var freshPeerDelivery = freshPeer.BeginDelivery();
        var operation = freshPeerDelivery.ReceivePairingOperationAsync(timeout.Token);
        await freshHostDelivery.SendPairingOperationAsync(true, timeout.Token);
        Assert.True(await operation);
        var resumeHost = freshHostDelivery.ResumeHistoricalCommittedAsync(reopenedVault, timeout.Token);
        var resumePeer = freshPeerDelivery.AnswerHistoricalCommittedAsync(reopened, timeout.Token);
        if (scenario is not ("resume" or "manual_replace_blocked"))
        {
            await Assert.ThrowsAnyAsync<Exception>(() => Task.WhenAll(resumeHost, resumePeer).WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.True(File.Exists(Path.Combine(vaultPath, "pending-prepare.bin")));
            Assert.True(File.Exists(Path.Combine(vaultPath, "pending-grant.bin")));
            Assert.True(reopenedVault.IsAuthorized("oldpeer", oldToken));
            if (replacement is not null)
                Assert.Equal(replacement.ToJson(), await File.ReadAllTextAsync(Path.Combine(peerPath, "peer-invitation.bin"), timeout.Token));
            return;
        }
        await Task.WhenAll(resumeHost, resumePeer).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(await resumeHost);
        Assert.True(await resumePeer);
        await Assert.ThrowsAsync<InvalidOperationException>(() => freshHostDelivery.ResumeHistoricalCommittedAsync(reopenedVault, timeout.Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => freshPeerDelivery.AnswerHistoricalCommittedAsync(reopened, timeout.Token));
        var finished = await reopenedVault.GetPairingRecoveryStatusAsync(timeout.Token);
        Assert.Equal(PairingRecoveryPhase.AppliedCleanup, finished.Phase);
        Assert.True(File.Exists(Path.Combine(vaultPath, "pending-prepare.bin")));
        Assert.True(File.Exists(Path.Combine(vaultPath, "pending-grant.bin")));
        await freshHostDelivery.CleanupHistoricalFinishedDeliveryAsync(timeout.Token);
        Assert.Equal(PairingRecoveryPhase.None, (await reopenedVault.GetPairingRecoveryStatusAsync(timeout.Token)).Phase);
        Assert.True(reopenedVault.IsAuthorized("oldpeer", oldToken));
        Assert.Equal("peer", reopened.Get()!.PeerName);
    }

#if PEER_LOCAL_REVOCATION_RESEARCH
    private static async Task AssertFreshConfirmedPairingAfterLogicalRevocationAsync(PeerInvitationStore store, string vaultPath,
        IMultiDeviceSecretProtector protector, MultiPeerInvitation prior, X509Certificate2 hostCertificate, X509Certificate2 peerCertificate, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var offer = new PeerIdentityOffer { Name = prior.PeerName, Platform = "windows", KeyboardFingerprint = DeskLinkFingerprint.OfCertificate(peerCertificate),
            Nonce = Guid.NewGuid().ToString("N"), ExpiresAtUtc = now.AddMinutes(2) };
        var identity = new PairingSessionIdentity(Guid.NewGuid(), Guid.ParseExact(offer.Nonce, "N"), Guid.NewGuid(),
            prior.HostName, prior.PeerName, DeskLinkFingerprint.OfCertificate(hostCertificate), offer.KeyboardFingerprint, now.AddMinutes(1));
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
        await using var vault = await MultiDeviceCredentialVault.OpenAsync(vaultPath, protector, ct);
        using var hostDelivery = host.BeginDelivery(); using var peerDelivery = peer.BeginDelivery();
        await hostDelivery.StageHostGrantAsync(vault, ct);
        await hostDelivery.FreezeHostInvitationForLoopbackTestAsync(24821, 24800, 24822, ct);
        await Task.WhenAll(hostDelivery.SendPrepareAndAwaitReadyAsync(ct), peerDelivery.ReceivePrepareAndStageAsync(store, ct));
        await hostDelivery.CommitVerifiedReadyAsync(ct);
        await Task.WhenAll(hostDelivery.SendCommittedAsync(ct), peerDelivery.ReceiveCommittedAsync(store, ct));
        await Task.WhenAll(hostDelivery.ReceiveAppliedAsync(ct), peerDelivery.PromoteAndSendAppliedAsync(store, ct));
        await Task.WhenAll(hostDelivery.SendFinalAndAwaitAckAsync(ct), peerDelivery.ReceiveFinalAndFinalizeAsync(store, ct));
        await hostDelivery.CleanupFinishedDeliveryAsync(ct);
        Assert.NotNull(store.Get());
        Assert.NotEqual(prior.Token, store.Get()!.Token);
        Assert.Equal(PairingRecoveryPhase.None, (await store.GetPairingRecoveryStatusAsync(ct)).Phase);
    }

    private static async Task AssertNoHistoricalAbsenceReplyAsync(PeerInvitationStore store, PairingHistoricalBinding oldBinding,
        X509Certificate2 hostCertificate, X509Certificate2 peerCertificate, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var offer = new PeerIdentityOffer { Name = oldBinding.Identity.PeerName, Platform = "windows",
            KeyboardFingerprint = DeskLinkFingerprint.OfCertificate(peerCertificate), Nonce = Guid.NewGuid().ToString("N"), ExpiresAtUtc = now.AddMinutes(2) };
        var identity = new PairingSessionIdentity(Guid.NewGuid(), Guid.ParseExact(offer.Nonce, "N"), Guid.NewGuid(),
            oldBinding.Identity.HostName, offer.Name, DeskLinkFingerprint.OfCertificate(hostCertificate), offer.KeyboardFingerprint, now.AddMinutes(1));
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
        using var delivery = peer.BeginDelivery();
        var sent = false;
        await Assert.ThrowsAnyAsync<InvalidOperationException>(() => store.SendHistoricalReadyOrAbsentAsync(delivery, oldBinding,
            (_, _) => { sent = true; return Task.CompletedTask; }, ct));
        Assert.False(sent); // A blocked local revoke must not be misreported as ABSENT or READY.
        await Assert.ThrowsAnyAsync<InvalidOperationException>(() => store.SendHistoricalCompletionAsync(delivery, oldBinding.Commitment(),
            _ => { sent = true; return Task.CompletedTask; }, ct));
        Assert.False(sent); // It must not report the old transaction as completed either.
    }

    private static async Task AssertReservationFastPathBlockedAsync(PeerInvitationStore store, string peerPath,
        PairingHistoricalBinding binding, PairingSessionIdentity identity, PeerIdentityOffer offer,
        X509Certificate2 hostCertificate, X509Certificate2 peerCertificate, CancellationToken ct)
    {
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
        using var delivery = peer.BeginDelivery();
        var reservation = Path.Combine(peerPath, "peer-reservation.bin");
        Assert.False(File.Exists(reservation));
        await File.WriteAllTextAsync(reservation, "synthetic reservation", ct);
        try
        {
            await Assert.ThrowsAsync<PairingRecoveryRequiredException>(() => store.ReserveCapacityAsync(delivery, binding, ct));
        }
        finally { File.Delete(reservation); }
    }

    private static async Task AssertRetiredFastPathBlockedAsync(PeerInvitationStore store, MultiDeviceCredentialVault vault,
        PeerInvitationStore.LocalRevocationReview review, string completionFile,
        X509Certificate2 hostCertificate, X509Certificate2 peerCertificate, CancellationToken ct, bool historyOnly = false)
    {
        var now = DateTimeOffset.UtcNow;
        var offer = new PeerIdentityOffer { Name = review.Binding.Identity.PeerName, Platform = "windows",
            KeyboardFingerprint = DeskLinkFingerprint.OfCertificate(peerCertificate), Nonce = Guid.NewGuid().ToString("N"), ExpiresAtUtc = now.AddMinutes(2) };
        var freshIdentity = new PairingSessionIdentity(Guid.NewGuid(), Guid.ParseExact(offer.Nonce, "N"), Guid.NewGuid(),
            review.Binding.Identity.HostName, offer.Name, DeskLinkFingerprint.OfCertificate(hostCertificate), offer.KeyboardFingerprint, now.AddMinutes(1));
        using var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start(1);
        using var peerSocket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        var connecting = peerSocket.ConnectAsync((IPEndPoint)listener.LocalEndpoint, ct);
        using var hostSocket = await listener.AcceptSocketAsync(ct); await connecting;
        var hostTask = PairingAuthenticatedChannel.StartHostAsync(hostSocket, hostCertificate, freshIdentity, offer, ct);
        var peerTask = PairingAuthenticatedChannel.StartPeerAsync(peerSocket, peerCertificate, freshIdentity, offer, ct);
        await Task.WhenAll(hostTask, peerTask);
        await using var host = await hostTask; await using var peer = await peerTask;
        await Task.WhenAll(host.ConfirmLocalAsync(ct), peer.ReceiveRemoteConfirmationAsync(ct));
        await Task.WhenAll(peer.ConfirmLocalAsync(ct), host.ReceiveRemoteConfirmationAsync(ct));
        using var hostDelivery = host.BeginDelivery(); using var peerDelivery = peer.BeginDelivery();
        var operation = peerDelivery.ReceivePairingOperationAsync(ct);
        await hostDelivery.SendPairingOperationAsync(true, ct); Assert.True(await operation);
        peerDelivery.BeforePeerRetireForResearchTest = async () =>
        {
            if (historyOnly)
                await File.WriteAllBytesAsync(Path.Combine(Path.GetDirectoryName(completionFile)!, "peer-local-revocation-history.bin"),
                    PeerInvitationStore.EncodeLocalRevocationHistoryForResearch([PeerInvitationStore.LocalRevocationRecord.FromReview(review)]), ct);
            else Assert.True(await store.PublishLocalRevocationMarkerForResearchAsync(review, ct));
            // Simulate an interrupted later cleanup in this synthetic test profile.
            File.Delete(completionFile);
        };
        var hostRecovery = hostDelivery.ResumeHistoricalCommittedAsync(vault, ct);
        var peerRecovery = peerDelivery.AnswerHistoricalCommittedAsync(store, ct);
        await Assert.ThrowsAsync<PairingRecoveryRequiredException>(() => peerRecovery.WaitAsync(TimeSpan.FromSeconds(5), ct));
        peerSocket.Dispose();
        await Assert.ThrowsAnyAsync<Exception>(() => hostRecovery.WaitAsync(TimeSpan.FromSeconds(5), ct));
        Assert.Throws<PairingRecoveryRequiredException>(() => store.Get());
    }
#endif

#if PEER_LOCAL_REVOCATION_RESEARCH
    private sealed class ResearchFakeOwnedProcess : IDeskflowOwnedProcess
    {
        private readonly TaskCompletionSource<int> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Id => 5678;
        public bool HasExited => completion.Task.IsCompleted;
        public Task<int> Completion => completion.Task;
        public Task StopAsync(CancellationToken ct = default) { completion.TrySetResult(0); return Task.CompletedTask; }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
#endif
    private static async Task ForwardAsync(NetworkStream from, NetworkStream to, Func<bool> shouldDrop,
        TaskCompletionSource dropped, CancellationToken ct)
    {
        var buffer = new byte[16384];
        try
        {
            while (true)
            {
                var count = await from.ReadAsync(buffer, ct);
                if (count == 0) break;
                if (shouldDrop()) { dropped.TrySetResult(); continue; }
                await to.WriteAsync(buffer.AsMemory(0, count), ct);
            }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or OperationCanceledException or SocketException) { }
    }

    private sealed class TestProtector : IMultiDeviceSecretProtector
    {
        public bool FailNextProtect { get; set; }
        public byte[] Protect(byte[] value)
        {
            if (FailNextProtect) { FailNextProtect = false; throw new CryptographicException("synthetic protection failure"); }
            return value.ToArray();
        }
        public byte[] Unprotect(byte[] value) => value.ToArray();
    }
}
