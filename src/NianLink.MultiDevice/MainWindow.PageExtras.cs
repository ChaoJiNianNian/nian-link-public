using DesktopToolbox.Windows.DeskSwitch;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using DesktopToolbox.DeskLink;
using Microsoft.Win32;

namespace NianLink.MultiDevice;

// 页面收尾用：键鼠/设置/被控各页的动态文案同步、设置开关、拓扑入口、预览页按钮包装。
// 依赖 MainWindow.xaml 中新增的 x:Name（见 .ui-work/draft/win-ui/pages/*.xaml）。
public partial class MainWindow
{
    // ================= 设置开关（开机自启 / 关闭最小化到托盘） =================
    private const string AutoStartRunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string AutoStartValueName = "NianLinkMultiDevice";
    private bool minimizeToTrayOnClose;

    private void InitializePageExtras()
    {
        LoadUiPreferences();
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(AutoStartRunKey);
            var value = key?.GetValue(AutoStartValueName) as string;
            if (HostAutoStartToggle is not null) HostAutoStartToggle.IsChecked = !string.IsNullOrWhiteSpace(value);
            }
        catch (Exception error) when (error is UnauthorizedAccessException or IOException or System.Security.SecurityException) { }
        if (HostMinimizeToTrayToggle is not null) HostMinimizeToTrayToggle.IsChecked = minimizeToTrayOnClose;

