using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using DesktopToolbox.DeskLink;
using DesktopToolbox.Mac.Services;
#if DISCOVERY_CANDIDATE
using NianLink.MacDiscoveryCandidate;
using System.Net;
#endif
#if FILELESS_PAIRING_CANDIDATE
using NianLink.MacDiscoveryCandidate;
#endif

namespace DesktopToolbox.Mac.Views;

public sealed partial class MacMultiDeviceWindow
{
    private static Control PageHeader(string title, string crumb)
    {
        var stack = new StackPanel { Margin = new Thickness(0, 0, 0, 4) };
        stack.Children.Add(Txt(title, 19, CInk, FontWeight.SemiBold, 26));
        var crumbText = Txt(crumb, 11, "#8A9BB1", FontWeight.Normal, 15);
        crumbText.Margin = new Thickness(0, 3, 0, 0);
        stack.Children.Add(crumbText);
        return stack;
    }

    /// <summary>固定左列宽度的两列布局：原型 CSS 里 grid 列会因按钮行 min-content 被撑宽（如键鼠页左卡 419）。</summary>
    private static Control Grid2WideLeft(Control left, Control right, double leftWidth = 419, double gap = 11)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions($"{leftWidth},{gap},*") };
        grid.Children.Add(left);
        Grid.SetColumn(right, 2);
        grid.Children.Add(right);
        return grid;
    }

    private static Control Grid2(Control left, Control right, double gap = 11)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions(gap % 1 == 0 ? $"*,{gap},*" : "*,*,*") };
        grid.Children.Add(left);
        Grid.SetColumn(right, 2);
        grid.Children.Add(right);
        if (gap % 1 != 0)
        {
            left.Margin = new Thickness(0, 0, gap / 2, 0);
            right.Margin = new Thickness(gap / 2, 0, 0, 0);
        }
        return grid;
    }

    private static Control RowItem(string title, string subtitle, Control right, double padding = 6, bool divider = false)
        => RowItem(title, Mini(subtitle, 11), right, padding, divider);

    private static Control RowItem(string title, TextBlock subtitle, Control right, double padding = 6, bool divider = false)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        var text = new StackPanel();
        text.Children.Add(Txt(title, 12, CInk, FontWeight.Bold, 16.8));
        text.Children.Add(subtitle);
        grid.Children.Add(text);
        right.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(right, 1);
        grid.Children.Add(right);
        var stack = new StackPanel { Margin = new Thickness(0, padding) };
        stack.Children.Add(grid);
        if (divider)
            stack.Children.Add(new Border { Height = 1, Background = Brush(CHair), Margin = new Thickness(0, padding + 2, 0, 0) });
        return stack;
    }

    private static Control Divider()
        => new Border { Height = 1, Background = Brush(CHair), Margin = new Thickness(0, 6) };

    private static Control TimelineRow(string time, string text, bool last = false)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("40,*"), Margin = new Thickness(0, 6) };
        var stamp = Txt(time, 11.5, "#93A4B8", FontWeight.Normal, 16.1);
        grid.Children.Add(stamp);
        var line = Txt(text, 11.5, "#4A6585", FontWeight.Normal, 16.1, wrap: true);
        Grid.SetColumn(line, 1);
        grid.Children.Add(line);
        if (last) return grid;
        var stack = new StackPanel();
        stack.Children.Add(grid);
        stack.Children.Add(new Border { Height = 1, Background = Brush(CHair) });
        return stack;
    }

    /// <summary>Custom toggle visual that drives the existing hidden CheckBox and its Click handlers.</summary>
    private Control ToggleVisual(CheckBox box)
    {
        var track = new Border { Width = 38, Height = 21, CornerRadius = new CornerRadius(10.5), Background = Brush("#3B78E7") };
        var knob = new Border
        {
            Width = 17, Height = 17, CornerRadius = new CornerRadius(8.5), Background = Brushes.White,
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 2, 0),
            BoxShadow = new BoxShadows(new BoxShadow { Blur = 2, OffsetY = 1, Color = Color.FromArgb(51, 0, 0, 0) }),
        };
        var grid = new Grid { Width = 38, Height = 21 };
        grid.Children.Add(track);
        grid.Children.Add(knob);
        void Sync()
        {
            var on = box.IsChecked == true;
            track.Background = Brush(on ? "#3B78E7" : "#CBD7E6");
            knob.HorizontalAlignment = on ? HorizontalAlignment.Right : HorizontalAlignment.Left;
            knob.Margin = on ? new Thickness(0, 0, 2, 0) : new Thickness(2, 0, 0, 0);
        }
        Sync();
        box.PropertyChanged += (_, e) => { if (e.Property == CheckBox.IsCheckedProperty) Sync(); };
        var hit = new Button
        {
            Content = grid,
            Width = 38, Height = 21,
            MinHeight = 0,
            Padding = new Thickness(0),
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        hit.Click += (_, _) =>
        {
            box.IsChecked = box.IsChecked != true;
            box.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        };
        return hit;
    }

    private Control StaticToggle(bool initial, bool interactive = true)
    {
        var box = new CheckBox { IsChecked = initial };
        var track = new Border { Width = 38, Height = 21, CornerRadius = new CornerRadius(10.5), Background = Brush("#3B78E7") };
        var knob = new Border
        {
            Width = 17, Height = 17, CornerRadius = new CornerRadius(8.5), Background = Brushes.White,
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 2, 0),
            BoxShadow = new BoxShadows(new BoxShadow { Blur = 2, OffsetY = 1, Color = Color.FromArgb(51, 0, 0, 0) }),
        };
        var grid = new Grid { Width = 38, Height = 21 };
        grid.Children.Add(track);
        grid.Children.Add(knob);
        void Sync()
        {
            var on = box.IsChecked == true;
            track.Background = Brush(on ? "#3B78E7" : "#CBD7E6");
            knob.HorizontalAlignment = on ? HorizontalAlignment.Right : HorizontalAlignment.Left;
            knob.Margin = on ? new Thickness(0, 0, 2, 0) : new Thickness(2, 0, 0, 0);
        }
        Sync();
        BoxToggles[box] = Sync;
        var hit = new Button
        {
            Content = grid, Width = 38, Height = 21, MinHeight = 0, Padding = new Thickness(0),
            Background = Brushes.Transparent, BorderThickness = new Thickness(0),
            HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        if (interactive) hit.Click += (_, _) => { box.IsChecked = box.IsChecked != true; Sync(); };
        else { hit.IsEnabled = false; hit.Opacity = 0.65; }
        return hit;
    }

    private readonly Dictionary<CheckBox, Action> BoxToggles = new();
    private void SyncAllToggles()
    {
        foreach (var sync in BoxToggles.Values) sync();
    }

    // ------------------------------------------------------------------------------- device page
    private Control BuildDevicePage()
    {
        var page = new StackPanel();
        page.Children.Add(PageHeader("本机与主控", "设备与连接 / 设备"));

        // status bar: connection pills + return control
        var left = HRow(9,
            new Border
            {
                Height = 25, Padding = new Thickness(10, 0), CornerRadius = new CornerRadius(12.5),
                Background = Brush(CPillSolidBg), BorderBrush = Brush(CPillSolidLine), BorderThickness = new Thickness(1),
                // 与其他胶囊一致：用垂直居中的 StackPanel 包裹文字，避免文字按行盒贴顶。
                Child = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Children = { state } },
            },
            (deviceKeyboardPill = LivePill("键鼠连接正常", dot: "#249B7A")).Border,
            (macNameText = Mini("Mac 名称：—", 11)));
        state.FontFamily = UiFont;
        state.FontSize = 11.3;
        state.FontWeight = FontWeight.SemiBold;
        // 状态文字在 25 高的胶囊里要垂直居中：以前直接作为 Border 子元素且带 LineHeight，
        // 会被放在顶部导致文字偏上、看起来“歪”。
        // 与其他胶囊一致：显式行高（11.3 * 1.4），否则自然行高会把文字顶到胶囊上半部。
        state.LineHeight = 11.3 * Line;
        // Avalonia 文本行盒的 descent 比 CSS 大，纯布局居中后字面仍偏高约 2~3px；
        // 这里做一次 2.5px 的光学校正，让状态胶囊与右侧带圆点的胶囊基线一致。
        state.RenderTransform = new TranslateTransform(0, 1.5);
        state.VerticalAlignment = VerticalAlignment.Center;
        state.TextWrapping = TextWrapping.NoWrap;
        state.TextTrimming = TextTrimming.CharacterEllipsis;
        state.MaxWidth = 420;
        state.Foreground = Brush(CAccent);
        macNameText.Margin = new Thickness(2, 0, 0, 0);
        var right = HRow(9, Btn("归还主控", () => SwitchAsync(false), BtnStyle.SmallPrimary));
        page.Children.Add(StatusBar(left, right));

        // paired host card
        var head = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };
        var headLeft = HRow(10, Ico("M2,4 L18,4 18,15 2,15 Z M7,19 L13,19 M10,15 L10,19"));
        var nameStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 0, 0) };
        deviceCardTitle = Txt("尚未配对主控", 13.5, CInk, FontWeight.Bold, 18.9);
        var masterPill = new Border
        {
            Background = Brush(CPillBg), BorderBrush = Brush(CPillLine), BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(9), Padding = new Thickness(7, 0), Height = 18,
            Child = Txt("主控", 10, "#41587A", FontWeight.SemiBold, 14),
        };
        var nameRow = HRow(7, deviceCardTitle, masterPill);
        nameStack.Children.Add(nameRow);
        deviceHint = Mini("Windows 主控 · 已配对");
        nameStack.Children.Add(deviceHint);
        headLeft.Children.Add(nameStack);
        head.Children.Add(headLeft);
        deviceStatusText = Txt("已连接", 11.3, "#1B7F4B", FontWeight.SemiBold, 15.8);
        deviceStatusBadge = new Border
        {
            Background = Brush("#E7F7EE"), CornerRadius = new CornerRadius(12.5), Height = 25,
            Padding = new Thickness(10, 0), VerticalAlignment = VerticalAlignment.Center,
            Child = HRow(6, Dot("#249B7A"), deviceStatusText),
        };
        Grid.SetColumn(deviceStatusBadge, 2);
        head.Children.Add(deviceStatusBadge);

        var kv = new StackPanel();
        kv.Children.Add(KV("连接方式", "局域网 · —", out deviceConnectionKvText));
        kv.Children.Add(KV("键鼠", "—", out deviceKeyboardKvText));
        kv.Children.Add(KV("画面", "—", out devicePreviewKvText));
        kv.Children.Add(KV("文件", "—", out deviceFilesKvText));

        Button connectStart;
