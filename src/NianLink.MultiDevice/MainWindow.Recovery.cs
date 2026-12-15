using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using DesktopToolbox.DeskLink;

namespace NianLink.MultiDevice;

public partial class MainWindow
{
    private bool focusReading;
    private long observedFocus;

    // Poll a local counter only. No extra native or network traffic while idle.
    private void InitializeFocusUpdates()
    {
        var pulse = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
        pulse.Tick += async (_, _) =>
        {
            var owner = host;
            if (owner is null || focusReading || busy || exitRequested ||
                owner.NetworkLossStatus != HostNetworkLossStatus.None) return;
            var generation = owner.FocusGeneration;
            if (generation == observedFocus) return;
            focusReading = true;
            try
            {
                var state = await owner.GetKeyboardStateAsync(CancellationToken.None);
                if (busy || exitRequested || !ReferenceEquals(host, owner) || generation != owner.FocusGeneration) return;
                observedFocus = generation;
                ApplyHostKeyboardState(state);
            }
            catch (Exception error) when (error is InvalidOperationException or System.IO.IOException or
                System.Net.Sockets.SocketException or TimeoutException or OperationCanceledException)
            {
                // Leave diagnostics and retry to the regular status tick.
                if (ReferenceEquals(host, owner)) observedFocus = generation;
            }
            finally { focusReading = false; }
        };
        Closed += (_, _) => pulse.Stop();
        pulse.Start();
    }

    private async void ReclaimInput_Click(object sender, RoutedEventArgs e) => await WorkAsync(async () =>
    {
        var runtime = host ?? throw new InvalidOperationException("请先准备主控。");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        var operation = runtime.ReclaimLocalInputAsync(deadline.Token);
        try
        {
            var result = await operation.WaitAsync(deadline.Token);
            if (!result.InputTransferred) throw new InvalidOperationException(result.Error);
            Feedback.Text = "键鼠已回主控。未发出新的切屏命令，请核对画面。";
        }
        catch (OperationCanceledException)
        {
            _ = operation.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            throw new InvalidOperationException("键鼠归还未确认，请检查位置后重试。");
        }
    });

    private async void ResumeHost_Click(object sender, RoutedEventArgs e) => await WorkAsync(async () =>
    {
        if (statusRefreshing || focusReading || selectingCandidate || offer is not null || unsavedInvitation is not null ||
            PeerDiscoveryPairingBusy()
#if FILELESS_PAIRING_CANDIDATE
            || filelessHost.Current is not null
#endif
            ) throw new InvalidOperationException("正在更新状态或处理配对，请稍后重试。");
        var old = host;
        if (old?.NetworkLossStatus != HostNetworkLossStatus.AwaitingNetworkApproval ||
            discoveryHostBinding is not { } previous || vault is null)
            throw new InvalidOperationException("请先确认上次共享已停止。");
        var name = HostName.Text.Trim();
        var fresh = previous.ReapproveCurrentNetwork(userApproved: true);
        if ((await vault.GetPairingRecoveryStatusAsync()).Phase != PairingRecoveryPhase.None)
            throw new InvalidOperationException("请先处理未完成的配对。");
        await StopDiscoveryUiAsync();
        await StopHostCoreAsync();
        if (!ReferenceEquals(host, old) || old.NetworkLossStatus != HostNetworkLossStatus.AwaitingNetworkApproval)
            throw new InvalidOperationException("原会话已变化，请检查状态。");
        await old.DisposeAsync();
        host = null; pairing = null; changes = null; discoveryHostBinding = null;
        hostClipboardCursor = null; hostClipboardTarget = null; observedFocus = 0;
        HostAddress.IsEnabled = true;
        PresentHostNetworkStatus(HostNetworkLossStatus.None);
        if (hostSettings is not null) { await hostSettings.DisposeAsync(); hostSettings = null; }
        await vault.DisposeAsync(); vault = null;
        await OpenHostAsync(name, fresh.ReapproveCurrentNetwork(userApproved: true));
        if (vault is null || !AutoConnectionPolicy.CanStartHost(vault.GetTrustedDevices().Count,
            (await vault.GetPairingRecoveryStatusAsync()).Phase == PairingRecoveryPhase.None)) return;
        await StartHostCoreAsync();
        Feedback.Text = "已重新启动共享，等待设备连接。共屏联动需重新确认。";
    });
}
