#if PEER_LOCAL_REVOCATION_RESEARCH
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography.X509Certificates;
using System.Windows.Threading;
using DesktopToolbox.DeskLink;
using DesktopToolbox.DeskLink.Collaboration;
using NianLink.MultiDevice;
#if RESEARCH_HIGH_LEVEL_PAIRING
using NianLink.CandidateDiscovery;
using NianLink.TestSupport;
#endif

namespace MultiDevice.Windows.Tests;

public sealed class PeerUnpairResearchUiTests
{
    [Fact]
    public void ExplicitUnpairStopsOwnedSessionAndResumesAfterInterruptedArchive()
    {
#if RESEARCH_HIGH_LEVEL_PAIRING
        if (VerifiedLanBinding.GetEligibleAddresses().Count == 0)
            throw Xunit.Sdk.SkipException.ForSkip("隔离高层测试需要可核验的私网物理网卡。");
#endif
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
            async void Run()
            {
                try { await RunScenario(); } catch (Exception error) { failure = error; }
                finally { Dispatcher.CurrentDispatcher.InvokeShutdown(); }
            }
            Dispatcher.CurrentDispatcher.BeginInvoke(new Action(Run)); Dispatcher.Run();
        });
        thread.SetApartmentState(ApartmentState.STA); thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(55)), "Synthetic UI test timed out.");
        if (failure is not null) throw new Xunit.Sdk.XunitException(failure.ToString());
    }

    private static async Task RunScenario()
    {
        var profile = Path.Combine(TestWorkRoot.Directory, "peer-unpair-ui-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(profile);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        await PrivateFiles.EnsureCertificateAsync(Path.Combine(profile, "host.pem"), timeout.Token);
        await PrivateFiles.EnsureCertificateAsync(Path.Combine(profile, "peer.pem"), timeout.Token);
        using var hostCert = PrivateFiles.LoadTlsCertificate(Path.Combine(profile, "host.pem"));
        using var peerCert = PrivateFiles.LoadTlsCertificate(Path.Combine(profile, "peer.pem"));
        var now = DateTimeOffset.UtcNow;
        var offer = new PeerIdentityOffer { Name = "peer", Platform = "windows", KeyboardFingerprint = DeskLinkFingerprint.OfCertificate(peerCert),
            Nonce = Guid.NewGuid().ToString("N"), ExpiresAtUtc = now.AddMinutes(2) };
        var identity = new PairingSessionIdentity(Guid.NewGuid(), Guid.ParseExact(offer.Nonce, "N"), Guid.NewGuid(),
            "host", "peer", DeskLinkFingerprint.OfCertificate(hostCert), offer.KeyboardFingerprint, now.AddMinutes(1));
        var protector = new Protector();
        var peerPath = Path.Combine(profile, "client", "trust");
        await using var vault = await MultiDeviceCredentialVault.OpenAsync(Path.Combine(profile, "vault"), protector, timeout.Token);
        var store = await PeerInvitationStore.OpenAsync(peerPath, protector, timeout.Token);
        await CreateLostAckAsync(store, vault, hostCert, peerCert, identity, offer, timeout.Token);
        var prior = store.Get()!;
        Assert.Equal(PairingRecoveryPhase.CompletedAwaitingHost, (await store.GetPairingRecoveryStatusAsync(timeout.Token)).Phase);
        var originalCompletion = Path.Combine(peerPath, $"peer-completed-{identity.TransactionId:N}.bin");
        var completionBytes = await File.ReadAllBytesAsync(originalCompletion, timeout.Token);
        var keyboard = Path.Combine(profile, "client", "keyboard");
        var fakeProcess = new FakeProcess();
        var dependencies = new DeskflowSessionDependencies
        {
            HasConflictingCore = _ => false,
            StartProcessAsync = (_, _) => Task.FromResult<IDeskflowOwnedProcess>(fakeProcess),
            ConnectCoreIpcAsync = (_, _) => Task.FromException<Stream>(new IOException("synthetic absent IPC"))
        };
        var link = new WindowsPeerLink(keyboard, Path.Combine(profile, "engine.exe"), prior, true, dependencies);
        await link.StartAsync(timeout.Token);
        var trustPath = Path.Combine(keyboard, "tls", "trusted-servers");
        await File.WriteAllTextAsync(trustPath, "synthetic keyboard trust", timeout.Token);
        var window = new MainWindow(profile, Path.Combine(profile, "engine.exe"));
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        ((DispatcherTimer)typeof(MainWindow).GetField("timer", flags)!.GetValue(window)!).Stop();
        typeof(MainWindow).GetField("peerStore", flags)!.SetValue(window, store);
        typeof(MainWindow).GetField("peer", flags)!.SetValue(window, link);
        typeof(MainWindow).GetField("peerData", flags)!.SetValue(window, MultiPeerCollaborationClient.Open(prior, true));
        typeof(MainWindow).GetField("peerResearchConflictingCoreForTesting", flags)!.SetValue(window, new Func<bool>(() => false));
        ((System.Windows.Controls.TextBox)typeof(MainWindow).GetField("PeerName", flags)!.GetValue(window)!).Text = "peer";
        var confirm = typeof(MainWindow).GetField("peerResearchConfirmationForTesting", flags)!;
        var remove = typeof(MainWindow).GetMethod("RemovePeerUnfinishedPairingForResearchAsync", flags)!;
        var otherProfile = Path.Combine(profile, "other-profile");
        var otherTrust = Path.Combine(otherProfile, "client", "keyboard", "tls", "trusted-servers");
        Directory.CreateDirectory(Path.GetDirectoryName(otherTrust)!);
        await File.WriteAllTextAsync(otherTrust, "other synthetic keyboard trust", timeout.Token);
        var otherWindow = new MainWindow(otherProfile, Path.Combine(otherProfile, "engine.exe"));
        ((DispatcherTimer)typeof(MainWindow).GetField("timer", flags)!.GetValue(otherWindow)!).Stop();
        typeof(MainWindow).GetField("peerStore", flags)!.SetValue(otherWindow, store);
        typeof(MainWindow).GetField("peerResearchConflictingCoreForTesting", flags)!.SetValue(otherWindow, new Func<bool>(() => false));
        confirm.SetValue(otherWindow, new Func<bool>(() => true));
        await Assert.ThrowsAsync<InvalidOperationException>(() => (Task)remove.Invoke(otherWindow, [store])!);
        Assert.True(File.Exists(otherTrust));
        Assert.False(File.Exists(Path.Combine(peerPath, "peer-local-revocation.bin")));
        confirm.SetValue(window, new Func<bool>(() => false));
        await ClickUnpairAsync(window, timeout.Token);
        Assert.False(fakeProcess.HasExited);
        Assert.True(File.Exists(trustPath));
        Assert.False(File.Exists(Path.Combine(peerPath, "peer-local-revocation.bin")));
        Assert.Equal("已保留现有配对资料。", ((System.Windows.Controls.TextBlock)typeof(MainWindow).GetField("Feedback", flags)!.GetValue(window)!).Text);
        confirm.SetValue(window, new Func<bool>(() => true));
        var lifecycle = typeof(MainWindow).GetField("peerConnectionLifecycle", flags)!.GetValue(window)!;
        Task? competingStop = null;
        store.LocalRevocationMarkerCheckpointForTesting = step =>
        {
            if (step == "before-publish") competingStop = (Task)lifecycle.GetType().GetMethod("StopAsync", flags)!.Invoke(lifecycle, [new Func<Task>(() => Task.CompletedTask)])!;
        };
        InvalidOperationException failure;
        try { failure = await Assert.ThrowsAsync<InvalidOperationException>(() => (Task)remove.Invoke(window, [store])!); }
        finally { store.LocalRevocationMarkerCheckpointForTesting = null; }
        Assert.True(competingStop is not null, $"未到达撤销提交点，实际异常：{failure}");
        await competingStop!.WaitAsync(TimeSpan.FromSeconds(5), timeout.Token);
        Assert.False(File.Exists(Path.Combine(peerPath, "peer-local-revocation.bin")));
        store.LocalLogicalRevocationCheckpointForTesting = step => { if (step == "active-archived") throw new IOException("synthetic interruption"); };
        await Assert.ThrowsAsync<IOException>(() => (Task)remove.Invoke(window, [store])!);
        Assert.True(fakeProcess.HasExited);
        Assert.Null(typeof(MainWindow).GetField("peer", flags)!.GetValue(window));
        Assert.Null(typeof(MainWindow).GetField("peerData", flags)!.GetValue(window));
        Assert.False(File.Exists(trustPath));
        Assert.Single(Directory.GetFiles(Path.Combine(keyboard, "tls"), "trusted-servers.unpaired-*"));
        Assert.Equal(completionBytes, await File.ReadAllBytesAsync(originalCompletion, timeout.Token));
        store.LocalLogicalRevocationCheckpointForTesting = null;
        await store.DisposeAsync();
        store = await PeerInvitationStore.OpenAsync(peerPath, protector, timeout.Token);
        typeof(MainWindow).GetField("peerStore", flags)!.SetValue(window, store);
        try
        {
            Assert.Throws<PairingRecoveryRequiredException>(() => store.Get());
            var conflict = typeof(MainWindow).GetField("peerResearchConflictingCoreForTesting", flags)!;
            conflict.SetValue(window, new Func<bool>(() => true));
            await Assert.ThrowsAsync<InvalidOperationException>(() => (Task)remove.Invoke(window, [store])!);
            Assert.True(File.Exists(Path.Combine(peerPath, "peer-local-revocation.bin")));
            Assert.Equal(completionBytes, await File.ReadAllBytesAsync(originalCompletion, timeout.Token));
            conflict.SetValue(window, new Func<bool>(() => false));
            using (var occupied = new FileStream(Path.Combine(keyboard, ".session.lock"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                await Assert.ThrowsAsync<IOException>(() => (Task)remove.Invoke(window, [store])!);
            Assert.True(File.Exists(Path.Combine(peerPath, "peer-local-revocation.bin")));
            Assert.Equal(completionBytes, await File.ReadAllBytesAsync(originalCompletion, timeout.Token));
            Task? stopDuringCompletion = null;
            store.LocalLogicalRevocationCheckpointForTesting = step =>
            {
                if (step == "before-publish") stopDuringCompletion = (Task)lifecycle.GetType().GetMethod("StopAsync", flags)!.Invoke(lifecycle, [new Func<Task>(() => Task.CompletedTask)])!;
            };
            try { await Assert.ThrowsAsync<InvalidOperationException>(() => (Task)remove.Invoke(window, [store])!); }
            finally { store.LocalLogicalRevocationCheckpointForTesting = null; }
            Assert.NotNull(stopDuringCompletion); await stopDuringCompletion.WaitAsync(TimeSpan.FromSeconds(5), timeout.Token);
            Assert.False(File.Exists(Path.Combine(peerPath, "peer-local-revocation-complete.bin")));
            await ClickUnpairAsync(window, timeout.Token);
            Assert.Null(store.Get());
            Assert.Contains("本机旧配对已解除", ((System.Windows.Controls.TextBlock)typeof(MainWindow).GetField("Feedback", flags)!.GetValue(window)!).Text);
            await Assert.ThrowsAsync<PairingRecoveryRequiredException>(() => store.SaveConfirmedAsync(prior, prior.CertificateSha256, timeout.Token));
            Assert.Equal(completionBytes, await File.ReadAllBytesAsync(Path.Combine(peerPath, $"peer-revoked-{identity.TransactionId:N}-completion.bin"), timeout.Token));
#if RESEARCH_HIGH_LEVEL_PAIRING
            await PairFreshHighLevelAsync(store, Path.Combine(profile, "new-vault"), protector, hostCert, peerCert, prior, timeout.Token);
#else
            await PairFreshAsync(store, Path.Combine(profile, "new-vault"), protector, hostCert, peerCert, prior, timeout.Token);
#endif
        }
        finally { await store.DisposeAsync(); }
        var finalStore = await PeerInvitationStore.OpenAsync(peerPath, protector, timeout.Token);
        Assert.NotNull(finalStore.Get());
        Assert.NotEqual(prior.Token, finalStore.Get()!.Token);
        var nowAgain = DateTimeOffset.UtcNow;
        var nextOffer = new PeerIdentityOffer { Name = "peer", Platform = "windows", KeyboardFingerprint = DeskLinkFingerprint.OfCertificate(peerCert),
            Nonce = Guid.NewGuid().ToString("N"), ExpiresAtUtc = nowAgain.AddMinutes(2) };
        var nextIdentity = new PairingSessionIdentity(Guid.NewGuid(), Guid.ParseExact(nextOffer.Nonce, "N"), Guid.NewGuid(),
            "host", "peer", DeskLinkFingerprint.OfCertificate(hostCert), nextOffer.KeyboardFingerprint, nowAgain.AddMinutes(1));
        await using (var nextVault = await MultiDeviceCredentialVault.OpenAsync(Path.Combine(profile, "second-vault"), protector, timeout.Token))
            await CreateLostAckAsync(finalStore, nextVault, hostCert, peerCert, nextIdentity, nextOffer, timeout.Token);
        var secondOld = finalStore.Get()!;
        Assert.Equal(PairingRecoveryPhase.CompletedAwaitingHost, (await finalStore.GetPairingRecoveryStatusAsync(timeout.Token)).Phase);
        typeof(MainWindow).GetField("peerStore", flags)!.SetValue(window, finalStore);
        finalStore.LocalLogicalRevocationCheckpointForTesting = step => { if (step == "previous-completion-archived") throw new IOException("synthetic interruption"); };
        await Assert.ThrowsAsync<IOException>(() => (Task)remove.Invoke(window, [finalStore])!);
        finalStore.LocalLogicalRevocationCheckpointForTesting = null;
        Assert.NotNull(await finalStore.CaptureLocalRevocationReviewAsync(timeout.Token));
        await finalStore.DisposeAsync();
        finalStore = await PeerInvitationStore.OpenAsync(peerPath, protector, timeout.Token);
        Assert.Equal(secondOld, finalStore.Get());
        await Assert.ThrowsAsync<PairingRecoveryRequiredException>(() => finalStore.SaveConfirmedAsync(prior, prior.CertificateSha256, timeout.Token));
        typeof(MainWindow).GetField("peerStore", flags)!.SetValue(window, finalStore);
        finalStore.LocalLogicalRevocationCheckpointForTesting = step => { if (step == "previous-marker-moved-before-verify") throw new IOException("synthetic interruption"); };
        await Assert.ThrowsAsync<IOException>(() => (Task)remove.Invoke(window, [finalStore])!);
        finalStore.LocalLogicalRevocationCheckpointForTesting = null;
        Assert.Throws<PairingRecoveryRequiredException>(() => finalStore.Get());
        var attempted = secondOld with { Token = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)) };
        await Assert.ThrowsAsync<PairingRecoveryRequiredException>(() => finalStore.SaveConfirmedAsync(attempted, attempted.CertificateSha256, timeout.Token));
        await Assert.ThrowsAsync<PairingRecoveryRequiredException>(() => finalStore.StagePendingAsync(nextIdentity, attempted, attempted.PeerName,
            attempted.CertificateSha256, PeerInvitationStore.ComputePendingDigest(attempted), DateTimeOffset.UtcNow, timeout.Token));
        Assert.NotNull(await finalStore.CaptureLocalRevocationReviewAsync(timeout.Token));
        await finalStore.DisposeAsync();
        finalStore = await PeerInvitationStore.OpenAsync(peerPath, protector, timeout.Token);
        Assert.Equal(secondOld, finalStore.Get());
        await Assert.ThrowsAsync<PairingRecoveryRequiredException>(() => finalStore.SaveConfirmedAsync(prior, prior.CertificateSha256, timeout.Token));
        typeof(MainWindow).GetField("peerStore", flags)!.SetValue(window, finalStore);
        await (Task)remove.Invoke(window, [finalStore])!;
        Assert.Null(finalStore.Get());
        await Assert.ThrowsAsync<PairingRecoveryRequiredException>(() => finalStore.SaveConfirmedAsync(prior, prior.CertificateSha256, timeout.Token));
        await Assert.ThrowsAsync<PairingRecoveryRequiredException>(() => finalStore.SaveConfirmedAsync(secondOld, secondOld.CertificateSha256, timeout.Token));
        await PairFreshAsync(finalStore, Path.Combine(profile, "third-vault"), protector, hostCert, peerCert, secondOld, timeout.Token);
        await finalStore.DisposeAsync();
        await using var finalReopen = await PeerInvitationStore.OpenAsync(peerPath, protector, timeout.Token);
        Assert.NotNull(finalReopen.Get());
        Assert.NotEqual(prior.Token, finalReopen.Get()!.Token);
        Assert.NotEqual(secondOld.Token, finalReopen.Get()!.Token);
    }

    private static async Task ClickUnpairAsync(MainWindow window, CancellationToken ct)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var button = (System.Windows.Controls.Button)typeof(MainWindow).GetField("PeerUnpairButton", flags)!.GetValue(window)!;
        button.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        while ((bool)typeof(MainWindow).GetField("busy", flags)!.GetValue(window)!)
            await Task.Delay(10, ct);
    }

    private static async Task CreateLostAckAsync(PeerInvitationStore store, MultiDeviceCredentialVault vault, X509Certificate2 hostCert,
        X509Certificate2 peerCert, PairingSessionIdentity identity, PeerIdentityOffer offer, CancellationToken ct)
    {
        using var hostListener = new TcpListener(IPAddress.Loopback, 0); hostListener.Start(1);
        using var proxyListener = new TcpListener(IPAddress.Loopback, 0); proxyListener.Start(1);
        using var peerSocket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        var connecting = peerSocket.ConnectAsync((IPEndPoint)proxyListener.LocalEndpoint, ct);
        using var proxyPeer = await proxyListener.AcceptSocketAsync(ct); await connecting;
        using var proxyHost = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        var upstream = proxyHost.ConnectAsync((IPEndPoint)hostListener.LocalEndpoint, ct);
        using var hostSocket = await hostListener.AcceptSocketAsync(ct); await upstream;
        using var peerStream = new NetworkStream(proxyPeer); using var hostStream = new NetworkStream(proxyHost);
        using var relayStop = new CancellationTokenSource();
        var drop = 0; var dropped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var up = Forward(peerStream, hostStream, () => Volatile.Read(ref drop) != 0, dropped, relayStop.Token);
        var down = Forward(hostStream, peerStream, () => false, dropped, relayStop.Token);
        var hostTask = PairingAuthenticatedChannel.StartHostAsync(hostSocket, hostCert, identity, offer, ct);
        var peerTask = PairingAuthenticatedChannel.StartPeerAsync(peerSocket, peerCert, identity, offer, ct);
        await Task.WhenAll(hostTask, peerTask);
        await using var host = await hostTask; await using var peer = await peerTask;
        await Task.WhenAll(host.ConfirmLocalAsync(ct), peer.ReceiveRemoteConfirmationAsync(ct));
        await Task.WhenAll(peer.ConfirmLocalAsync(ct), host.ReceiveRemoteConfirmationAsync(ct));
        using var hd = host.BeginDelivery(); using var pd = peer.BeginDelivery();
        await hd.StageHostGrantAsync(vault, ct); await hd.FreezeHostInvitationForLoopbackTestAsync(24821, 24800, 24822, ct);
        await Task.WhenAll(hd.SendPrepareAndAwaitReadyAsync(ct), pd.ReceivePrepareAndStageAsync(store, ct));
        await hd.CommitVerifiedReadyAsync(ct);
        await Task.WhenAll(hd.SendCommittedAsync(ct), pd.ReceiveCommittedAsync(store, ct));
        await Task.WhenAll(hd.ReceiveAppliedAsync(ct), pd.PromoteAndSendAppliedAsync(store, ct));
        Volatile.Write(ref drop, 1);
        var waitingAck = hd.SendFinalAndAwaitAckAsync(ct); var finishing = pd.ReceiveFinalAndFinalizeAsync(store, ct);
        await dropped.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        proxyHost.Dispose(); proxyPeer.Dispose();
        await Assert.ThrowsAnyAsync<Exception>(() => waitingAck.WaitAsync(TimeSpan.FromSeconds(5), ct));
        await Assert.ThrowsAnyAsync<Exception>(() => finishing.WaitAsync(TimeSpan.FromSeconds(5), ct));
        relayStop.Cancel(); await Task.WhenAll(up, down);
    }

    private static async Task Forward(NetworkStream input, NetworkStream output, Func<bool> drop, TaskCompletionSource dropped, CancellationToken ct)
    {
        var bytes = new byte[16384];
        try { while (true) { var count = await input.ReadAsync(bytes, ct); if (count == 0) break; if (drop()) { dropped.TrySetResult(); continue; } await output.WriteAsync(bytes.AsMemory(0, count), ct); } }
        catch (Exception error) when (error is IOException or ObjectDisposedException or OperationCanceledException or SocketException) { }
    }

    private static async Task PairFreshAsync(PeerInvitationStore store, string vaultPath, IMultiDeviceSecretProtector protector,
        X509Certificate2 hostCert, X509Certificate2 peerCert, MultiPeerInvitation prior, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var offer = new PeerIdentityOffer { Name = prior.PeerName, Platform = "windows", KeyboardFingerprint = DeskLinkFingerprint.OfCertificate(peerCert),
            Nonce = Guid.NewGuid().ToString("N"), ExpiresAtUtc = now.AddMinutes(2) };
        offer = await DiscoverOnLoopbackAsync(offer, ct);
        var identity = new PairingSessionIdentity(Guid.NewGuid(), Guid.ParseExact(offer.Nonce, "N"), Guid.NewGuid(),
            prior.HostName, prior.PeerName, DeskLinkFingerprint.OfCertificate(hostCert), offer.KeyboardFingerprint, now.AddMinutes(1));
        using var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start(1);
        using var peerSocket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        var connecting = peerSocket.ConnectAsync((IPEndPoint)listener.LocalEndpoint, ct);
        using var hostSocket = await listener.AcceptSocketAsync(ct); await connecting;
        var hostTask = PairingAuthenticatedChannel.StartHostAsync(hostSocket, hostCert, identity, offer, ct);
        var peerTask = PairingAuthenticatedChannel.StartPeerAsync(peerSocket, peerCert, identity, offer, ct);
        await Task.WhenAll(hostTask, peerTask);
        await using var host = await hostTask; await using var peer = await peerTask;
        await Task.WhenAll(host.ConfirmLocalAsync(ct), peer.ReceiveRemoteConfirmationAsync(ct));
        await Task.WhenAll(peer.ConfirmLocalAsync(ct), host.ReceiveRemoteConfirmationAsync(ct));
        await using var vault = await MultiDeviceCredentialVault.OpenAsync(vaultPath, protector, ct);
        using var hd = host.BeginDelivery(); using var pd = peer.BeginDelivery();
        await hd.StageHostGrantAsync(vault, ct); await hd.FreezeHostInvitationForLoopbackTestAsync(24821, 24800, 24822, ct);
        await Task.WhenAll(hd.SendPrepareAndAwaitReadyAsync(ct), pd.ReceivePrepareAndStageAsync(store, ct));
        await hd.CommitVerifiedReadyAsync(ct);
        await Task.WhenAll(hd.SendCommittedAsync(ct), pd.ReceiveCommittedAsync(store, ct));
        await Task.WhenAll(hd.ReceiveAppliedAsync(ct), pd.PromoteAndSendAppliedAsync(store, ct));
        await Task.WhenAll(hd.SendFinalAndAwaitAckAsync(ct), pd.ReceiveFinalAndFinalizeAsync(store, ct));
        await hd.CleanupFinishedDeliveryAsync(ct);
        Assert.NotNull(store.Get());
        Assert.NotEqual(prior.Token, store.Get()!.Token);
    }

#if RESEARCH_HIGH_LEVEL_PAIRING
    private static async Task PairFreshHighLevelAsync(PeerInvitationStore store, string vaultPath, IMultiDeviceSecretProtector protector,
        X509Certificate2 hostCert, X509Certificate2 peerCert, MultiPeerInvitation prior, CancellationToken ct)
    {
        var address = VerifiedLanBinding.GetEligibleAddresses().FirstOrDefault()
            ?? throw new InvalidOperationException("This isolated high-level test requires an active private physical interface.");
        var lan = VerifiedLanBinding.VerifyCurrentNetwork(address, true);
        var binding = DiscoveryNetworkBinding.CreateForCurrentNetwork(lan);
        var now = DateTimeOffset.UtcNow;
        var offer = await DiscoverOnLoopbackAsync(new PeerIdentityOffer { Name = prior.PeerName, Platform = "windows",
            KeyboardFingerprint = DeskLinkFingerprint.OfCertificate(peerCert), Nonce = Guid.NewGuid().ToString("N"), ExpiresAtUtc = now.AddMinutes(2) }, ct);
        var identity = new PairingSessionIdentity(Guid.NewGuid(), Guid.ParseExact(offer.Nonce, "N"), Guid.NewGuid(),
            prior.HostName, prior.PeerName, DeskLinkFingerprint.OfCertificate(hostCert), offer.KeyboardFingerprint, now.AddMinutes(1));
        using var listener = new TcpListener(address, 0); listener.Start(1);
        using var peerSocket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        peerSocket.Bind(new IPEndPoint(address, 0));
        var connect = peerSocket.ConnectAsync((IPEndPoint)listener.LocalEndpoint, ct);
        using var hostSocket = await listener.AcceptSocketAsync(ct); await connect;
        listener.Stop();
        Assert.Equal(address, ((IPEndPoint)hostSocket.RemoteEndPoint!).Address);
        var hostChannel = PairingAuthenticatedChannel.StartHostAsync(hostSocket, hostCert, identity, offer, ct);
        var peerChannel = PairingAuthenticatedChannel.StartPeerAsync(peerSocket, peerCert, identity, offer, ct);
        await Task.WhenAll(hostChannel, peerChannel);
        await using var vault = await MultiDeviceCredentialVault.OpenAsync(vaultPath, protector, ct);
        await using var runtime = MultiPeerRuntime.CreateForLan(vault, Path.Combine(vaultPath, "runtime"), prior.HostName, lan,
            24821, 24822, Path.Combine(vaultPath, "not-started-engine.exe"), MultiPeerKeyboardSession.ExperimentalEngineSha256);
        var coordinator = new MultiPeerPairingCoordinator(vault, prior.HostName, address.ToString(), 24821, 24822, 24800, identity.HostFingerprint);
        var certificateDirectory = Directory.GetParent(vaultPath)!.FullName;
        await using var host = Construct<SecurePairingHost>(await hostChannel, DiscoveryReviewLease.Start(binding),
            CancellationTokenSource.CreateLinkedTokenSource(ct), Task.CompletedTask, PrivateFiles.LoadTlsCertificate(Path.Combine(certificateDirectory, "host.pem")), runtime);
        await using var peer = Construct<SecurePairingPeer>(await peerChannel, new TestNetwork(binding),
            CancellationTokenSource.CreateLinkedTokenSource(ct), PrivateFiles.LoadTlsCertificate(Path.Combine(certificateDirectory, "peer.pem")));
        await Assert.ThrowsAsync<InvalidOperationException>(() => host.CompletePairingAsync(coordinator, ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => peer.AcceptPairingOperationAsync(store, ct));
        Assert.Null(store.Get());
        await Task.WhenAll(host.ConfirmAsync(ct), peer.WaitForRemoteConfirmationAsync(ct));
        await Task.WhenAll(peer.ConfirmAsync(ct), host.WaitForRemoteConfirmationAsync(ct));
        var hostCompletion = host.CompletePairingAsync(coordinator, ct);
        var peerCompletion = peer.AcceptPairingOperationAsync(store, ct);
        await Task.WhenAll(hostCompletion, peerCompletion).WaitAsync(TimeSpan.FromSeconds(20), ct);
        Assert.True(await peerCompletion);
        Assert.Equal(prior.PeerName, (await hostCompletion).Name);
        Assert.NotNull(store.Get());
        Assert.NotEqual(prior.Token, store.Get()!.Token);
        await Assert.ThrowsAsync<PairingRecoveryRequiredException>(() => store.SaveConfirmedAsync(prior, prior.CertificateSha256, ct));
    }

    private static T Construct<T>(params object[] args) => (T)(Activator.CreateInstance(typeof(T),
        BindingFlags.Instance | BindingFlags.NonPublic, null, args, null) ?? throw new InvalidOperationException("Cannot create isolated high-level session."));
    private sealed class TestNetwork(DiscoveryNetworkBinding binding) : PairingNetworkHandoff
    {
        internal override DiscoveryNetworkBinding Binding => binding;
        internal override CancellationToken RevocationToken => CancellationToken.None;
        internal override Task<bool> RevalidateAsync(CancellationToken ct) { ct.ThrowIfCancellationRequested(); return Task.FromResult(true); }
        public override ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
#endif

    private static async Task<PeerIdentityOffer> DiscoverOnLoopbackAsync(PeerIdentityOffer offer, CancellationToken ct)
    {
        var index = NetworkInterface.GetAllNetworkInterfaces()
            .Where(item => item.NetworkInterfaceType == NetworkInterfaceType.Loopback && item.OperationalStatus == OperationalStatus.Up)
            .Select(item => item.GetIPProperties().GetIPv4Properties()?.Index ?? 0).First(item => item > 0);
        var responderAddress = IPAddress.Parse("127.0.0.1");
        var scannerAddress = IPAddress.Parse("127.0.0.2");
        var responderSocket = DiscoveryUdpSocket.OpenForLoopbackTest(index, 0, responder: true, local: responderAddress);
        var scannerSocket = DiscoveryUdpSocket.OpenForLoopbackTest(index, 0, responder: false, local: scannerAddress);
        var responder = new DiscoveryResponderState(offer, DiscoveryUdpSocket.Group, index, DiscoverySubnet.LoopbackForTest(responderAddress));
        var scanner = DiscoveryScanState.ForLoopbackTest(scannerAddress, index, TimeSpan.FromSeconds(10), responderSocket.Port);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var responderTask = DiscoverySessionRunner.RunResponderAsync(responderSocket, responder, stop.Token);
        var scannerTask = DiscoverySessionRunner.RunScannerAsync(scannerSocket, scanner, stop.Token);
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(5));
            while (scanner.GetCandidates().Count == 0) await Task.Delay(10, deadline.Token);
            var candidate = Assert.Single(scanner.GetCandidates());
            Assert.Equal(responderAddress, candidate.Source);
            Assert.Equal(offer, candidate.Offer);
            return candidate.Offer;
        }
        finally
        {
            stop.Cancel();
            await Task.WhenAll(responderTask, scannerTask).WaitAsync(TimeSpan.FromSeconds(3), ct);
        }
    }
    private sealed class Protector : IMultiDeviceSecretProtector { public byte[] Protect(byte[] value) => value.ToArray(); public byte[] Unprotect(byte[] value) => value.ToArray(); }
    private sealed class FakeProcess : IDeskflowOwnedProcess
    {
        private readonly TaskCompletionSource<int> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Id => 5678; public bool HasExited => completion.Task.IsCompleted; public Task<int> Completion => completion.Task;
        public Task StopAsync(CancellationToken ct = default) { completion.TrySetResult(0); return Task.CompletedTask; }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
#endif
