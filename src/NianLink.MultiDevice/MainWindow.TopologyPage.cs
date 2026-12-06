using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using DesktopToolbox.DeskLink;
using NianLink.Windows;

namespace NianLink.MultiDevice;

/// <summary>主控「设备拓扑」页：用真实设备/接口数据重建画布与右侧详情。</summary>
public partial class MainWindow
{
    private string topologySelectedDevice = "";
    private string? topologySignature;
    private readonly Dictionary<string, string> displayInterfaceByDevice = new(StringComparer.OrdinalIgnoreCase);

    private void InitializeTopologyPage()
    {
        if (HostTopologyCanvas is null) return;
        HostTopologyCanvas.SizeChanged += (_, _) => { if (HostTopologyCard?.IsVisible == true || topologySignature is null) RefreshTopologyPage(); };
    }

    /// <summary>从显示器页动态生成的行里提炼「接口 · 设备」标签与设备→接口映射（同时供设备页显示器条使用）。</summary>
    private void RefreshDisplayInterfaceLabels()
    {
        displayInterfaceLabels ??= [];
        displayInterfaceLabels.Clear();
        displayInterfaceByDevice.Clear();
        if (GroupDisplayRows is null) return;
        string? pendingLabel = null;
        foreach (var child in GroupDisplayRows.Children)
        {
            if (child is TextBlock text) { pendingLabel = CompactInterfaceRowLabel(text.Text); continue; }
            if (child is not ComboBox combo || pendingLabel is null) continue;
            var value = combo.SelectedItem switch { DisplayInputChoice choice => choice.Label, _ => combo.Text };
            if (!string.IsNullOrWhiteSpace(value))
            {
                displayInterfaceLabels.Add(CompactInterfaceLabel(value) + " · " + pendingLabel);
                displayInterfaceByDevice[pendingLabel] = value;
                var device = (host?.Devices ?? []).FirstOrDefault(item =>
                    string.Equals(TopologyDeviceLabel(item.Name), pendingLabel, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(item.Name, pendingLabel, StringComparison.OrdinalIgnoreCase));
                if (device is not null) displayInterfaceByDevice[device.Name] = value;
            }
            pendingLabel = null;
        }
    }

    /// <summary>显示器页的行标题（如「本机（主控）连接的接口」）压缩成设备短名，供设备页胶囊使用。</summary>
    private static string CompactInterfaceRowLabel(string label)
    {
        var text = (label ?? "").Replace("连接的接口编号", "").Replace("连接的接口", "").Trim();
        if (text.StartsWith("本机", StringComparison.Ordinal)) return "本机";
        return text;
    }

    /// <summary>接口名压缩成胶囊短标签：去掉「（常见名称，需确认）」等长后缀，DisplayPort 简写 DP。</summary>
    private static string CompactInterfaceLabel(string label)
    {
        var text = (label ?? "").Trim();
        foreach (var suffix in new[] { "（常见名称，需确认）", "（设备报告，未确认）", "（需确认）" })
            text = text.Replace(suffix, "");
        text = text.Replace("DisplayPort", "DP");
        return text.Trim();
    }

    private string InterfaceForDevice(string name) =>
        displayInterfaceByDevice.TryGetValue(name, out var value) || displayInterfaceByDevice.TryGetValue(TopologyDeviceLabel(name), out value)
            ? value : "";

    private void RefreshTopologyPage()
    {
        if (HostTopologyCanvas is null) return;
        RefreshDisplayInterfaceLabels();
        var width = HostTopologyCanvas.ActualWidth;
        if (double.IsNaN(width) || width < 200) return;

        var connected = HostKeyboardSnapshot?.ConnectedComputers ?? [];
        var devices = (host?.Devices ?? []).Where(item => connected.Contains(item.Name, StringComparer.Ordinal)).Select(item => item.Name).ToList();
        if (devices.Count == 0) devices = (host?.Devices ?? []).Take(2).Select(item => item.Name).ToList();
        var monitor = GroupMonitorLabel();
        var labels = displayInterfaceLabels ?? [];
        var signature = string.Join("|", devices) + "#" + monitor + "#" + string.Join("|", labels) + "#" + (HostKeyboardSnapshot?.ActiveComputer ?? "");
        if (signature == topologySignature && HostTopologyCanvas.Children.Count > 0) return;
        topologySignature = signature;

        HostTopologyCanvas.Children.Clear();
        var mainWidth = 180.0;
        var nodeWidth = Math.Min(172.0, Math.Max(120.0, (width - 24 - 12 * (devices.Count - 1)) / Math.Max(1, devices.Count)));
        var mainLeft = (width - mainWidth) / 2;
        var mainTop = 140.0;
        var nodeTop = 16.0;
        var nodeHeight = 62.0;

        for (var index = 0; index < devices.Count; index++)
        {
            var name = devices[index];
            var left = devices.Count == 1 ? (width - nodeWidth) / 2 : 12 + index * (width - 24 - nodeWidth) / Math.Max(1, devices.Count - 1);
            var lineEnd = new Point(mainLeft + mainWidth / 2, mainTop);
            var lineStart = new Point(left + nodeWidth / 2, nodeTop + nodeHeight);
            var isConnected = connected.Contains(name, StringComparer.Ordinal);
            HostTopologyCanvas.Children.Add(new Line
            {
                X1 = lineStart.X, Y1 = lineStart.Y, X2 = lineEnd.X, Y2 = lineEnd.Y,
                Stroke = new SolidColorBrush(isConnected ? Color.FromRgb(0xB5, 0xCB, 0xE8) : Color.FromRgb(0xD3, 0xDF, 0xEE)),
                StrokeThickness = 1.6, StrokeDashArray = new DoubleCollection { 4, 3 }
            });
            var label = InterfaceForDevice(name);
            if (label.Length > 0)
            {
                var pill = new Border
                {
                    Background = new SolidColorBrush(Color.FromRgb(0xEE, 0xF4, 0xFF)),
                    BorderBrush = new SolidColorBrush(Color.FromRgb(0xD3, 0xE3, 0xFB)), BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(12.5), Height = 19, Padding = new Thickness(7, 0, 7, 0),
                    Child = new TextBlock { Text = label, FontSize = 10, FontWeight = FontWeights.SemiBold, Foreground = new SolidColorBrush(Color.FromRgb(0x2F, 0x63, 0xC8)), VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.NoWrap }
                };
                Canvas.SetLeft(pill, lineStart.X + (lineEnd.X - lineStart.X) * 0.5 - 22);
                Canvas.SetTop(pill, lineStart.Y + (lineEnd.Y - lineStart.Y) * 0.35 - 9);
                HostTopologyCanvas.Children.Add(pill);
            }
            var active = string.Equals(HostKeyboardSnapshot?.ActiveComputer, name, StringComparison.Ordinal);
            var node = BuildTopologyDeviceNode(name, active ? "使用中" : isConnected ? "已连接" : "未连接");
            node.Width = nodeWidth;
            node.Cursor = Cursors.Hand;
            node.MouseLeftButtonDown += (_, _) => { topologySelectedDevice = name; RefreshTopologyDetail(); };
            Canvas.SetLeft(node, left);
            Canvas.SetTop(node, nodeTop);
            HostTopologyCanvas.Children.Add(node);
        }

        var localName = HostName?.Text?.Trim() ?? "";
        var localLabel = DeviceLabelConverter.Normalize(DisplayDeviceName(localName));
        if (localLabel.Length == 0 || localLabel.StartsWith("PC-", StringComparison.OrdinalIgnoreCase)) localLabel = "本机";
        var monitorText = monitor.Length == 0 ? "共用显示器未配置" : monitor;
        if (monitorText.Length > 14) monitorText = monitorText[..14] + "…";

        var mainNode = new Border
        {
            Style = (Style)FindResource("ProtoDeviceNodeActive"),
            Width = mainWidth,
            Child = new StackPanel
            {
                Children =
                {
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        Children =
                        {
                            DotGrid("#356FEB"),
                            new TextBlock
                            {
                                Text = localLabel + " · 主控", FontSize = 12, FontWeight = FontWeights.Bold,
                                Foreground = new SolidColorBrush(Color.FromRgb(0x2F, 0x63, 0xC8)),
                                TextWrapping = TextWrapping.NoWrap, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 126
                            }
                        }
                    },
                    new TextBlock
                    {
                        Text = monitorText + " · 控制中", FontSize = 11, Foreground = new SolidColorBrush(Color.FromRgb(0x8A, 0x9B, 0xB1)),
                        Margin = new Thickness(0, 3, 0, 0), TextWrapping = TextWrapping.NoWrap, TextTrimming = TextTrimming.CharacterEllipsis
                    }
                }
            }
        };
        Canvas.SetLeft(mainNode, mainLeft);
        Canvas.SetTop(mainNode, mainTop);
        HostTopologyCanvas.Children.Add(mainNode);

        var addNode = new Border
        {
            Style = (Style)FindResource("ProtoDeviceNode"), Width = 176,
            BorderBrush = new SolidColorBrush(Color.FromRgb(0xD5, 0xE2, 0xF1)),
            Background = new SolidColorBrush(Color.FromRgb(0xFB, 0xFD, 0xFF)),
            Child = new StackPanel
            {
                Children =
                {
                    new TextBlock { Text = "＋ 添加设备", FontSize = 12, FontWeight = FontWeights.Bold, Foreground = new SolidColorBrush(Color.FromRgb(0x5C, 0x6F, 0x87)), TextWrapping = TextWrapping.NoWrap },
                    new TextBlock
                    {
                        Text = (host?.Devices.Count ?? 0) >= 3 ? "接口已用完（3/3）" : "打开发现与配对添加电脑", FontSize = 11,
                        Foreground = new SolidColorBrush(Color.FromRgb(0x8A, 0x9B, 0xB1)), Margin = new Thickness(0, 2, 0, 0),
                        TextWrapping = TextWrapping.NoWrap, TextTrimming = TextTrimming.CharacterEllipsis
                    }
                }
            }
        };
        addNode.Cursor = Cursors.Hand;
        addNode.MouseLeftButtonDown += (_, _) => ShowSettingsPage("HostPairingCard");
        Canvas.SetLeft(addNode, (width - 176) / 2);
        Canvas.SetTop(addNode, 246);
        HostTopologyCanvas.Children.Add(addNode);

        if (topologySelectedDevice.Length == 0 || !devices.Contains(topologySelectedDevice, StringComparer.Ordinal))
            topologySelectedDevice = devices.FirstOrDefault() ?? "";
        RefreshTopologyDetail();
    }

