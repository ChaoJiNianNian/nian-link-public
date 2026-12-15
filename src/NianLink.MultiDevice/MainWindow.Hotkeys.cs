using System;
using System.Collections.Generic;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using DesktopToolbox.DeskLink;

namespace NianLink.MultiDevice;

public partial class MainWindow
{
    private string hotkeySettingsPath = "";

    private void InitializeHotkeyUi()
    {
        try
        {
            hotkeySettingsPath = Path.Combine(root, "settings", "hotkeys.json");
            DeskLinkHotkeys.Load(hotkeySettingsPath);
            RefreshHotkeyHint();
        }
        catch (Exception) { /* Settings UI must never block startup. */ }
    }

    private void RefreshHotkeyHint()
    {
        if (FindName("HostReturnHotkeyHint") is TextBlock hint)
            hint.Text = DeskLinkHotkeys.Current.ReturnLabel;
        if (FindName("ActiveReturnHotkey") is TextBlock active)
            active.Text = DeskLinkHotkeys.Current.ReturnLabel;
        if (FindName("HostSwitchHotkeyHint") is TextBlock target)
            target.Text = DeskLinkHotkeys.Current.SwitchLabel;
    }

    private void EditReturnHotkey_Click(object sender, RoutedEventArgs e) => EditHotkey(true);
    private void EditSwitchHotkey_Click(object sender, RoutedEventArgs e) => EditHotkey(false);

