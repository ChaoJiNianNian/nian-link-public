using System.Diagnostics;
using System.Runtime.InteropServices;

namespace DesktopToolbox.Mac.Services;

public static class MacPermissions
{
    public static void OpenAccessibility() => Open("x-apple.systempreferences:com.apple.preference.security?Privacy_Accessibility");
    public static void OpenScreenRecording() => Open("x-apple.systempreferences:com.apple.preference.security?Privacy_ScreenCapture");
    public static void OpenInputMonitoring() => Open("x-apple.systempreferences:com.apple.preference.security?Privacy_ListenEvent");
    public static void OpenPrivacy() => Open("x-apple.systempreferences:com.apple.preference.security?Privacy");

    /// <summary>辅助功能权限（AXIsProcessTrusted）。</summary>
    public static bool AccessibilityAllowed
    {
        get
        {
            try { return OperatingSystem.IsMacOS() && AXIsProcessTrusted(); }
            catch { return false; }
        }
    }

    /// <summary>屏幕录制权限（CGPreflightScreenCaptureAccess，不会弹出授权框）。</summary>
    public static bool ScreenRecordingAllowed
    {
        get
        {
            try { return OperatingSystem.IsMacOS() && CGPreflightScreenCaptureAccess(); }
            catch { return false; }
        }
    }

    private static void Open(string uri)
    {
        if (!OperatingSystem.IsMacOS()) throw new PlatformNotSupportedException("请在 Mac 上打开系统权限设置。");
        var start = new ProcessStartInfo("/usr/bin/open") { UseShellExecute = false };
        start.ArgumentList.Add(uri);
        using var process = Process.Start(start) ?? throw new IOException("无法打开系统设置，请手动打开隐私与安全性。");
    }

    [DllImport("/System/Library/Frameworks/ApplicationServices.framework/ApplicationServices", EntryPoint = "AXIsProcessTrusted")]
    private static extern bool AXIsProcessTrusted();

    [DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics", EntryPoint = "CGPreflightScreenCaptureAccess")]
    private static extern bool CGPreflightScreenCaptureAccess();
}
