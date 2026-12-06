using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using DesktopToolbox.DeskLink;
using DesktopToolbox.DeskLink.Collaboration;

namespace NianLink.MultiDevice;

/// <summary>主控「文件」页的共享文件夹浏览器：浏览本机共享目录（真实数据），支持面包屑/预览/打开。</summary>
public partial class MainWindow
{
    internal sealed class HostFileEntry
    {
        public string Name { get; init; } = "";
        public string Meta { get; init; } = "";
        public string Kind { get; init; } = "Doc";
        public Geometry? Icon { get; init; }
        public Brush? ThumbBrush { get; init; }
        public string? RootId { get; init; }
        public string Relative { get; init; } = "";
        public bool IsDirectory { get; init; }
        public bool IsShareRoot { get; init; }
        public long Length { get; init; }
    }

    private string? hostBrowseRootId;
    private string hostBrowseRelative = "";
    private string? hostBrowseDevice;
    private bool hostBrowseBusy;
    private long hostBrowseGeneration;
    private int hostBrowseColumns = 4;
    private bool hostBrowseAutoEntered;
    private readonly List<(string? Root, string Relative)> hostBrowseForward = new();
    private readonly List<(string? Root, string Relative)> hostBrowseBack = new();
    private readonly List<HostFileEntry> hostBrowseEntries = new();
    private SharedDirectory[] hostBrowseShares = [];

    private void InitializeHostFilesBrowser()
    {
        if (HostDevices is not null) HostDevices.SelectionChanged += (_, _) => { if (HostFilesCard?.IsVisible == true) _ = RefreshHostFilesPageAsync(); };
    }

    private static readonly string[] ImageExtensions = [".jpg", ".jpeg", ".png", ".gif", ".webp", ".bmp"];

    private async Task RefreshHostFilesPageAsync()
    {
        if (HostFileGrid is null || hostBrowseBusy) return;
        hostBrowseBusy = true;
        var generation = ++hostBrowseGeneration;
        try
        {
            var current = host;
            var device = HostDevices?.SelectedItem as TrustedDeviceIdentity;
            if (current is null || device is null || !current.Devices.Any(item => item.Name == device.Name))
            {
                hostBrowseShares = [];
                ShowHostFileEntries([], "请先选择一台已配对的设备，并准备主控共享。");
                if (HostReceivePathText is not null) HostReceivePathText.Text = "未设置接收文件夹";
                if (HostSharePathText is not null) HostSharePathText.Text = "未选择共享目录";
                return;
            }
            if (hostBrowseDevice != device.Name) { hostBrowseDevice = device.Name; hostBrowseRootId = null; hostBrowseRelative = ""; hostBrowseBack.Clear(); hostBrowseForward.Clear(); hostBrowseAutoEntered = false; }
            var settings = await current.GetFileSettingsAsync(device.Name, CancellationToken.None);
            if (generation != hostBrowseGeneration) return;
            if (HostReceivePathText is not null) HostReceivePathText.Text = string.IsNullOrWhiteSpace(settings.ReceiveDirectory) ? "未设置接收文件夹" : settings.ReceiveDirectory;
            hostBrowseShares = (settings.Shares ?? []).ToArray();
            if (hostBrowseShares.Length == 0)
            {
                hostBrowseRootId = null; hostBrowseRelative = "";
                ShowHostFileEntries([], "尚未选择共享目录，或目录为空。\n点下方「添加共享目录」选择一个本机文件夹。");
                if (HostSharePathText is not null) HostSharePathText.Text = "未选择共享目录";
                UpdateHostBrowserChrome();
                return;
            }
            if (hostBrowseRootId is not null && hostBrowseShares.All(share => share.RootId != hostBrowseRootId))
            { hostBrowseRootId = null; hostBrowseRelative = ""; }
            // 首次进入时直接展示第一个共享目录的内容（原型是目录内容视图，不是共享目录列表）。
            if (hostBrowseRootId is null && !hostBrowseAutoEntered && hostBrowseShares.Length > 0)
            { hostBrowseRootId = hostBrowseShares[0].RootId; hostBrowseRelative = ""; hostBrowseAutoEntered = true; }

            List<HostFileEntry> entries;
            if (hostBrowseRootId is null)
            {
                entries = hostBrowseShares.Select(share => new HostFileEntry
                {
                    Name = share.Name, Meta = "共享目录", Kind = "Folder", Icon = IconFolder(), IsDirectory = true,
                    IsShareRoot = true, RootId = share.RootId
                }).ToList();
                if (HostSharePathText is not null) HostSharePathText.Text = hostBrowseShares[0].Path;
            }
            else
            {
                var listing = await current.ListLocalSharedAsync(device.Name, hostBrowseRootId, hostBrowseRelative, CancellationToken.None);
                if (generation != hostBrowseGeneration) return;
                entries = listing.Items.Select(ToHostFileEntry).ToList();
                var share = hostBrowseShares.FirstOrDefault(item => item.RootId == hostBrowseRootId);
                if (HostSharePathText is not null)
                    HostSharePathText.Text = share is null ? hostBrowseRelative
                        : hostBrowseRelative.Length == 0 ? share.Path : Path.Combine(share.Path, hostBrowseRelative.Replace('/', Path.DirectorySeparatorChar));
            }
            ShowHostFileEntries(entries, hostBrowseRootId is null ? "" : "这个共享目录还没有文件。");
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or UnauthorizedAccessException or System.Net.Sockets.SocketException or OperationCanceledException)
        {
            if (generation != hostBrowseGeneration) return;
            ShowHostFileEntries([], "共享目录暂时不可用：" + UserErrorMessage.For(error));
        }
        finally
        {
            hostBrowseBusy = false;
            UpdateHostBrowserChrome();
        }
    }

