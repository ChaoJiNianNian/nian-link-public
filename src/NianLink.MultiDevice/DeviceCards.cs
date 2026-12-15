using System;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using DesktopToolbox.DeskLink;

namespace NianLink.MultiDevice;

public sealed class DevicePlatformConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => value is string platform
        ? platform.ToLowerInvariant() switch { "mac" or "macos" => "macOS", "windows" => "Windows 11", _ => "电脑" } : "电脑";
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}

public sealed class DevicePlatformIconConverter : IValueConverter
{
    private static readonly Geometry Mac = Geometry.Parse("M 2,3 L 16,3 16,12 2,12 Z M 9,12 L 9,15 M 6,15 L 12,15");
    private static readonly Geometry Windows = Geometry.Parse("M 3,3 L 15,3 15,12 3,12 Z M 1,14 L 17,14 16,16 2,16 Z");
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => value is string platform && (platform.Equals("mac", StringComparison.OrdinalIgnoreCase) || platform.Equals("macos", StringComparison.OrdinalIgnoreCase)) ? Mac : Windows;
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}

public sealed class DeviceConnectionConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        if (values.Length < 2 || values[0] is not string name || values[1] is not DeskLinkState state) return "状态未知";
        if (state.ProcessState == DeskLinkProcessState.Stopped) return "未连接";
        if (state.ProcessState is DeskLinkProcessState.Starting or DeskLinkProcessState.Stopping) return "连接状态更新中";
        if (state.ProcessState != DeskLinkProcessState.Running || !state.NativeControlAvailable) return "状态未知";
        return state.ConnectedComputers.Contains(name, StringComparer.Ordinal) ? "已连接" : "未连接";
    }
    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

public sealed class DeviceSwitchAvailableConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture) =>
        values.Length >= 3 && values[0] is string name && values[1] is DeskLinkState state &&
        values[2] is true && state.ProcessState == DeskLinkProcessState.Running && state.NativeControlAvailable &&
        state.ConnectedComputers.Contains(name, StringComparer.Ordinal);
    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

public partial class MainWindow
{
    public static readonly DependencyProperty HostKeyboardSnapshotProperty = DependencyProperty.Register(
        nameof(HostKeyboardSnapshot), typeof(DeskLinkState), typeof(MainWindow));
    public DeskLinkState? HostKeyboardSnapshot { get => (DeskLinkState?)GetValue(HostKeyboardSnapshotProperty); set => SetValue(HostKeyboardSnapshotProperty, value); }

    public static readonly DependencyProperty HostSharedRunningProperty = DependencyProperty.Register(
        nameof(HostSharedRunning), typeof(bool), typeof(MainWindow));
    public bool HostSharedRunning { get => (bool)GetValue(HostSharedRunningProperty); private set => SetValue(HostSharedRunningProperty, value); }

