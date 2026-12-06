#if DISPLAY_LINK_CANDIDATE
using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using DesktopToolbox.DeskLink.Coordination;
using DesktopToolbox.Windows.DeskSwitch;

namespace NianLink.MultiDevice;

// DEPRECATED（多设备）：本文件的「共屏测试」只支持主机+单台设备（inputs.Length != 2 直接拒绝）。
// 多设备场景的自动切屏由 MainWindow.DisplayAutoSwitch.cs 按「键鼠控制权变化」统一处理。
public partial class MainWindow
{
    private Button candidateDisplayStart = null!;
    private bool candidateDisplayStarting;

    private void InitializeCandidateDisplayStart(StackPanel panel)
    {
        // 旧两节点共屏测试入口已废弃：多设备场景由 MainWindow.DisplayAutoSwitch.cs 的
        // 「键鼠控制权变化 → 主控直接切源」接管，保留控件但隐藏，避免两套流程互相矛盾。
        candidateDisplayStart = new Button { Content = "确认当前画面并开始共屏测试", IsEnabled = false, HorizontalAlignment = HorizontalAlignment.Left, Visibility = Visibility.Collapsed };
        candidateDisplayStart.Click += async (_, _) =>
        {
            var current = hostDisplaySetup;
            if (current is not null) await WorkAsync(() => StartCandidateDisplayGraphAsync(current));
        };
        panel.Children.Add(candidateDisplayStart);
    }

    private async Task StartCandidateDisplayGraphAsync(HostDisplaySetupContext value)
    {
        if (candidateDisplayStarting || !ReferenceEquals(hostDisplaySetup, value) || !IsHostDisplaySetupCurrent(value)) return;
        var prepared = preparedDisplaySetup;
        if (prepared is null) return;
        candidateDisplayStart.IsEnabled = true;
        var device = SelectedHostDevice();
        if (!string.Equals(device.Name, value.Peer, StringComparison.Ordinal)) return;
        var revision = displayModeSelections.CaptureSharedMode(device.Name, device.Fingerprint);
        if (!AskBlueConfirmation("确认当前画面", $"请先确认共用显示器现在显示的是本机“{DisplayDeviceName(value.Layout.HostName)}”的画面。\n\n开始后，切换结果仍需要按实际画面确认。", "是，开始共屏测试", CancellationToken.None)) return;
        if (!ReferenceEquals(hostDisplaySetup, value) || !IsHostDisplaySetupCurrent(value) || revision() != 0) return;
        candidateDisplayStarting = true;
        candidateDisplayStart.IsEnabled = false;
        try
        {
            var screenId = MultiDeviceDisplayTopologyDraft.ScreenIdFor(value.Monitor.Id);
            var screen = value.Layout.Screens.Single(item => item.ScreenId == screenId);
            var inputs = screen.Attachments.Select(item => item.Input ?? throw new InvalidOperationException("显示器接口尚未确认。" )).ToArray();
            if (inputs.Length != 2 || !inputs.Contains(value.HostInput)) throw new InvalidOperationException("当前测试仅支持两台电脑共用一块屏幕。" );
            var bridge = displayBridge ?? throw new InvalidOperationException("显示器检测组件尚未准备好。" );
            var profileRoot = Path.GetDirectoryName(root) ?? throw new InvalidOperationException("测试资料目录无效。" );
            var writer = new CandidateDisplayConfiguration(root, profileRoot, "host", value.Layout.HostName, value.Peer,
                value.Monitor.Id, value.HostInput, inputs);
            var guard = new MultiPeerDisplayCommandGuard(screenId, inputs);
            CandidateDisplaySession? graph = null;
            var monitor = new WindowsMultiDisplayDevice(bridge, screenId, value.Monitor.Id, writer.PrepareAsync,
                () => graph?.IsExecutingConfirmedSource(screenId, value.Layout.HostName) == true);
            var executor = new LocalScreenExecutor(guard.Epoch, value.Monitor.Id, new MultiPeerDisplayExecutor(guard, monitor));
            var review = await value.Runtime.BeginCandidateLinkedExecutionReviewAsync(prepared.Value.Receipt, prepared.Value.Handoff,
                prepared.Value.Registration, [value.Peer], revision, CancellationToken.None);
            if (!ReferenceEquals(hostDisplaySetup, value) || !IsHostDisplaySetupCurrent(value) || revision() != 0)
                throw new InvalidOperationException("显示器设置已变化，请重新核对。" );
            review.ConfirmVisible(value.Layout.HostName);
            graph = await review.InstallOnCurrentRuntimeAsync(id => id == screenId ? executor : null, CancellationToken.None);
            preparedDisplaySetup = null;
            hostDisplaySetupStatus.Text = "共屏测试已准备；切换后请按实际画面确认，才能继续切换。";
        }
        catch
        {
            if (ReferenceEquals(hostDisplaySetup, value))
            {
                InvalidateHostDisplaySetup();
                hostDisplaySetupStatus.Text = "共屏测试未能开启，请重新核对；普通键鼠共享可继续使用。";
            }
            throw;
        }
        finally { candidateDisplayStarting = false; }
    }

    private async Task TryStartPeerCandidateDisplayExecutionAsync(PeerDisplaySetupContext value, MultiPeerDisplayCommandGuard guard)
    {
        var offer = await value.Service.GetRegisteredExecutionOfferAsync(guard, CancellationToken.None);
        if (offer is null || !ReferenceEquals(peerDisplaySetup, value) || !IsPeerDisplaySetupCurrent(value)) return;
        if (offer.Host != value.Invitation.HostName || offer.Peer != value.Invitation.PeerName ||
            offer.MonitorId != value.Snapshot.MonitorId || offer.PeerInput != value.Snapshot.Input || offer.HostInput == offer.PeerInput)
            throw new InvalidOperationException("显示器接口与本次核对不一致。");
        var bridge = displayBridge ?? throw new InvalidOperationException("显示器检测组件尚未准备好。");
        var profileRoot = Path.GetDirectoryName(root) ?? throw new InvalidOperationException("测试资料目录无效。");
        var inputs = new[] { offer.HostInput, offer.PeerInput };
        var writer = new CandidateDisplayConfiguration(root, profileRoot, "peer", offer.Peer, offer.Host,
            offer.MonitorId, offer.PeerInput, inputs);
        var monitor = new WindowsMultiDisplayDevice(bridge, offer.ScreenId, offer.MonitorId, writer.PrepareAsync,
            () => Volatile.Read(ref peerDisplayExecutionWorker) is not null &&
                  ReferenceEquals(Volatile.Read(ref peerDisplaySetup), value) && IsPeerDisplaySetupCurrent(value));
        var worker = await value.Service.TryEnterExecutionAsync(value.SetupData, guard, monitor,
            () => ReferenceEquals(Volatile.Read(ref peerDisplaySetup), value) && IsPeerDisplaySetupCurrent(value),
            TimeSpan.FromMilliseconds(500), CancellationToken.None);
        if (worker is null) return;
        if (!ReferenceEquals(peerDisplaySetup, value) || !IsPeerDisplaySetupCurrent(value))
        {
            await value.Service.StopAsync();
            return;
        }
        Volatile.Write(ref peerDisplayExecutionWorker, worker);
        worker.Start();
        peerDisplaySetupStatus.Text = "共屏测试已准备；请在主控确认显示器当前画面。";
    }
}
#endif