        if (HostFilesCard is not null) HostFilesCard.IsVisibleChanged += async (_, _) => { if (HostFilesCard.IsVisible) await RefreshHostFilesPageAsync(); };
        InitializeHostFilesBrowser();
        InitializeTopologyPage();
    }

    private string UiPreferencesFile => Path.Combine(root, "settings", "ui-state.json");
    private sealed record UiPreferences(bool MinimizeToTray);

    private void LoadUiPreferences()
    {
        try
        {
            if (!File.Exists(UiPreferencesFile)) return;
            var value = JsonSerializer.Deserialize<UiPreferences>(File.ReadAllText(UiPreferencesFile));
            if (value is not null) minimizeToTrayOnClose = value.MinimizeToTray;
        }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException) { }
    }

    private bool SaveUiPreferences(bool enabled)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(UiPreferencesFile)!);
            var temporary = UiPreferencesFile + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temporary, JsonSerializer.Serialize(new UiPreferences(enabled)));
                File.Move(temporary, UiPreferencesFile, overwrite: true);
                return true;
            }
            finally { File.Delete(temporary); }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Feedback.Text = "设置保存未完成：" + UserErrorMessage.For(error);
            return false;
        }
    }

    private void HostAutoStart_Click(object sender, RoutedEventArgs e) => SetAutoStart(HostAutoStartToggle?.IsChecked == true);

    private void SetAutoStart(bool enabled)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(AutoStartRunKey, writable: true)
                ?? throw new InvalidOperationException("无法写入开机启动设置。");
            if (enabled)
            {
                var executable = Environment.ProcessPath ?? throw new InvalidOperationException("无法定位程序路径。");
                var command = '"' + executable + '"';
                if (productRole == AutomaticPackageRole.Host) command += " --product";
                key.SetValue(AutoStartValueName, command);
            }
            else key.DeleteValue(AutoStartValueName, throwOnMissingValue: false);
            Feedback.Text = enabled ? "已开启开机自动启动。" : "已关闭开机自动启动。";
        }
        catch (Exception error)
        {
            if (HostAutoStartToggle is not null) HostAutoStartToggle.IsChecked = !enabled;
            ShowFailure(error, "开机自动启动设置");
        }
    }

    private void HostMinimizeToTray_Click(object sender, RoutedEventArgs e) => SetMinimizeToTray(HostMinimizeToTrayToggle?.IsChecked == true);

    private void SetMinimizeToTray(bool enabled)
    {
        if (!SaveUiPreferences(enabled))
        {
            if (HostMinimizeToTrayToggle is not null) HostMinimizeToTrayToggle.IsChecked = minimizeToTrayOnClose;
            return;
        }
        minimizeToTrayOnClose = enabled;
        if (HostMinimizeToTrayToggle is not null && HostMinimizeToTrayToggle.IsChecked != enabled) HostMinimizeToTrayToggle.IsChecked = enabled;
        Feedback.Text = enabled ? "关闭窗口时将最小化到托盘。" : "关闭窗口时将询问退出方式。";
    }

    // ================= 设置与权限页 =================
    private void RefreshHostSettingsPage()
    {
        if (HostSettingsVersion is null) return;
        var devices = host?.Devices.Count ?? 0;
        HostSettingsVersion.Text = $"年年互联 {AppVersions.Current} · Windows 主控 · 设备已配对 {devices} 台";
    }

    private void CheckUpdate_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo("https://github.com/ChaoJiNianNian/nian-link-public/releases")
                { UseShellExecute = true });
            Feedback.Text = $"本机版本 {AppVersions.Current}，请在 GitHub 发布页查看对应设备的更新。";
        }
        catch (Exception error) { ShowFailure(error, "打开发布页"); }
    }

    private void OpenLogs_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var directory = Path.Combine(root, "settings");
            Directory.CreateDirectory(directory);
            Process.Start(new ProcessStartInfo(directory) { UseShellExecute = true });
        }
        catch (Exception error) { ShowFailure(error, "打开日志目录"); }
    }

    private void ShowDiagnostics_Click(object sender, RoutedEventArgs e)
    {
        var text = "年年互联 " + AppVersions.Current + "\n" +
                   (productRole == AutomaticPackageRole.Peer ? "Windows 被控端" : "Windows 主控") + "\n" +
                   "本机名称：" + (HostName?.Text ?? "—") + "\n" +
                   "主控状态：" + (HostStatus?.Text ?? "—") + "\n";
        new Window
        {
            Owner = this, Title = "诊断信息", Width = 620, Height = 420,
            Content = new TextBox { Text = text, IsReadOnly = true, TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(16) }
        }.ShowDialog();
    }

    // ================= 主控-键鼠页 =================
    private void RefreshKeyboardPage()
    {
        if (HostKeyboardCard is null) return;
        var state = HostKeyboardSnapshot;
        var active = state?.ActiveComputer;
        var activeLabel = active is { Length: > 0 } ? DeviceLabelConverter.Normalize(DisplayDeviceName(active)) : "等待";
        if (HostKeyboardCurrentPill is not null) HostKeyboardCurrentPill.Text = "当前控制 · " + activeLabel;
        HostKeyboardMetric.Text = state switch
        {
            { ProcessState: DeskLinkProcessState.Running, NativeControlAvailable: true } => "键鼠服务可用",
            { ProcessState: DeskLinkProcessState.Faulted } => "键鼠服务异常",
            { ProcessState: DeskLinkProcessState.Stopping } => "正在停止共享",
            { ProcessState: DeskLinkProcessState.Stopped } or null => "键鼠未连接",
            _ => "正在准备键鼠"
        };
        if (HostDevices.SelectedItem is not TrustedDeviceIdentity device)
        {
            HostPreviewMetric.Text = "未选择设备";
            HostClipboardMetric.Text = "";
            return;
        }
        HostPreviewMetric.Text = hostPreviewShares.Contains(device.Name) ? "本机允许共享画面" : "本机未开启画面共享";
        HostClipboardMetric.Text = HostClipboard.IsChecked == true ? "本机允许同步文字" : "本机未开启文字同步";
    }

    // ================= 主控-显示器页 =================
    private void RefreshDisplayStatusPills()
    {
        if (HostDisplayStatusPills is null) return;
        HostDisplayStatusPills.Children.Clear();
        var monitor = GroupMonitorLabel();
        var labels = displayInterfaceLabels ?? [];
        if (string.IsNullOrWhiteSpace(monitor))
        {
            HostDisplayStatusPills.Children.Add(StatusPill("未选择共用显示器", "#AEBBCA", "#F8FBFF", "#E1EAF6", "#41587A"));
            if (HostDisplayInterfacePills is not null) HostDisplayInterfacePills.Children.Clear();
            return;
        }
        // 第一行只放显示器本身，接口映射独占第二行，左侧对齐，避免胶囊挤成两行错位。
        HostDisplayStatusPills.Children.Add(StatusPill(monitor, "#248B70", "#EEF4FF", "#D3E3FB", "#2F63C8"));
        if (HostDisplayInterfacePills is null) return;
        HostDisplayInterfacePills.Children.Clear();
        HostDisplayInterfacePills.Visibility = labels.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        foreach (var label in labels)
            HostDisplayInterfacePills.Children.Add(StatusPill(label, "#248B70", "#F8FBFF", "#E1EAF6", "#41587A"));
    }

    private void RefreshDisplayStatusCard()
    {
        if (HostDisplayAutoSwitchValue is null) return;
#if DISPLAY_LINK_CANDIDATE
        HostDisplayAutoSwitchValue.Text = hostAnchorRuntime is not null ? "已启用" : "未启用";
        HostDisplayLastSwitchValue.Text = hostAnchorRuntime is not null
            ? (hostAnchorErrorDisplayed ? "需要确认" : "键鼠控制权变化时自动切换")
            : "—";
#else
        HostDisplayAutoSwitchValue.Text = "未启用";
        HostDisplayLastSwitchValue.Text = "—";
#endif
    }

    private void EditDisplayInterfaces_Click(object sender, RoutedEventArgs e)
    {
        if (HostDisplayLegacyConfigPanel is null) return;
        // 原型默认不展示配置控件；「编辑接口」展开/收起真实配置区（检测/选择接口都在这里）。
        var show = HostDisplayLegacyConfigPanel.Visibility != Visibility.Visible;
        HostDisplayLegacyConfigPanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (show && GroupMonitorChoice is not null) GroupMonitorChoice.Focus();
        Feedback.Text = show ? "已展开接口配置：检测并选择共用显示器和各电脑接口。" : "接口配置已收起。";
    }

    // ================= 主控-画面：停止/保存截图 =================
    private async void StopHostPreview_Click(object sender, RoutedEventArgs e) => await WorkAsync(StopHostPreviewAsync);

    private void SaveHostPreview_Click(object sender, RoutedEventArgs e)
    {
        if (HostPreviewImage?.Source is not BitmapSource bitmap) { Feedback.Text = "当前没有可保存的画面。"; return; }
        try
        {
            var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "年年互联截图");
            Directory.CreateDirectory(folder);
            var file = Path.Combine(folder, "预览-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + ".png");
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var stream = File.Create(file);
            encoder.Save(stream);
            Feedback.Text = "截图已保存：" + file;
        }
        catch (Exception error) { ShowFailure(error, "保存截图"); }
    }

    /// <summary>真实状态没有可识别的共用显示器时，用「未配置接口」占位行保持原型的三行接口分配结构。</summary>
    private void RefreshDisplayPlaceholderRows()
    {
        if (HostDisplayPlaceholderRows is null) return;
        if (GroupDisplayRows is { Children.Count: > 0 } || host is null)
        {
            HostDisplayPlaceholderRows.Visibility = Visibility.Collapsed;
            return;
        }
        HostDisplayPlaceholderRows.Visibility = Visibility.Visible;
        if (HostDisplayPlaceholderRows.Children.Count > 0) return;
        var names = new List<string> { "本机（主控）" };
        foreach (var device in host.Devices.Take(2)) names.Add(DeviceLabelConverter.Normalize(DisplayDeviceName(device.Name)));
        foreach (var name in names)
        {
            HostDisplayPlaceholderRows.Children.Add(new TextBlock
            {
                Text = name + "连接的接口", FontSize = 11.3, FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(Color.FromRgb(0x6B, 0x7F, 0x98)), Margin = new Thickness(0, 9, 0, 5)
            });
            var field = new DockPanel { LastChildFill = true };
            var arrow = new System.Windows.Shapes.Path
            {
                Data = Geometry.Parse("M 0 0 L 4 4 L 8 0"), Stroke = new SolidColorBrush(Color.FromRgb(0x82, 0x95, 0xB0)),
                StrokeThickness = 1.5, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 0, 0)
            };
            DockPanel.SetDock(arrow, Dock.Right);
            field.Children.Add(arrow);
            field.Children.Add(new TextBlock { Text = "未选择接口", Style = (Style)FindResource("ProtoFieldText") });
            HostDisplayPlaceholderRows.Children.Add(new Border { Style = (Style)FindResource("ProtoFieldBox"), Child = field });
        }
    }

    // ================= 统一刷新入口（RefreshStatusAsync 末尾调用） =================
    private void RefreshPageExtras()
    {
        try
        {
            RefreshKeyboardPage();
            RefreshHostSettingsPage();
            RefreshDisplayInterfaceLabels();
            RefreshDisplayPlaceholderRows();
            RefreshDisplayStatusPills();
            RefreshDisplayStatusCard();
            RefreshHostMonitorInterfaces();
            RefreshTopologyPage();
            // 共用屏配置过的话，启动/进入页面后自动载入，避免显示成「未选择共用显示器」。
            if (host is not null && GroupMonitorChoice is not null)
            {
                var autoMonitor = GroupMonitorChoice.SelectedItem as DisplayMonitorInfo;
                if (autoMonitor is null || autoMonitor.Inputs.Length < 2 || GroupDisplayRows is not { Children.Count: > 0 })
                    _ = EnsureDisplaySetupLoadedAsync();
            }
            if (HostFilesCard?.IsVisible == true) _ = RefreshHostFilesPageAsync();
        }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException or NullReferenceException) { }
    }
}
