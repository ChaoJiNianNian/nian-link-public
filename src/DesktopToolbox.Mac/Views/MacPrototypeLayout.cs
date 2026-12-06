using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using DesktopToolbox.Mac.Models;
using DesktopToolbox.DeskLink;
#if FILELESS_PAIRING_CANDIDATE
using NianLink.MacDiscoveryCandidate;
using System.Net;
#endif
#if DISCOVERY_CANDIDATE
using NianLink.MacDiscoveryCandidate;
using System.Net;
#endif

namespace DesktopToolbox.Mac.Views;

/// <summary>
/// Prototype-accurate layout for the Mac peer window (design source:
/// .ui-work/prototypes/m1..m6). Geometry tokens follow design-system.css:
/// header bottom border at 63.5 logical px, sidebar 168, main padding 20/24,
/// content width 1000. Dynamic state stays bound to the existing controls and
/// handlers ("deviceHostCard", "previewChoice", ...) that the window logic owns.
/// </summary>
public sealed partial class MacMultiDeviceWindow
{
    // ---- design tokens (design-system.css) -------------------------------------------------
    private const string CInk = "#1E2F45";
    private const string CCardTitle = "#2C4464";
    private const string CBody = "#4A6585";
    private const string CMuted = "#7B8EA6";
    private const string CMini = "#8A9BB1";
    private const string CAccent = "#2F63C8";
    private const string CAccentBlue = "#356FEB";
    private const string CLine = "#E5EDF8";
    private const string CHair = "#EDF2F9";
    private const string CButton = "#F3F8FF";
    private const string CButtonLine = "#D6E4F8";
    private const string CPillLine = "#E1EAF6";
    private const string CPillBg = "#F8FBFF";
    private const string CPillSolidBg = "#EEF4FF";
    private const string CPillSolidLine = "#D3E3FB";
    private const string CSideBg1 = "#ECF3FC";
    private const string CSideBg2 = "#E9F1FB";
    private const string CMainBg = "#F7FAFF";
    private const string CFrameBg = "#F5F8FE";
    private const float Line = 1.4f;

    private readonly Dictionary<string, (Button Button, TextBlock Text, Avalonia.Controls.Shapes.Path Icon)> navItems = new();
    private ContentControl? pageHost;
    private ScrollViewer? pageScroll;
    private Button? settingsLinkButton, networkLinkButton;
    private TextBlock? macNameText, keyboardStatusText;
    private Control? previewToggleVisual, shareToggleVisual, clipboardToggleVisual;
    private TextBlock? fileFootText;
    private Grid? viewerOverlay;

    private static FontFamily UiFont => new("PingFang SC, .AppleSystemUIFont, Helvetica Neue, Segoe UI");

    private static SolidColorBrush Brush(string hex) => new(Color.Parse(hex));