#if FILELESS_PAIRING_CANDIDATE
        connectStart = ActionButton("开始连接", StartUserAsync, true);
#else
        connectStart = ActionButton("开始连接", StartAsync, true);
#endif
        connectStartButton = connectStart;
        connectStopButton = ActionButton("停止连接", StopAsync);
        connectReturnButton = ActionButton("归还主控", () => SwitchAsync(false));
        deviceActions = HRow(12, connectStart, connectStopButton, connectReturnButton);
        deviceActions.Margin = new Thickness(0, 10, 0, 0);
        deviceDelete = Btn("删除主控设备", RemoveHostPairingAsync, BtnStyle.Link);
        deviceDelete.Margin = new Thickness(0, 10, 0, 0);
        deviceDelete.HorizontalAlignment = HorizontalAlignment.Left;

        deviceNotPaired = Mini("尚未配对主控。请到「发现与配对」完成配对；配对成功后，这里会出现主控设备卡片。");
        deviceNotPaired.IsVisible = false;

        var cardBody = new StackPanel();
        cardBody.Children.Add(head);
        cardBody.Children.Add(kv);
        cardBody.Children.Add(deviceActions);
        cardBody.Children.Add(deviceDelete);
        cardBody.Children.Add(deviceNotPaired);
        deviceHostCard = Card(null, cardBody, marginBottom: 12);
        page.Children.Add(deviceHostCard);

        var permissionRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        permissionRow.Children.Add(Mini("管理辅助功能、屏幕录制与局域网权限。"));
        settingsLinkButton = Btn("查看设置", () => { NavigateTo("设置与权限"); return Task.CompletedTask; }, BtnStyle.Small);
        settingsLinkButton.HorizontalAlignment = HorizontalAlignment.Right;
        Grid.SetColumn(settingsLinkButton, 1);
        permissionRow.Children.Add(settingsLinkButton);
        page.Children.Add(Card("本机权限", permissionRow, compact: true, marginBottom: 0));

        return page;
    }

    private void wireHidden(TextBlock block, string initial)
    {
        block.IsVisible = false;
        block.PropertyChanged += (_, e) => { if (e.Property == TextBlock.TextProperty) block.IsVisible = block.Text != initial; };
    }

    // --------------------------------------------------------------------------- discovery page
    private Control BuildPairPage()
    {
        var page = new StackPanel();
        page.Children.Add(PageHeader("发现与配对", "设备与连接 / 发现"));

        var local = new StackPanel();
        localNameInput = new TextBox
        {
            Text = "PC-02939A1A2AF8",
            FontFamily = UiFont, FontSize = 12,
            Height = 36, MinHeight = 0, Padding = new Thickness(12, 0),
            Background = Brush("#F7FAFF"), BorderBrush = Brush("#D9E5F4"), BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10), Foreground = Brush("#33475F"),
            VerticalContentAlignment = VerticalAlignment.Center,
        };
        localNameInput.LostFocus += async (_, _) => { try { await SaveLocalNameAsync(); } catch { } };
        localNameInput.KeyDown += async (_, e) => { if (e.Key == Key.Enter) { try { await SaveLocalNameAsync(); } catch { } } };
        local.Children.Add(Field("本机名称", localNameInput));