    private void RefreshDeviceControls()
    {
        RefreshTopologyOverview();
        RefreshOverviewHeader();
        if (HostStartButton is null || HostDevices is null) return;
        bool active = host is not null && host.Devices.Count > 0;
        HostSharedRunning = active;
        RefreshHostPreviewToggle();
        var connected = active && HostDevices.SelectedItem is TrustedDeviceIdentity selectedDevice &&
            HostKeyboardSnapshot is { ProcessState: DeskLinkProcessState.Running, NativeControlAvailable: true } state &&
            host!.Devices.Any(device => device.Name == selectedDevice.Name) &&
            state.ConnectedComputers.Contains(selectedDevice.Name, StringComparer.Ordinal);
        RefreshDisplayMode(connected);
        bool selected = HostDevices.SelectedItem is TrustedDeviceIdentity;
        RefreshSelectedTargetLabels();
        HostEmptyState.Visibility = HostDevices.Items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        HostEmptyTitle.Text = host is null ? "准备后查看设备" : "还没有设备";
        HostEmptyHint.Text = host is null ? "先准备主控，已有配对也会显示在这里。" : "先添加另一台电脑，完成安全配对。";
        HostEmptyButton.Content = host is null ? "准备主控" : "添加设备";
        HostEmptyButton.Tag = host is null ? "HostConnectionCard" : "HostPairingCard";
        HostStartButton.Visibility = active ? Visibility.Collapsed : Visibility.Visible;
        HostStartButton.IsEnabled = host?.NetworkLossStatus == HostNetworkLossStatus.None && HostDevices.Items.Count > 0;
        HostStopButton.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
        HostSelectedActions.Visibility = selected ? Visibility.Visible : Visibility.Collapsed;
        HostClipboard.Visibility = selected ? Visibility.Visible : Visibility.Collapsed;
        HostMiniButton.Visibility = selected ? Visibility.Visible : Visibility.Collapsed;
        HostMiniButton.IsEnabled = selected && active;
        HostConnectionDetails.Visibility = host is not null ? Visibility.Visible : Visibility.Collapsed;
        HostPrepareButton.Content = host is null ? "准备主控" : "主控已准备";
        HostPrepareButton.IsEnabled = host is null;
        HostRefreshNetworkButton.IsEnabled = host is null;
        var device = HostDevices.SelectedItem as TrustedDeviceIdentity;
        HostSwitchButton.IsEnabled = active && device is not null && HostKeyboardSnapshot is { ProcessState: DeskLinkProcessState.Running, NativeControlAvailable: true } snapshot && snapshot.ConnectedComputers.Contains(device.Name, StringComparer.Ordinal);
        HostQuickSend.IsEnabled = active;
        HostReturnButton.IsEnabled = active;
        // 原型设备总览页不显示启动/停止/小窗/批量操作条；这些入口在「设置与权限」页保留。
        HostStartButton.Visibility = Visibility.Collapsed;
        HostStopButton.Visibility = Visibility.Collapsed;
        HostMiniButton.Visibility = Visibility.Collapsed;
        HostSelectedActions.Visibility = Visibility.Collapsed;
    }

