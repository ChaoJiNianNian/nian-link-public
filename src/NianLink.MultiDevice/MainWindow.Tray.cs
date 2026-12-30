using System;
using System.IO;
using System.Windows;
using Forms = System.Windows.Forms;

namespace NianLink.MultiDevice;

public partial class MainWindow
{
    private Forms.NotifyIcon? trayIcon;
    private System.Drawing.Icon? trayImage;
    private Forms.ContextMenuStrip? trayMenu;
    private bool exitRequested;

    private void InitializeTray()
    {
        if (trayIcon is not null) return;
        Forms.ContextMenuStrip? menu = null;
        System.Drawing.Icon? icon = null;
        Forms.NotifyIcon? notify = null;
        try
        {
            menu = new Forms.ContextMenuStrip();
            menu.Items.Add("打开年年互联", null, (_, _) => Dispatcher.BeginInvoke(ShowMainWindow));
            menu.Items.Add("打开互联小窗", null, (_, _) => Dispatcher.BeginInvoke(OpenMiniFromTray));
            menu.Items.Add("退出年年互联", null, (_, _) => Dispatcher.BeginInvoke(RequestExit));
            var executable = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(executable))
                try { icon = System.Drawing.Icon.ExtractAssociatedIcon(executable); }
                catch (Exception error) when (error is ArgumentException or IOException or System.ComponentModel.Win32Exception) { }
            icon ??= (System.Drawing.Icon)System.Drawing.SystemIcons.Application.Clone();
            notify = new Forms.NotifyIcon { Text = productRole == AutomaticPackageRole.Peer ? "年年互联 · 被控端" : "年年互联 · 主控端", Icon = icon, ContextMenuStrip = menu, Visible = true };
            notify.DoubleClick += (_, _) => Dispatcher.BeginInvoke(ShowMainWindow);
            trayMenu = menu; trayImage = icon; trayIcon = notify;
        }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception or IOException)
        {
            notify?.Dispose(); icon?.Dispose(); menu?.Dispose();
            // Without a tray, allow the normal close path rather than hiding a window the user cannot restore.
        }
    }

    internal void ShowMainWindow()
    {
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    private void DismissMainForMini()
    {
        if (trayIcon is not null) Hide();
        else WindowState = WindowState.Minimized;
    }

    private void OpenMiniFromTray()
    {
        // Keep error feedback visible if the connection is not ready.
        ShowMainWindow();
        if (ModeTabs.SelectedIndex == 1) OpenPeerMini_Click(this, new RoutedEventArgs());
        else OpenHostMini_Click(this, new RoutedEventArgs());
    }

    private void RequestExit()
    {
        if (busy) { ShowMainWindow(); Feedback.Text = "正在处理操作，请稍后退出。"; return; }
        exitRequested = true;
        Close();
    }

    private enum CloseChoice { Cancel, MinimizeToBackground, Exit }

    private CloseChoice AskCloseChoice()
    {
        var canMinimize = trayIcon is not null;
        var choice = CloseChoice.Cancel;
        var dialog = new System.Windows.Window
        {
            Owner = this,
            WindowStartupLocation = System.Windows.WindowStartupLocation.CenterOwner,
            WindowStyle = System.Windows.WindowStyle.None,
            ResizeMode = System.Windows.ResizeMode.NoResize,
            AllowsTransparency = false,
            Background = System.Windows.Media.Brushes.White,
            SizeToContent = System.Windows.SizeToContent.Height,
            Width = 420,
            ShowInTaskbar = false,
            Topmost = true
        };
        var stack = new System.Windows.Controls.StackPanel();
        stack.Children.Add(new System.Windows.Controls.TextBlock
        {
            Text = canMinimize ? "要退出年年互联吗？" : "要退出年年互联吗？",
            FontSize = 18,
            FontWeight = System.Windows.FontWeights.SemiBold,
            Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(31, 45, 61))
        });
        stack.Children.Add(new System.Windows.Controls.TextBlock
        {
            Text = canMinimize
                ? "选择「最小化到后台」后，键鼠共享、文件传输和画面预览会继续运行，可从右下角托盘图标重新打开。"
                : "退出后将停止当前共享与键鼠切换。",
            FontSize = 12.5,
            Margin = new System.Windows.Thickness(0, 8, 0, 18),
            TextWrapping = System.Windows.TextWrapping.Wrap,
            Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(101, 118, 139))
        });
        var row = new System.Windows.Controls.WrapPanel();
        System.Windows.Controls.Button MakeButton(string text, bool primary, CloseChoice result)
        {
            var button = new System.Windows.Controls.Button
            {
                Content = text,
                MinWidth = 108,
                Height = 34,
                Margin = new System.Windows.Thickness(0, 0, 8, 8),
                Padding = new System.Windows.Thickness(14, 6, 14, 6),
                Background = new System.Windows.Media.SolidColorBrush(primary
                    ? System.Windows.Media.Color.FromRgb(57, 117, 231)
                    : System.Windows.Media.Color.FromRgb(228, 239, 255)),
                Foreground = new System.Windows.Media.SolidColorBrush(primary
                    ? System.Windows.Media.Colors.White
                    : System.Windows.Media.Color.FromRgb(45, 99, 188)),
                BorderBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(209, 226, 248)),
                BorderThickness = new System.Windows.Thickness(1),
                Cursor = System.Windows.Input.Cursors.Hand
            };
            button.Click += (_, _) => { choice = result; dialog.DialogResult = true; };
            return button;
        }
        if (canMinimize) row.Children.Add(MakeButton("最小化到后台", true, CloseChoice.MinimizeToBackground));
        row.Children.Add(MakeButton("退出软件", !canMinimize, CloseChoice.Exit));
        row.Children.Add(MakeButton("取消", false, CloseChoice.Cancel));
        stack.Children.Add(row);
        dialog.Content = new System.Windows.Controls.Border
        {
            Background = System.Windows.Media.Brushes.White,
            BorderBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(224, 232, 245)),
            BorderThickness = new System.Windows.Thickness(1),
            CornerRadius = new System.Windows.CornerRadius(16),
            Padding = new System.Windows.Thickness(24, 20, 24, 16),
            Child = stack
        };
        dialog.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == System.Windows.Input.Key.Escape) { choice = CloseChoice.Cancel; dialog.DialogResult = true; e.Handled = true; }
        };
        dialog.ShowDialog();
        return choice;
    }

    private void DisposeTray()
    {
        trayIcon?.Dispose(); trayIcon = null;
        trayMenu?.Dispose(); trayMenu = null;
        trayImage?.Dispose(); trayImage = null;
    }
}
