using System.Windows;
using System.Windows.Controls;
using System.Diagnostics;
using DesktopToolbox.DeskLink;
using DesktopToolbox.DeskLink.Collaboration;

namespace NianLink.MultiDevice;

public partial class MainWindow
{
    private Task? transferTask;
    private CancellationTokenSource? transferCancellation;
    private long transferGeneration;
    private long lastAutomaticReceiveAttempt;

    private void BeginHostTransfer(MultiPeerRuntime current, string device, string[] paths)
    {
        BeginTransfer(HostFilesStatus, async (token, _) =>
        {
            await current.QueueFilesAsync(device, paths, token);
            return "文件已加入 " + DisplayDeviceName(device) + " 的待收列表。";
        });
        ShowSettingsPage("HostFilesCard");
    }

    private void BeginPeerTransfer(CollaborationClient data, string[] paths)
    {
        BeginTransfer(PeerFilesStatus, async (token, progress) =>
        {
            var receipt = await data.SendFilesAsync(paths, progress, token);
            return $"已发送 {receipt.SavedPaths.Count} 个项目到主控。";
        });
        ShowSettingsPage("PeerFilesCard");
    }

    private void BeginPeerReceive(CollaborationClient data, string directory) =>
        BeginTransfer(PeerFilesStatus, async (token, progress) =>
        {
            var receipts = await data.ReceivePendingAsync(directory, progress, token);
            lastAutomaticReceiveAttempt = 0;
            return receipts.Count == 0 ? "暂无待收文件。" : $"已接收 {receipts.Count} 项，保存在 {directory}。";
        });

    private void BeginPeerDownload(CollaborationClient data, SharedItem item, string directory) =>
        BeginTransfer(PeerFilesStatus, async (token, progress) =>
        {
            var receipt = await data.DownloadSharedAsync(item.RootId, item.RelativePath, directory, progress, token);
            return $"已保存 {receipt.SavedPaths.Count} 个项目到 {directory}。";
        });

    private void BeginTransfer(TextBlock status, Func<CancellationToken, IProgress<TransferProgress>, Task<string>> action)
    {
        if (transferTask is { IsCompleted: false }) throw new InvalidOperationException("已有文件正在传输，请先等待或取消。");
        PeerTransferProgress.Value = 0;
        PeerTransferProgress.Visibility = Visibility.Visible;
        transferSpeedBytes = -1;
        transferSpeedAt = Stopwatch.GetTimestamp();
        var cancellation = new CancellationTokenSource();
        transferCancellation = cancellation;
        var generation = ++transferGeneration;
        var progress = new Progress<TransferProgress>(value =>
        {
            if (generation == transferGeneration && ReferenceEquals(transferCancellation, cancellation)) UpdateTransferProgress(status, value);
        });
        status.Text = "正在准备文件…";
        transferTask = RunTransferAsync(status, action, cancellation, progress);
    }

    private async Task RunTransferAsync(TextBlock status, Func<CancellationToken, IProgress<TransferProgress>, Task<string>> action,
        CancellationTokenSource cancellation, IProgress<TransferProgress> progress)
    {
        try { status.Text = await action(cancellation.Token, progress); }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { status.Text = "传输已取消，原文件保留。"; }
        catch (Exception error) { status.Text = "传输未完成：" + UserErrorMessage.For(error); ShowFailure(error, "传输"); }
        finally
        {
            if (ReferenceEquals(transferCancellation, cancellation)) transferCancellation = null;
            cancellation.Dispose();
            PeerTransferProgress.Visibility = Visibility.Collapsed;
            PeerTransferProgress.Value = 0;
            transferSpeedBytes = -1;
        }
    }

    private double transferSpeedBytes = -1;
    private long transferSpeedAt;

    private void UpdateTransferProgress(TextBlock status, TransferProgress value)
    {
        var percent = value.TotalBytes > 0 ? Math.Clamp(value.BytesTransferred * 100.0 / value.TotalBytes, 0, 100) : 0;
        PeerTransferProgress.Value = percent;
        var now = Stopwatch.GetTimestamp();
        if (transferSpeedBytes < 0) { transferSpeedBytes = 0; transferSpeedAt = now; }
        var elapsed = Stopwatch.GetElapsedTime(transferSpeedAt, now).TotalSeconds;
        if (elapsed >= 0.5)
        {
            var instant = value.BytesTransferred / Math.Max(elapsed, 0.001);
            transferSpeedBytes = transferSpeedBytes <= 0 ? instant : transferSpeedBytes * 0.6 + instant * 0.4;
            transferSpeedAt = now;
        }
        var speedText = transferSpeedBytes > 0 ? " · " + HumanBytes((long)transferSpeedBytes) + "/s" : "";
        var eta = transferSpeedBytes > 0 && value.TotalBytes > value.BytesTransferred
            ? " · 剩余 " + FormatEta((value.TotalBytes - value.BytesTransferred) / transferSpeedBytes)
            : "";
        status.Text = $"{value.Name} · {percent:0}%{speedText}{eta}";
    }

    private static string HumanBytes(long bytes) => bytes switch
    {
        >= 1L << 30 => (bytes / (double)(1L << 30)).ToString("0.0") + " GB",
        >= 1L << 20 => (bytes / (double)(1L << 20)).ToString("0.0") + " MB",
        >= 1L << 10 => (bytes / (double)(1L << 10)).ToString("0") + " KB",
        _ => bytes + " B"
    };

    private static string FormatEta(double seconds) => seconds < 60
        ? Math.Max(1, (int)Math.Ceiling(seconds)) + " 秒"
        : (int)(seconds / 60) + " 分 " + (int)(seconds % 60) + " 秒";

    private async void CancelTransfer_Click(object sender, RoutedEventArgs e) => await CancelTransferAsync();

    private void MaybeReceivePending(CollaborationClient data, CollaborationStatus status)
    {
        if (status.PendingTransfers.Count == 0 || transferTask is { IsCompleted: false }) return;
        if (peerReceiveDirectory is null || !Directory.Exists(peerReceiveDirectory))
        { PeerFilesStatus.Text = "主控有待收文件，请先选择可用的收件文件夹。"; return; }
        if (lastAutomaticReceiveAttempt != 0 && Stopwatch.GetElapsedTime(lastAutomaticReceiveAttempt) < TimeSpan.FromSeconds(30)) return;
        lastAutomaticReceiveAttempt = Stopwatch.GetTimestamp();
        BeginPeerReceive(data, peerReceiveDirectory);
    }
    private async Task CancelTransferAsync()
    {
        var cancellation = transferCancellation;
        if (cancellation is null) return;
        cancellation.Cancel();
        if (transferTask is { } task) await task;
    }
}