    private async void EditHotkey(bool returnToHost)
    {
        if (busy) return;
        var dialog = new HotkeyCaptureWindow(this, returnToHost);
        if (dialog.ShowDialog() != true || dialog.Combination is not { Length: > 0 } combination) return;
        var settings = returnToHost ? DeskLinkHotkeys.Current with { ReturnCombination = combination }
            : DeskLinkHotkeys.Current with { SwitchCombination = combination };
        if (settings == DeskLinkHotkeys.Current) return;
        await WorkAsync(async () =>
        {
            var running = host is not null && host.Devices.Count > 0;
            if (running && MessageBox.Show(this, "修改快捷键需要重启共享，正在传输的文件和预览会中断。继续吗？",
                dialog.Title, MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK) return;
            var previous = DeskLinkHotkeys.Current;
            DeskLinkHotkeys.Save(hotkeySettingsPath, settings);
            if (running)
            {
                try { await StopHostCoreAsync(); }
                catch { DeskLinkHotkeys.Save(hotkeySettingsPath, previous); throw; }
            }
            RefreshHotkeyHint();
            if (!running) { Feedback.Text = "快捷键已保存，下次启动共享后生效。"; return; }
            await StartHostCoreAsync();
            var state = await host!.GetKeyboardStateAsync(System.Threading.CancellationToken.None);
            if (state.ProcessState != DeskLinkProcessState.Running)
                throw new InvalidOperationException("快捷键已保存，共享尚未启动，请检查连接。");
            Feedback.Text = "共享已启动，归还键为 " + settings.ReturnLabel + "，切换键为 " + settings.SwitchLabel;
        });
    }

    private sealed class HotkeyCaptureWindow : Window
    {
        private readonly TextBlock hint;
        private readonly bool returnToHost;
        internal string? Combination { get; private set; }

        internal HotkeyCaptureWindow(Window owner, bool returnToHost)
        {
            Owner = owner;
            this.returnToHost = returnToHost;
            Title = returnToHost ? "设置归还主控快捷键" : "设置切到首台被控快捷键";
            Width = 440;
            SizeToContent = SizeToContent.Height;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            ResizeMode = ResizeMode.NoResize;
            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            Background = Brushes.Transparent;
            Topmost = true;

            var shell = new Border
            {
                Background = Brushes.White,
                BorderBrush = new SolidColorBrush(Color.FromRgb(224, 232, 245)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(16),
                Padding = new Thickness(24, 20, 24, 18),
                Effect = new System.Windows.Media.Effects.DropShadowEffect
                {
                    BlurRadius = 24, ShadowDepth = 6, Opacity = 0.18,
                    Color = Color.FromRgb(31, 45, 61)
                }
            };
            var panel = new StackPanel();
            panel.Children.Add(new TextBlock
            {
                Text = Title,
                FontSize = 18,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(Color.FromRgb(31, 45, 61))
            });
            panel.Children.Add(new TextBlock
            {
                Text = returnToHost ? "键鼠在其他电脑上时，按这个组合键切回主控。"
                    : "目标是本次共享配置中的第一台被控。切到其他电脑请在设备总览中选择。",
                FontSize = 12.5,
                Foreground = new SolidColorBrush(Color.FromRgb(101, 118, 139)),
                Margin = new Thickness(0, 6, 0, 16),
                TextWrapping = TextWrapping.Wrap
            });
            hint = new TextBlock
            {
                Text = "请直接按下组合键…",
                FontSize = 16,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(Color.FromRgb(53, 111, 235)),
                HorizontalAlignment = HorizontalAlignment.Center
            };
            panel.Children.Add(new Border
            {
                Background = new SolidColorBrush(Color.FromRgb(242, 246, 253)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(214, 226, 244)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(16, 14, 16, 14),
                Child = hint
            });
            panel.Children.Add(new TextBlock
            {
                Text = "至少包含 Ctrl 或 Alt，可以再加 Shift；按 Esc 取消。",
                FontSize = 12,
                Foreground = new SolidColorBrush(Color.FromRgb(146, 161, 179)),
                Margin = new Thickness(0, 12, 0, 14),
                TextWrapping = TextWrapping.Wrap
            });
            var cancel = new Button
            {
                Content = "取消",
                Padding = new Thickness(18, 6, 18, 6),
                HorizontalAlignment = HorizontalAlignment.Right,
                Background = Brushes.Transparent,
                BorderBrush = new SolidColorBrush(Color.FromRgb(214, 226, 244)),
                Foreground = new SolidColorBrush(Color.FromRgb(101, 118, 139))
            };
            cancel.Click += (_, _) => DialogResult = false;
            panel.Children.Add(cancel);
            shell.Child = panel;
            Content = shell;
            PreviewKeyDown += CaptureKey;
            Loaded += (_, _) => Focus();
        }

        private void CaptureKey(object sender, KeyEventArgs e)
        {
            e.Handled = true;
            var key = e.Key == Key.System ? e.SystemKey : e.Key;
            if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin or Key.None) return;
            if (key == Key.Escape && Keyboard.Modifiers == ModifierKeys.None) { DialogResult = false; return; }
            var token = HotkeyToken(key);
            if (token is null) { hint.Text = "这个按键不支持，换一个试试"; return; }
            var modifiers = new List<string>();
            if ((Keyboard.Modifiers & ModifierKeys.Control) != 0) modifiers.Add("control");
            if ((Keyboard.Modifiers & ModifierKeys.Alt) != 0) modifiers.Add("alt");
            if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0) modifiers.Add("shift");
            if ((Keyboard.Modifiers & ModifierKeys.Windows) != 0) modifiers.Add("meta");
            if (!modifiers.Contains("control") && !modifiers.Contains("alt"))
            {
                hint.Text = "请同时按住 Ctrl 或 Alt，再按其他键";
                return;
            }
            var chosen = string.Join("+", modifiers) + "+" + token;
            var current = DeskLinkHotkeys.Current;
            try { DeskflowProfile.ValidateHotkeys(returnToHost ? chosen : current.ReturnCombination,
                returnToHost ? current.SwitchCombination : chosen); }
            catch (ArgumentException error) { hint.Text = error.Message.Split('(')[0].Trim(); return; }
            Combination = chosen;
            DialogResult = true;
        }

        private static string? HotkeyToken(Key key)
        {
            if (key is >= Key.A and <= Key.Z) return char.ToLowerInvariant((char)('a' + (key - Key.A))).ToString();
            if (key is >= Key.D0 and <= Key.D9) return ((char)('0' + (key - Key.D0))).ToString();
            if (key is >= Key.NumPad0 and <= Key.NumPad9) return ((char)('0' + (key - Key.NumPad0))).ToString();
            if (key is >= Key.F1 and <= Key.F12) return "F" + (key - Key.F1 + 1);
            return key switch
            {
                Key.Space => "space",
                Key.Tab => "tab",
                Key.Enter => "return",
                Key.Back => "backspace",
                Key.Insert => "insert",
                Key.Delete => "delete",
                Key.Home => "home",
                Key.End => "end",
                Key.PageUp => "pageup",
                Key.PageDown => "pagedown",
                Key.Up => "up",
                Key.Down => "down",
                Key.Left => "left",
                Key.Right => "right",
                _ => null
            };
        }
    }
}