#if DISCOVERY_CANDIDATE
        discoveryNetworks.FontFamily = UiFont;
        discoveryNetworks.FontSize = 12;
        discoveryNetworks.Height = 36;
        discoveryNetworks.MinHeight = 0;
        discoveryNetworks.Padding = new Thickness(12, 0);
        discoveryNetworks.Background = Brush("#F7FAFF");
        discoveryNetworks.BorderBrush = Brush("#D9E5F4");
        discoveryNetworks.BorderThickness = new Thickness(1);
        discoveryNetworks.CornerRadius = new CornerRadius(10);
        discoveryNetworks.HorizontalAlignment = HorizontalAlignment.Stretch;
        discoveryNetworks.Foreground = Brush("#33475F");
        discoveryNetworks.PlaceholderText = "选择网络接口";
        local.Children.Add(Field("网络接口", discoveryNetworks));
        var (refresh, start, stop) = BuildDiscoveryActions();
        var discoveryActions = HRow(12, refresh, start, stop);
        discoveryActions.Margin = new Thickness(0, 10, 0, 0);
        local.Children.Add(discoveryActions);
        var discoveryHint = discoveryStatus;
        discoveryHint.FontSize = 11;
        discoveryHint.LineHeight = 17.6;
        discoveryHint.Text = "停留本页自动开启发现，30 秒后自动停止。";
        discoveryHint.Margin = new Thickness(0, 8, 0, 0);
        discoveryHint.IsVisible = true;
        var hintRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(0, 8, 0, 0) };
        discoveryHint.Margin = new Thickness(0);
        hintRow.Children.Add(discoveryHint);
        var identityButton = Btn("生成身份卡", CreateIdentityAsync, BtnStyle.Link);
        identityButton.Height = 18;
        identityButton.FontSize = 11;
        identityButton.HorizontalAlignment = HorizontalAlignment.Right;
        Grid.SetColumn(identityButton, 1);
        hintRow.Children.Add(identityButton);
        local.Children.Add(hintRow);
#else
        local.Children.Add(Field("网络接口", InputBox("192.0.2.10 · en0")));
        var fallbackIdentity = HRow(12, Btn("生成身份卡", CreateIdentityAsync, BtnStyle.Link));
        fallbackIdentity.Margin = new Thickness(0, 8, 0, 0);
        local.Children.Add(fallbackIdentity);
