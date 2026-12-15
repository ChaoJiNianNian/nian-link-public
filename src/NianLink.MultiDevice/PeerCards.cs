using System;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Threading;
using DesktopToolbox.DeskLink;
using DesktopToolbox.DeskLink.Collaboration;

namespace NianLink.MultiDevice;

public sealed class PeerFileMetaConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is not SharedItem item) return string.Empty;
        if (item.IsDirectory) return "文件夹";
        var extension = Path.GetExtension(item.Name ?? string.Empty).TrimStart('.');
        var kind = string.IsNullOrEmpty(extension) ? "文件" : extension.ToUpperInvariant();
        return kind + " · " + FormatSize(item.Length);
    }

    private static string FormatSize(long bytes) => bytes switch
    {
        < 1024 => bytes + " B",
        < 1024 * 1024 => Math.Max(1, (long)Math.Round(bytes / 1024.0)) + " KB",
        < 1024L * 1024 * 1024 => (bytes / (1024.0 * 1024)).ToString("0.#", CultureInfo.InvariantCulture) + " MB",
        _ => (bytes / (1024.0 * 1024 * 1024)).ToString("0.#", CultureInfo.InvariantCulture) + " GB"
    };

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}

public sealed class PeerBoolVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var flag = value is true;
        if (parameter is string text && text.Equals("invert", StringComparison.OrdinalIgnoreCase)) flag = !flag;
        return flag ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}

/// <summary>被控端（Peer）页面的原型化展示：把真实配对 / 连接状态映射到新的界面元素。
/// 独立 partial 文件（Peer 前缀），只读取 MainWindow 已有的私有状态，不修改共享逻辑。</summary>
public partial class MainWindow
{
    private DispatcherTimer? peerCardsTimer;