    private Geometry IconFolder() => (Geometry)FindResource("IconFolderRound");
    private Geometry IconImage() => (Geometry)FindResource("IconFileImage");
    private Geometry IconDocument() => (Geometry)FindResource("IconFileDoc");

    private Brush ThumbBrushFor(int index) => (Brush)FindResource(index % 3 == 1 ? "ProtoThumbOrange" : index % 3 == 2 ? "ProtoThumbCyan" : "ProtoThumbBlue");

    private HostFileEntry ToHostFileEntry(SharedItem item) => new()
    {
        Name = item.Name,
        Meta = item.IsDirectory ? "文件夹" : FormatHostFileMeta(item),
        Kind = item.IsDirectory ? "Folder" : ImageExtensions.Contains(Path.GetExtension(item.Name).ToLowerInvariant()) ? "Thumb" : "Doc",
        Icon = item.IsDirectory ? IconFolder() : IconDocument(),
        ThumbBrush = item.IsDirectory ? null : ThumbBrushFor(hostBrowseEntries.Count),
        RootId = item.RootId, Relative = item.RelativePath, IsDirectory = item.IsDirectory, Length = item.Length
    };

    private static string FormatHostFileMeta(SharedItem item)
    {
        var extension = Path.GetExtension(item.Name).TrimStart('.').ToUpperInvariant();
        return (extension.Length == 0 ? "文件" : extension) + " · " + HumanBytes(item.Length);
    }

    private void ShowHostFileEntries(List<HostFileEntry> entries, string emptyText)
    {
        hostBrowseEntries.Clear();
        hostBrowseEntries.AddRange(entries);
        if (HostFileGrid is not null)
        {
            HostFileGrid.ItemsSource = null;
            HostFileGrid.ItemsSource = entries;
            HostFileGrid.Visibility = entries.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        }
        if (HostFileGridEmpty is not null)
        {
            HostFileGridEmpty.Visibility = entries.Count == 0 && emptyText.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            if (emptyText.Length > 0) HostFileGridEmpty.Text = emptyText;
        }
        if (HostFileBrowserSummary is not null)
            HostFileBrowserSummary.Text = $"{entries.Count} 个项目 · 选中 0 个 · 设备端可在自己的文件页浏览这些内容";
        ClearHostFilePreview();
        UpdateHostBrowserChrome();
    }

