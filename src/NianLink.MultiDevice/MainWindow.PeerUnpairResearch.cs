#if PEER_LOCAL_REVOCATION_RESEARCH || PEER_LOCAL_REVOCATION_PRODUCT
using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using DesktopToolbox.DeskLink;

namespace NianLink.MultiDevice;

public partial class MainWindow
{
#if PEER_LOCAL_REVOCATION_RESEARCH
    // Only the isolated UI fixture sets these callbacks.
    private Func<bool>? peerResearchConfirmationForTesting = null;
    private Func<bool>? peerResearchConflictingCoreForTesting = null;
#endif

    private async Task RemovePeerUnfinishedPairingForResearchAsync(PeerInvitationStore store)
    {
#if !FILELESS_PAIRING_CANDIDATE
        throw new InvalidOperationException("隔离研究需要完整的候选配对生命周期。");
#else
#if PEER_LOCAL_REVOCATION_RESEARCH
        var allowed = typeof(PeerInvitationStore).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .Single(attribute => attribute.Key == "NianPeerRevocationResearchRoot").Value
            ?? throw new InvalidOperationException("缺少隔离研究目录。");
        var prefix = Path.TrimEndingDirectorySeparator(Path.GetFullPath(allowed)) + Path.DirectorySeparatorChar;
        if (!Path.GetFullPath(root).StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("此解除流程只能在隔离测试目录运行。");
#endif
        if (!ReferenceEquals(peerStore, store) || !await store.IsWindowsProfileForResearchAsync(root))
            throw new InvalidOperationException("配对资料与本机资料目录不一致，请重新操作。");

        var existingMarker = await store.ReadLocalRevocationMarkerForResearchAsync();
        var previousCompleted = existingMarker is not null && await store.IsLogicalRevocationCompleteForResearchAsync();
        var review = existingMarker is null || previousCompleted ? await store.CaptureLocalRevocationReviewAsync() : null;
        if ((existingMarker is null || previousCompleted) && review is null)
            throw new InvalidOperationException("待处理的配对资料已变化，请重新查看。");
#if PEER_LOCAL_REVOCATION_RESEARCH
        var approved = peerResearchConfirmationForTesting?.Invoke() ?? AskBlueConfirmation("解除本机配对",
#else
        var approved = AskBlueConfirmation("解除本机配对",
#endif
            "解除本机尚未完成的旧配对？当前连接会停止，旧资料会保留用于防止重复使用。本机保存的其他历史主控键鼠信任也会重置；请在主控也移除旧配对，再重新核对身份。", "确认解除", CancellationToken.None);
        if (!approved) { Feedback.Text = "已保留现有配对资料。"; return; }

        ++peerDiscoveryVisit;
        autoPeerDiscovery.Pause();
        autoPeerConnection.StoppedByUser();
        await StopDiscoveryUiAsync();
        await peerConnectionLifecycle.StopAsync(async () =>
        {
            if (peer is { } current)
            {
                StopPeerControl(current);
                await using var stopped = await current.AcquireStoppedResearchLeaseAsync(Path.Combine(root, "client", "keyboard"));
                if (stopped is null || !ReferenceEquals(peer, current)) throw new InvalidOperationException("当前连接已变化，请重新操作。");
            }
            await ClosePeerMiniAsync();
            await StopPeerInsideAsync();
        });
        var completed = await peerConnectionLifecycle.RunPairingTransactionResearchAsync(async (commitMarker, commitCompletion) =>
        {
            if (!ReferenceEquals(peerStore, store) || peer is not null || peerData is not null || peerDataRetirement.HasPending ||
                peerLiveUpload is not null || peerUploadRetirement.HasPending)
                throw new InvalidOperationException("连接尚未完全停止，请重试解除配对。");
            if (!await store.IsWindowsProfileForResearchAsync(root))
                throw new InvalidOperationException("配对资料与本机资料目录不一致，请重新操作。");
#if PEER_LOCAL_REVOCATION_RESEARCH
            if (peerResearchConflictingCoreForTesting?.Invoke() ?? new DeskflowSessionDependencies().HasConflictingCore(null))
#else
            if (new DeskflowSessionDependencies().HasConflictingCore(null))
#endif
                throw new InvalidOperationException("检测到键鼠共享核心仍在运行，请先正常退出后重试。");
            using var keyboardLease = PeerKeyboardTrustArchive.AcquireAndArchive(Path.Combine(root, "client", "keyboard"));
            if (previousCompleted && (review is null || !await store.ArchivePreviousLogicalRevocationForResearchAsync(review))) return false;
            if (existingMarker is null || previousCompleted)
            {
                if (review is null || !await store.PublishLocalRevocationMarkerWithCommitForResearchAsync(review, commitMarker)) return false;
            }
            else if (!commitMarker(() => { })) return false;
            return await store.PersistLocalRevocationHistoryForResearchAsync() &&
                await store.ResumeLogicalRevocationWithCommitForResearchAsync(commitCompletion);
        });
        if (!completed)
            throw new InvalidOperationException("解除尚未完成，请重试。");
        onboarding = new MultiPeerClientOnboarding(store, PeerName.Text.Trim());
        hostPreview = null; InvitationDetails.Text = ""; peerPairingConfirmed = false;
        peerReceiveDirectory = null; peerClipboardEnabled = false; peerClipboardCursor = null;
        autoPeerDiscovery.LeavePage();
        RefreshPairingGuide();
        PeerDiscoveryStatus.Text = Feedback.Text = "本机旧配对已解除。请在主控也移除旧配对，然后重新配对。";
#endif
    }
}
#endif
