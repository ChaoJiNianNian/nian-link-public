using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security;

namespace DesktopToolbox.Mac.Services;

/// <summary>登录时自动启动：通过用户的 LaunchAgents plist 实现，不修改系统级设置。</summary>
public static class MacAutoStart
{
    private const string Label = "com.nianlink.niandesklink";

    private static string PlistPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "LaunchAgents", Label + ".plist");

    public static bool IsEnabled()
    {
        try { return OperatingSystem.IsMacOS() && File.Exists(PlistPath); }
        catch { return false; }
    }

    public static void Set(bool enabled)
    {
        if (!OperatingSystem.IsMacOS()) throw new PlatformNotSupportedException("自动启动仅支持 Mac。");
        if (enabled) Enable(); else Disable();
    }

    private static void Enable()
    {
        var executable = Environment.ProcessPath ?? throw new InvalidOperationException("找不到应用可执行文件路径。");
        var directory = Path.GetDirectoryName(PlistPath) ?? throw new InvalidOperationException("找不到 LaunchAgents 目录。");
        Directory.CreateDirectory(directory);
        var plist = $"""
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
  <key>Label</key>
  <string>{Label}</string>
  <key>ProgramArguments</key>
  <array>
    <string>{SecurityElement.Escape(executable)}</string>
  </array>
  <key>RunAtLoad</key>
  <true/>
</dict>
</plist>
""";
        var temporary = PlistPath + ".tmp";
        File.WriteAllText(temporary, plist);
        File.Move(temporary, PlistPath, overwrite: true);
        RunLaunchctl("bootstrap", $"gui/{UserId()}", PlistPath);
        RunLaunchctl("enable", $"gui/{UserId()}/{Label}");
    }

    private static void Disable()
    {
        RunLaunchctl("bootout", $"gui/{UserId()}/{Label}");
        if (File.Exists(PlistPath)) File.Delete(PlistPath);
    }

    private static int UserId()
    {
        try { return (int)getuid(); }
        catch { return 0; }
    }

    [DllImport("libc", EntryPoint = "getuid")]
    private static extern uint getuid();

    private static void RunLaunchctl(string verb, string argument, string? path = null)
    {
        try
        {
            var start = new ProcessStartInfo("/bin/launchctl") { UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true };
            start.ArgumentList.Add(verb);
            start.ArgumentList.Add(argument);
            if (path is not null) start.ArgumentList.Add(path);
            using var process = Process.Start(start);
            process?.WaitForExit(3000);
        }
        catch
        {
            // launchctl 失败不影响 plist 状态；下次登录仍会加载（bootout 失败时残留的 job 会在注销后消失）。
        }
    }
}
