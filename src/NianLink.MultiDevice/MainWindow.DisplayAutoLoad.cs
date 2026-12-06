using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DesktopToolbox.DeskLink.Coordination;
using DesktopToolbox.Windows.DeskSwitch;
using NianLink.Windows;

namespace NianLink.MultiDevice;

public partial class MainWindow
{
    private bool displayAutoLoadRunning;
    private int displayAutoLoadTries;
    private DateTime displayAutoLoadNextTry = DateTime.MinValue;
    private object? displayAutoLoadRuntime;

    /// <summary>进入设备/显示器页或启动后自动读取显示器并载入已保存的共用屏配置。
    /// DDC 接口清单读取在刚启动时偶发失败，所以这里做有限次重试；成功后设备页会直接
    /// 显示「Y27q-30 · N 个接口」以及各电脑的接口胶囊，不需要再手动点「检测显示器」。</summary>
    private async Task EnsureDisplaySetupLoadedAsync()
    {
        if (displayAutoLoadRunning || host is null || GroupMonitorChoice is null) return;
        if (!ReferenceEquals(displayAutoLoadRuntime, host))
        {
            displayAutoLoadRuntime = host;
            displayAutoLoadTries = 0;
            displayAutoLoadNextTry = DateTime.MinValue;
        }
        var rowsReady = GroupDisplayRows is { Children.Count: > 0 };
        if (GroupMonitorChoice.SelectedItem is DisplayMonitorInfo current && current.Inputs.Length >= 2 && rowsReady) return;
        if (displayAutoLoadTries >= 15) return;
        if (DateTime.UtcNow < displayAutoLoadNextTry) return;
        displayAutoLoadRunning = true;
        var attempt = displayAutoLoadTries++;
        displayAutoLoadNextTry = DateTime.UtcNow.AddSeconds(attempt == 0 ? 1 : Math.Min(2 + attempt, 6));
        try
        {
            var runtime = host;
            displayBridge ??= new SafeDisplayBridgeProcess(Path.Combine(AppContext.BaseDirectory, "DisplayBridge.exe"));
            DisplayMonitorInfo[] monitors;
            try { monitors = await ListMonitorsWithRetryAsync(); }
            catch { return; }
            if (!ReferenceEquals(host, runtime) || GroupMonitorChoice is null) return;
            detectedDisplays = monitors;
            displayFormGeneration++;
            updatingDisplays = true;
            try { GroupMonitorChoice.ItemsSource = monitors; }
            finally { updatingDisplays = false; }
            if (monitors.Length == 0)
            {
                GroupDisplayStatus.Text = DisplayModePolicy.NoInputsMessage;
                return;
            }

            MultiScreenLayout? layout = null;
            try { layout = await runtime.GetScreenTopologyAsync(CancellationToken.None); }
            catch { /* 主控运行时尚未就绪时下一轮再试 */ }
            PrimeSharedPeersFromLayout(layout);
            var target = MatchSavedMonitor(layout, monitors)
                ?? GuessDisplayMonitor(monitors)
                ?? (monitors.Length == 1 ? monitors[0] : null);
            if (target is null) return; // 多块显示器且无法判断时，交给用户选择

            updatingDisplays = true;
            try { GroupMonitorChoice.SelectedItem = target; }
            finally { updatingDisplays = false; }

            if (target.Inputs.Length >= 2)
            {
                await RefreshDisplayRowsAsync();
                // 设备可能还没连上、保存的接口配置可能还没读回来：没渲染出接口行就继续重试，
                // 这样应用刚启动时也不会一直停在「未选择共用显示器」。
                if (GroupDisplayRows is { Children.Count: > 0 }) return;
                GroupDisplayStatus.Text = "已识别显示器，正在等待设备连接后载入接口配置…";
                return;
            }
            GroupDisplayStatus.Text = $"已识别显示器：{target.Name}；正在读取接口清单…";
        }
        finally { displayAutoLoadRunning = false; }
    }

    /// <summary>已保存的共用屏拓扑里挂着的设备，重新启动后也要标记为「共用一块显示器」，
    /// 否则显示器页只会列出部分设备，DP 等接口映射看起来像丢了。</summary>
    private void PrimeSharedPeersFromLayout(MultiScreenLayout? layout)
    {
        if (layout is null || vault is null) return;
        var attached = layout.Screens
            .Where(screen => !screen.IsBuiltIn && screen.Attachments.Count >= 2)
            .SelectMany(screen => screen.Attachments.Select(attachment => attachment.DeviceName))
            .ToHashSet(StringComparer.Ordinal);
        if (attached.Count == 0) return;
        foreach (var device in vault.GetTrustedDevices())
            if (attached.Contains(device.Name))
                displayModeSelections.Set(device.Name, device.Fingerprint, true);
    }

    /// <summary>保存的屏幕拓扑：先按显示器 ID 匹配，ID 变化时再按保存的接口编号反查。</summary>
    private static DisplayMonitorInfo? MatchSavedMonitor(MultiScreenLayout? layout, DisplayMonitorInfo[] monitors)
    {
        if (layout is null || monitors.Length == 0) return null;
        var screens = layout.Screens
            .Where(screen => !screen.IsBuiltIn && screen.Attachments.Count >= 2)
            .ToArray();
        foreach (var screen in screens)
        {
            var byId = monitors.FirstOrDefault(item => string.Equals(item.Id, screen.ScreenId, StringComparison.OrdinalIgnoreCase));
            if (byId is not null) return byId;
            var savedInputs = screen.Attachments
                .Select(attachment => attachment.Input)
                .Where(input => input is > 0 and <= 255)
                .Select(input => input!.Value)
                .ToHashSet();
            if (savedInputs.Count == 0) continue;
            var byInputs = monitors.FirstOrDefault(item => item.Inputs.Any(input => savedInputs.Contains(input.Value)));
            if (byInputs is not null) return byInputs;
        }
        return null;
    }

    /// <summary>没有可读的保存配置时，优先选唯一一块报告了多个输入接口的显示器；
    /// 笔记本内置屏通常报告 0 个接口，所以不会抢走共用屏。</summary>
    private static DisplayMonitorInfo? GuessDisplayMonitor(DisplayMonitorInfo[] monitors)
    {
        if (monitors.Length == 0) return null;
        if (monitors.Length == 1) return monitors[0];
        var switchable = monitors.Where(item => item.Inputs.Length >= 2).ToArray();
        return switchable.Length == 1 ? switchable[0] : null;
    }
}
