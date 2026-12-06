#if DISPLAY_LINK_CANDIDATE
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using DesktopToolbox.DeskLink;
using DesktopToolbox.DeskLink.Coordination;
using DesktopToolbox.Windows.DeskSwitch;

namespace NianLink.MultiDevice;

public partial class MainWindow
{
    private MultiPeerRuntime? hostAnchorRuntime;
    private string[] hostAnchorPeers = [];
    private Func<string, long>? hostAnchorUiCurrent;
    private Button hostAnchorRecovery = null!;
    private StackPanel hostAnchorRecoveryPanel = null!;
    private bool hostAnchorErrorDisplayed;

    private void InitializeHostAnchorRecovery()
    {
        if (HostDevicesCard.Child is not StackPanel panel) throw new InvalidOperationException("设备页面不可用。");
        hostAnchorRecoveryPanel = new StackPanel { Visibility = Visibility.Collapsed, Margin = new Thickness(0, 0, 0, 10) };
        hostAnchorRecoveryPanel.Children.Add(new TextBlock { Text = "切屏结果未确认。请先检查显示器画面和键鼠位置，再结束共屏联动。", TextWrapping = TextWrapping.Wrap });
        hostAnchorRecovery = new Button { Content = "已检查画面，结束共屏联动",
            HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 6, 0, 0) };
        hostAnchorRecovery.Click += async (_, _) => await WorkAsync(async () =>
        {
            var current = hostAnchorRuntime;
            if (current is null || !ReferenceEquals(host, current)) throw new InvalidOperationException("共享会话已变化，请重新检查。");
            await current.RecoverHostAnchorAfterManualCheckAsync(true, CancellationToken.None);
            if (!ReferenceEquals(hostAnchorRuntime, current)) return;
            hostAnchorRuntime = null; hostAnchorPeers = []; hostAnchorUiCurrent = null;
            hostAnchorErrorDisplayed = false;
            hostAnchorRecoveryPanel.Visibility = Visibility.Collapsed;
            GroupDisplayStatus.Text = "共屏联动已结束，请按当前画面继续使用。";
        });
        hostAnchorRecoveryPanel.Children.Add(hostAnchorRecovery);
        panel.Children.Insert(0, hostAnchorRecoveryPanel);
    }

    private void RefreshHostAnchorStatus()
    {
        var current = hostAnchorRuntime;
        if (current is null || !ReferenceEquals(host, current))
        {
            hostAnchorRecoveryPanel.Visibility = Visibility.Collapsed;
            return;
        }
        hostAnchorRecoveryPanel.Visibility = current.HostAnchorRecoveryRequired ? Visibility.Visible : Visibility.Collapsed;
        if (current.HostAnchorRecoveryRequired)
        {
            hostAnchorErrorDisplayed = true;
            GroupDisplayStatus.Text = "切屏结果未确认。请先检查显示器画面和键鼠位置，再结束共屏联动。";
            return;
        }
        if (hostAnchorUiCurrent is null || !hostAnchorPeers.Any(name => hostAnchorUiCurrent(name) == 0))
        {
            hostAnchorErrorDisplayed = false;
            GroupDisplayStatus.Text = "显示器设置已变化，自动切屏已暂停；请重新确认接口。";
        }
        else if (current.HostAnchorError is { Length: > 0 } error)
        {
            hostAnchorErrorDisplayed = true;
            GroupDisplayStatus.Text = "自动切屏需要处理：" + error;
        }
        else if (hostAnchorErrorDisplayed)
        {
            hostAnchorErrorDisplayed = false;
            GroupDisplayStatus.Text = "自动切屏已开启。请以显示器实际画面为准。";
        }
    }

    private async Task RemoveSelectedHostAnchorAsync(MultiPeerRuntime? current, string device)
    {
        if (current is null || !ReferenceEquals(hostAnchorRuntime, current) || !hostAnchorPeers.Contains(device, StringComparer.Ordinal)) return;
        // A peer that switches to its own screen must not stop the other
        // peers that still share this display.
        if (hostAnchorUiCurrent is { } active && hostAnchorPeers.Any(name => name != device && active(name) == 0))
        {
            Feedback.Text = current.HostAnchorHasPendingOperation
                ? "此前切屏尚未结束，请检查画面。"
                : "该设备已改用各自显示器。";
            return;
        }
        try
        {
            await current.RemoveHostConfirmedAnchorAsync(CancellationToken.None);
            if (ReferenceEquals(hostAnchorRuntime, current) && hostAnchorPeers.Contains(device, StringComparer.Ordinal))
            {
                hostAnchorRuntime = null;
                hostAnchorPeers = [];
                hostAnchorUiCurrent = null;
                hostAnchorErrorDisplayed = false;
                Feedback.Text = "已改用各自显示器。";
            }
        }
        catch (Exception)
        {
            Feedback.Text = "自动切屏已停止派发；显示器操作尚未结束，请检查画面后重试。";
        }
    }

    // The same confirmed host display is used for both Windows and Mac peers.
    private static MultiScreenDefinition RequireAnchorSelection(MultiScreenLayout layout, TrustedDeviceIdentity peer,
        string monitorId, bool confirmed, bool connected, bool shared)
    {
        if (!confirmed || !connected || !shared || string.IsNullOrWhiteSpace(monitorId) ||
            !layout.Peers.Contains(peer.Name, StringComparer.Ordinal))
            throw new InvalidOperationException("请先确认共用显示器接线，并连接所选设备。");
        var matches = layout.Screens.Where(screen => !screen.IsBuiltIn && !screen.ManualSwitchOnly &&
            screen.Attachments.Count is >= 2 and <= 5 &&
            screen.Attachments.Any(item => item.DeviceName == layout.HostName && item.LocalMonitorId == monitorId) &&
            screen.Attachments.Any(item => item.DeviceName == peer.Name)).ToArray();
        if (matches.Length != 1) throw new InvalidOperationException("请为所选设备重新确认共用屏幕和接口。");
        var screen = matches[0];
        var hostInput = screen.Attachments.Single(item => item.DeviceName == layout.HostName).Input;
        var peerInput = screen.Attachments.Single(item => item.DeviceName == peer.Name).Input;
        if (hostInput is null or 0 or > 255 || peerInput is null or 0 or > 255 || hostInput == peerInput)
            throw new InvalidOperationException("请为主控和所选设备选择不同的显示器接口。");
        if (screen.Attachments.Any(item => item.Input is null or 0 or > 255) ||
            screen.Attachments.Select(item => item.Input).Distinct().Count() != screen.Attachments.Count)
            throw new InvalidOperationException("请为共屏设备选择不同的显示器接口。");
        return screen;
    }

    private async Task StartHostAnchorAsync(MultiPeerRuntime current, MultiScreenLayout layout,
        TrustedDeviceIdentity device, DisplayMonitorInfo monitor, long formGeneration, long editGeneration, bool confirmed)
    {
        var connected = SharedConnectedDisplayPeers(current).Contains(device.Name, StringComparer.Ordinal);
        var shared = displayModeSelections.IsShared(device.Name, device.Fingerprint);
        var screen = RequireAnchorSelection(layout, device, monitor.Id, confirmed, connected, shared);
        var trusted = vault?.GetTrustedDevices() ?? throw new InvalidOperationException("设备配对信息不可用。");
        var connectedPeers = SharedConnectedDisplayPeers(current).ToHashSet(StringComparer.Ordinal);
        var peers = screen.Attachments.Where(item => item.DeviceName != layout.HostName && connectedPeers.Contains(item.DeviceName))
            .Select(item => item.DeviceName).ToArray();
        if (peers.Length == 0 || !peers.Contains(device.Name, StringComparer.Ordinal))
            throw new InvalidOperationException("请先连接所选共屏设备。");
        var screenRevision = Interlocked.Read(ref displayAnchorMonitorRevision);
        var choices = new Dictionary<string, (Func<long> Mode, AnchorInputRevision Input, long Revision)>(StringComparer.Ordinal);
        foreach (var name in peers)
        {
            var peer = trusted.SingleOrDefault(item => item.Name == name)
                ?? throw new InvalidOperationException("设备配对信息已变化，请重新确认。");
            var input = AnchorInputFor(name);
            choices.Add(name, (displayModeSelections.CaptureSharedMode(peer.Name, peer.Fingerprint), input, Interlocked.Read(ref input.Value)));
        }
        long CurrentMode(string name) => choices.TryGetValue(name, out var choice) &&
            choice.Mode() == 0 && Interlocked.Read(ref choice.Input.Value) == choice.Revision &&
            Interlocked.Read(ref displayAnchorMonitorRevision) == screenRevision ? 0 : 1;
        bool SetupCurrent() => ReferenceEquals(host, current) && ReferenceEquals(GroupMonitorChoice.SelectedItem, monitor) &&
            Interlocked.Read(ref displayFormGeneration) == formGeneration &&
            Interlocked.Read(ref displayEditGeneration) == editGeneration && peers.All(name => CurrentMode(name) == 0);
        if (!SetupCurrent())
            throw new InvalidOperationException("显示器设置已变化，请重新确认。");
        var bridge = displayBridge ?? throw new InvalidOperationException("请先检测显示器。");
        var profileRoot = Path.GetDirectoryName(root) ?? throw new InvalidOperationException("测试资料目录无效。");
        await current.RemoveHostConfirmedAnchorAsync(CancellationToken.None);
        if (ReferenceEquals(hostAnchorRuntime, current)) { hostAnchorRuntime = null; hostAnchorPeers = []; hostAnchorUiCurrent = null; hostAnchorErrorDisplayed = false; }
        if (!SetupCurrent())
            throw new InvalidOperationException("显示器设置已变化，请重新确认。");
        await current.InstallHostConfirmedAnchorAsync(layout, screen.ScreenId, peers, CurrentMode, true,
            (keyboard, admission, mappings) => new WindowsDisplayAnchor(root, profileRoot, mappings, keyboard, admission, bridge, TimeSpan.FromSeconds(4)),
            CancellationToken.None);
        hostAnchorRuntime = current;
        hostAnchorPeers = peers;
        hostAnchorUiCurrent = CurrentMode;
        hostAnchorErrorDisplayed = false;
        if (SetupCurrent())
        {
            GroupDisplayStatus.Text = "自动切屏已开启。首次切换请留意实际画面；不支持时可改用各自显示器。";
        }
        else if (!peers.Any(name => CurrentMode(name) == 0))
        {
            await current.RemoveHostConfirmedAnchorAsync(CancellationToken.None);
            if (ReferenceEquals(hostAnchorRuntime, current))
            {
                hostAnchorRuntime = null; hostAnchorPeers = []; hostAnchorUiCurrent = null; hostAnchorErrorDisplayed = false;
            }
        }
    }
}
#endif
