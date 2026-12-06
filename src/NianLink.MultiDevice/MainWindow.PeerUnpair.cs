using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using DesktopToolbox.DeskLink;

namespace NianLink.MultiDevice;

public partial class MainWindow
{
    private async void RemovePeerPairing_Click(object sender, RoutedEventArgs e) => await WorkAsync(async () =>
    {
        await EnsurePeerStoreAsync();
        var store = peerStore!;
        var recovery = await store.GetPairingRecoveryStatusAsync();
#if PEER_LOCAL_REVOCATION_RESEARCH || PEER_LOCAL_REVOCATION_PRODUCT
        if (recovery.Phase == PairingRecoveryPhase.CompletedAwaitingHost ||
            recovery.Phase == PairingRecoveryPhase.EvidenceProblem && await store.ReadLocalRevocationMarkerForResearchAsync() is not null)
        {
            await RemovePeerUnfinishedPairingForResearchAsync(store);
            return;
        }
#endif
        if (recovery.Phase != PairingRecoveryPhase.None)
            throw new InvalidOperationException("本机有待处理的配对资料，暂时不能解除。请查看未完成的配对；如果主控已删除旧配对，请保留本机资料以便检查。");
        var reviewed = store.Get();
        if (reviewed is null) { Feedback.Text = "本机没有已保存的主控配对。"; return; }
        if (!AskBlueConfirmation("解除本机配对", $"解除这台电脑与 {reviewed.HostName} 的配对？当前连接会停止。重新配对时需要再次核对身份和键鼠指纹。\n\n本机保存的其他历史主控键鼠信任也会重置；主控上的配对不会自动删除。", "解除配对", CancellationToken.None)) return;

        ++peerDiscoveryVisit;
        autoPeerDiscovery.Pause();
        autoPeerConnection.StoppedByUser();
        await StopDiscoveryUiAsync();
        await peerConnectionLifecycle.StopAsync(async () =>
        {
            if (peer is { } current) StopPeerControl(current);
            await ClosePeerMiniAsync();
            await StopPeerInsideAsync();
        });
        using var lease = peerConnectionLifecycle.TryBeginPairing()
            ?? throw new InvalidOperationException("连接状态正在变化，请稍后再解除配对。");
        using var keyboardLease = PeerKeyboardTrustArchive.AcquireAndArchive(Path.Combine(root, "client", "keyboard"));
        if (!await store.RemoveConfirmedAsync(reviewed))
            throw new InvalidOperationException("配对状态已变化，请重新操作。");

        onboarding = new MultiPeerClientOnboarding(store, PeerName.Text.Trim());
        hostPreview = null;
        InvitationDetails.Text = "";
        peerPairingConfirmed = false;
        peerReceiveDirectory = null;
        peerClipboardEnabled = false;
        peerClipboardCursor = null;
        autoPeerDiscovery.LeavePage();
        PeerDiscoveryStatus.Text = Feedback.Text = "本机配对已解除。请在主控也删除旧配对，然后重新配对。";
    });
}
