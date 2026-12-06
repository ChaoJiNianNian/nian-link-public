#if DISPLAY_LINK_CANDIDATE
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using DesktopToolbox.DeskLink;
using DesktopToolbox.DeskLink.Coordination;

namespace NianLink.MultiDevice;

public partial class MainWindow
{
    private StackPanel displayStopRecoveryPanel = null!;
    private bool displayStopRecoveryRefreshing;
    private MultiPeerRuntime? displayStopReadyRuntime;
    private string displayStopRecoveryKey = "\0";
    private DesktopToolbox.Windows.DeskSwitch.DisplayMonitorInfo[]? displayStopRecoveryDisplays;

    private void InitializeCandidateDisplayStopRecovery(StackPanel devicePanel)
    {
        displayStopRecoveryPanel = new StackPanel { Visibility = Visibility.Collapsed, Margin = new Thickness(0, 0, 0, 12) };
        devicePanel.Children.Insert(0, displayStopRecoveryPanel);
        timer.Tick += async (_, _) => await RefreshCandidateDisplayStopRecoveryAsync();
    }

    private async Task RefreshCandidateDisplayStopRecoveryAsync()
    {
        if (displayStopRecoveryRefreshing) return;
        var current = host;
        if (!ReferenceEquals(displayStopReadyRuntime, current)) displayStopReadyRuntime = null;
        if (current is null)
        {
            displayStopRecoveryPanel.Visibility = Visibility.Collapsed;
            displayStopRecoveryPanel.Children.Clear();
            displayStopRecoveryKey = "\0";
            displayStopRecoveryDisplays = null;
            return;
        }
        displayStopRecoveryRefreshing = true;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            var pending = await current.GetCandidateDisplayStopObservationsAsync(timeout.Token);
            if (!ReferenceEquals(host, current)) return;
            var retry = ReferenceEquals(displayStopReadyRuntime, current);
            var displays = detectedDisplays;
            var identities = displays.Select(display => (ScreenId: HasReliableUniqueId(displays, display)
                ? MultiDeviceDisplayTopologyDraft.ScreenIdFor(display.Id) : "", display.Name)).ToArray();
            var labels = pending.Select(item => DisplayModePolicy.RecoveryScreenLabel(item.Command.Plan.ScreenId, identities)).ToArray();
            var key = string.Join("|", pending.Select((item, index) => $"{item.SessionId:N}:{item.Command.Id:N}:{labels[index]}")) + (retry ? ":retry" : "");
            if (key == displayStopRecoveryKey && ReferenceEquals(displays, displayStopRecoveryDisplays)) return;
            displayStopRecoveryKey = key;
            displayStopRecoveryDisplays = displays;
            displayStopRecoveryPanel.Children.Clear();
            if (pending.Length == 0 && !retry)
            {
                displayStopRecoveryPanel.Visibility = Visibility.Collapsed;
                return;
            }
            displayStopRecoveryPanel.Visibility = Visibility.Visible;
            displayStopRecoveryPanel.Children.Add(new TextBlock
            {
                Text = pending.Length > 0 ? "共享尚未完全停止。请看共用显示器，确认画面在哪台电脑；如果本机看不到，请先手动切回。" : "画面已确认，可以重试停止共享。",
                TextWrapping = TextWrapping.Wrap,
                FontWeight = FontWeights.SemiBold
            });
            for (var index = 0; index < pending.Length; index++)
            {
                var captured = pending[index];
                var label = labels[index];
                if (label is null)
                {
                    displayStopRecoveryPanel.Children.Add(new TextBlock { Text = "无法唯一识别待确认的显示器。请检查连接并手动处理；当前不能确认。", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) });
                    continue;
                }
                displayStopRecoveryPanel.Children.Add(new TextBlock { Text = "共用显示器：" + label, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) });
                var buttons = new WrapPanel();
                foreach (var device in new[] { captured.Command.Plan.SourceDevice, captured.Command.TargetDevice })
                {
                    var chosen = device;
                    var button = new Button { Content = DisplayDeviceName(chosen), Margin = new Thickness(0, 4, 8, 0) };
                    button.Click += async (_, _) => await ConfirmDisplayStopRecoveryAsync(current, captured, chosen, displays);
                    buttons.Children.Add(button);
                }
                displayStopRecoveryPanel.Children.Add(buttons);
            }
            if (retry && pending.Length == 0)
            {
                var button = new Button { Content = "重试停止共享", HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 6, 0, 0) };
                button.Click += async (_, _) => await RetryDisplayStopAsync(current);
                displayStopRecoveryPanel.Children.Add(button);
            }
        }
        catch (Exception)
        {
            // A query failure is not evidence of a completed screen command.
            displayStopRecoveryKey = "\0";
            displayStopRecoveryDisplays = null;
            displayStopRecoveryPanel.Children.Clear();
            displayStopRecoveryPanel.Visibility = Visibility.Collapsed;
        }
        finally { displayStopRecoveryRefreshing = false; }
    }

    private async Task ConfirmDisplayStopRecoveryAsync(MultiPeerRuntime current, CandidateDisplaySession.Observation item, string device, DesktopToolbox.Windows.DeskSwitch.DisplayMonitorInfo[] displays)
    {
        await WorkAsync(async () =>
        {
            if (!ReferenceEquals(host, current) || !ReferenceEquals(detectedDisplays, displays)) throw new InvalidOperationException("共享会话或显示器检测结果已变化，请重新核对。");
            await current.ConfirmCandidateDisplayObservationAsync(item.SessionId, item.Command.Plan.ScreenId, item.Command.Id, device, CancellationToken.None,
                () => ReferenceEquals(Volatile.Read(ref host), current) && ReferenceEquals(Volatile.Read(ref detectedDisplays), displays));
            displayStopReadyRuntime = current;
            displayStopRecoveryKey = "\0";
        });
        await RefreshCandidateDisplayStopRecoveryAsync();
    }

    private async Task RetryDisplayStopAsync(MultiPeerRuntime current)
    {
        await WorkAsync(async () =>
        {
            if (!ReferenceEquals(host, current)) throw new InvalidOperationException("共享会话已变化，请重新核对。");
            await StopHostCoreAsync();
            displayStopReadyRuntime = null;
            displayStopRecoveryKey = "\0";
        });
        await RefreshCandidateDisplayStopRecoveryAsync();
    }
}
#endif