    private void PeerCards_Loaded(object sender, RoutedEventArgs e)
    {
        if (peerCardsTimer is not null) return;
        RefreshPeerCards();
        peerCardsTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1000) };
        peerCardsTimer.Tick += (_, _) => RefreshPeerCards();
        peerCardsTimer.Start();
    }

    private void PeerPage_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is true) RefreshPeerCards();
    }

    private string PeerHostDisplayName()
    {
        try
        {
            if (peerStore is null) return peer is null ? "尚未配对" : "主控电脑";
            return peerStore.Get() is { } invitation ? DisplayDeviceName(invitation.HostName) : "尚未配对";
        }
        catch (Exception) { return "配对待处理"; }
    }

    private string PeerLocalDisplayName() =>
        string.IsNullOrWhiteSpace(localIdentity) ? PeerName.Text.Trim() : localIdentity;

    private void RefreshPeerCards()
    {
        if (PeerDeviceHostPill is null) return;
        try { RefreshPeerDeviceCard(); } catch (Exception) { }
        try { PeerDiscoveryHint.Visibility = string.IsNullOrWhiteSpace(PeerDiscoveryStatus.Text) ? Visibility.Visible : Visibility.Collapsed; } catch (Exception) { }
        try { RefreshPeerPreviewCard(); } catch (Exception) { }
        try { RefreshPeerKeyboardCard(); } catch (Exception) { }
        try { RefreshPeerFilesCard(); } catch (Exception) { }
        try { RefreshPeerSettingsCard(); } catch (Exception) { }
    }

    // ---------- 被控-设备 ----------
    private void RefreshPeerDeviceCard()
    {
        var state = peerKeyboardSnapshot;
        var connected = peer is not null && state?.ConnectionState == DeskLinkConnectionState.Connected;
        var host = PeerHostDisplayName();
        var local = PeerLocalDisplayName();
        PeerDeviceHostPill.Text = connected ? "已连接主控 · " + host
            : peer is not null ? "正在连接主控 · " + host : "未连接主控 · " + host;
        PeerDeviceKbPill.Text = connected
            ? state?.NativeControlAvailable == true ? "键鼠连接正常" : "键鼠连接中"
            : "键鼠未连接";
        PeerDeviceLocalText.Text = "本机：" + (string.IsNullOrWhiteSpace(local) ? "正在准备…" : local);
        PeerDeviceHostName.Text = host;
        var paired = peerStore is not null && peerStore.Get() is not null;
        PeerDeviceHostMeta.Text = paired ? "Windows 主控 · 已配对" : "Windows 主控 · 未配对";
        PeerDeviceConnectedText.Text = connected ? "已连接" : "未连接";
        PeerDeviceConnText.Text = connected ? "局域网已连接" : "等待连接";
        PeerDeviceKbText.Text = connected
            ? state?.NativeControlAvailable == true
                ? "控制位置 · " + PeerPosition(connected)
                : "暂不可用"
            : "等待连接";
        PeerDeviceScreenText.Text = PeerViewPreview.IsChecked == true ? "允许查看对方画面" : "未开启预览";
        PeerDeviceFileText.Text = peerData is not null ? "可发送 / 接收" : "等待连接";
    }

    // ---------- 被控-画面 ----------
    private void RefreshPeerPreviewCard()
    {
        var previewing = PeerViewPreview.IsChecked == true;
        PeerPreviewStatePill.Text = previewing ? "主控画面 · 预览中"
            : peerData is not null ? "主控画面 · 已关闭" : "主控画面 · 未连接";
    }

    // ---------- 被控-键鼠 ----------
    private string PeerPosition(bool connected)
    {
        if (PeerControlUnresolved || PeerControlUnconfirmed) return "位置待确认";
        try
        {
            var saved = peerStore?.Get();
            return PeerControlPosition.Describe(connected,
                peerKeyboardSnapshot is { NativeControlAvailable: true, PendingPeerFingerprint: null },
                peerKeyboardSnapshot?.ActiveComputer, saved?.PeerName, saved?.HostName);
        }
        catch (InvalidOperationException) { return "位置待确认"; }
    }

    private void RefreshPeerKeyboardCard()
    {
        var state = peerKeyboardSnapshot;
        var connected = peer is not null && state?.ConnectionState == DeskLinkConnectionState.Connected;
        var position = PeerPosition(connected);
        PeerKeyboardStatusPill.Text = connected
            ? state?.NativeControlAvailable == true ? "键鼠连接正常" : "键鼠连接中"
            : "键鼠未连接";
        PeerKeyboardOwnerText.Text = "控制位置 · " + position;
        PeerKeyboardControlText.Text = position;
        PeerKeyboardControlDetail.Text = position switch
        {
            "本机" => "本机 · " + PeerLocalDisplayName(),
            "主控" => "主控电脑 · " + PeerHostDisplayName(),
            _ => position
        };
    }

    // ---------- 被控-设置与权限 ----------
    private void RefreshPeerSettingsCard() =>
        PeerAboutVersion.Text = "年年互联 " + AppVersions.Current + " · Windows 被控端";

    // ---------- 被控-文件 ----------
    private void RefreshPeerFilesCard()
    {
        PeerReceivePathText.Text = string.IsNullOrWhiteSpace(peerReceiveDirectory) ? "未设置" : peerReceiveDirectory;
        PeerSharePath.Text = string.IsNullOrWhiteSpace(sharedRelative) ? "共享" : sharedRelative.Replace('\\', '/');
        var total = SharedFiles.Items.Count;
        var selected = SharedFiles.SelectedItems.Count;
        PeerFileCountText.Text = total + " 个项目 · 选中 " + selected + " 个";
        if (peerData is not null) return;
        if (SharedFiles.Items.Count == 0) SharedFilesEmpty.Visibility = Visibility.Visible;
    }

    private void PeerSharedFiles_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (SharedFiles.SelectedItem is SharedItem item)
        {
            PeerPreviewName.Text = item.Name;
            var meta = new PeerFileMetaConverter().Convert(item, typeof(string), null!, CultureInfo.CurrentCulture);
            PeerPreviewMeta.Text = meta + " · 主控共享";
        }
        else
        {
            PeerPreviewName.Text = "未选择项目";
            PeerPreviewMeta.Text = "单击文件可预览";
        }
        PeerFileCountText.Text = SharedFiles.Items.Count + " 个项目 · 选中 " + SharedFiles.SelectedItems.Count + " 个";
    }

    private void PeerSelectAll_Click(object sender, RoutedEventArgs e) => SharedFiles.SelectAll();

    private void PeerFilesGridView_Click(object sender, RoutedEventArgs e) => SetPeerFilesView(grid: true);

    private void PeerFilesListView_Click(object sender, RoutedEventArgs e) => SetPeerFilesView(grid: false);

    private void SetPeerFilesView(bool grid)
    {
        if (SharedFiles is null) return;
        SharedFiles.ItemTemplate = (DataTemplate)PeerFilesCard.FindResource(grid ? "PeerFileTileTemplate" : "PeerFileListTemplate");
        SharedFiles.ItemsPanel = (ItemsPanelTemplate)PeerFilesCard.FindResource(grid ? "PeerFileGridPanel" : "PeerFileListPanel");
        if (PeerViewGridButton is not null && PeerViewListButton is not null)
        {
            PeerViewGridButton.Background = new System.Windows.Media.SolidColorBrush(grid
                ? System.Windows.Media.Color.FromRgb(0xEA, 0xF2, 0xFF) : System.Windows.Media.Color.FromRgb(0xF7, 0xFA, 0xFF));
            PeerViewGridButton.Foreground = new System.Windows.Media.SolidColorBrush(grid
                ? System.Windows.Media.Color.FromRgb(0x2F, 0x63, 0xC8) : System.Windows.Media.Color.FromRgb(0x82, 0x96, 0xAD));
            PeerViewListButton.Background = new System.Windows.Media.SolidColorBrush(grid
                ? System.Windows.Media.Color.FromRgb(0xF7, 0xFA, 0xFF) : System.Windows.Media.Color.FromRgb(0xEA, 0xF2, 0xFF));
            PeerViewListButton.Foreground = new System.Windows.Media.SolidColorBrush(grid
                ? System.Windows.Media.Color.FromRgb(0x82, 0x96, 0xAD) : System.Windows.Media.Color.FromRgb(0x2F, 0x63, 0xC8));
        }
    }

    private async void PeerStopPreview_Click(object sender, RoutedEventArgs e) => await WorkAsync(StopPeerPreviewAsync);

    private void PeerShareLocalInfo_Click(object sender, RoutedEventArgs e) =>
        Feedback.Text = "本机共享目录由主控统一配置；这里可以设置接收文件夹。";

    private void PeerShareForward_Click(object sender, RoutedEventArgs e) =>
        Feedback.Text = "已在最新浏览位置；双击文件夹可继续进入。";

    private async void PeerPreviewOpenSystem_Click(object sender, RoutedEventArgs e)
    {
        if (SharedFiles.SelectedItem is not SharedItem) { Feedback.Text = "请先选择一个共享项目。"; return; }
        if (SharedFiles.SelectedItem is SharedItem { IsDirectory: true }) { Feedback.Text = "请双击文件夹进入后再打开文件。"; return; }
        SharedFiles_DoubleClick(SharedFiles, null!);
        await Task.CompletedTask;
    }
}
