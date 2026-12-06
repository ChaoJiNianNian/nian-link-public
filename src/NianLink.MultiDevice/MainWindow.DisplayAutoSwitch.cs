#if DISPLAY_LINK_CANDIDATE
using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using DesktopToolbox.DeskLink;
using DesktopToolbox.DeskLink.Coordination;
using DesktopToolbox.Windows.DeskSwitch;

namespace NianLink.MultiDevice;

public partial class MainWindow
{
    private enum SharedDisplayFollow { Switched, NotConfigured, Uncertain, Failed }
    private string? lastDisplayFollowTarget;
    private int displayFollowGate;

    /// <summary>Whichever computer owns the keyboard also owns the shared monitor.</summary>
    private async Task FollowKeyboardControlAsync(DeskLinkState state)
    {
        var active = state.ActiveComputer;
        if (string.IsNullOrWhiteSpace(active) || host is null) return;
        if (string.Equals(active, lastDisplayFollowTarget, StringComparison.Ordinal)) return;
        lastDisplayFollowTarget = active;
        if (Interlocked.CompareExchange(ref displayFollowGate, 1, 0) != 0) return;
        try
        {
            var current = host;
            if (current is null) return;
            await Task.Delay(150).ConfigureAwait(false);
            var result = await TrySwitchSharedDisplayAsync(current, active, CancellationToken.None).ConfigureAwait(false);
            if (result is SharedDisplayFollow.Uncertain or SharedDisplayFollow.Failed)
                Dispatcher.InvokeAsync(() => ShowDisplayFollowFallback(active));
        }
        catch (Exception) { /* Display following is best effort; keyboard control is unaffected. */ }
        finally { Interlocked.Exchange(ref displayFollowGate, 0); }
    }

    /// <summary>切屏失败或不确定时给出重试与手动切换指引，而不是只留一行提示。</summary>
    private void ShowDisplayFollowFallback(string targetDevice)
    {
        if (displayFallbackOpen) return;
        displayFallbackOpen = true;
        try
        {
            var dialog = new Window
            {
                Owner = this,
                Title = "显示器未确认切换",
                Width = 460,
                SizeToContent = SizeToContent.Height,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                ResizeMode = ResizeMode.NoResize,
                WindowStyle = WindowStyle.ToolWindow,
                Background = Brushes.White,
                Topmost = true
            };
            var panel = new StackPanel { Margin = new Thickness(22, 18, 22, 16) };
            panel.Children.Add(new TextBlock
            {
                Text = "显示器可能没有切到 " + DisplayDeviceName(targetDevice),
                FontSize = 17,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(Color.FromRgb(31, 45, 61))
            });
            panel.Children.Add(new TextBlock
            {
                Text = "键鼠已经切换，切屏命令已发送但显示器未回报确认。可以先点“重试切换”；如果仍然无效，请按显示器上的输入源按键手动切换。",
                FontSize = 12.5,
                Foreground = new SolidColorBrush(Color.FromRgb(101, 118, 139)),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 8, 0, 14)
            });
            var steps = new TextBlock
            {
                Text = "手动切换步骤：\n1. 按显示器实体按键打开输入源菜单\n2. 选择与目标电脑连接的接口（如 HDMI 2 / DisplayPort 1）\n3. 若仍无画面，检查线缆是否插在所选接口上",
                FontSize = 12,
                Foreground = new SolidColorBrush(Color.FromRgb(74, 101, 133)),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 14),
                Visibility = Visibility.Collapsed
            };
            panel.Children.Add(steps);
            var row = new WrapPanel();
            Button Make(string text, bool primary, Action action)
            {
                var button = new Button
                {
                    Content = text,
                    MinWidth = 108,
                    Height = 34,
                    Margin = new Thickness(0, 0, 8, 8),
                    Padding = new Thickness(14, 6, 14, 6),
                    Background = new SolidColorBrush(primary ? Color.FromRgb(57, 117, 231) : Color.FromRgb(243, 248, 255)),
                    Foreground = new SolidColorBrush(primary ? Colors.White : Color.FromRgb(45, 99, 188)),
                    BorderBrush = new SolidColorBrush(Color.FromRgb(209, 226, 248)),
                    BorderThickness = new Thickness(1),
                    Cursor = System.Windows.Input.Cursors.Hand
                };
                button.Click += (_, _) => action();
                return button;
            }
            row.Children.Add(Make("重试切换", true, () =>
            {
                dialog.Close();
                lastDisplayFollowTarget = null;
                if (HostKeyboardSnapshot is { } snapshot) _ = FollowKeyboardControlAsync(snapshot);
            }));
            row.Children.Add(Make("手动切换说明", false, () => steps.Visibility = steps.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible));
            row.Children.Add(Make("知道了", false, () => dialog.Close()));
            panel.Children.Add(row);
            dialog.Content = panel;
            dialog.ShowDialog();
        }
        finally { displayFallbackOpen = false; }
    }

    private bool displayFallbackOpen;

    private async Task<SharedDisplayFollow> TrySwitchSharedDisplayAsync(MultiPeerRuntime current, string targetDevice, CancellationToken ct)
    {
        MultiScreenLayout? layout;
        try { layout = await current.GetScreenTopologyAsync(ct); }
        catch (Exception) { return SharedDisplayFollow.NotConfigured; }
        if (layout is null || layout.Screens.Count == 0) return SharedDisplayFollow.NotConfigured;
        MultiScreenDefinition? chosen = null;
        MultiScreenAttachment? target = null;
        foreach (var screen in layout.Screens)
        {
            if (screen.IsBuiltIn || screen.Attachments.Count < 2) continue;
            var attachment = screen.Attachments.FirstOrDefault(item => string.Equals(item.DeviceName, targetDevice, StringComparison.Ordinal));
            if (attachment?.Input is not uint input || input is 0 or > 255) continue;
            var hostAttachment = screen.Attachments.FirstOrDefault(item => string.Equals(item.DeviceName, layout.HostName, StringComparison.Ordinal));
            if (hostAttachment?.LocalMonitorId is not { Length: > 0 }) continue;
            if (chosen is null || (!chosen.AutoSwitchEnabled && screen.AutoSwitchEnabled)) { chosen = screen; target = attachment; }
        }
        if (chosen is null || target?.Input is not uint targetInput) return SharedDisplayFollow.NotConfigured;
        var monitorId = chosen.Attachments.First(item => string.Equals(item.DeviceName, layout.HostName, StringComparison.Ordinal)).LocalMonitorId!;
        try
        {
            var note = await Task.Run(() => SwitchInputAndConfirm(monitorId, targetInput, ct), ct);
            return note is null ? SharedDisplayFollow.Switched : SharedDisplayFollow.Uncertain;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception) { return SharedDisplayFollow.Failed; }
    }

    // The monitor usually stops answering DDC reads as soon as its input leaves this link, so a
    // read mismatch is not proof of failure. Treat an accepted write as success, retry once, and
    // only report uncertainty when the best-effort readback still disagrees.
    private static string? SwitchInputAndConfirm(string monitorId, uint input, CancellationToken ct)
    {
        var control = new NativeMonitorControl();
        control.SetInput(monitorId, input);
        ct.ThrowIfCancellationRequested();
        Thread.Sleep(1200);
        for (var attempt = 0; attempt < 2; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var monitor = control.Enumerate().FirstOrDefault(item => string.Equals(item.Id, monitorId, StringComparison.OrdinalIgnoreCase));
                if (monitor?.CurrentInput == input) return null;
            }
            catch (Exception) { return null; }
            control.SetInput(monitorId, input);
            Thread.Sleep(1200);
        }
        return "stale";
    }
}
#endif
