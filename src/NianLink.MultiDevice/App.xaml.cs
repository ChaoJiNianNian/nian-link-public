using System.IO;
using System.Windows;
#if DISPLAY_LINK_CANDIDATE || PRODUCT_INSTALL
using DesktopToolbox.Core;
#endif

namespace NianLink.MultiDevice;

public partial class App : Application
{
#if DISPLAY_LINK_CANDIDATE
    private DataDirectoryLease? displayRootLease;
    private DataDirectoryLease? displayProfileLease;
#endif
#if PRODUCT_INSTALL
    private DataDirectoryLease? productProfileLease;
    private ProductInstanceLease? productInstanceLease;
    private ProductActivation? productActivation;
    private ProductSessionLease? productSessionLease;
#endif
    internal static bool IsDiscoveryPortableBuild =>
#if DISCOVERY_PORTABLE
        true;
#else
        false;
#endif

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool SetProcessDpiAwarenessContext(System.IntPtr value);

    protected override void OnStartup(StartupEventArgs e)
    {
        try { SetProcessDpiAwarenessContext(new System.IntPtr(-4)); } catch (System.Exception) { }
        base.OnStartup(e);
        var args = e.Args;
        var productEntry = false;
#if PRODUCT_INSTALL
        var productRole = AutoConnectionPolicy.Role(typeof(MainWindow).Assembly);
        var productProfileRoot = ProductPathPolicy.ProfileRoot;
        var productMutexPrefix = @"Local\NianLinkProduct";
#if PRODUCT_QA
        string productQaRoot;
        try
        {
            var qa = ProductQaPolicy.Read(typeof(MainWindow).Assembly);
            productQaRoot = qa.Root;
            productProfileRoot = Path.Combine(productQaRoot, "Profiles");
            productMutexPrefix = @"Local\NianLinkProductQa-" + qa.Id;
        }
        catch { Shutdown(-1); return; }
#endif
        // Installed builds never fall back to a development or display-test profile.
        {
            if (!ProductPathPolicy.TryResolveUnderRoot(args, productProfileRoot, System.AppContext.BaseDirectory, productRole, out var productArgs))
            {
#if !PRODUCT_QA
                MessageBox.Show(args is [] or ["--product"]
                    ? "未找到可用的键鼠组件或程序目录异常。请重新运行对应的年年互联安装程序，保留 App 与 Keyboard 文件夹。"
                    : "启动参数无效。请从开始菜单打开年年互联，或直接双击已安装的主程序。", "年年互联");
#endif
                Shutdown(1); return;
            }
            args = productArgs;
            productEntry = true;
            try
            {
                if (!ProductInstanceLease.TryAcquire(productMutexPrefix, productRole, out productInstanceLease))
                {
#if !PRODUCT_QA
                    if (!ProductActivation.Request(productMutexPrefix, productRole))
                        MessageBox.Show("年年互联已经运行，请从任务栏或托盘打开。", "年年互联");
#endif
                    Shutdown(); return;
                }
#if !PRODUCT_QA
                productActivation = new ProductActivation(productMutexPrefix, productRole, () =>
                    Dispatcher.BeginInvoke(new System.Action(() =>
                    {
                        if (!Dispatcher.HasShutdownStarted && MainWindow is MainWindow window && window.IsLoaded)
                            window.ShowMainWindow();
                    })));
#endif
            }
            catch (System.Exception error) when (error is System.UnauthorizedAccessException or IOException or System.Threading.WaitHandleCannotBeOpenedException)
            {
#if !PRODUCT_QA
                MessageBox.Show("无法安全检查程序运行状态，请关闭其他年年互联窗口后重试。", "年年互联");
#endif
                Shutdown(); return;
            }
        }
#endif
#if DISPLAY_LINK_CANDIDATE || DISCOVERY_PORTABLE
        var validatedDisplayLaunch = false;
#endif
#if DISPLAY_LINK_CANDIDATE
#if DISCOVERY_PORTABLE
        var validatedPortableDisplayLaunch = DisplayPortableLaunchPolicy.TryResolve(args, out var portableDisplayArgs);
        if (productEntry) validatedDisplayLaunch = true;
        else
        if (validatedPortableDisplayLaunch)
        {
            args = portableDisplayArgs;
            validatedDisplayLaunch = true;
        }
        else
#endif
        {
        if (!DisplayLinkPathPolicy.TryResolveLaunch(args, out var displayArgs))
        {
            MessageBox.Show("请使用显示联动测试包中的专用启动入口。", "年年互联 · 显示联动测试");
            Shutdown(); return;
        }
        try
        {
            displayRootLease = DataDirectoryLease.Acquire(DisplayLinkPathPolicy.ProfileRoot, createIfMissing: true);
            if (!DisplayLinkPathPolicy.ClaimProfileUnderRoot(displayArgs[0], DisplayLinkPathPolicy.ProfileRoot))
                throw new IOException("专用测试资料目录已存在但不属于此测试包。");
            displayProfileLease = DataDirectoryLease.Acquire(displayArgs[0]);
            if (!displayProfileLease.Exists) throw new IOException("无法确认专用测试资料目录。");
            args = displayArgs;
            validatedDisplayLaunch = true;
        }
        catch (System.Exception error) when (error is IOException or System.UnauthorizedAccessException or System.ArgumentException)
        {
            displayProfileLease?.Dispose(); displayRootLease?.Dispose();
            MessageBox.Show(error.Message, "年年互联 · 显示联动测试");
            Shutdown(); return;
        }
        }
#endif
#if DISCOVERY_PORTABLE
        var betaEntry = args.Length == 1 && args[0] == "--beta-portable";
        if (betaEntry && BetaPathPolicy.TryResolveLaunch(args, out var betaArgs)) args = betaArgs;
        if (!validatedDisplayLaunch && !productEntry && !CandidatePathPolicy.IsDiscoveryLaunch(args) && !(betaEntry && BetaPathPolicy.IsLaunch(args)))
        {
            MessageBox.Show("测试版需要正确的专用资料目录、配套核心和启动参数；请使用对应测试包中的启动入口。", "年年互联 · 发现便携测试");
            Shutdown(); return;
        }
#endif
        // Explicit paths ensure a developer cannot accidentally run this candidate
        // against the installed application's profile or bundled keyboard core.
        var discoveryPortable = args.Length == 3 && args[2] == "--discovery-portable";
#if DISPLAY_LINK_CANDIDATE
        var displayLinkCandidate = validatedDisplayLaunch;
#else
        var displayLinkCandidate = false;
#endif
#if DISCOVERY_PORTABLE
        var betaPortable = args.Length == 3 && args[2] == "--beta-portable";
#else
        var betaPortable = false;
#endif
        if ((!discoveryPortable && !betaPortable && !displayLinkCandidate && !productEntry && args.Length != 2) || !Path.IsPathFullyQualified(args[0]) || !Path.IsPathFullyQualified(args[1]))
        {
            MessageBox.Show("测试版需要指定独立资料目录和测试核心路径。", "年年互联 · 多设备测试");
            Shutdown(); return;
        }
        var root = Path.GetFullPath(args[0]);
        var engine = Path.GetFullPath(args[1]);
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if ((discoveryPortable && !CandidatePathPolicy.IsDiscoveryProfile(root)) ||
            !CandidatePathPolicy.IsIsolated(root, Path.Combine(local, "NianLinkMultiDeviceCandidate")) && (discoveryPortable || betaPortable || displayLinkCandidate) ||
            !CandidatePathPolicy.IsIsolated(root, Path.Combine(local, "NianLinkStandalone")) ||
            !CandidatePathPolicy.IsIsolated(root, Path.Combine(local, "DesktopToolbox")))
        {
#if !PRODUCT_QA
            MessageBox.Show(productEntry ? "无法安全访问本机资料目录。" : "测试版不能使用正式版资料目录。", productEntry ? "年年互联" : "年年互联 · 多设备测试");
#endif
            Shutdown(); return;
        }
#if DISCOVERY_PORTABLE
        if (!productEntry &&
#if DISPLAY_LINK_CANDIDATE
            (!displayLinkCandidate || validatedPortableDisplayLaunch) &&
#else
            !displayLinkCandidate &&
#endif
            !(betaPortable ? BetaPathPolicy.ClaimProfile(root) : CandidatePathPolicy.ClaimDiscoveryProfile(root)))
        {
            MessageBox.Show("发现测试资料目录已存在但不属于此包，或无法安全创建。", "年年互联 · 发现便携测试");
            Shutdown(); return;
        }
#endif
#if PRODUCT_INSTALL
        if (productEntry)
        {
            try
            {
                var productLockRoot = Path.Combine(Path.GetDirectoryName(productProfileRoot)!, "Locks");
                productSessionLease = ProductSessionLease.Acquire(productLockRoot, productRole);
                productProfileLease = ProductPathPolicy.ClaimUnderRoot(productProfileRoot, productRole);
            }
            catch (System.Exception error) when (error is IOException or InvalidDataException or System.UnauthorizedAccessException or System.ArgumentException)
            {
#if !PRODUCT_QA
                MessageBox.Show(error.Message, "年年互联");
#endif
                Shutdown(); return;
            }
#if PRODUCT_QA
            try { Shutdown(ProductQaPolicy.WaitForRelease(productQaRoot, productRole) ? 0 : 2); }
            catch { Shutdown(-1); }
            return;
#endif
        }
#endif
#if PRODUCT_INSTALL
        MainWindow = new MainWindow(root, engine, productEntry ? productRole : AutomaticPackageRole.Unknown);
#else
        MainWindow = new MainWindow(root, engine);
#endif
#if DISPLAY_LINK_CANDIDATE
        MainWindow.Title = productEntry ? "年年互联" : "年年互联 · 显示联动测试";
#elif DISCOVERY_PORTABLE
        MainWindow.Title = "年年互联 · 发现便携测试";
#endif
        MainWindow.Show();
    }
#if DISPLAY_LINK_CANDIDATE || PRODUCT_INSTALL
    protected override void OnExit(ExitEventArgs e)
    {
#if DISPLAY_LINK_CANDIDATE
        displayProfileLease?.Dispose();
        displayRootLease?.Dispose();
#endif
#if PRODUCT_INSTALL
        productProfileLease?.Dispose();
        productSessionLease?.Dispose();
        productActivation?.Dispose();
        productInstanceLease?.Dispose();
#endif
        base.OnExit(e);
    }
#endif
}
