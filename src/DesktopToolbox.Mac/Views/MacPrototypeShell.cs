using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace DesktopToolbox.Mac.Views;

public sealed partial class MacMultiDeviceWindow
{
    private static readonly string[] PageOrder = ["设备", "发现与配对", "画面", "键鼠", "文件", "设置与权限"];

    /// <summary>Builds the prototype shell: 1000 wide window, 63.5 header border, 168 sidebar, 192 content.</summary>
    private Control BuildPrototypeLayout()
    {
        var pages = new Dictionary<string, Control>
        {
            ["设备"] = BuildDevicePage(),
            ["发现与配对"] = BuildPairPage(),
            ["画面"] = BuildPreviewPage(),
            ["键鼠"] = BuildKeyboardPage(),
            ["文件"] = BuildFilesPage(),
            ["设置与权限"] = BuildSettingsPage(),
        };

        pagesCache = pages;
        if (!pages.ContainsKey(initialPage)) initialPage = "设备";
        pageHost = new ContentControl { Content = pages[initialPage], HorizontalContentAlignment = HorizontalAlignment.Stretch };
        pageScroll = new ScrollViewer
        {
            Name = "MacCandidatePageScroll",
            Content = pageHost,
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            Padding = new Thickness(24, 20, 24, 20),
            Background = Brushes.Transparent,
        };

        var body = new Grid { ColumnDefinitions = new ColumnDefinitions("168,*") };
        var sidebar = BuildSidebar();
        body.Children.Add(sidebar);
        var mainArea = BuildMainArea();
        Grid.SetColumn(mainArea, 1);
        body.Children.Add(mainArea);

        // Header content is 63.5 tall; the 1px bottom border is its own root row so the
        // line lands exactly on the prototype's 63.5 logical boundary.
        var root = new Grid { RowDefinitions = new RowDefinitions("63.5,1,*,Auto"), Background = Brush(CFrameBg) };
        root.Children.Add(BuildHeader());
        var headerLine = new Border { Background = Brush("#E7EEF7") };
        Grid.SetRow(headerLine, 1);
        root.Children.Add(headerLine);
        Grid.SetRow(body, 2);
        root.Children.Add(body);

        // Prototype has no feedback bar; the element stays alive (collapsed) because the
        // existing window logic keeps writing Feedback.Text for diagnostics.
        feedback.IsVisible = false;
        Grid.SetRow(feedback, 3);
        root.Children.Add(feedback);
        feedback.FontSize = 12;
        feedback.Margin = new Thickness(20, 6);

        var viewer = BuildFileViewerOverlay();
        Grid.SetRowSpan(viewer, 4);
        root.Children.Add(viewer);
        KeyDown += (_, e) =>
        {
            if (viewerOverlay is { IsVisible: true } && e.Key == Avalonia.Input.Key.Escape)
            {
                CloseFileViewer();
                e.Handled = true;
            }
        };
        NavigateTo(initialPage);
        return root;
    }

    private Control BuildMainArea()
    {
        // radial-gradient(800px 260px at 100% 0%,#F2F8FF,transparent), #F7FAFF
        var radial = new RadialGradientBrush
        {
            Center = new RelativePoint(1, 0, RelativeUnit.Relative),
            GradientOrigin = new RelativePoint(1, 0, RelativeUnit.Relative),
            RadiusX = new RelativeScalar(0.96, RelativeUnit.Relative),
            RadiusY = new RelativeScalar(0.5, RelativeUnit.Relative),
        };
        radial.GradientStops.Add(new GradientStop(Color.Parse("#F2F8FF"), 0));
        radial.GradientStops.Add(new GradientStop(Colors.Transparent, 1));
        var grid = new Grid { Background = Brush(CMainBg) };
        grid.Children.Add(new Border { Background = radial });
        if (pageScroll is not null) grid.Children.Add(pageScroll);
        return grid;
    }

    private Control BuildHeader()
    {
        var logo = new Border
        {
            Width = 32, Height = 32,
            CornerRadius = new CornerRadius(9),
            Background = Gradient145("#5B9AFB", "#2F63D8"),
            Child = Svg("M2.5,3.5 L17.5,3.5 17.5,13.5 2.5,13.5 Z M10,13.5 L10,17 M7,17.5 L13,17.5", 18, "#FFFFFF", 1.6),
        };
        var brandText = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        brandText.Children.Add(Txt("年年互联", 16, CInk, FontWeight.SemiBold, 22.4));
        brandText.Children.Add(Txt("多设备测试 · 这台 Mac", 11, CMuted, FontWeight.Normal, 15.4));
        var brand = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 11, VerticalAlignment = VerticalAlignment.Center };
        brand.Children.Add(logo);
        brand.Children.Add(brandText);

        var role = new Border
        {
            Background = Brush("#ECF3FF"),
            BorderBrush = Brush("#D6E4FA"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(12, 6),
            VerticalAlignment = VerticalAlignment.Center,
            Child = Txt("Mac · 被控端", 11.5, CAccent, FontWeight.SemiBold, 16.1),
        };
        var content = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        content.Children.Add(brand);
        Grid.SetColumn(role, 1);
        content.Children.Add(role);
        return new Border { Background = Brushes.White, Padding = new Thickness(20, 0), Child = content };
    }

