using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using DesktopToolbox.Mac.Services;

namespace DesktopToolbox.Mac.Views;

/// <summary>
/// Shared helper methods the existing candidate window logic (discovery panel, dialog
/// wiring, preview choices) still uses. The page markup itself lives in
/// MacPrototypeLayout.cs / MacPrototypePages.cs / MacPrototypeFiles.cs.
/// </summary>
public sealed partial class MacMultiDeviceWindow
{
    private static WrapPanel WrapActions(params Control[] controls)
    {
        var panel = new WrapPanel { Orientation = Orientation.Horizontal };
        foreach (var control in controls)
        {
            control.Margin = new Thickness(0, 0, 8, 8);
            // Action rows share one button size so mixed primary/secondary buttons line up.
            if (control is Button button)
            {
                if (double.IsNaN(button.MinWidth) || button.MinWidth < 96) button.MinWidth = 96;
                button.Height = 34;
                button.Padding = new Thickness(16, 6);
                button.VerticalAlignment = VerticalAlignment.Center;
            }
            panel.Children.Add(control);
        }
        return panel;
    }

    private async Task SetScreenChoiceAsync(bool sharing, bool enabled)
    {
        var current = collaboration;
        if (current is null || closing)
        {
            previewChoice.IsChecked = false; shareScreenChoice.IsChecked = false;
            if (!closing) feedback.Text = "请先开始连接。";
            return;
        }
        // Do not disable the window while an OS permission prompt is pending:
        // the user must be able to turn sharing off immediately.
        var version = sharing ? ++shareChoiceVersion : ++viewChoiceVersion;
        bool Current() => !closing && ReferenceEquals(current, collaboration) &&
            version == (sharing ? shareChoiceVersion : viewChoiceVersion);
        try
        {
            if (sharing) await current.SetShareScreenEnabledAsync(enabled);
            else await current.SetViewPreviewEnabledAsync(enabled);
        }
        catch (OperationCanceledException) when (!Current()) { }
        catch (Exception error) { if (Current()) feedback.Text = "操作未完成：" + error.Message; }
        finally
        {
            if (Current())
            {
                previewChoice.IsChecked = current.Snapshot.Settings.PreviewEnabled;
                shareScreenChoice.IsChecked = current.Snapshot.Settings.ShareScreenEnabled;
            }
        }
    }

    private async Task SetClipboardChoiceAsync(bool enabled)
    {
        var current = collaboration;
        if (current is null || closing)
        {
            clipboardChoice.IsChecked = false;
            if (!closing) feedback.Text = "请先开始连接。";
            return;
        }
        try
        {
            await current.SetClipboardEnabledAsync(enabled);
        }
        catch (Exception error)
        {
            feedback.Text = "操作未完成：" + error.Message;
            clipboardChoice.IsChecked = current.Snapshot.Settings.ClipboardEnabled;
        }
    }

    private async Task RefreshPreviewAsync()
    {
        var current = collaboration ?? throw new InvalidOperationException("请先开始连接。");
        if (!current.Snapshot.Settings.PreviewEnabled) throw new InvalidOperationException("请先开启查看对方画面。");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await current.RefreshOnceAsync(timeout.Token);
        feedback.Text = "已刷新画面状态；画面更新取决于对方共享设置。";
    }

    private async Task StartPreviewControlAsync()
    {
        await OpenPreviewAsync();
        var window = detachedPreview ?? throw new InvalidOperationException("预览窗口未打开。");
        await window.StartControlFromUserAsync();
    }

}