    private void ClearHostFilePreview()
    {
        if (HostFilePreviewImage is not null) { HostFilePreviewImage.Source = null; HostFilePreviewImage.Visibility = Visibility.Collapsed; }
        if (HostFilePreviewThumb is not null) HostFilePreviewThumb.Visibility = Visibility.Visible;
        if (HostFilePreviewIcon is not null) HostFilePreviewIcon.Visibility = Visibility.Collapsed;
        if (HostFilePreviewName is not null) HostFilePreviewName.Text = "未选择项目";
        if (HostFilePreviewMeta is not null) HostFilePreviewMeta.Text = "—";
        if (HostFileOpenButton is not null) HostFileOpenButton.IsEnabled = false;
        if (HostFileRevealButton is not null) HostFileRevealButton.IsEnabled = false;
    }

    private void UpdateHostBrowserChrome()
    {
        if (HostBrowserBack is not null) HostBrowserBack.IsEnabled = hostBrowseBack.Count > 0;
        if (HostBrowserForward is not null) HostBrowserForward.IsEnabled = hostBrowseForward.Count > 0;
        if (HostBrowserUp is not null) HostBrowserUp.IsEnabled = hostBrowseRootId is not null && hostBrowseRelative.Length > 0;
        if (HostBrowserPath is null) return;
        HostBrowserPath.Children.Clear();
        var share = hostBrowseShares.FirstOrDefault(item => item.RootId == hostBrowseRootId);
        AddBreadcrumb("本机", hostBrowseRootId is null);
        if (share is not null)
        {
            AddBreadcrumb("/", false);
            AddBreadcrumb(share.Name, hostBrowseRelative.Length == 0);
            if (hostBrowseRelative.Length > 0)
            {
                var parts = hostBrowseRelative.Split('/');
                for (var index = 0; index < parts.Length; index++)
                {
                    AddBreadcrumb("/", false);
                    AddBreadcrumb(parts[index], index == parts.Length - 1);
                }
            }
        }
    }