    private Control BuildSidebar()
    {
        var stack = new StackPanel { Spacing = 2, Margin = new Thickness(9, 14, 9, 14) };
        foreach (var name in PageOrder)
        {
            if (name == "设置与权限")
                stack.Children.Add(new Border
                {
                    Height = 1,
                    Margin = new Thickness(9, 7, 9, 7),
                    Background = new LinearGradientBrush
                    {
                        StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                        EndPoint = new RelativePoint(1, 0, RelativeUnit.Relative),
                        GradientStops =
                        {
                            new GradientStop(Colors.Transparent, 0),
                            new GradientStop(Color.Parse("#D8E5F3"), 0.5),
                            new GradientStop(Colors.Transparent, 1),
                        },
                    },
                });
            var (iconPath, label) = NavGlyph(name);
            var icon = Svg(iconPath, 15, "#7A8EA6", 1.5);
            var text = Txt(label, 12.5, "#5C6F87", FontWeight.Medium, 17.5);
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };
            row.Children.Add(icon);
            Grid.SetColumn(text, 1);
            text.Margin = new Thickness(9, 0, 0, 0);
            row.Children.Add(text);
            var button = new Button
            {
                Content = row,
                Tag = name,
                Height = 36,
                MinHeight = 0,
                Padding = new Thickness(11, 0),
                CornerRadius = new CornerRadius(9),
                BorderThickness = new Thickness(1),
                BorderBrush = Brushes.Transparent,
                Background = Brushes.Transparent,
                Foreground = Brush("#5C6F87"),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                VerticalContentAlignment = VerticalAlignment.Center,
                FontFamily = UiFont,
            };
            AutomationProperties.SetName(button, name);
            button.Click += (_, _) => NavigateTo(name);
            navItems[name] = (button, text, icon);
            stack.Children.Add(button);
        }
        var result = new Border
        {
            Background = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
                GradientStops =
                {
                    new GradientStop(Color.Parse(CSideBg1), 0),
                    new GradientStop(Color.Parse(CSideBg2), 1),
                },
            },
            BorderBrush = Brush("#E3ECF7"),
            BorderThickness = new Thickness(0, 0, 1, 0),
            Child = new ScrollViewer
            {
                Content = stack,
                HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
                VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
            },
        };
        return result;
    }

    private static (string Path, string Label) NavGlyph(string name) => name switch
    {
        "设备" => ("M2,4 L18,4 18,15 2,15 Z M7,19 L13,19 M10,15 L10,19", "设备"),
        "发现与配对" => ("M3.5,10 A3,3 0 1,1 9.5,10 A3,3 0 1,1 3.5,10 M10.5,10 A3,3 0 1,1 16.5,10 A3,3 0 1,1 10.5,10 M9.7,10 L10.3,10", "发现与配对"),
        "画面" => ("M2,4 L18,4 18,15 2,15 Z M8.2,7.6 L12.9,9.5 8.2,11.4 Z", "画面"),
        "键鼠" => ("M6,2.5 L14,2.5 14,17.5 6,17.5 Z M10,6 L10,9", "键鼠"),
        "文件" => ("M2.5,6.5 L2.5,16 17.5,16 17.5,6.5 10.4,6.5 8.8,4.7 4.5,4.7 2.5,4.7 Z", "文件"),
        "设置与权限" => ("M3.5,5.5 L16.5,5.5 16.5,13.5 3.5,13.5 Z M7,17.5 L13,17.5 M10,13.5 L10,17.5", "设置与权限"),
        _ => ("", name),
    };

    private void NavigateTo(string name)
    {
        if (pageHost is null || pagesCache is null || !pagesCache.TryGetValue(name, out var page)) return;
        pageHost.Content = page;
        pageScroll?.ScrollToHome();
        selectedPage = name;
        OnPageShown(name);
        foreach (var (key, item) in navItems)
        {
            var active = key == name;
            item.Button.Background = active ? Brushes.White : Brushes.Transparent;
            item.Button.BorderBrush = active ? Brush("#E2ECF9") : Brushes.Transparent;
            item.Button.Foreground = Brush(active ? CAccentBlue : "#5C6F87");
            item.Text.Foreground = Brush(active ? CAccentBlue : "#5C6F87");
            item.Text.FontWeight = active ? FontWeight.SemiBold : FontWeight.Medium;
            item.Icon.Stroke = Brush(active ? CAccentBlue : "#7A8EA6");
        }
#if FILELESS_PAIRING_CANDIDATE
        AutoDiscoveryContextChanged();
#endif
        UpdateViewerVisibility();
    }

    private Dictionary<string, Control>? pagesCache;

    private void WireCommonSidebar()
    {
        settingsLinkButton = null;
        networkLinkButton = null;
    }

    private static LinearGradientBrush Gradient145(string from, string to) => new()
    {
        StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
        EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
        GradientStops =
        {
            new GradientStop(Color.Parse(from), 0),
            new GradientStop(Color.Parse(to), 1),
        },
    };
}
