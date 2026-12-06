using System.Reflection;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Headless;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.VisualTree;
using DesktopToolbox.Mac.Views;

/// <summary>
/// Prototype comparison capture mode: renders the real Mac window page by page at 2x
/// (matching the 2x prototype PNGs) into an output directory, then exits.
/// Invoked from the command line as: Mac.MultiDeviceVisual --ui-capture /abs/output/dir
/// A fresh window is created per page so the requested client size is applied before the
/// first layout pass (headless windows cannot be reliably resized after Show()).
/// </summary>
internal static partial class Program
{
    // Logical window size per prototype page. Standard pages use the prototype frame height
    // (585.5 logical rounded to 586); the files page uses its 800px tall frame.
    private static readonly (string page, string file, int height)[] UiCapturePages =
    [
        ("设备", "Mac-设备", 586),
        ("画面", "Mac-画面", 586),
        ("发现与配对", "Mac-发现与配对", 586),
        ("键鼠", "Mac-键鼠", 586),
        ("设置与权限", "Mac-设置与权限", 586),
    ];

    private static Task RunUiCaptureAsync(IClassicDesktopStyleApplicationLifetime life)
    {
        var outDir = uiCaptureOutput;
        Directory.CreateDirectory(outDir);
        var report = new List<object>();
        try
        {
            foreach (var (page, file, height) in UiCapturePages)
            {
                var window = NewWindow(height, page);
                try
                {
                    Capture(window, page, file, outDir, report);
                }
                finally { window.Close(); }
            }

            // The files page has three prototype states: default thumbnails (m5a), one tile
            // selected with the preview pane (m5), and the dark large-image viewer (m5c).
            var files = NewWindow(800, "文件");
            try
            {
                InvokeHook(files, "CaptureSeedDemoSharedFolder");
                Capture(files, "文件", "Mac-文件-缩略图状态", outDir, report);
                if (InvokeHook(files, "CaptureSelectSharedItem", "封面.png"))
                {
                    files.UpdateLayout();
                    Capture(files, "文件", "Mac-文件", outDir, report);
                }
                if (InvokeHook(files, "CaptureOpenFileViewer", "照片.jpg"))
                {
                    files.UpdateLayout();
                    Capture(files, "文件", "Mac-文件-大图查看器", outDir, report);
                    InvokeHook(files, "CaptureCloseFileViewer");
                }
            }
            finally { files.Close(); }
            Console.WriteLine("CAPTURE=" + JsonSerializer.Serialize(report));
        }
        catch (Exception error)
        {
            Console.Error.WriteLine("UI capture failed: " + error);
            life.Shutdown(2);
            return Task.CompletedTask;
        }
        life.Shutdown(0);
        return Task.CompletedTask;
    }

    private static void Pump()
    {
        for (var i = 0; i < 10; i++)
        {
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        }
    }

    private static MacMultiDeviceWindow NewWindow(int logicalHeight, string? page = null)
    {
        var window = new MacMultiDeviceWindow(Path.Combine(AppContext.BaseDirectory, "ui-capture-profile"), true, new FakeVault(), page ?? "设备")
        { RequestedThemeVariant = ThemeVariant.Light, ShowInTaskbar = false };
        Avalonia.Headless.HeadlessWindowExtensions.SetRenderScaling(window, 2.0);
        window.Width = 1000;
        window.Height = logicalHeight;
        window.Show();
        window.UpdateLayout();
        InvokeHook(window, "CaptureApplyPrototypeState");
        window.UpdateLayout();
        var buttons = window.GetVisualDescendants().OfType<Button>()
            .Select(b => (b.Tag as string) + ":" + (b.Content as string ?? b.Content?.GetType().Name ?? ""))
            .ToArray();
        Console.WriteLine("BUTTONS=" + string.Join(" | ", buttons));
        return window;
    }

    private static bool InvokeHook(MacMultiDeviceWindow window, string method, params object?[] args)
    {
        var info = typeof(MacMultiDeviceWindow).GetMethod(method, BindingFlags.Public | BindingFlags.Instance);
        if (info is null) { Console.WriteLine("HOOK-MISSING=" + method); return false; }
        info.Invoke(window, args);
        return true;
    }

    private static void Navigate(MacMultiDeviceWindow window, string page)
    {
        var nav = window.GetVisualDescendants().OfType<Button>().FirstOrDefault(x => (x.Tag as string) == page);
        if (nav is not null)
            nav.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        else
        {
            // Before the window is shown the visual tree has no descendants yet; drive the
            // real navigation handler directly so the page is selected pre-Show.
            var method = typeof(MacMultiDeviceWindow).GetMethod("NavigateTo", BindingFlags.NonPublic | BindingFlags.Instance)
                ?? throw new InvalidOperationException("NavigateTo missing");
            method.Invoke(window, [page]);
        }
        window.UpdateLayout();
        var scroll = window.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault(s => s.Name == "MacCandidatePageScroll");
        if (scroll is not null) scroll.Offset = new Vector(0, 0);
        window.UpdateLayout();
    }

    private static void Capture(MacMultiDeviceWindow window, string page, string file, string outDir, List<object> report)
    {
        window.UpdateLayout();
        var scroll = window.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault(s => s.Name == "MacCandidatePageScroll");
        if (scroll is not null) scroll.Offset = new Vector(0, 0);
        window.UpdateLayout();
        Pump();
        var path = Path.Combine(outDir, file + ".png");
        Pump();
        using var frame = Avalonia.Headless.HeadlessWindowExtensions.CaptureRenderedFrame(window)
            ?? throw new InvalidOperationException("CaptureRenderedFrame returned null");
        var width = frame.PixelSize.Width;
        var height = frame.PixelSize.Height;
        frame.Save(path);
        report.Add(new
        {
            page, file, path,
            logical = new[] { window.Bounds.Width, window.Bounds.Height },
            pixels = new[] { width, height },
            scrollExtent = scroll?.Extent.ToString(),
            scrollViewport = scroll?.Viewport.ToString(),
        });
    }
}