    private void AddBreadcrumb(string text, bool current)
    {
        HostBrowserPath.Children.Add(new TextBlock
        {
            Text = text, FontSize = 11.5, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 7, 0),
            Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString(current ? "#2F63C8" : "#8296AD")),
            FontWeight = current ? FontWeights.Bold : FontWeights.Normal
        });
    }

    private HostFileEntry? SelectedHostFileEntry() => HostFileGrid?.SelectedItem as HostFileEntry;

    private string? ResolveHostFilePath(HostFileEntry entry)
    {
        if (entry.RootId is null) return null;
        var share = hostBrowseShares.FirstOrDefault(item => item.RootId == entry.RootId);
        if (share is null) return null;
        var relative = (entry.IsShareRoot ? "" : entry.Relative).Replace('/', Path.DirectorySeparatorChar);
        var root = Path.GetFullPath(share.Path).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var path = Path.GetFullPath(Path.Combine(root, relative));
        return path.StartsWith(root, StringComparison.OrdinalIgnoreCase) ? path : null;
    }

    private void HostFileGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var entry = SelectedHostFileEntry();
        if (HostFileBrowserSummary is not null && hostBrowseEntries.Count > 0)
            HostFileBrowserSummary.Text = $"{hostBrowseEntries.Count} 个项目 · 选中 {(entry is null ? 0 : 1)} 个 · 设备端可在自己的文件页浏览这些内容";
        if (entry is null) { ClearHostFilePreview(); return; }
        if (HostFilePreviewName is not null) HostFilePreviewName.Text = entry.Name;
        if (HostFilePreviewMeta is not null) HostFilePreviewMeta.Text = entry.IsShareRoot ? "本机共享目录" : entry.Meta;
        if (HostFileOpenButton is not null) HostFileOpenButton.IsEnabled = true;
        if (HostFileRevealButton is not null) HostFileRevealButton.IsEnabled = true;
        if (HostFilePreviewImage is null || HostFilePreviewThumb is null || HostFilePreviewIcon is null) return;
        HostFilePreviewImage.Source = null; HostFilePreviewImage.Visibility = Visibility.Collapsed;
        HostFilePreviewThumb.Visibility = entry.Kind == "Thumb" ? Visibility.Visible : Visibility.Collapsed;
        HostFilePreviewIcon.Visibility = entry.Kind == "Thumb" ? Visibility.Collapsed : Visibility.Visible;
        if (HostFilePreviewThumb.Visibility == Visibility.Visible && HostFilePreviewThumb.Background is null)
            HostFilePreviewThumb.Background = (Brush)FindResource("ProtoThumbBlue");
        var path = ResolveHostFilePath(entry);
        if (path is null || entry.Kind != "Thumb" || !File.Exists(path)) return;
        try
        {
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.DecodePixelWidth = 480;
            bitmap.UriSource = new Uri(path, UriKind.Absolute);
            bitmap.EndInit();
            bitmap.Freeze();
            HostFilePreviewImage.Source = bitmap;
            HostFilePreviewImage.Visibility = Visibility.Visible;
            HostFilePreviewThumb.Visibility = Visibility.Collapsed;
            if (HostFilePreviewIcon is not null) HostFilePreviewIcon.Visibility = Visibility.Collapsed;
        }
        catch (Exception error) when (error is IOException or NotSupportedException or UnauthorizedAccessException or ArgumentException) { }
    }

    private void HostFileGrid_DoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        var entry = SelectedHostFileEntry();
        if (entry is null) return;
        if (entry.IsDirectory) { OpenHostFileFolder(entry); return; }
        HostFileOpen_Click(this, new RoutedEventArgs());
    }

    private void OpenHostFileFolder(HostFileEntry entry)
    {
        hostBrowseBack.Add((hostBrowseRootId, hostBrowseRelative));
        hostBrowseForward.Clear();
        if (entry.IsShareRoot) { hostBrowseRootId = entry.RootId; hostBrowseRelative = ""; }
        else { hostBrowseRootId = entry.RootId; hostBrowseRelative = entry.Relative; }
        _ = RefreshHostFilesPageAsync();
    }

    private async void HostBrowserBack_Click(object sender, RoutedEventArgs e)
    {
        if (hostBrowseBack.Count == 0) return;
        var target = hostBrowseBack[^1];
        hostBrowseBack.RemoveAt(hostBrowseBack.Count - 1);
        hostBrowseForward.Add((hostBrowseRootId, hostBrowseRelative));
        hostBrowseRootId = target.Root; hostBrowseRelative = target.Relative;
        await RefreshHostFilesPageAsync();
    }

    private async void HostBrowserForward_Click(object sender, RoutedEventArgs e)
    {
        if (hostBrowseForward.Count == 0) return;
        var target = hostBrowseForward[^1];
        hostBrowseForward.RemoveAt(hostBrowseForward.Count - 1);
        hostBrowseBack.Add((hostBrowseRootId, hostBrowseRelative));
        hostBrowseRootId = target.Root; hostBrowseRelative = target.Relative;
        await RefreshHostFilesPageAsync();
    }

    private async void HostBrowserUp_Click(object sender, RoutedEventArgs e)
    {
        if (hostBrowseRootId is null) return;
        hostBrowseBack.Add((hostBrowseRootId, hostBrowseRelative));
        hostBrowseForward.Clear();
        if (hostBrowseRelative.Length == 0) { hostBrowseRootId = null; hostBrowseRelative = ""; }
        else
        {
            var index = hostBrowseRelative.LastIndexOf('/');
            hostBrowseRelative = index < 0 ? "" : hostBrowseRelative[..index];
        }
        await RefreshHostFilesPageAsync();
    }

    private async void HostBrowserRefresh_Click(object sender, RoutedEventArgs e) => await RefreshHostFilesPageAsync();

    private async void HostBrowserAddDirectory_Click(object sender, RoutedEventArgs e) => await WorkAsync(async () =>
    {
        var current = host ?? throw new InvalidOperationException("请先准备主控共享。");
        var device = SelectedHostDevice();
        var folder = ChooseFolder();
        if (folder is null) return;
        var settings = await current.GetFileSettingsAsync(device.Name, CancellationToken.None);
        var shares = (settings.Shares ?? []).ToList();
        var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(folder));
        if (string.IsNullOrWhiteSpace(name)) name = "共享文件夹";
        if (shares.Any(item => string.Equals(Path.GetFullPath(item.Path), Path.GetFullPath(folder), StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("这个目录已经在共享列表里。");
        shares.Add(new SharedDirectory("shared" + shares.Count, name, folder));
        await current.SetSharedDirectoriesAsync(device.Name, shares, CancellationToken.None);
        hostBrowseRootId = null; hostBrowseRelative = "";
        Feedback.Text = "已添加共享目录：" + folder;
        await RefreshHostFilesPageAsync();
    });

    private async void HostBrowserRemoveDirectory_Click(object sender, RoutedEventArgs e) => await WorkAsync(async () =>
    {
        var current = host ?? throw new InvalidOperationException("请先准备主控共享。");
        var device = SelectedHostDevice();
        var settings = await current.GetFileSettingsAsync(device.Name, CancellationToken.None);
        var shares = (settings.Shares ?? []).ToList();
        if (shares.Count == 0) throw new InvalidOperationException("当前没有共享目录。");
        var target = hostBrowseRootId is null ? shares[0] : shares.FirstOrDefault(item => item.RootId == hostBrowseRootId);
        if (target is null) throw new InvalidOperationException("请选择要移除的共享目录。");
        shares.Remove(target);
        await current.SetSharedDirectoriesAsync(device.Name, shares, CancellationToken.None);
        hostBrowseRootId = null; hostBrowseRelative = "";
        Feedback.Text = "已移除共享目录：" + target.Name;
        await RefreshHostFilesPageAsync();
    });

    private void HostBrowserOpenLocation_Click(object sender, RoutedEventArgs e)
    {
        var entry = SelectedHostFileEntry();
        var path = entry is null ? null : ResolveHostFilePath(entry);
        if (path is null && hostBrowseRootId is not null)
        {
            var share = hostBrowseShares.FirstOrDefault(item => item.RootId == hostBrowseRootId);
            if (share is not null) path = Path.Combine(share.Path, hostBrowseRelative.Replace('/', Path.DirectorySeparatorChar));
        }
        if (path is null && hostBrowseShares.Length > 0) path = hostBrowseShares[0].Path;
        if (path is null) { Feedback.Text = "还没有可打开的共享目录。"; return; }
        try { Process.Start(new ProcessStartInfo("explorer.exe", "\"" + path + "\"") { UseShellExecute = true }); }
        catch (Exception error) { ShowFailure(error, "打开所在位置"); }
    }

    private void HostFileOpen_Click(object sender, RoutedEventArgs e)
    {
        var entry = SelectedHostFileEntry() ?? throw new InvalidOperationException("请先选择文件。");
        if (entry.IsDirectory) { OpenHostFileFolder(entry); return; }
        var path = ResolveHostFilePath(entry) ?? throw new InvalidOperationException("无法定位这个文件。");
        try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); }
        catch (Exception error) { ShowFailure(error, "打开文件"); }
    }

    private void HostFileReveal_Click(object sender, RoutedEventArgs e)
    {
        var entry = SelectedHostFileEntry() ?? throw new InvalidOperationException("请先选择文件。");
        var path = ResolveHostFilePath(entry) ?? throw new InvalidOperationException("无法定位这个文件。");
        try { Process.Start(new ProcessStartInfo("explorer.exe", "/select,\"" + path + "\"") { UseShellExecute = true }); }
        catch (Exception error) { ShowFailure(error, "在文件夹中显示"); }
    }

    private void HostFileGrid_Columns(int columns)
    {
        if (HostFileGrid is null) return;
        hostBrowseColumns = columns;
        HostFileGrid.ItemsPanel = (ItemsPanelTemplate)FindResource(columns == 4 ? "ProtoFilePanel4" : "ProtoFilePanel1");
        HostFileGrid.ItemTemplate = (DataTemplate)FindResource("ProtoFileTile");
    }

    private void HostBrowserGridView_Click(object sender, RoutedEventArgs e) => HostFileGrid_Columns(4);
    private void HostBrowserListView_Click(object sender, RoutedEventArgs e) => HostFileGrid_Columns(1);
}