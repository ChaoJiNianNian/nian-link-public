#if FILELESS_PAIRING_CANDIDATE
using System.Net;
using Avalonia.Controls;
using NianLink.MacDiscoveryCandidate;

namespace DesktopToolbox.Mac.Views;

public sealed partial class MacMultiDeviceWindow
{
    private readonly MacAutoDiscoveryPolicy autoDiscovery = new();
    private bool autoDiscoveryBusy, autoNetworksLoaded, autoDiscoveryFailed;

    private bool AutoDiscoveryVisible => !closing && IsVisible && WindowState != WindowState.Minimized &&
        (selectedPage == "设备" || selectedPage == "发现与配对");

    private void AutoDiscoveryContextChanged()
    {
        if (AutoDiscoveryVisible) return;
        autoDiscovery.Invalidate();
        autoNetworksLoaded = false;
        _ = SuspendAutoDiscoveryAsync();
    }

    private async Task SuspendAutoDiscoveryAsync()
    {
        try { await discovery.StopAsync(); }
        catch { if (!closing) { autoDiscoveryFailed = true; discoveryStatus.Text = "发现停止失败，请关闭测试版。"; } }
    }

    private async Task PollAutoConnectionAndDiscoveryAsync()
    {
        var current = client;
        if (autoDiscoveryBusy || busy || closing || current is null || filelessWork.Current is not null || filelessWork.IsPoisoned) return;
        autoDiscoveryBusy = true;
        try
        {
            if (discovery.Status.StartsWith("发现因网络变化", StringComparison.Ordinal)) autoDiscoveryFailed = true;
            var pairingState = await current.GetAutoPairingStateAsync();
            if (closing || !ReferenceEquals(current, client) || busy || filelessWork.Current is not null) return;
            if (pairingState is MacAutoPairingState.RecoveryRequired or MacAutoPairingState.EvidenceProblem)
            {
                autoDiscovery.Invalidate();
                if (!discovery.CanStart) await discovery.StopAsync();
                if (closing || !ReferenceEquals(current, client)) return;
                discoveryStatus.Text = pairingState == MacAutoPairingState.RecoveryRequired
                    ? "有未完成的配对，请先查看并处理。"
                    : "配对资料需要检查，请保留资料并查看未完成的配对。";
                feedback.Text = discoveryStatus.Text;
                return;
            }
            var paired = pairingState == MacAutoPairingState.Paired;
            if (paired && autoDiscovery.CanAttemptConnection)
            {
                autoDiscovery.Invalidate();
                await discovery.StopAsync();
                if (closing || !ReferenceEquals(current, client) || busy || filelessWork.Current is not null) return;
                if (autoDiscovery.TryAutoConnect(true, false))
                    await RunAsync(StartAsync);
                return;
            }
            if (!MacAutoDiscoveryPolicy.ShouldDiscover(pairingState) || !AutoDiscoveryVisible || !autoDiscovery.CanDiscover || autoDiscoveryFailed || !discovery.CanStart) return;
            var version = autoDiscovery.Begin();
            bool Current() => autoDiscovery.IsCurrent(version) && AutoDiscoveryVisible && !closing && !busy &&
                ReferenceEquals(client, current) && filelessWork.Current is null && !filelessWork.IsPoisoned;
            if (!autoNetworksLoaded)
            {
                await discovery.RefreshAsync();
                if (!Current()) return;
                updatingDiscoveryNetworks = true;
                try { discoveryNetworks.ItemsSource = discovery.Networks;
                    discoveryNetworks.SelectedItem = MacAutoDiscoveryPolicy.OnlyNetwork(discovery.Networks) is { } only ? only : discovery.Networks.FirstOrDefault(); }
                finally { updatingDiscoveryNetworks = false; }
                autoNetworksLoaded = true;
            }
            if (!Current()) return;
            if (discoveryNetworks.SelectedItem is not IPAddress selected)
            {
                discoveryStatus.Text = discovery.Networks.Count > 1 ? "请在发现与配对中选择当前局域网。" : "未找到可用局域网，请检查网络。";
                feedback.Text = discoveryStatus.Text;
                return;
            }
            var started = await discovery.StartAsync(selected, () => current.CreateIdentityAsync(DateTimeOffset.UtcNow),
                (_, _) => Task.FromResult(Current()));
            if (started && Current())
            {
                UpdateDiscoveryUi();
                feedback.Text = "本机正在被局域网发现；如需停止，请在发现与配对页面点击停止。";
            }
        }
        catch (Exception error)
        {
            autoDiscoveryFailed = true;
            if (!closing) { discoveryStatus.Text = "自动发现或连接未完成：" + error.Message; feedback.Text = discoveryStatus.Text; }
        }
        finally { autoDiscoveryBusy = false; }
    }
}
#endif