    private void RefreshOverviewHeader()
    {
        if (HostStatusPills is null) return;
        var state = HostKeyboardSnapshot;
        HostStatusPills.Children.Clear();
        // 名称来自本机显示名（可修改），不能写死；没有名称时只显示角色。
        var localLabel = (string.IsNullOrWhiteSpace(localIdentity) ? HostName.Text : DisplayDeviceName(localIdentity))?.Trim() ?? "";
        HostStatusPills.Children.Add(StatusPill(string.IsNullOrEmpty(localLabel) ? "主控" : "主控 · " + localLabel, "#248B70", "#EEF4FF", "#D3E3FB", "#2F63C8"));
        var metrics = new Dictionary<string, DeviceMetricSet>(StringComparer.Ordinal);
        if (host is not null)
        {
            var monitorLabel = GroupMonitorLabel();
            var sharedConfigured = !string.IsNullOrWhiteSpace(monitorLabel);
            foreach (var device in host.Devices)
            {
                var connected = state is { ProcessState: DeskLinkProcessState.Running } &&
                    state.ConnectedComputers.Contains(device.Name, StringComparer.Ordinal);
                var active = state?.ActiveComputer is { } activeName && string.Equals(activeName, device.Name, StringComparison.Ordinal);
                metrics[device.Name] = new DeviceMetricSet(
                    sharedConfigured ? "共用屏" : "未配置",
                    active ? "控制中" : connected ? "待切换" : "未连接",
                    connected ? "1 秒/帧 · 960×540" : "可选",
                    connected ? "双向同步" : "关闭");
                HostStatusPills.Children.Add(StatusPill(PillDeviceName(device.Name), connected ? "#248B70" : "#AEBBCA", "#F8FBFF", "#E1EAF6", "#41587A"));
            }
        }
        DeviceMetricConverter.Current = metrics;
        RefreshHostMonitorInterfaces();
        HostStatusCurrent.Text = state?.ActiveComputer is { } activeDevice ? DisplayDeviceName(activeDevice) : "等待";
        if (HostMonitorName is not null)
            HostMonitorName.Text = string.IsNullOrWhiteSpace(GroupMonitorLabel()) ? "未选择共用显示器" : GroupMonitorLabel();
        var configured = GroupDisplayRows is { } rows ? rows.Children.OfType<ComboBox>().Count() : 0;
        var hasMonitor = !string.IsNullOrWhiteSpace(GroupMonitorChoice?.Text);
        if (HostMonitorSuffix is not null)
            HostMonitorSuffix.Visibility = hasMonitor ? Visibility.Visible : Visibility.Collapsed;
        if (HostMonitorHint is not null)
        {
            // 未配置时提示如何开始；配置好之后由下方胶囊行表达接口分布，不再重复长句。
            HostMonitorHint.Visibility = configured > 0 ? Visibility.Collapsed : Visibility.Visible;
            HostMonitorHint.Text = "检测显示器后可为每台电脑确认接口";
        }
        if (HostMonitorInterfaces is not null)
            HostMonitorInterfaces.Visibility = configured > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>原型胶囊：高 25、圆角 12.5（WPF 放大圆角会被压扁）、字号 11.3、圆点 6 + 11 光圈、水平内边距 10。</summary>
    private static Border StatusPill(string text, string dotColor, string background, string border, string textColor)
    {
        var color = (Color)ColorConverter.ConvertFromString(dotColor);
        var dot = new Grid { Width = 11, Height = 11, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) };
        dot.Children.Add(new System.Windows.Shapes.Ellipse { Fill = new SolidColorBrush(Color.FromArgb(0x21, color.R, color.G, color.B)), Width = 11, Height = 11 });
        dot.Children.Add(new System.Windows.Shapes.Ellipse { Fill = new SolidColorBrush(color), Width = 6, Height = 6, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center });
        var panel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        panel.Children.Add(dot);
        panel.Children.Add(new TextBlock
        {
            Text = text, FontSize = 11.3, FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString(textColor)),
            VerticalAlignment = VerticalAlignment.Center
        });
        return new Border
        {
            Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString(background)),
            BorderBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(border)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12.5),
            Height = 25,
            Padding = new Thickness(10, 0, 10, 0),
            Margin = new Thickness(0, 0, 8, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Child = panel
        };
    }

    /// <summary>显示器接口条上的接口胶囊（HDMI 1 · 主控 / DisplayPort 1 · 台式机 …）。
    /// 真实接口分配来自显示器设置；未配置时不渲染胶囊，保持原型空状态。</summary>
    private void RefreshHostMonitorInterfaces()
    {
        if (HostMonitorInterfaces is null) return;
        HostMonitorInterfaces.Children.Clear();
        var labels = displayInterfaceLabels;
        HostMonitorInterfaces.Visibility = labels is { Count: > 0 } ? Visibility.Visible : Visibility.Collapsed;
        if (labels is null) return;
        foreach (var item in labels)
        {
            var panel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            var dot = new Grid { Width = 11, Height = 11, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) };
            dot.Children.Add(new System.Windows.Shapes.Ellipse { Fill = new SolidColorBrush(Color.FromArgb(0x21, 0x24, 0x8B, 0x70)), Width = 11, Height = 11 });
            dot.Children.Add(new System.Windows.Shapes.Ellipse { Fill = new SolidColorBrush(Color.FromRgb(0x24, 0x8B, 0x70)), Width = 6, Height = 6, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center });
            panel.Children.Add(dot);
            panel.Children.Add(new TextBlock { Text = item, FontSize = 11.3, FontWeight = FontWeights.SemiBold, Foreground = new SolidColorBrush(Color.FromRgb(0x41, 0x58, 0x7A)), VerticalAlignment = VerticalAlignment.Center });
            HostMonitorInterfaces.Children.Add(new Border
            {
                Background = new SolidColorBrush(Color.FromRgb(0xF8, 0xFB, 0xFF)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(0xE1, 0xEA, 0xF6)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(12.5),
                Height = 25,
                Padding = new Thickness(10, 0, 10, 0),
                Margin = new Thickness(0, 0, 8, 4),
                VerticalAlignment = VerticalAlignment.Center,
                Child = panel
            });
        }
    }

    private static System.Collections.Generic.List<string>? displayInterfaceLabels;

    /// <summary>ComboBox.Text 在只选 Item 时可能为空；统一从 SelectedItem 取显示器名称。</summary>
    private string GroupMonitorLabel() => GroupMonitorChoice?.SelectedItem is DesktopToolbox.Windows.DeskSwitch.DisplayMonitorInfo monitor
        ? monitor.Name
        : GroupMonitorChoice?.Text ?? "";

    private string PillDeviceName(string name)
    {
        var trimmed = (name ?? string.Empty).Trim();
        if (trimmed.Equals("MAC", StringComparison.OrdinalIgnoreCase) || trimmed.Equals("MACOS", StringComparison.OrdinalIgnoreCase)) return "Mac";
        return DeviceLabelConverter.Normalize(DisplayDeviceName(trimmed));
    }

    private void HostCardMore_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: TrustedDeviceIdentity device } element || !HostDevices.Items.Contains(device)) return;
        HostDevices.SelectedItem = device;
        var menu = new ContextMenu();
        void Add(string header, RoutedEventHandler handler)
        {
            var item = new MenuItem { Header = header };
            item.Click += handler;
            menu.Items.Add(item);
        }
        Add("重命名这台设备…", (_, _) => RenameSelected_Click(this, new RoutedEventArgs()));
        Add("打开互联小窗", (_, _) => OpenHostMini_Click(this, new RoutedEventArgs()));
        Add("发送文件", (_, _) => HostSend_Click(this, new RoutedEventArgs()));
        Add("归还主控", (_, _) => ReturnHost_Click(this, new RoutedEventArgs()));
        menu.PlacementTarget = element;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    private void RefreshSelectedTargetLabels()
    {
        if (HostPreviewTarget is null || HostFilesTarget is null || HostDevices is null) return;
        var label = HostDevices.SelectedItem is TrustedDeviceIdentity device ? PillDeviceName(device.Name) : "未选择";
        HostPreviewTarget.Text = HostFilesTarget.Text = "当前设备 · " + label;
    }

    private void HostMore_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { ContextMenu: { } menu } button) { menu.PlacementTarget = button; menu.IsOpen = true; }
    }

    private void HostCardSwitch_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: TrustedDeviceIdentity device } || !HostDevices.Items.Contains(device)) return;
        HostDevices.SelectedItem = device;
        if (!HostSwitchButton.IsEnabled) { Feedback.Text = "该设备尚未连接，无法切换键鼠。"; return; }
        SwitchHost_Click(sender, e);
    }

    private void HostCardView_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: TrustedDeviceIdentity device } || !HostDevices.Items.Contains(device)) return;
        HostDevices.SelectedItem = device;
        NavigateSettings_Click(sender, e);
    }
}
public sealed record DeviceMetricSet(string Display, string Keyboard, string Preview, string Clipboard);

public sealed class DeviceMetricConverter : IMultiValueConverter
{
    internal static IReadOnlyDictionary<string, DeviceMetricSet> Current { get; set; } = new Dictionary<string, DeviceMetricSet>();

    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        if (values.Length == 0 || values[0] is not string name || parameter is not string field) return "—";
        if (!Current.TryGetValue(name, out var metric)) return "—";
        return field switch
        {
            "display" => metric.Display,
            "keyboard" => metric.Keyboard,
            "preview" => metric.Preview,
            "clipboard" => metric.Clipboard,
            _ => "—"
        };
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

public sealed class DeviceActiveConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        if (values.Length < 2 || values[0] is not string name || values[1] is not DeskLinkState state) return Visibility.Collapsed;
        return string.Equals(state.ActiveComputer, name, StringComparison.Ordinal) ? Visibility.Visible : Visibility.Collapsed;
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) => throw new NotSupportedException();
}
