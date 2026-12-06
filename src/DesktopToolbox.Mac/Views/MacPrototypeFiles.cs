using Avalonia;
using Avalonia.Automation;
using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using DesktopToolbox.DeskLink.Collaboration;

namespace DesktopToolbox.Mac.Views;

public sealed partial class MacMultiDeviceWindow
{
    private sealed record DemoFile(string Name, bool IsFolder, string Meta, string? Thumb);

    private static readonly DemoFile[] DemoFiles =
    [
        new("2026-11-20", true, "文件夹 · 5 项", null),
        new("照片.jpg", false, "JPG · 157 KB", "warm"),
        new("截图-001.png", false, "PNG · 365 KB", "cool"),
        new("设计稿", true, "文件夹 · 12 项", null),
        new("封面.png", false, "PNG · 210 KB", "blue"),
        new("Win2Mac.txt", false, "文本 · 28 B", null),
        new("共享说明.md", false, "Markdown · 1.2 KB", null),
        new("备份", true, "文件夹 · 8 项", null),
    ];

    private readonly Dictionary<string, Border> fileTiles = new(StringComparer.Ordinal);
    private Grid? fileGrid;
    private string? selectedFile;
    private bool demoSharedSeeded;
    private TextBlock? filePreviewName, filePreviewMeta, receivePathText, viewerTitle, viewerMeta;
    private Border? filePreviewThumb;
    private Grid? filePreviewEmpty;
    private Button? fileSaveButton, fileOpenButton;
    private readonly List<Border> viewerThumbs = new();
    private string viewerSelection = "";

    private static string FolderIcon = "M4,10 A3,3 0 0 1 7,7 L13,7 16,10.4 26,10.4 A3,3 0 0 1 29,13.4 L29,24.4 A3,3 0 0 1 26,27.4 L7,27.4 A3,3 0 0 1 4,24.4 Z";
    private static string DocIcon = "M9,5 L20,5 26,11 26,29 A2,2 0 0 1 24,31 L9,31 A2,2 0 0 1 7,29 L7,7 A2,2 0 0 1 9,5 Z M20,5 L20,11 26,11";

    // ------------------------------------------------------------------------------- files page
    private Control BuildFilesPage()
    {
        var page = new StackPanel();
        page.Children.Add(PageHeader("文件与文字", "设备与连接 / 文件"));

        // send card
        var send = new StackPanel();
        var drop = new Grid { Height = 90 };
        drop.Children.Add(new Border { CornerRadius = new CornerRadius(10), Background = Brush("#F7FAFF"), BorderBrush = Brush("#D9E5F4"), BorderThickness = new Thickness(1) });
        drop.Children.Add(new Avalonia.Controls.Shapes.Rectangle
        {
            RadiusX = 10, RadiusY = 10, Stroke = Brush("#C9D9EE"), StrokeThickness = 1,
            StrokeDashArray = new AvaloniaList<double> { 4, 3 }, Margin = new Thickness(0.5),
        });
        var dropLabel = Txt("拖文件到这里发送给主控", 12, "#93A4B8", FontWeight.Normal, 16.8);
        dropLabel.HorizontalAlignment = HorizontalAlignment.Center;
        dropLabel.VerticalAlignment = VerticalAlignment.Center;
        drop.Children.Add(dropLabel);
        send.Children.Add(drop);
        var sendActs = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*"), Margin = new Thickness(0, 10, 0, 0) };
        var choose = ActionButton("选择文件", ChooseFilesAsync, true);
        choose.HorizontalAlignment = HorizontalAlignment.Stretch;
        choose.MaxWidth = 180;
        var pause = ActionButton("暂停传输", () => Task.CompletedTask);
        pause.HorizontalAlignment = HorizontalAlignment.Right;
        pause.MaxWidth = 180;
        pause.Margin = new Thickness(8, 0, 0, 0);
        sendActs.Children.Add(choose);
        Grid.SetColumn(pause, 1);
        sendActs.Children.Add(pause);
        send.Children.Add(sendActs);
        fileStatus.IsVisible = false;
        wireHidden(fileStatus, "连接后可选择文件和收件文件夹。");
        send.Children.Add(fileStatus);

        // receive card
        var receive = new StackPanel();
        receivePathText = Txt("下载/年年互联收件", 12, "#33475F", FontWeight.Normal, 16.8);
        receivePathText.TextTrimming = TextTrimming.CharacterEllipsis;
        var receivePath = new Border
        {
            Height = 36, Background = Brush("#F7FAFF"), BorderBrush = Brush("#D9E5F4"), BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10), Padding = new Thickness(12, 0), Child = receivePathText,
        };
        receive.Children.Add(Field("本机收件文件夹", receivePath));
        var receiveActs = HRow(12, ActionButton("选择收件文件夹", ChooseReceiveAsync));
        receiveActs.Margin = new Thickness(0, 10, 0, 0);
        receive.Children.Add(receiveActs);
        var receiveNote = Mini("收到文件后可离线使用。");
        receiveNote.Margin = new Thickness(0, 8, 0, 0);
        receive.Children.Add(receiveNote);
        fileStatus.PropertyChanged += (_, e) =>
        {
            if (e.Property != TextBlock.TextProperty || receivePathText is null) return;
            var text = fileStatus.Text ?? "";
            if (text.StartsWith("收件位置：", StringComparison.Ordinal)) receivePathText.Text = text["收件位置：".Length..];
        };