#endif
        var localCard = Card("本机发现", local);

        var foundStack = new StackPanel();
        discoveredListControls = foundStack;
        var foundCard = Card("发现的设备", foundStack);
        page.Children.Add(Grid2(localCard, foundCard));
        RenderDiscoveredDevices();

        var pairingPanel = new StackPanel();
        pairing.Text = "配对前请核对完整指纹；配对文件只在本机使用，不上传。";
        pairing.FontSize = 11;
        pairing.LineHeight = 17.6;
        pairing.Foreground = Brush(CMini);
        pairing.Margin = new Thickness(0, 0, 0, 8);
        pairingPanel.Children.Add(pairing);
        var pairingActions = HRow(12,
            ActionButton("导入配对文件", ImportAsync, true),
            ActionButton("确认主控", ConfirmAsync));
#if FILELESS_PAIRING_CANDIDATE
        pairingActions.Children.Add(Btn("查看未完成的配对 ›", ReviewMacPairingRecoveryAsync, BtnStyle.Link));
#endif
        pairingPanel.Children.Add(pairingActions);
        identity.FontSize = 11;
        identity.LineHeight = 17.6;
        identity.Foreground = Brush(CMini);
        identity.Margin = new Thickness(0, 8, 0, 0);
        pairingPanel.Children.Add(identity);
        wireHidden(identity, "正在准备本机身份…");
        page.Children.Add(Card("安全配对", pairingPanel, marginBottom: 0));
        return page;
    }

    // ----------------------------------------------------------------------------- preview page
    private Control BuildPreviewPage()
    {
        var page = new StackPanel();
        page.Children.Add(PageHeader("画面", "设备与连接 / 画面"));

        var stopPreview = Btn("停止预览", async () => await SetScreenChoiceAsync(false, false), BtnStyle.Small);
        page.Children.Add(StatusBar(
            HRow(9, (previewStatusPill = LivePill("主控画面 · 未开启", solid: true, dot: "#AEBBCA")).Border,
                (previewFpsPill = LivePill("1 秒/帧", dot: "#249B7A")).Border),
            HRow(9, Btn("刷新", RefreshPreviewAsync, BtnStyle.Small), stopPreview)));
        if (previewFpsPill is not null) previewFpsPill.SetVisible(false);

        previewPlaceholder.Text = "预览未开启";
        previewPlaceholder.FontSize = 12;
        previewPlaceholder.FontFamily = UiFont;
        previewPlaceholder.Foreground = Brush("#8FA6C2");
        previewLogo = Svg("M2,4 L18,4 18,15 2,15 Z M7,19 L13,19 M10,15 L10,19", 22, "#8FA6C2", 1.4);
        previewLogo.VerticalAlignment = VerticalAlignment.Center;
        previewLogo.HorizontalAlignment = HorizontalAlignment.Center;
        previewLogo.Margin = new Thickness(0, 0, 0, 8);
        var previewGrid = new Grid();
        previewGrid.Children.Add(new Border
        {
            CornerRadius = new CornerRadius(12), Height = 190,
            BorderBrush = Brush("#DCE8F8"), BorderThickness = new Thickness(1),
            Background = Gradient145("#EAF3FF", "#F7FBFF"),
        });
        previewGrid.Children.Add(previewImage);
        previewImage.Height = 188;
        previewImage.Stretch = Stretch.Uniform;
        var placeholderPanel = new StackPanel
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { previewLogo, previewPlaceholder },
        };
        previewGrid.Children.Add(placeholderPanel);
        var previewCardBody = new StackPanel();
        previewCardBody.Children.Add(previewGrid);
        var startPreview = ActionButton("开始预览", StartPreviewControlAsync, true);
        startPreviewButton = startPreview;
        stopPreviewButton = stopPreview;
        var fullScreen = ActionButton("全屏", OpenPreviewAsync);
        var previewActs = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*"), Margin = new Thickness(0, 10, 0, 0) };
        startPreview.HorizontalAlignment = HorizontalAlignment.Stretch;
        startPreview.MaxWidth = 180;
        fullScreen.HorizontalAlignment = HorizontalAlignment.Right;
        fullScreen.MaxWidth = 180;
        fullScreen.Margin = new Thickness(8, 0, 0, 0);
        previewActs.Children.Add(startPreview);
        Grid.SetColumn(fullScreen, 1);
        previewActs.Children.Add(fullScreen);
        previewCardBody.Children.Add(previewActs);
        var previewCard = Card("主控画面", previewCardBody);

        var permission = new StackPanel();
        shareToggleVisual = ToggleVisual(shareScreenChoice);
        shareScreenChoice.Click += async (_, _) => await SetScreenChoiceAsync(true, shareScreenChoice.IsChecked == true);
        permission.Children.Add(RowItem("允许对方看 Mac 画面", "需要系统屏幕录制权限", shareToggleVisual, 6, true));
        previewToggleVisual = ToggleVisual(previewChoice);
        previewChoice.Click += async (_, _) => await SetScreenChoiceAsync(false, previewChoice.IsChecked == true);
        permission.Children.Add(RowItem("查看对方画面", "在主控允许的前提下可用", previewToggleVisual, 6));
        var permissionNote = Mini("每次重启会话后需要重新允许屏幕录制。");
        permissionNote.Margin = new Thickness(0, 6, 0, 0);
        permission.Children.Add(permissionNote);
        screenShareStatusText = Mini("");
        screenShareStatusText.Margin = new Thickness(0, 4, 0, 0);
        screenShareStatusText.Foreground = Brush("#C77C10");
        permission.Children.Add(screenShareStatusText);
        var permissionCard = Card("画面权限", permission);

        refreshChoice.IsVisible = false;
        permission.Children.Add(refreshChoice);
        page.Children.Add(Grid2(previewCard, permissionCard, 11));
        return page;
    }

    private Control? previewLogo;

    private TextBlock? keyboardControlPositionValue;
    private LiveStatusPill? deviceKeyboardPill, keyboardStatusPill, keyboardControlPill, previewStatusPill, previewFpsPill;
    private LiveStatusPill? accessibilityStatusPill, screenRecordingStatusPill;
    private TextBlock? deviceKeyboardKvText, devicePreviewKvText, deviceFilesKvText, keyboardSessionKvText, keyboardControlKvText, settingsStatusText, screenShareStatusText, clipboardStatusText, deviceConnectionKvText;
    private StackPanel? discoveredListControls;
    private LiveStatusPill? lanStatusPill;
    private string discoveredRenderKey = "";
    private Button? connectStartButton, connectStopButton, connectReturnButton, discoveryRefreshButton, startPreviewButton, stopPreviewButton;
    private readonly CheckBox autoStartChoice = new() { Content = "登录时自动启动" };
    private int liveStatusTick;

    private void SetText(TextBlock block, string text) { if (block.Text != text) block.Text = text; }

    /// <summary>把真实连接状态同步到各页面的状态胶囊/设备卡片按钮。</summary>
    private void UpdateLiveStatus(DesktopToolbox.DeskLink.DeskLinkState? value)
    {
        var connected = value?.ConnectionState == DeskLinkConnectionState.Connected;
        var native = value?.NativeControlAvailable == true;
        var connecting = value?.ConnectionState is DeskLinkConnectionState.Connecting or DeskLinkConnectionState.Listening;
        var engineRunning = value?.ProcessState == DeskLinkProcessState.Running;
        var (keyboardText, keyboardColor) = connected
            ? (engineRunning ? "键鼠连接正常" : "键鼠未运行", engineRunning ? "#249B7A" : "#C77C10")
            : connecting ? ("正在连接", "#C77C10") : ("未连接", "#AEBBCA");
        deviceKeyboardPill?.Set(keyboardText, keyboardColor);
        keyboardStatusPill?.Set(keyboardText, keyboardColor);
        keyboardControlPill?.Set(connected ? "控制权在主控" : "—", connected ? "#249B7A" : "#AEBBCA");
        if (deviceKeyboardKvText is not null)
            SetText(deviceKeyboardKvText, connected ? (engineRunning ? "可用 · 控制权在主控" : "已连接 · 键鼠未运行") : connecting ? "正在连接" : "未连接");
        if (keyboardSessionKvText is not null)
            SetText(keyboardSessionKvText, connected ? "已连接主控" : connecting ? "正在连接" : "尚未连接");
        if (keyboardControlKvText is not null)
            SetText(keyboardControlKvText, connected ? "主控" : "—");

        var snapshot = collaboration?.Snapshot;
        var displayName = snapshot?.Settings.LocalDisplayName;
        if (macNameText is not null && !string.IsNullOrWhiteSpace(displayName))
            SetText(macNameText, "Mac 名称：" + displayName);
        if (!string.IsNullOrWhiteSpace(displayName) &&
            identity.Text.StartsWith("本机名称：", StringComparison.Ordinal) && !identity.Text.Contains("键鼠指纹", StringComparison.Ordinal))
            identity.Text = "本机名称：" + displayName;

        var previewOn = snapshot?.Settings.PreviewEnabled == true;
        if (devicePreviewKvText is not null) SetText(devicePreviewKvText, previewOn ? "预览已开启" : "预览未开启");
        if (deviceFilesKvText is not null) SetText(deviceFilesKvText, snapshot?.IsOnline == true ? "可发送/接收" : "未连接");
        if (deviceConnectionKvText is not null)
            SetText(deviceConnectionKvText, pairedHostEndpoint.Length > 0 ? "局域网 · " + pairedHostEndpoint : "局域网 · —");
        RenderDiscoveredDevices();
        previewStatusPill?.Set(previewOn ? "主控画面 · 预览中" : "主控画面 · 未开启", previewOn ? "#249B7A" : "#AEBBCA");
        if (startPreviewButton is not null) startPreviewButton.IsEnabled = !previewOn;
        if (stopPreviewButton is not null) stopPreviewButton.IsEnabled = previewOn;
        if (!previewOn && previewPlaceholder.Text == "等待对方画面") previewPlaceholder.Text = "预览未开启";
        if (previewFpsPill is not null)
        {
            var seconds = snapshot?.Settings.PreviewRefreshSeconds ?? 0;
            if (seconds > 0) previewFpsPill.Set(seconds + " 秒/帧");
            previewFpsPill.SetVisible(previewOn);
        }

        if (screenShareStatusText is not null)
        {
            var message = snapshot?.Error;
            if (string.IsNullOrWhiteSpace(message) && snapshot is not null && snapshot.Status.Contains("屏幕录制", StringComparison.Ordinal))
                message = snapshot.Status;
            SetText(screenShareStatusText, message ?? "");
            screenShareStatusText.IsVisible = !string.IsNullOrWhiteSpace(message);
        }
        if (clipboardStatusText is not null)
        {
            var message = snapshot?.ClipboardError;
            SetText(clipboardStatusText, message ?? "");
            clipboardStatusText.IsVisible = !string.IsNullOrWhiteSpace(message);
        }
        if (++liveStatusTick % 3 == 0) RefreshSettingsLive();
    }

    private void RefreshSettingsLive()
    {
        var accessibility = MacPermissions.AccessibilityAllowed;
        accessibilityStatusPill?.Set(accessibility ? "已授权" : "待授权", accessibility ? "#249B7A" : "#C77C10");
        var recording = MacPermissions.ScreenRecordingAllowed;
        screenRecordingStatusPill?.Set(recording ? "已授权" : "待授权", recording ? "#249B7A" : "#C77C10");
        var lanAllowed = LocalNetworkInUse();
        lanStatusPill?.Set(lanAllowed ? "已允许" : "待确认", lanAllowed ? "#249B7A" : "#AEBBCA");
        try
        {
            var autoStart = MacAutoStart.IsEnabled();
            if (autoStartChoice.IsChecked != autoStart) autoStartChoice.IsChecked = autoStart;
            if (settingsStatusText is not null &&
                (settingsStatusText.Text == (autoStart ? "已关闭登录时自动启动。" : "已设置登录时自动启动。")))
                SetText(settingsStatusText, "");
        }
        catch { /* 读取 LaunchAgents 失败时保持当前显示 */ }
    }

    private async void OnAutoStartToggled(object? sender, RoutedEventArgs e)
    {
        var desired = autoStartChoice.IsChecked == true;
        try
        {
            MacAutoStart.Set(desired);
            if (settingsStatusText is not null) SetText(settingsStatusText, desired ? "已设置登录时自动启动。" : "已关闭登录时自动启动。");
        }
        catch (Exception error)
        {
            autoStartChoice.IsChecked = !desired;
            if (settingsStatusText is not null) SetText(settingsStatusText, "自动启动设置失败：" + error.Message);
        }
        await Task.CompletedTask;
    }

    /// <summary>页面切换时补加载：发现页首次进入自动读取网络接口；设置页刷新真实权限状态。</summary>
    private void OnPageShown(string page)
    {
#if DISCOVERY_CANDIDATE
        if (page == "发现与配对" && discoveryNetworks is not null && discoveryNetworks.ItemsSource is null && discoveryRefreshButton is not null)
            discoveryRefreshButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
#endif
        if (page == "设置与权限") RefreshSettingsLive();
    }


    // ---------------------------------------------------------------------------- keyboard page
    private Control BuildKeyboardPage()
    {
        var page = new StackPanel();
        page.Children.Add(PageHeader("键鼠共享", "设备与连接 / 键鼠"));
        page.Children.Add(StatusBar(
            HRow(9, (keyboardStatusPill = LivePill("键鼠连接正常", solid: true, dot: "#249B7A")).Border,
                (keyboardControlPill = LivePill("控制权在主控", dot: "#249B7A")).Border),
            HRow(9,
                ActionButton("切到 Mac", () => SwitchAsync(true)),
                Btn("归还主控", () => SwitchAsync(false), BtnStyle.SmallPrimary))));

        var control = new StackPanel();
        var controlPosition = Mini("主控电脑 · 尚未配对");
        keyboardControlPositionValue = controlPosition;
        control.Children.Add(RowItem("当前控制位置", controlPosition, Pill("主控", solid: true), 6, true));
        clipboardToggleVisual = ToggleVisual(clipboardChoice);
        clipboardChoice.Click += async (_, _) => await SetClipboardChoiceAsync(clipboardChoice.IsChecked == true);
        control.Children.Add(RowItem("同步文字剪贴板", "与主控双向同步", clipboardToggleVisual, 6));
        var keyboardActions = HRow(12,
            ActionButton("切到 Mac", () => SwitchAsync(true)),
            ActionButton("归还主控", () => SwitchAsync(false)),
            ActionButton("打开互联小窗", OpenMiniAsync));
        keyboardActions.Margin = new Thickness(0, 10, 0, 0);
        control.Children.Add(keyboardActions);
        var keyboardNote = Mini("连接时自动核对主控键鼠指纹，无需单独确认。");
        keyboardNote.Margin = new Thickness(0, 8, 0, 0);
        control.Children.Add(keyboardNote);
        clipboardStatusText = Mini("");
        clipboardStatusText.Margin = new Thickness(0, 4, 0, 0);
        clipboardStatusText.Foreground = Brush("#C77C10");
        control.Children.Add(clipboardStatusText);

        var timeline = new StackPanel();
        timeline.Children.Add(KV("会话状态", "尚未连接", out keyboardSessionKvText));
        timeline.Children.Add(KV("控制权", "—", out keyboardControlKvText));
        var timelineHint = Mini("连接后这里会显示键鼠切换与重连记录。");
        timelineHint.Margin = new Thickness(0, 8, 0, 0);
        timeline.Children.Add(timelineHint);

        page.Children.Add(Grid2WideLeft(Card("键鼠控制", control), Card("连接状态", timeline, marginBottom: 0)));
        return page;
    }

    // ---------------------------------------------------------------------------- settings page
    private Control BuildSettingsPage()
    {
        var page = new StackPanel();
        page.Children.Add(PageHeader("设置与权限", "设备与连接 / 设置"));

        var permission = new StackPanel();
        var accessibilityPill = accessibilityStatusPill = LivePill("检查中…", dot: "#AEBBCA");
        var accessibility = RowItem("辅助功能", "用于键鼠控制", accessibilityPill.Border, 7, true);
        accessibility.PointerPressed += (_, _) => MacPermissions.OpenAccessibility();
        permission.Children.Add(accessibility);
        var recordingPill = screenRecordingStatusPill = LivePill("检查中…", dot: "#AEBBCA");
        var recording = RowItem("屏幕录制", "用于画面共享", recordingPill.Border, 7, true);
        recording.PointerPressed += (_, _) => MacPermissions.OpenScreenRecording();
        permission.Children.Add(recording);
        lanStatusPill = LivePill("检查中…", dot: "#AEBBCA");
        var lan = RowItem("局域网", "用于发现与连接", lanStatusPill.Border, 7);
        lan.PointerPressed += (_, _) => NavigateTo("发现与配对");
        permission.Children.Add(lan);
        var permissionActs = HRow(12, ActionButton("打开系统设置", () => { MacPermissions.OpenPrivacy(); return Task.CompletedTask; }, true));
        permissionActs.Margin = new Thickness(0, 10, 0, 0);
        permission.Children.Add(permissionActs);
        settingsStatusText = Mini("");
        settingsStatusText.Margin = new Thickness(0, 8, 0, 0);
        permission.Children.Add(settingsStatusText);

        var general = new StackPanel();
        try { autoStartChoice.IsChecked = MacAutoStart.IsEnabled(); } catch { autoStartChoice.IsChecked = false; }
        autoStartChoice.Click += OnAutoStartToggled;
        general.Children.Add(RowItem("登录时自动启动", "开机后自动连接主控", ToggleVisual(autoStartChoice), 6, true));
        general.Children.Add(RowItem("关闭窗口后保持在后台", "固定开启：关闭窗口后键鼠共享不中断", StaticToggle(true, interactive: false), 6));
        var version = typeof(MacMultiDeviceWindow).Assembly.GetName().Version;
        var versionText = Mini($"年年互联 {version?.Major}.{version?.Minor}.{version?.Build} · Mac 被控端");
        versionText.Margin = new Thickness(0, 8, 0, 0);
        general.Children.Add(versionText);

        page.Children.Add(Grid2(Card("系统权限", permission), Card("常规", general, marginBottom: 0)));
        return page;
    }

    // ---------------------------------------------------------------------------- discovery wiring
