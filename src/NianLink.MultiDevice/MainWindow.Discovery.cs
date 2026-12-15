using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using DesktopToolbox.DeskLink;
using NianLink.CandidateDiscovery;

namespace NianLink.MultiDevice;

public partial class MainWindow
{
    private readonly DiscoveryUiLifetime<CandidateDiscoveryRun> discoveryLifetime = new();
    private VerifiedLanBinding? discoveryHostBinding;
    private DiscoveryReviewLease? discoveryReviewLease;
    private string? discoveryReviewId;
    private long discoveryUiEpoch;
    private bool discoveryIsScan, selectingCandidate;
    private readonly AutoDiscoveryScanGate autoDiscoveryScan = new();
    private readonly AutoDiscoveryScanGate autoPeerDiscovery = new();
    private readonly AutoPeerConnectionGate autoPeerConnection = new();
    private int discoveryStops;
    private long hostDiscoveryVisit, peerDiscoveryVisit;

    private bool HostDiscoveryPage => ModeTabs.SelectedIndex == 0 && HostPairingCard.Visibility == Visibility.Visible;
    private bool PeerDiscoveryPage => ModeTabs.SelectedIndex == 1 && PeerConnectionCard.Visibility == Visibility.Visible;

    private async void PeerDiscoveryVisibilityChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if ((bool)e.NewValue) return;
        ++peerDiscoveryVisit;
        autoPeerDiscovery.LeavePage();
        if (!IsLoaded || discoveryStops != 0) return;
        try { await StopDiscoveryUiAsync(); }
        catch (Exception error) { ShowFailure(error, "停止局域网发现"); }
    }

    private async void PeerDiscoveryWindowStateChanged(object? sender, EventArgs e)
    {
        if (WindowState != WindowState.Minimized || !PeerDiscoveryPage || !IsLoaded) return;
        ++peerDiscoveryVisit; // Even a stop already draining must invalidate a pending start.
        if (discoveryStops != 0) return;
        try { await StopDiscoveryUiAsync(); }
        catch (Exception error) { ShowFailure(error, "停止局域网发现"); }
    }

    private bool PeerDiscoveryPairingBusy()
    {
#if FILELESS_PAIRING_CANDIDATE
        return incomingPromptOpen || filelessPeerHandoff || filelessStarting || filelessPeer.Current is not null || filelessDeliveryFinished is not null;
#else
        return false;
#endif
    }

    private bool PeerDiscoveryAttemptCurrent(long visit, IPAddress address) =>
        PeerDiscoveryNetworkPolicy.CanContinue(visit, peerDiscoveryVisit, PeerDiscoveryPage, WindowState == WindowState.Minimized,
            busy, Equals(PeerDiscoveryNetwork.SelectedItem, address), peer is not null || PeerDiscoveryPairingBusy());

    private void TryStartAutomaticPeerResponder()
    {
        if (!PeerDiscoveryPage || !IsLoaded || WindowState == WindowState.Minimized || busy || discoveryStops != 0) return;
        if ((peer is not null || peerPairingConfirmed) && !PeerDiscoveryPairingBusy())
        {
            autoPeerDiscovery.Pause();
            if (!discoveryIsScan && discoveryLifetime.Current is { } existing)
                _ = StopPeerDiscoveryAfterPairingAsync(existing, discoveryUiEpoch);
            else if (peer is null) TryConnectSavedPeer();
            return;
        }
        if (autoPeerDiscovery.IsPaused) return;
        var available = PeerDiscoveryNetwork.Items.OfType<IPAddress>().ToArray();
        var selected = PeerDiscoveryNetworkPolicy.Select(PeerDiscoveryNetwork.SelectedItem as IPAddress, available);
        if (selected is null)
        {
            if (available.Length > 1) PeerDiscoveryStatus.Text = "发现多个局域网，请选择与主控相同的网络。";
            else if (available.Length == 0) PeerDiscoveryStatus.Text = "没有可用局域网，请连接网络后刷新。";
            return;
        }
        if (PeerDiscoveryNetwork.SelectedItem is null)
        {
            PeerDiscoveryNetwork.SelectedItem = selected;
            return; // Selection change first drains any previous discovery run.
        }
        var ready = !string.IsNullOrWhiteSpace(localIdentity) && peer is null && !PeerDiscoveryPairingBusy();
        if (autoPeerDiscovery.ShouldStart(onPage: true, ready, discoveryLifetime.Current is not null))
            _ = RunPeerDiscoveryResponderAsync(automatic: true);
    }

    private async Task StopPeerDiscoveryAfterPairingAsync(CandidateDiscoveryRun run, long generation)
    {
        if (discoveryStops != 0 || generation != discoveryUiEpoch || !ReferenceEquals(discoveryLifetime.Current, run)) return;
        try
        {
            await StopDiscoveryUiAsync();
            if (discoveryUiEpoch == generation + 1 && PeerDiscoveryPage)
                PeerDiscoveryStatus.Text = "已配对，发现已关闭；可以开始连接主控。";
        }
        catch (Exception error) { ShowFailure(error, "停止局域网发现"); }
    }

    private async void HostDiscoveryVisibilityChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if ((bool)e.NewValue) return;
        ++hostDiscoveryVisit;
        autoDiscoveryScan.LeavePage();
        // Other navigation paths already stop discovery before hiding the page.
        // Direct page changes (such as drag-and-drop) must stop it too.
        if (!IsLoaded || discoveryStops != 0) return;
        try { await StopDiscoveryUiAsync(); }
        catch (Exception error) { ShowFailure(error, "停止局域网发现"); }
    }

    private void TryStartAutomaticHostScan()
    {
        if (!HostDiscoveryPage) return;
        var binding = discoveryHostBinding;
        var ready = IsLoaded && !busy && discoveryStops == 0 && pairing is not null && binding is not null && binding.IsStillAvailable() &&
                    unsavedInvitation is null && !selectingCandidate && offer is null;
#if FILELESS_PAIRING_CANDIDATE
        ready = ready && !filelessStarting;
#endif
        if (autoDiscoveryScan.ShouldStart(HostDiscoveryPage, ready, discoveryLifetime.Current is not null))
            _ = RunHostDiscoveryScanAsync(automatic: true);
    }

    private async void StartDiscoveryResponder_Click(object sender, RoutedEventArgs e) => await RunPeerDiscoveryResponderAsync(automatic: false);

    private async Task RunPeerDiscoveryResponderAsync(bool automatic)
    {
        var visit = peerDiscoveryVisit;
        var startClaimed = automatic;
        try
        {
            if (!PeerDiscoveryPage || PeerDiscoveryNetwork.SelectedItem is not IPAddress address)
                throw new InvalidOperationException("请先选择被控电脑的活动局域网。");
            if (!automatic)
            {
                if (!autoPeerDiscovery.TryStartManualScan(PeerDiscoveryPairingBusy() || peer is not null))
                    throw new InvalidOperationException("请先完成或停止当前连接与配对。");
                startClaimed = true;
            }
            var name = PeerName.Text.Trim();
            DeskflowProfile.ValidateName(name);
            var beforePrompt = discoveryUiEpoch;
            if (!automatic && !AskBlueConfirmation("公开身份确认", "允许同一局域网中的设备在 30 秒内发现本机？本机名称、系统和完整键鼠指纹可能被同网段设备看到。", "同意，开启 30 秒", CancellationToken.None))
            {
                autoPeerDiscovery.Pause();
                await StopDiscoveryUiAsync();
                return;
            }
            if (automatic)
            {
                await EnsurePeerStoreAsync();
#if FILELESS_PAIRING_CANDIDATE
                var recovery = await peerStore!.GetPairingRecoveryStatusAsync();
                if (beforePrompt != discoveryUiEpoch || !PeerDiscoveryAttemptCurrent(visit, address)) return;
                if (recovery.Phase != PairingRecoveryPhase.None)
                    throw new InvalidOperationException("存在未完成的配对，请先查看未完成的配对。");
#endif
                if (beforePrompt != discoveryUiEpoch || !PeerDiscoveryAttemptCurrent(visit, address)) return;
                if (peerStore!.Get() is not null)
                {
                    autoPeerDiscovery.Pause();
                    if (visit == peerDiscoveryVisit && PeerDiscoveryPage)
                    {
                        PeerDiscoveryStatus.Text = "已配对，正在准备连接主控。";
                        TryConnectSavedPeer();
                    }
                    return;
                }
            }
            if (beforePrompt != discoveryUiEpoch || !PeerDiscoveryAttemptCurrent(visit, address)) return;
            var expectedStop = discoveryUiEpoch + 1;
            await StopDiscoveryUiAsync();
            if (expectedStop != discoveryUiEpoch || !PeerDiscoveryAttemptCurrent(visit, address)) return;
            var generation = ++discoveryUiEpoch;
            discoveryIsScan = false;
#if FILELESS_PAIRING_DIAGNOSTICS
            ResetPairingDiagnostics();
#endif
            PeerDiscoveryStatus.Text = "正在准备本机身份…";
            PeerIdentityOffer? card = null;
            var profile = Path.Combine(root, "client", "keyboard");
            var selected = new IPAddress(address.GetAddressBytes());
            var started = await discoveryLifetime.StartAsync(async token =>
            {
                token.ThrowIfCancellationRequested();
                var binding = VerifiedLanBinding.VerifyCurrentNetwork(selected, userApproved: true);
                token.ThrowIfCancellationRequested();
                card = await PeerIdentityOffer.CreateAsync(profile, name, "windows", DateTimeOffset.UtcNow, token);
                token.ThrowIfCancellationRequested();
                return CandidateDiscoveryRun.StartResponder(binding, card, TimeSpan.FromSeconds(30), token);
            });
            if (!started) return;
            if (generation != discoveryUiEpoch || !PeerDiscoveryAttemptCurrent(visit, address))
            {
                if (generation == discoveryUiEpoch) await discoveryLifetime.StopAsync();
                return;
            }
            PeerIdentity.Text = $"本机键鼠指纹：\n{card!.KeyboardFingerprint}\n有效期至：{card.ExpiresAtUtc.ToLocalTime():HH:mm:ss}";
            PeerDiscoveryStatus.Text = "本机可被发现；停留此页面将自动续期，可随时停止。";
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            if (visit == peerDiscoveryVisit && PeerDiscoveryPage)
            {
                if (startClaimed) autoPeerDiscovery.Pause();
                ShowFailure(error, "开启局域网发现");
            }
        }
        finally { if (startClaimed) autoPeerDiscovery.ScanStartFinished(); }
    }

    // Background retries are restricted to an explicitly packaged peer and
    // an existing trust record. Discovery and new approvals stay foreground-only.
    private bool SavedConnectionAllowed => IsLoaded && !exitRequested &&
        AutoConnectionPolicy.MayConnectSaved(productRole, ModeTabs.SelectedIndex == 1,
            PeerDiscoveryPage && WindowState != WindowState.Minimized, PeerControlUnresolved);

    private void TryConnectSavedPeer()
    {
        var store = peerStore;
        if (store is null || !SavedConnectionAllowed || busy ||
            discoveryStops != 0 || peer is not null || PeerDiscoveryPairingBusy() || discoveryLifetime.Current is not null) return;
        MultiPeerInvitation? saved;
        try { saved = store.Get(); }
        catch (Exception) { return; } // Unsettled pairing stays available to recovery controls.
        if (saved is null || !autoPeerConnection.CanBegin(hasPairing: true, ready: true)) return;
        _ = ConnectSavedPeerAsync(store, saved, peerDiscoveryVisit);
    }

    private async Task ConnectSavedPeerAsync(PeerInvitationStore store, MultiPeerInvitation invitation, long visit)
    {
        await WorkAsync(async () =>
        {
            if (visit != peerDiscoveryVisit || !SavedConnectionAllowed ||
                peer is not null || PeerDiscoveryPairingBusy() || !ReferenceEquals(peerStore, store) || !ReferenceEquals(store.Get(), invitation)) return;
#if FILELESS_PAIRING_CANDIDATE
            await RequireSettledPeerPairingAsync();
            if (visit != peerDiscoveryVisit || !SavedConnectionAllowed ||
                peer is not null || PeerDiscoveryPairingBusy() || !ReferenceEquals(peerStore, store) || !ReferenceEquals(store.Get(), invitation)) return;
#endif
            if (!autoPeerConnection.TryBegin(hasPairing: true, ready: true)) return;
            var attemptGeneration = autoPeerConnection.AttemptGeneration;
            PeerDiscoveryStatus.Text = "正在连接已配对的主控…";
            bool started;
            try { started = await StartPeerInsideAsync(); }
            catch (Exception error) when (AutoConnectionPolicy.IsTransientNetworkFailure(error))
            {
                if (!autoPeerConnection.IsCurrentAttempt(attemptGeneration)) return;
                var willRetry = autoPeerConnection.TransientFailure(attemptGeneration, DateTimeOffset.UtcNow);
                if (visit == peerDiscoveryVisit && PeerDiscoveryPage) PeerDiscoveryStatus.Text = willRetry
                    ? "主控暂不可达，将稍后重试。" : "连接未完成，请检查主控后手动重试。";
                return;
            }
            catch
            {
                if (autoPeerConnection.IsCurrentAttempt(attemptGeneration) && visit == peerDiscoveryVisit && PeerDiscoveryPage)
                    PeerDiscoveryStatus.Text = "连接未完成，请查看下方提示或手动重试。";
                throw;
            }
            if (!autoPeerConnection.IsCurrentAttempt(attemptGeneration)) return;
            if (!started) autoPeerConnection.CancelAttempt(attemptGeneration);
            if (visit == peerDiscoveryVisit && PeerDiscoveryPage) PeerDiscoveryStatus.Text = started
                ? "已开始连接；如提示核对键鼠指纹，请先核对。" : "连接未启动，请查看状态或手动重试。";
        });
    }

    private async void StartDiscoveryScan_Click(object sender, RoutedEventArgs e) => await RunHostDiscoveryScanAsync(automatic: false);

    private async Task RunHostDiscoveryScanAsync(bool automatic)
    {
        var visit = hostDiscoveryVisit;
        var startClaimed = automatic;
        try
        {
            if (!HostDiscoveryPage || pairing is null || discoveryHostBinding is null || unsavedInvitation is not null)
                throw new InvalidOperationException("请先准备主控并选择活动局域网。");
            var pairingBusy = selectingCandidate || offer is not null;
#if FILELESS_PAIRING_CANDIDATE
            pairingBusy = pairingBusy || filelessStarting || filelessHost.Current is not null || filelessDeliveryFinished is not null;
#endif
            if (!automatic)
            {
                if (!autoDiscoveryScan.TryStartManualScan(pairingBusy))
                    throw new InvalidOperationException("请先完成或取消当前配对，再重新扫描。");
                startClaimed = true;
            }
            else if (pairingBusy) return;
            var expectedStop = discoveryUiEpoch + 1;
            await StopDiscoveryUiAsync();
            if (expectedStop != discoveryUiEpoch || !HostDiscoveryPage) return;
            var generation = ++discoveryUiEpoch;
            discoveryIsScan = true;
            HostDiscoveryStatus.Text = "正在扫描，设备尚未验证…";
            var binding = discoveryHostBinding;
            var started = await discoveryLifetime.StartAsync(token =>
                Task.FromResult(CandidateDiscoveryRun.StartScan(binding, TimeSpan.FromSeconds(30), token, preserveLiveCandidates: true)));
            if (started && generation == discoveryUiEpoch && HostDiscoveryPage)
            {
                autoDiscoveryScan.BeginRound();
                RefreshDiscoveryUi();
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            if (visit == hostDiscoveryVisit && HostDiscoveryPage)
            {
                if (startClaimed) autoDiscoveryScan.Pause();
                ShowFailure(error, "扫描局域网设备");
            }
        }
        finally { if (startClaimed) autoDiscoveryScan.ScanStartFinished(); }
    }

    private async void ChooseDiscoveryCandidate_Click(object sender, RoutedEventArgs e)
    {
        CandidateReviewSelection? selected = null;
        var visit = hostDiscoveryVisit;
        var reviewStarted = false;
        try
        {
            var run = discoveryLifetime.Current;
            var coordinator = pairing;
            if (!HostDiscoveryPage || unsavedInvitation is not null || !discoveryIsScan || selectingCandidate || run is null || coordinator is null ||
                DiscoveryChoices.SelectedItem is not CandidateDiscoveryChoice choice)
                throw new InvalidOperationException("请先从扫描结果选择一台设备。");
            var generation = discoveryUiEpoch;
            autoDiscoveryScan.BeginPairing();
            reviewStarted = true;
            selectingCandidate = true;
            selected = await run.SelectCandidateAsync(run.Generation, choice.Id);
            if (generation != discoveryUiEpoch || !HostDiscoveryPage || !ReferenceEquals(pairing, coordinator) ||
                !ReferenceEquals(discoveryLifetime.Current, run) || DateTimeOffset.UtcNow >= selected.ExpiresAtUtc)
                throw new InvalidOperationException("发现结果已失效，请重新扫描。");
            await discoveryLifetime.StopAsync();
            if (generation != discoveryUiEpoch || !HostDiscoveryPage || DateTimeOffset.UtcNow >= selected.ExpiresAtUtc)
                throw new InvalidOperationException("发现结果已失效，请重新扫描。");
            var now = DateTimeOffset.UtcNow;
            var preview = coordinator.ReviewForDiscovery(selected.Offer.ToJson(now), now, selected.Lease);
            discoveryReviewLease = selected.Lease; discoveryReviewId = preview.Id; selected = null;
            offer = preview; pairingReviewGeneration++; pairingFileSaved = false;
            OfferDetails.Text = $"未验证设备：{offer.Name} · {offer.Platform}\n键鼠指纹：\n{offer.KeyboardFingerprint}\n有效期至：{offer.ExpiresAtUtc.ToLocalTime():HH:mm:ss}";
            HostDiscoveryStatus.Text = "请与另一台电脑逐字核对完整指纹。";
            DiscoveryChoices.ItemsSource = null;
            RefreshHostDiscoveryListChrome();
            RefreshPairingGuide();
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { ShowFailure(error, "选择发现的设备"); }
        finally
        {
            selectingCandidate = false;
            if (selected is not null) await selected.Lease.DisposeAsync();
            if (reviewStarted && visit == hostDiscoveryVisit && HostDiscoveryPage && offer is null && unsavedInvitation is null)
                autoDiscoveryScan.FinishPairing(settled: true);
        }
    }

    private async void StopDiscovery_Click(object sender, RoutedEventArgs e)
    {
        if (HostDiscoveryPage) autoDiscoveryScan.Pause();
        if (PeerDiscoveryPage) autoPeerDiscovery.Pause();
        try { await StopDiscoveryUiAsync(); }
        catch (Exception error) { ShowFailure(error, "停止局域网发现"); }
    }

    private async void PeerDiscoveryNetwork_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded) return;
        try { await StopDiscoveryUiAsync(); }
        catch (Exception error) { ShowFailure(error, "停止局域网发现"); }
    }

    private async void ModeTabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!ReferenceEquals(e.OriginalSource, ModeTabs)) return;
        if (IsInitialized && productRole is AutomaticPackageRole.Host or AutomaticPackageRole.Peer)
        {
            var fixedIndex = productRole == AutomaticPackageRole.Host ? 0 : 1;
            if (ModeTabs.SelectedIndex != fixedIndex) { ModeTabs.SelectedIndex = fixedIndex; return; }
        }
        if (!IsLoaded) return;
        try { await StopDiscoveryUiAsync(); }
        catch (Exception error) { ShowFailure(error, "停止局域网发现"); }
    }

    private async Task ReleaseDiscoveryReviewAsync(string? id)
    {
        if (id is null || id != discoveryReviewId) return;
        var lease = discoveryReviewLease;
        discoveryReviewId = null; discoveryReviewLease = null;
        if (offer?.Id == id)
        {
            pairing?.CancelReview(id);
            offer = null; pairingReviewGeneration++; OfferDetails.Text = "";
        }
        if (lease is not null) await lease.DisposeAsync();
    }

    private async Task CancelLegacyReviewAsync(MultiPeerPairingPreview reviewed)
    {
        await ReleaseDiscoveryReviewAsync(reviewed.Id);
        if (ReferenceEquals(offer, reviewed))
        {
            pairing?.CancelReview(reviewed.Id);
            offer = null; pairingReviewGeneration++; OfferDetails.Text = "";
        }
        if (HostDiscoveryPage && offer is null && unsavedInvitation is null)
            autoDiscoveryScan.FinishPairing(settled: true);
        RefreshPairingGuide();
    }

    private async Task StopDiscoveryUiAsync()
    {
        discoveryStops++;
        try
        {
#if FILELESS_PAIRING_DIAGNOSTICS
        var diagnosticRun = discoveryLifetime.Current;
        var diagnosticStopEpoch = discoveryUiEpoch + 1;
#endif
        ++discoveryUiEpoch;
#if FILELESS_PAIRING_CANDIDATE
        await StopFilelessPairingUiAsync();
#endif
        DiscoveryChoices.ItemsSource = null;
        RefreshHostDiscoveryListChrome();
        HostDiscoveryStatus.Text = "发现已停止。";
        PeerDiscoveryStatus.Text = "发现已停止。";
        var review = discoveryReviewId;
        try { await DiscoveryUiStop.StopAndReleaseAsync(() => ReleaseDiscoveryReviewAsync(review), () => discoveryLifetime.StopAsync()); }
        finally
        {
#if FILELESS_PAIRING_DIAGNOSTICS
            FinishPairingDiagnostics(diagnosticRun, diagnosticStopEpoch);
#endif
            RefreshPairingGuide();
        }
        }
        finally { discoveryStops--; }
    }

    /// <summary>发现的设备卡片：无候选时显示原型的虚线空状态，有候选时显示列表。</summary>
    private void RefreshHostDiscoveryListChrome()
    {
        if (HostDiscoveryEmpty is null || DiscoveryChoices is null) return;
        var hasItems = DiscoveryChoices.Items.Count > 0;
        HostDiscoveryEmpty.Visibility = hasItems ? Visibility.Collapsed : Visibility.Visible;
        DiscoveryChoices.Visibility = hasItems ? Visibility.Visible : Visibility.Collapsed;
        // 原型卡片里没有常驻状态行：只有需要用户注意的提示才显示，
        // 默认的“正在扫描/已停止”由空状态文案承担。
        var status = HostDiscoveryStatus.Text;
        var informational = status.Length > 0 && status != "正在扫描，尚未发现设备。" && status != "发现已停止。" && status != "正在扫描，设备尚未验证…";
        HostDiscoveryStatus.Visibility = informational ? Visibility.Visible : Visibility.Collapsed;
    }

    private async Task CloseDiscoveryUiAsync()
    {
        ++discoveryUiEpoch;
#if FILELESS_PAIRING_CANDIDATE
        await StopFilelessPairingUiAsync();
#endif
        var review = discoveryReviewId;
        await DiscoveryUiStop.StopAndReleaseAsync(() => ReleaseDiscoveryReviewAsync(review), () => discoveryLifetime.CloseAsync());
    }

    private void RefreshDiscoveryUi()
    {
        if (productRole == AutomaticPackageRole.Peer && (!PeerDiscoveryPage || WindowState == WindowState.Minimized))
            TryConnectSavedPeer();
        TryStartAutomaticHostScan();
        TryStartAutomaticPeerResponder();
        var run = discoveryLifetime.Current;
#if FILELESS_PAIRING_DIAGNOSTICS
        UpdatePairingDiagnostics(run);
#endif
        if (run is null || selectingCandidate) return;
        if (run.Completion.IsCompleted)
        {
            _ = FinishDiscoveryUiAsync(run, discoveryUiEpoch);
            return;
        }
#if FILELESS_PAIRING_CANDIDATE
        if (!discoveryIsScan && PeerDiscoveryPage)
        {
            ObserveFilelessPairingRequest();
            return;
        }
#endif
        if (!discoveryIsScan || !HostDiscoveryPage) return;
        var selected = (DiscoveryChoices.SelectedItem as CandidateDiscoveryChoice)?.Id;
        var choices = run.GetCandidateChoices();
        DiscoveryChoices.ItemsSource = choices;
        DiscoveryChoices.SelectedItem = choices.FirstOrDefault(x => x.Id == selected);
        RefreshHostDiscoveryListChrome();
        HostDiscoveryStatus.Text = choices.Count == 0 ? "正在扫描，尚未发现设备。" : "发现未验证设备，请选择后核对指纹。";
        var pairingBusy = selectingCandidate || offer is not null || discoveryStops != 0;
#if FILELESS_PAIRING_CANDIDATE
        pairingBusy = pairingBusy || filelessStarting || filelessHost.Current is not null || filelessDeliveryFinished is not null;
#endif
        if (autoDiscoveryScan.ShouldRotate(choices.Count != 0, pairingBusy))
            _ = RestartScanAfterCandidatesExpiredAsync(run, discoveryUiEpoch);
    }

    private async Task RestartScanAfterCandidatesExpiredAsync(CandidateDiscoveryRun run, long generation)
    {
        if (generation != discoveryUiEpoch || !HostDiscoveryPage || !ReferenceEquals(discoveryLifetime.Current, run)) return;
        try
        {
            await StopDiscoveryUiAsync();
            if (discoveryUiEpoch == generation + 1 && HostDiscoveryPage) HostDiscoveryStatus.Text = "设备已过期，正在重新查找…";
        }
        catch (Exception error)
        {
            autoDiscoveryScan.Pause();
            ShowFailure(error, "重新扫描局域网设备");
        }
    }

    private async Task FinishDiscoveryUiAsync(CandidateDiscoveryRun run, long generation)
    {
        if (generation != discoveryUiEpoch || !ReferenceEquals(discoveryLifetime.Current, run)) return;
        try
        {
            var error = run.Error;
            if (error is not null && discoveryIsScan && HostDiscoveryPage) autoDiscoveryScan.Pause();
            if (error is not null && !discoveryIsScan && PeerDiscoveryPage) autoPeerDiscovery.Pause();
#if FILELESS_PAIRING_CANDIDATE
            if (!discoveryIsScan && filelessPeerHandoff && error is null)
            {
                // Natural expiry stops only discovery; a separately approved pairing session may continue.
                await discoveryLifetime.StopAsync();
                return;
            }
#endif
            await StopDiscoveryUiAsync();
            if (error is not null) ShowFailure(error, "局域网发现已停止");
        }
        catch (Exception error) { ShowFailure(error, "停止局域网发现"); }
    }
}