    private Border BuildTopologyDeviceNode(string name, string badge)
    {
        var titleRow = new StackPanel { Orientation = Orientation.Horizontal };
        titleRow.Children.Add(new TextBlock
        {
            Text = TopologyDeviceLabel(name), FontSize = 12, FontWeight = FontWeights.Bold,
            Foreground = new SolidColorBrush(Color.FromRgb(0x1E, 0x2F, 0x45)),
            TextWrapping = TextWrapping.NoWrap, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 96
        });
        titleRow.Children.Add(new Border
        {
            Style = (Style)FindResource("ProtoPillSolid"), Height = 17, Padding = new Thickness(6, 0, 6, 0), Margin = new Thickness(7, 0, 0, 0),
            Child = new TextBlock
            {
                Text = badge, FontSize = 9.5, FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(Color.FromRgb(0x2F, 0x63, 0xC8)), VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.NoWrap
            }
        });
        return new Border
        {
            Style = (Style)FindResource("ProtoDeviceNode"),
            Child = new StackPanel
            {
                Children =
                {
                    titleRow,
                    new TextBlock
                    {
                        Text = "已连接 · 共用屏", FontSize = 11, Foreground = new SolidColorBrush(Color.FromRgb(0x8A, 0x9B, 0xB1)),
                        Margin = new Thickness(0, 3, 0, 0), TextWrapping = TextWrapping.NoWrap
                    }
                }
            }
        };
    }

