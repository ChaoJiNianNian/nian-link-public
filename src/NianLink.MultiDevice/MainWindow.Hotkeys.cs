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
    }

    private void EditReturnHotkey_Click(object sender, RoutedEventArgs e) => EditHotkey_Click();

    private void EditHotkey_Click()
    {
        var dialog = new HotkeyCaptureWindow(this) { Owner = this };
        if (dialog.ShowDialog() != true || dialog.Combination is not { Length: > 0 } combination) return;
        var settings = DeskLinkHotkeys.Current with { ReturnCombination = combination };
        DeskLinkHotkeys.Save(hotkeySettingsPath, settings);
        RefreshHotkeyHint();
        if (host is null) { Feedback.Text = "快捷键已保存，启动共享后生效。"; return; }
        Feedback.Text = "快捷键已保存，正在重启共享以生效…";
        _ = RestartHostForHotkeyAsync();
    }

    private async System.Threading.Tasks.Task RestartHostForHotkeyAsync()
    {
        try
        {
            await WorkAsync(async () =>
            {
                await StopHostCoreAsync();
                await StartHostCoreAsync();
            });
            Feedback.Text = "快捷键已生效：" + DeskLinkHotkeys.Current.ReturnLabel + "（切回主控）";
        }
        catch (Exception error)
        {
            Feedback.Text = "快捷键已保存，但重启共享失败，请手动停止后再启动共享：" + error.Message;
        }
    }

    private sealed class HotkeyCaptureWindow : Window
    {
        private readonly TextBlock hint;
        internal string? Combination { get; private set; }

        internal HotkeyCaptureWindow(Window owner)
        {
            Owner = owner;
            Title = "设置切换快捷键";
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
                Text = "设置切换快捷键",
                FontSize = 18,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(Color.FromRgb(31, 45, 61))
            });
            panel.Children.Add(new TextBlock
            {
                Text = "键鼠在其他电脑上时，按这个组合键切回主控。",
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
            Combination = string.Join("+", modifiers) + "+" + token;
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