#if DISCOVERY_CANDIDATE
    private (Button Refresh, Button Start, Button Stop) BuildDiscoveryActions()
    {
        var refresh = Btn("刷新网络", null, BtnStyle.Small);
        discoveryRefreshButton = refresh;
        refresh.Click += async (_, _) =>
        {
#if FILELESS_PAIRING_CANDIDATE
            autoDiscovery.Invalidate(); autoNetworksLoaded = false; autoDiscoveryFailed = false;
#endif
            updatingDiscoveryNetworks = true;
            try { discoveryNetworks.ItemsSource = null; discoveryNetworks.SelectedItem = null; if (discoveryStart is not null) discoveryStart.IsEnabled = false; }
            finally { updatingDiscoveryNetworks = false; }
            try
            {
#if FILELESS_PAIRING_CANDIDATE
                await StopMacFilelessPairingAsync();
#endif
                await discovery.RefreshAsync();
                updatingDiscoveryNetworks = true;
                try
                {
                    discoveryNetworks.ItemsSource = discovery.Networks;
#if FILELESS_PAIRING_CANDIDATE
                    discoveryNetworks.SelectedItem = MacAutoDiscoveryPolicy.OnlyNetwork(discovery.Networks); autoNetworksLoaded = true;
#endif
                }
                finally { updatingDiscoveryNetworks = false; }
                UpdateDiscoveryUi();
            }
            catch { discoveryStatus.Text = "无法读取网络，请稍后重试。"; }
        };
        discoveryStart = Btn("允许被发现 30 秒", null, BtnStyle.SmallPrimary);
        discoveryStart.IsEnabled = false;
        discoveryStart.Click += async (_, _) =>
        {
#if FILELESS_PAIRING_CANDIDATE
            autoDiscovery.AllowDiscoveryByUser(); autoDiscoveryFailed = false;
#endif
            discoveryStart.IsEnabled = false;
            try
            {
#if FILELESS_PAIRING_CANDIDATE
                await StopMacFilelessPairingAsync();
#endif
                var selected = discoveryNetworks.SelectedItem as IPAddress;
                PeerIdentityOffer? advertised = null;
                var started = await discovery.StartAsync(selected, async () =>
                {
                    advertised = await (client ?? throw new InvalidOperationException("请等待本机身份准备完成。"))
                        .CreateIdentityAsync(DateTimeOffset.UtcNow);
                    return advertised;
                }, ConfirmDiscoveryAsync);
#if FILELESS_PAIRING_CANDIDATE
                if (!started) autoDiscovery.StopDiscoveryByUser();
#endif
                if (started && advertised is not null)
                    identity.Text = $"本机名称：{advertised.Name}\n键鼠指纹：\n{advertised.KeyboardFingerprint}\n有效期至：{advertised.ExpiresAtUtc.ToLocalTime():HH:mm:ss}";
                UpdateDiscoveryUi();
            }
            catch (Exception error) { discoveryStatus.Text = "无法开启发现：" + error.Message; }
            finally { UpdateDiscoveryUi(); }
        };
        var stop = Btn("停止被发现", null, BtnStyle.Small);
        stop.Click += async (_, _) =>
        {
#if FILELESS_PAIRING_CANDIDATE
            autoDiscovery.StopDiscoveryByUser();
#endif
            try
            {
#if FILELESS_PAIRING_CANDIDATE
                var stopDiscovery = discovery.StopAsync();
                try { await StopMacFilelessPairingAsync(); }
                finally { await stopDiscovery; }
#else
                await discovery.StopAsync();
#endif
                UpdateDiscoveryUi();
            }
            catch { discoveryStatus.Text = "无法停止发现，请关闭测试版。"; }
        };
        discoveryNetworks.SelectionChanged += async (_, _) =>
        {
            if (updatingDiscoveryNetworks) return;
#if FILELESS_PAIRING_CANDIDATE
            autoDiscovery.Invalidate();
#endif
            try
            {
#if FILELESS_PAIRING_CANDIDATE
                await StopMacFilelessPairingAsync();
#endif
                await discovery.StopAsync(); UpdateDiscoveryUi();
            }
            catch { discoveryStatus.Text = "无法停止发现，请关闭测试版。"; }
        };
        return (refresh, discoveryStart, stop);
    }