    private static Grid DotGrid(string color)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color));
        var grid = new Grid { Width = 11, Height = 11, Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center };
        grid.Children.Add(new Ellipse { Width = 11, Height = 11, Fill = new SolidColorBrush(Color.FromArgb(0x21, brush.Color.R, brush.Color.G, brush.Color.B)) });
        grid.Children.Add(new Ellipse { Width = 6, Height = 6, Fill = brush, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center });
        return grid;
    }

    private void RefreshTopologyDetail()
    {
        if (HostTopologyDetailTitle is null) return;
        if (topologySelectedDevice.Length == 0)
        {
            HostTopologyDetailTitle.Text = "还没有设备";
            HostTopologyDetailInterface.Text = "—";
            HostTopologyDetailInterfaceMeta.Text = "完成配对后在这里查看接口";
            HostTopologyDetailStatus.Text = "未连接";
            HostTopologyDetailAutoSwitch.Text = "关";
            HostTopologyDetailLastConfirm.Text = "—";
            HostTopologyDetailScreen.Text = "—";
            if (HostTopologySwitchButton is not null) HostTopologySwitchButton.IsEnabled = false;
            return;
        }
        var connected = HostKeyboardSnapshot?.ConnectedComputers ?? [];
        var name = topologySelectedDevice;
        var isConnected = connected.Contains(name, StringComparer.Ordinal);
        var active = string.Equals(HostKeyboardSnapshot?.ActiveComputer, name, StringComparison.Ordinal);
        var label = InterfaceForDevice(name);
        HostTopologyDetailTitle.Text = "连到 " + TopologyDeviceLabel(name);
        HostTopologyDetailInterface.Text = label.Length == 0 ? "未分配接口" : label;
        HostTopologyDetailInterfaceMeta.Text = label.Length == 0 ? "在显示器页分配接口" : "共用屏接口 · 可在显示器页修改";
        HostTopologyDetailStatus.Text = active ? "使用中" : isConnected ? "已连接" : "未连接";
#if DISPLAY_LINK_CANDIDATE
        HostTopologyDetailAutoSwitch.Text = hostAnchorRuntime is not null ? "开" : "关";
        HostTopologyDetailLastConfirm.Text = "—";
        HostTopologyDetailScreen.Text = hostAnchorRuntime is null ? "—" : hostAnchorErrorDisplayed ? "需要确认" : "已核对接线";
#else
        HostTopologyDetailAutoSwitch.Text = "关";
        HostTopologyDetailLastConfirm.Text = "—";
        HostTopologyDetailScreen.Text = "—";
#endif
        if (HostTopologySwitchButton is not null) HostTopologySwitchButton.IsEnabled = isConnected;
    }

    private string TopologyDeviceLabel(string name) => DeviceLabelConverter.Normalize(DisplayDeviceName(name));

    private void HostTopologySwitch_Click(object sender, RoutedEventArgs e)
    {
        if (topologySelectedDevice.Length == 0) return;
        var device = (host?.Devices ?? []).FirstOrDefault(item => item.Name == topologySelectedDevice);
        if (device is null) { Feedback.Text = "设备已不在配对列表。"; return; }
        HostDevices.SelectedItem = device;
        if (HostSwitchButton?.IsEnabled == true) SwitchHost_Click(this, new RoutedEventArgs());
        else Feedback.Text = "该设备尚未连接，无法切换键鼠。";
    }

    private void HostTopologyAutoLayout_Click(object sender, RoutedEventArgs e) { topologySignature = null; RefreshTopologyPage(); Feedback.Text = "已按当前设备重新布局拓扑。"; }
    private void HostTopologySave_Click(object sender, RoutedEventArgs e) => Feedback.Text = "拓扑按实时设备与接口自动生成，无需单独保存。";
}