        page.Children.Add(Grid2(Card("发送文件", send), Card("接收文件", receive)));

        // shared folder card
        var shared = new StackPanel();
        var crumbBar = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,Auto,Auto,*,Auto,Auto"), Margin = new Thickness(0, 4, 0, 4) };
        var back = CrumbButton("‹", async () => { try { await SharedBackAsync(); } catch { } });
        var next = CrumbButton("›", null);
        var up = CrumbButton("↑", async () => { try { await SharedBackAsync(); } catch { } });
        var path = new Border
        {
            Height = 32, CornerRadius = new CornerRadius(9), Background = Brush("#FBFDFF"),
            BorderBrush = Brush("#E2EBF7"), BorderThickness = new Thickness(1),
            Padding = new Thickness(11, 0), Child = HRow(7,
                Txt("主控", 11.5, "#8296AD", FontWeight.Normal, 16.1),
                Txt("/", 11.5, "#8296AD", FontWeight.Normal, 16.1),
                Txt("共享", 11.5, "#8296AD", FontWeight.Normal, 16.1),
                Txt("/", 11.5, "#8296AD", FontWeight.Normal, 16.1),
                Txt("照片", 11.5, CAccent, FontWeight.Bold, 16.1)),
        };
        var refresh = CrumbButton("⟳", async () => { try { await ShowSharedAsync(); } catch { } });
        var seg = new Border { Height = 30, CornerRadius = new CornerRadius(8), BorderBrush = Brush("#E2EBF7"), BorderThickness = new Thickness(1), Child = new Grid { ColumnDefinitions = new ColumnDefinitions("30,30"), Children = { SegCell("▦", true), SegCell("☰", false) } } };
        var crumbStack = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7, VerticalAlignment = VerticalAlignment.Center, Children = { back, next, up, path, refresh, seg } };
        crumbBar.Children.Add(crumbStack);
        path.HorizontalAlignment = HorizontalAlignment.Stretch;
        Grid.SetColumn(crumbStack, 0);
        Grid.SetColumnSpan(crumbStack, 6);
        shared.Children.Add(crumbBar);

        var explorer = new Grid { ColumnDefinitions = new ColumnDefinitions("*,250"), Margin = new Thickness(0, 0, 0, 0) };
        fileGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*,*,*"), Margin = new Thickness(-4.5) };
        explorer.Children.Add(fileGrid);
        filePreviewThumb = new Border { Height = 150, CornerRadius = new CornerRadius(10), Margin = new Thickness(0, 0, 0, 9) };
        filePreviewEmpty = new Grid
        {
            Height = 150, Margin = new Thickness(0, 0, 0, 9),
        };
        filePreviewEmpty.Children.Add(new Border { CornerRadius = new CornerRadius(10), Background = Brush("#F5F9FF") });
        filePreviewEmpty.Children.Add(new Avalonia.Controls.Shapes.Rectangle
        {
            RadiusX = 10, RadiusY = 10, Stroke = Brush("#D6E4F6"), StrokeThickness = 1,
            StrokeDashArray = new AvaloniaList<double> { 4, 3 }, Margin = new Thickness(0.5),
        });
        var emptyLabel = Txt("选中图片后可预览", 11.5, "#8FA6C2", FontWeight.Normal, 16.1);
        emptyLabel.HorizontalAlignment = HorizontalAlignment.Center;
        emptyLabel.VerticalAlignment = VerticalAlignment.Center;
        filePreviewEmpty.Children.Add(emptyLabel);
        filePreviewName = Txt("未选择文件", 12, "#C3CFDD", FontWeight.Bold, 16.8);
        filePreviewMeta = Mini("单击图片预览，双击文件夹进入", 11);
        filePreviewMeta.Margin = new Thickness(0, 3, 0, 9);
        fileSaveButton = Btn("保存到本机", DownloadSharedAsync, BtnStyle.SmallPrimary);
        fileSaveButton.HorizontalAlignment = HorizontalAlignment.Stretch;
        fileOpenButton = Btn("用系统工具打开", null, BtnStyle.Small);
        fileOpenButton.HorizontalAlignment = HorizontalAlignment.Stretch;
        var previewPane = new StackPanel();
        var previewLabel = Mini("预览");
        previewLabel.Margin = new Thickness(0, 0, 0, 7);
        previewPane.Children.Add(previewLabel);
        previewPane.Children.Add(filePreviewEmpty);
        previewPane.Children.Add(filePreviewThumb);
        previewPane.Children.Add(filePreviewName);
        previewPane.Children.Add(filePreviewMeta);
        previewPane.Children.Add(fileSaveButton);
        previewPane.Children.Add(new Border { Height = 7 });
        previewPane.Children.Add(fileOpenButton);
        var previewPaneBorder = new Border
        {
            Background = Brush("#FBFDFF"), BorderBrush = Brush(CLine), BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12), Padding = new Thickness(11), Child = previewPane,
        };
        Grid.SetColumn(previewPaneBorder, 1);
        explorer.Children.Add(previewPaneBorder);
        shared.Children.Add(explorer);

        var foot = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(0, 11, 0, 0) };
        var footWrap = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(0, 10, 0, 0) };
        foot.Children.Add(new Border { Height = 1, Background = Brush(CHair), VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 0, 0, 0) });
        Grid.SetColumnSpan(foot.Children[0], 2);
        fileFootText = Mini("8 个项目 · 选中 1 个 · 双击文件夹进入，单击图片可预览");
        footWrap.Children.Add(fileFootText);
        var footActions = HRow(12,
            Btn("刷新", async () => { try { await ShowSharedAsync(); } catch { } }, BtnStyle.Small),
            Btn("全选", () => Task.CompletedTask, BtnStyle.Small),
            Btn("保存选中项目", DownloadSharedAsync, BtnStyle.SmallPrimary));
        Grid.SetColumn(footActions, 1);
        footWrap.Children.Add(footActions);
        foot.Children.Add(footWrap);
        shared.Children.Add(foot);

        var titleRight = Mini("在线浏览 · 只读", 11);
        page.Children.Add(Card("主控共享文件夹", shared, titleRight, marginBottom: 0));

        RenderFileTiles(null);
        if (sharedFiles.Items is System.Collections.Specialized.INotifyCollectionChanged items)
            items.CollectionChanged += (_, _) => RenderFileTiles(selectedFile);
        return page;
    }

    private static Button CrumbButton(string text, Func<Task>? action)
    {
        var button = new Button
        {
            Content = text, Width = 30, Height = 30, MinHeight = 0,
            CornerRadius = new CornerRadius(8), Background = Brush("#F7FAFF"),
            BorderBrush = Brush("#E2EBF7"), BorderThickness = new Thickness(1),
            Foreground = Brush("#4C6B96"),
            HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center,
            Padding = new Thickness(0), FontSize = 13, FontWeight = FontWeight.Bold, FontFamily = UiFont,
        };
        if (action is not null) button.Click += async (_, _) => await action();
        return button;
    }

    private static Border SegCell(string glyph, bool on)
    {
        var border = new Border { Background = Brush(on ? "#EAF2FF" : "#F7FAFF"), Child = Txt(glyph, 12, on ? CAccent : "#8296AD", FontWeight.Normal, 16.8) };
        border.HorizontalAlignment = HorizontalAlignment.Stretch;
        return border;
    }

    private void RenderFileTiles(string? selected)
    {
        if (fileGrid is null) return;
        fileTiles.Clear();
        fileGrid.Children.Clear();
        fileGrid.RowDefinitions.Clear();
        var entries = new List<(string Name, bool Folder, string Meta, string? Thumb, SharedItem? Item)>();
        foreach (var item in sharedFiles.Items.OfType<ListBoxItem>())
        {
            if (item.Tag is SharedItem shared)
                entries.Add((shared.Name, shared.IsDirectory, shared.IsDirectory ? "文件夹" : FormatSize(shared.Length), ImageThumb(shared.Name), shared));
        }
        if (entries.Count == 0 && demoSharedSeeded)
            entries.AddRange(DemoFiles.Select(f => (f.Name, f.IsFolder, f.Meta, f.Thumb, (SharedItem?)null)));
        var rows = Math.Max(1, (entries.Count + 3) / 4);
        for (var r = 0; r < rows; r++) fileGrid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
        for (var i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            var tile = BuildFileTile(entry.Name, entry.Folder, entry.Meta, entry.Thumb, entry.Item, selected == entry.Name);
            Grid.SetRow(tile, i / 4);
            Grid.SetColumn(tile, i % 4);
            fileGrid.Children.Add(tile);
            fileTiles[entry.Name] = tile;
        }
        if (entries.Count == 0) SelectFile(null);
        UpdateFileFoot(entries.Count);
    }

    private Border BuildFileTile(string name, bool folder, string meta, string? thumb, SharedItem? item, bool selected)
    {
        var stack = new StackPanel { VerticalAlignment = VerticalAlignment.Top };
        if (thumb is not null)
        {
            stack.Children.Add(ThumbVisual(thumb, 44, 8, new Thickness(0, 0, 0, 7)));
        }
        else
        {
            var ico = new Border
            {
                Height = 44, Margin = new Thickness(0, 0, 0, 7),
                Child = Svg(folder ? FolderIcon : DocIcon, 34, "#5B8FD6", 1.4, fill: "#EAF3FF"),
            };
            stack.Children.Add(ico);
        }
        var nameText = Txt(name, 11.5, CCardTitle, FontWeight.SemiBold, 16.1);
        nameText.TextTrimming = TextTrimming.CharacterEllipsis;
        nameText.HorizontalAlignment = HorizontalAlignment.Center;
        stack.Children.Add(nameText);
        var metaText = Txt(meta, 10.5, "#93A4B8", FontWeight.Normal, 14.7);
        metaText.Margin = new Thickness(0, 1, 0, 0);
        metaText.HorizontalAlignment = HorizontalAlignment.Center;
        stack.Children.Add(metaText);
        var tile = new Border
        {
            Height = 154,
            Margin = new Thickness(4.5),
            Padding = new Thickness(8, 9),
            CornerRadius = new CornerRadius(11),
            Background = Brush(selected ? "#EFF6FF" : "#FBFDFF"),
            BorderBrush = Brush(selected ? "#7FA9EA" : "#00000000"),
            BorderThickness = new Thickness(1),
            BoxShadow = selected ? new BoxShadows(new BoxShadow { Blur = 8, OffsetY = 2, Color = Color.FromArgb(31, 47, 99, 216) }) : default,
            Child = stack,
        };
        tooltipText(tile, name);
        tile.PointerPressed += (_, e) =>
        {
            SelectFile(name);
            if (item is not null) sharedFiles.SelectedItem = sharedFiles.Items.OfType<ListBoxItem>().FirstOrDefault(x => ReferenceEquals(x.Tag, item));
            if (e.ClickCount >= 2) OpenSelectedFile();
        };
        return tile;
    }

    private static void tooltipText(Control control, string text) => ToolTip.SetTip(control, text);

    private static string FormatSize(long length) => length switch
    {
        < 1024 => length + " B",
        < 1024 * 1024 => (length / 1024.0).ToString("0.#") + " KB",
        _ => (length / 1024.0 / 1024.0).ToString("0.#") + " MB",
    };

    private static string? ImageThumb(string name)
    {
        var extension = System.IO.Path.GetExtension(name).ToLowerInvariant();
        return extension is ".png" ? "cool" : extension is ".jpg" or ".jpeg" or ".gif" or ".webp" ? "warm" : null;
    }

    private static IBrush ThumbBrush(string kind)
    {
        var start = kind switch { "warm" => "#FFE2C4", "cool" => "#CFE9FF", _ => "#BBD7FF" };
        var middle = kind switch { "warm" => "#F3B77A", "cool" => "#86C2E8", _ => "#7FAEEF" };
        var end = kind switch { "warm" => "#D98A3E", "cool" => "#4C93C4", _ => "#4A86E8" };
        return new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(Color.Parse(start), 0),
                new GradientStop(Color.Parse(middle), 0.6),
                new GradientStop(Color.Parse(end), 1),
            },
        };
    }

    private static IBrush ThumbHighlight(byte alpha = 115)
    {
        return new LinearGradientBrush
        {
            StartPoint = new RelativePoint(1, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(Color.FromArgb(alpha, 255, 255, 255), 0),
                new GradientStop(Colors.Transparent, 0.45),
            },
        };
    }

    private static Control ThumbVisual(string kind, double height, double radius, Thickness margin)
    {
        var grid = new Grid { Height = height, Margin = margin };
        grid.Children.Add(new Border { CornerRadius = new CornerRadius(radius), Background = ThumbBrush(kind) });
        grid.Children.Add(new Border { CornerRadius = new CornerRadius(radius), Background = ThumbHighlight() });
        return grid;
    }

    private void SelectFile(string? name)
    {
        selectedFile = name;
        foreach (var (key, tile) in fileTiles)
        {
            var active = key == name;
            tile.Background = Brush(active ? "#EFF6FF" : "#FBFDFF");
            tile.BorderBrush = Brush(active ? "#7FA9EA" : "#00000000");
            tile.BoxShadow = active ? new BoxShadows(new BoxShadow { Blur = 8, OffsetY = 2, Color = Color.FromArgb(31, 47, 99, 216) }) : default;
        }
        if (name is null)
        {
            if (filePreviewThumb is not null) filePreviewThumb.IsVisible = false;
            if (filePreviewEmpty is not null) filePreviewEmpty.IsVisible = true;
            if (filePreviewName is not null) { filePreviewName.Text = "未选择文件"; filePreviewName.Foreground = Brush("#C3CFDD"); }
            if (filePreviewMeta is not null) filePreviewMeta.Text = "单击图片预览，双击文件夹进入";
            if (fileSaveButton is not null) { fileSaveButton.Opacity = 0.45; }
            if (fileOpenButton is not null) { fileOpenButton.Opacity = 0.45; }
            return;
        }
        var demo = DemoFiles.FirstOrDefault(f => f.Name == name);
        var shared = sharedFiles.Items.OfType<ListBoxItem>().Select(x => x.Tag).OfType<SharedItem>().FirstOrDefault(x => x.Name == name);
        var thumb = demo?.Thumb ?? (shared is not null ? ImageThumb(shared.Name) : null);
        var meta = demo?.Meta ?? (shared is null ? "" : shared.IsDirectory ? "文件夹" : FormatSize(shared.Length));
        if (filePreviewThumb is not null)
        {
            filePreviewThumb.IsVisible = thumb is not null;
            if (thumb is null) filePreviewThumb.Child = null;
            if (thumb is not null) filePreviewThumb.Child = ThumbVisual(thumb, 150, 10, new Thickness(0));
        }
        if (filePreviewEmpty is not null) filePreviewEmpty.IsVisible = thumb is null;
        if (filePreviewName is not null) { filePreviewName.Text = name; filePreviewName.Foreground = Brush(CCardTitle); }
        if (filePreviewMeta is not null) filePreviewMeta.Text = meta.Length > 0 ? meta + " · 主控共享" : "主控共享";
        if (fileSaveButton is not null) fileSaveButton.Opacity = 1;
        if (fileOpenButton is not null) fileOpenButton.Opacity = 1;
        UpdateFileFoot(fileTiles.Count > 0 ? fileTiles.Count : DemoFiles.Length);
    }

    private void UpdateFileFoot(int count)
    {
        if (fileFootText is null) return;
        var selected = selectedFile is null ? "选中 0 个" : "选中 1 个";
        fileFootText.Text = $"{count} 个项目 · {selected} · 双击文件夹进入，单击图片可预览";
    }

    // ------------------------------------------------------------------------------ file viewer
    private Control BuildFileViewerOverlay()
    {
        var card = new Grid { RowDefinitions = new RowDefinitions("55,*,59"), Width = 1000, Height = 640, HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Center };
        var top = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(18, 0) };
        viewerTitle = Txt("照片.jpg", 13, "#E7EEF9", FontWeight.SemiBold, 18.2);
        var tag = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(46, 90, 150, 255)),
            CornerRadius = new CornerRadius(9), Padding = new Thickness(8, 2), Height = 18,
            Child = Txt("主控共享 · 只读", 10.5, "#9CC2FF", FontWeight.SemiBold, 14.7),
            Margin = new Thickness(9, 0, 0, 0),
        };
        var titleRow = HRow(0, viewerTitle);
        titleRow.Children.Add(tag);
        titleRow.VerticalAlignment = VerticalAlignment.Center;
        top.Children.Add(titleRow);
        var tools = HRow(8,
            ViewerButton("－"), ViewerButton("100%"), ViewerButton("＋"), ViewerButton("适应窗口"),
            ViewerPrimaryButton("保存到本机", DownloadSharedAsync), ViewerButton("✕", () => { CloseFileViewer(); return Task.CompletedTask; }));
        tools.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(tools, 1);
        top.Children.Add(tools);
        var topBorder = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(10, 255, 255, 255)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(20, 255, 255, 255)),
            BorderThickness = new Thickness(0, 0, 0, 1), Child = top,
        };
        card.Children.Add(topBorder);

        var bodyArea = new Grid { RowDefinitions = new RowDefinitions("*") };
        var leftNav = ViewerNav("‹", () => CycleViewer(-1));
        var rightNav = ViewerNav("›", () => CycleViewer(1));
        var image = new Grid { Width = 620, Height = 400, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        image.Children.Add(new Border { CornerRadius = new CornerRadius(10), Background = ThumbBrush("blue") });
        image.Children.Add(new Border { CornerRadius = new CornerRadius(10), Background = ThumbHighlight(85) });
        image.Children.Add(new Border
        {
            CornerRadius = new CornerRadius(10), BorderBrush = new SolidColorBrush(Color.FromArgb(80, 0, 0, 0)),
            BorderThickness = new Thickness(1),
        });
        var center = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 14,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        center.Children.Add(leftNav);
        center.Children.Add(image);
        center.Children.Add(rightNav);
        leftNav.Margin = new Thickness(0);
        rightNav.Margin = new Thickness(0);
        viewerMeta = Txt("1920 × 1280\nJPG · 157 KB\n第 3 / 10 张", 11, "#B8C7DB", FontWeight.Normal, 18.7);
        viewerMeta.TextAlignment = TextAlignment.Right;
        viewerMeta.HorizontalAlignment = HorizontalAlignment.Right;
        viewerMeta.VerticalAlignment = VerticalAlignment.Top;
        viewerMeta.Margin = new Thickness(0, 14, 18, 0);
        var metaHost = new Grid();
        metaHost.Children.Add(center);
        metaHost.Children.Add(viewerMeta);
        bodyArea.Children.Add(metaHost);
        bodyArea.Margin = new Thickness(0);
        Grid.SetRow(bodyArea, 1);
        card.Children.Add(bodyArea);

        var foot = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(18, 0) };
        foot.Children.Add(Txt("双击文件夹进入 · 左右方向键切换图片 · Esc 关闭", 11, "#A9BACF", FontWeight.Normal, 16.1));
        var strip = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7, VerticalAlignment = VerticalAlignment.Center };
        for (var i = 0; i < 5; i++)
        {
            var thumb = new Border { Width = 56, Height = 38, CornerRadius = new CornerRadius(6), Opacity = i == 1 ? 1 : 0.55, Background = ThumbBrush("blue") };
            thumb.BorderBrush = Brush("#5B9AFB");
            thumb.BorderThickness = new Thickness(i == 1 ? 2 : 0);
            viewerThumbs.Add(thumb);
            strip.Children.Add(thumb);
        }
        Grid.SetColumn(strip, 1);
        foot.Children.Add(strip);
        var footBorder = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(10, 255, 255, 255)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(20, 255, 255, 255)),
            BorderThickness = new Thickness(0, 1, 0, 0), Child = foot,
        };
        Grid.SetRow(footBorder, 2);
        card.Children.Add(footBorder);

        var cardBorder = new Border
        {
            Background = Brush("#0F1420"), CornerRadius = new CornerRadius(16), ClipToBounds = true,
            BoxShadow = new BoxShadows(new BoxShadow { Blur = 60, OffsetY = 24, Color = Color.FromArgb(115, 15, 20, 32) }),
            Child = card,
        };
        var overlay = new Grid { Background = Brush("#E9EEF6"), IsVisible = false, Focusable = true };
        overlay.Children.Add(cardBorder);
        overlay.KeyDown += (_, e) => { if (e.Key == Key.Escape) { CloseFileViewer(); e.Handled = true; } };
        viewerOverlay = overlay;
        return overlay;
    }

    private static Button ViewerButton(string text, Func<Task>? action = null)
    {
        var button = new Button
        {
            Content = text, Height = 30, MinHeight = 0, MinWidth = 64, Padding = new Thickness(12, 0),
            CornerRadius = new CornerRadius(8), Background = new SolidColorBrush(Color.FromArgb(15, 255, 255, 255)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(36, 255, 255, 255)), BorderThickness = new Thickness(1),
            Foreground = Brush("#DCE7F7"), FontSize = 11.5, FontWeight = FontWeight.SemiBold, FontFamily = UiFont,
            HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center,
        };
        if (action is not null) button.Click += async (_, _) => await action();
        return button;
    }

    private static Button ViewerPrimaryButton(string text, Func<Task>? action = null)
    {
        var button = ViewerButton(text, action);
        button.Background = Brush("#3F7BEA");
        button.BorderBrush = Brush("#3F7BEA");
        return button;
    }

    private static Button ViewerNav(string glyph, Action action)
    {
        var button = new Button
        {
            Content = glyph, Width = 34, Height = 52, MinHeight = 0, Padding = new Thickness(0),
            CornerRadius = new CornerRadius(9), Background = new SolidColorBrush(Color.FromArgb(18, 255, 255, 255)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(31, 255, 255, 255)), BorderThickness = new Thickness(1),
            Foreground = Brush("#DCE7F7"), FontSize = 17, FontFamily = UiFont,
            HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center,
            Margin = new Thickness(14, 0),
        };
        button.Click += (_, _) => action();
        return button;
    }

    private void OpenFileViewer(string name)
    {
        if (viewerOverlay is null) return;
        viewerSelection = name;
        ApplyViewerSelection();
        viewerOverlay.IsVisible = true;
        viewerOverlay.Focus();
        UpdateViewerVisibility();
    }

    private void ApplyViewerSelection()
    {
        if (viewerTitle is null) return;
        viewerTitle.Text = viewerSelection;
        if (viewerMeta is not null)
        {
            var demo = DemoFiles.FirstOrDefault(f => f.Name == viewerSelection);
            var lines = demo is null
                ? $"1920 × 1280\n主控共享 · 只读\n第 3 / 10 张"
                : $"{DemoImageSize(viewerSelection)}\n{demo.Meta}\n第 3 / 10 张";
            viewerMeta.Text = lines;
        }
    }

    private static string DemoImageSize(string name) => name == "照片.jpg" ? "1920 × 1280" : name == "截图-001.png" ? "2560 × 1440" : "1600 × 1000";

    private void CycleViewer(int delta)
    {
        var names = DemoFiles.Where(f => !f.IsFolder).Select(f => f.Name).ToArray();
        if (names.Length == 0) return;
        var index = Array.IndexOf(names, viewerSelection);
        viewerSelection = names[((index + delta) % names.Length + names.Length) % names.Length];
        ApplyViewerSelection();
    }

    private void CloseFileViewer()
    {
        if (viewerOverlay is not null) viewerOverlay.IsVisible = false;
        UpdateViewerVisibility();
    }

    private void OpenSelectedFile()
    {
        if (selectedFile is null) return;
        var demo = DemoFiles.FirstOrDefault(f => f.Name == selectedFile);
        if (demo is { IsFolder: true }) { _ = ShowSharedAsync(); return; }
        OpenFileViewer(selectedFile);
    }

    // --------------------------------------------------------------------- capture hooks (files)
    /// <summary>Seeds the prototype's demo shared-folder items for pixel comparison captures.</summary>
    public void CaptureSeedDemoSharedFolder()
    {
        demoSharedSeeded = true;
        RenderFileTiles(selectedFile);
    }

    /// <summary>Selects a shared-folder tile exactly like a single click would.</summary>
    public void CaptureSelectSharedItem(string name) => SelectFile(name);

    /// <summary>Opens the large-image viewer overlay exactly like a double click would.</summary>
    public void CaptureOpenFileViewer(string name) => OpenFileViewer(name);

    /// <summary>Closes the large-image viewer overlay.</summary>
    public void CaptureCloseFileViewer() => CloseFileViewer();
}