#endif

    // ------------------------------------------------------------------------ capture state hooks
    /// <summary>Fills the window with the prototype demo state for pixel comparison captures.</summary>
    public void CaptureApplyPrototypeState()
    {
        UpdateDeviceCard("笔记本");
        UpdateDeviceStatus(DesktopToolbox.DeskLink.DeskLinkConnectionState.Connected);
        if (deviceHint is not null) deviceHint.Text = "Windows 主控 · 已配对";
        if (deviceConnectionKvText is not null) deviceConnectionKvText.Text = "局域网 · 24800";
        lanStatusPill?.Set("已允许", "#249B7A");
        state.Text = "已连接主控 · 笔记本";
        if (macNameText is not null) macNameText.Text = "Mac 名称：PC-02939A1A2AF8";
        if (deviceActions is not null) deviceActions.IsVisible = true;
        if (deviceDelete is not null) deviceDelete.IsVisible = true;
        if (deviceHostCard is not null) deviceHostCard.IsVisible = true;
        if (deviceNotPaired is not null) deviceNotPaired.IsVisible = false;
        previewChoice.IsChecked = true;
        shareScreenChoice.IsChecked = true;
        clipboardChoice.IsChecked = true;
        if (localNameInput is not null) localNameInput.Text = "PC-02939A1A2AF8";
#if DISCOVERY_CANDIDATE
        // Fill the interface selector with the prototype demo network (capture only).
        updatingDiscoveryNetworks = true;
        try { discoveryNetworks.ItemsSource = new[] { "192.0.2.10 · en0" }; discoveryNetworks.SelectedIndex = 0; discoveryStart.IsEnabled = true; }
        finally { updatingDiscoveryNetworks = false; }
        discoveryStatus.Text = "停留本页自动开启发现，30 秒后自动停止。";
#endif
        SyncAllToggles();
    }

    // ------------------------------------------------------------------ 发现的设备（真实数据）
    /// <summary>把“等待确认的配对请求 / 已配对主控”渲染到发现的设备卡片；没有数据时保持原型的空状态。</summary>
    private void RenderDiscoveredDevices()
    {
        if (discoveredListControls is null) return;
        var pending = PendingPairingHost();
        var paired = pairedHostDisplayName;
        var online = collaboration?.Snapshot.IsOnline == true;
        var key = (pending?.Name ?? "") + "|" + (pending?.Fingerprint ?? "") + "|" + paired + "|" + (online ? "1" : "0");
        if (key == discoveredRenderKey) return;
        discoveredRenderKey = key;
        discoveredListControls.Children.Clear();
        if (pending is { } request)
        {
            Button? open = null;
            open = Btn("查看", () => { OpenPendingPairingRequest(); return Task.CompletedTask; }, BtnStyle.Link);
            discoveredListControls.Children.Add(DiscoveredDeviceRow(
                request.Name, "主控请求安全配对 · 请核对指纹", "待确认", "#C77C10", open));
        }
        else if (!string.IsNullOrWhiteSpace(paired))
        {
            discoveredListControls.Children.Add(DiscoveredDeviceRow(
                paired, online ? "已配对主控 · 当前已连接" : "已配对主控 · 等待连接",
                online ? "已连接" : "未连接", online ? "#249B7A" : "#AEBBCA", null));
        }
        else
        {
            discoveredListControls.Children.Add(new Border
            {
                Height = 118, CornerRadius = new CornerRadius(11), Background = Brush("#FBFDFF"),
                BorderBrush = Brush("#D5E2F1"), BorderThickness = new Thickness(1),
                Child = new StackPanel
                {
                    VerticalAlignment = VerticalAlignment.Center,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Children =
                    {
                        Txt("暂未发现主控", 11.5, "#93A4B8", FontWeight.Normal, 16.1),
                        Mini("请确认主控已开启共享并允许被发现", 11),
                    },
                },
            });
        }
    }

    private Control DiscoveredDeviceRow(string name, string hint, string status, string statusColor, Button? action)
    {
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(Txt(name, 11.8, CInk, FontWeight.SemiBold, 16.5));
        text.Children.Add(Mini(hint, 10.5));
        var children = new System.Collections.Generic.List<Control> { text, Pill(status, dot: statusColor) };
        if (action is not null) children.Add(action);
        var row = HRow(10, children.ToArray());
        return new Border
        {
            Height = 60, CornerRadius = new CornerRadius(11), Background = Brush("#FBFDFF"),
            BorderBrush = Brush("#D5E2F1"), BorderThickness = new Thickness(1),
            Padding = new Thickness(12, 0), Child = row,
        };
    }
}