    private static LinearGradientBrush Gradient(string from, string to, double angle = 90)
    {
        var brush = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(Color.Parse(from), 0),
                new GradientStop(Color.Parse(to), 1),
            },
        };
        if (angle == 145)
        {
            brush.StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative);
            brush.EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative);
        }
        return brush;
    }

    private static TextBlock Txt(string text, double size, string color, FontWeight weight = FontWeight.Normal,
        double? lineHeight = null, bool wrap = false)
    {
        return new TextBlock
        {
            Text = text,
            FontSize = size,
            FontFamily = UiFont,
            Foreground = Brush(color),
            FontWeight = weight,
            LineHeight = lineHeight ?? size * Line,
            TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap,
            VerticalAlignment = VerticalAlignment.Center,
        };
    }

    private static TextBlock CardTitleText(string text, double size = 13, string color = CCardTitle)
        => Txt(text, size, color, FontWeight.Bold, size * Line);

    private static Avalonia.Controls.Shapes.Path Svg(string data, double size, string stroke, double thickness = 1.5, string? fill = null)
    {
        return new Avalonia.Controls.Shapes.Path
        {
            Data = Geometry.Parse(data),
            Width = size,
            Height = size,
            Stretch = Stretch.Uniform,
            Stroke = fill is null && stroke.Length == 0 ? null : Brush(stroke),
            StrokeThickness = thickness,
            Fill = fill is null ? null : Brush(fill),
            StrokeLineCap = PenLineCap.Round,
            StrokeJoin = PenLineJoin.Round,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
    }

    private static Border Dot(string color = "#249B7A")
    {
        var ring = new Avalonia.Controls.Shapes.Ellipse { Width = 13, Height = 13, Fill = Brush(color), Opacity = 0.14 };
        var core = new Avalonia.Controls.Shapes.Ellipse { Width = 7, Height = 7, Fill = Brush(color) };
        var grid = new Grid { Width = 13, Height = 13 };
        grid.Children.Add(ring); grid.Children.Add(core);
        return new Border { Child = grid, VerticalAlignment = VerticalAlignment.Center, Background = Brushes.Transparent };
    }

    private static Border Pill(string text, bool solid = false, string? dot = null, double fontSize = 11.3)
    {
        var stack = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        if (dot is not null) stack.Children.Add(Dot(dot));
        stack.Children.Add(Txt(text, fontSize, solid ? CAccent : "#41587A", FontWeight.SemiBold, fontSize * Line));
        return new Border
        {
            Background = Brush(solid ? CPillSolidBg : CPillBg),
            BorderBrush = Brush(solid ? CPillSolidLine : CPillLine),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12.5),
            Padding = new Thickness(10, 0),
            Height = 25,
            Child = stack,
            VerticalAlignment = VerticalAlignment.Center,
        };
    }

    /// <summary>可实时更新的状态胶囊：保留圆点引用，连接状态变化时更新文字/圆点颜色。</summary>
    private sealed class LiveStatusPill
    {
        internal Border Border { get; }
        private readonly TextBlock value;
        private readonly Avalonia.Controls.Shapes.Ellipse? ring, core;

        internal LiveStatusPill(string text, bool solid, string? dot, double fontSize)
        {
            var stack = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
            if (dot is not null)
            {
                ring = new Avalonia.Controls.Shapes.Ellipse { Width = 13, Height = 13, Fill = Brush(dot), Opacity = 0.14 };
                core = new Avalonia.Controls.Shapes.Ellipse { Width = 7, Height = 7, Fill = Brush(dot) };
                var dotGrid = new Grid { Width = 13, Height = 13 };
                dotGrid.Children.Add(ring);
                dotGrid.Children.Add(core);
                stack.Children.Add(new Border { Child = dotGrid, VerticalAlignment = VerticalAlignment.Center, Background = Brushes.Transparent });
            }
            value = Txt(text, fontSize, solid ? CAccent : "#41587A", FontWeight.SemiBold, fontSize * Line);
            stack.Children.Add(value);
            Border = new Border
            {
                Background = Brush(solid ? CPillSolidBg : CPillBg),
                BorderBrush = Brush(solid ? CPillSolidLine : CPillLine),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(12.5),
                Padding = new Thickness(10, 0),
                Height = 25,
                Child = stack,
                VerticalAlignment = VerticalAlignment.Center,
            };
        }

        internal void Set(string text, string? dotColor = null)
        {
            if (value.Text != text) value.Text = text;
            if (dotColor is not null)
            {
                if (ring is not null) ring.Fill = Brush(dotColor);
                if (core is not null) core.Fill = Brush(dotColor);
            }
        }

        internal void SetVisible(bool visible) => Border.IsVisible = visible;
    }

    private static LiveStatusPill LivePill(string text, bool solid = false, string? dot = null, double fontSize = 11.3)
        => new(text, solid, dot, fontSize);

    private static StackPanel HRow(double spacing, params Control[] children)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = spacing, VerticalAlignment = VerticalAlignment.Center };
        foreach (var child in children) row.Children.Add(child);
        return row;
    }

    private static Control Card(string? title, Control content, Control? titleRight = null, bool compact = false,
        double marginBottom = 12)
    {
        var stack = new StackPanel { HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Top };
        if (title is not null)
        {
            var head = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
            head.Children.Add(CardTitleText(title));
            if (titleRight is not null) { Grid.SetColumn(titleRight, 1); titleRight.VerticalAlignment = VerticalAlignment.Center; head.Children.Add(titleRight); }
            head.Margin = new Thickness(0, 0, 0, 8);
            stack.Children.Add(head);
        }
        stack.Children.Add(content);
        var margin = new Thickness(0, 0, 0, marginBottom);
        // The shadow lives on a sibling layer: the headless Skia renderer misplaces the
        // children of a Border that carries both BoxShadow and content.
        var shadow = new Border
        {
            Background = Brushes.White,
            CornerRadius = new CornerRadius(14),
            Margin = margin,
            BoxShadow = new BoxShadows(new BoxShadow { Blur = 12, OffsetY = 3, Color = Color.FromArgb(13, 23, 45, 80) }),
            IsHitTestVisible = false,
        };
        var face = new Border
        {
            Background = Brushes.White,
            BorderBrush = Brush(CLine),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(14),
            Padding = compact ? new Thickness(14, 12) : new Thickness(17, 15),
            Margin = margin,
            Child = stack,
        };
        var wrapper = new Grid();
        wrapper.Children.Add(shadow);
        wrapper.Children.Add(face);
        return wrapper;
    }

    private static Border Ico(string data)
    {
        return new Border
        {
            Width = 34, Height = 34,
            CornerRadius = new CornerRadius(9),
            Background = Brush("#F1F7FF"),
            BorderBrush = Brush("#E2ECFA"),
            BorderThickness = new Thickness(1),
            Child = Svg(data, 17, "#4B7FCC"),
        };
    }

    private enum BtnStyle { Primary, Secondary, Small, SmallPrimary, Link, SmallLink }

    private Button Btn(string text, Func<Task>? action, BtnStyle style = BtnStyle.Secondary)
    {
        var primary = style is BtnStyle.Primary or BtnStyle.SmallPrimary;
        var small = style is BtnStyle.Small or BtnStyle.SmallPrimary or BtnStyle.SmallLink;
        var link = style is BtnStyle.Link or BtnStyle.SmallLink;
        var button = new Button
        {
            Content = text,
            FontFamily = UiFont,
            FontSize = small ? 11.5 : 12.5,
            FontWeight = FontWeight.SemiBold,
            Height = link || small ? 28 : 34,
            MinHeight = 0,
            MinWidth = link ? 0 : small ? 84 : 120,
            Padding = link ? new Thickness(2, 0) : new Thickness(10, 0),
            CornerRadius = new CornerRadius(link ? 0 : small ? 8 : 10),
            Background = primary ? Gradient("#4A86EE", "#326BE0") : link ? Brushes.Transparent : Brush(CButton),
            BorderBrush = primary ? Brush("#2F63D8") : link ? Brushes.Transparent : Brush(CButtonLine),
            BorderThickness = new Thickness(link ? 0 : 1),
            Foreground = primary ? Brushes.White : link ? Brush("#4C6B96") : Brush(CAccent),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        if (action is not null)
            button.Click += async (_, _) => await RunAsync(action);
        return button;
    }

    private Button ActionButton(string text, Func<Task> action, bool primary = false)
        => Btn(text, action, primary ? BtnStyle.Primary : BtnStyle.Secondary);

    private static TextBlock Mini(string text, double size = 11)
        => Txt(text, size, CMini, FontWeight.Normal, size * 1.6, wrap: true);

    private static Border InputBox(string text, double height = 36)
    {
        return new Border
        {
            Height = height,
            Background = Brush("#F7FAFF"),
            BorderBrush = Brush("#D9E5F4"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(12, 0),
            Child = Txt(text, 12, "#33475F"),
        };
    }

    private static Control Field(string label, Control input)
    {
        var stack = new StackPanel { Margin = new Thickness(0, 0, 0, 6) };
        stack.Children.Add(Txt(label, 11.3, "#6B7F98", FontWeight.SemiBold, 11.3 * Line));
        stack.Children.Add(new Border { Height = 5 });
        stack.Children.Add(input);
        return stack;
    }

    private static Control KV(string label, string value)
        => KV(label, value, out _);

    private static Control KV(string label, string value, out TextBlock valueText)
    {
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(0, 3) };
        row.Children.Add(Txt(label, 11.3, CMuted, FontWeight.Normal, 11.3 * Line));
        valueText = Txt(value, 11.3, "#3B5478", FontWeight.SemiBold, 11.3 * Line);
        Grid.SetColumn(valueText, 1);
        row.Children.Add(valueText);
        return row;
    }

    private static Control StatusBar(Control left, Control right)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        left.VerticalAlignment = VerticalAlignment.Center;
        grid.Children.Add(left);
        right.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(right, 1);
        grid.Children.Add(right);
        var margin = new Thickness(0, 0, 0, 13);
        var result = new Grid { Margin = margin };
        result.Children.Add(new Border
        {
            Height = 50,
            Padding = new Thickness(13, 0),
            CornerRadius = new CornerRadius(12),
            BorderBrush = Brush("#DCE8F9"),
            BorderThickness = new Thickness(1),
            Background = Gradient("#F6FBFF", "#F7FBFF"),
            Child = grid,
        });
        return result;
    }
}
