using System;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace NianLink.MultiDevice;

/// <summary>Brings an already running product window to the foreground instead of only showing a
/// blocking message, so a double launch feels like one app with focus.</summary>
internal static class ProductActivation
{
    private const int SwRestore = 9;

    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr handle);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr handle, int command);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr handle);

    internal static bool ActivateExisting()
    {
        try
        {
            var current = Environment.ProcessId;
            foreach (var process in Process.GetProcesses())
            {
                try
                {
                    if (process.Id == current) continue;
                    if (!string.Equals(process.ProcessName, "NianLink.DiscoveryPortable", StringComparison.OrdinalIgnoreCase)) continue;
                    var handle = process.MainWindowHandle;
                    if (handle == IntPtr.Zero) continue;
                    if (IsIconic(handle)) ShowWindow(handle, SwRestore);
                    SetForegroundWindow(handle);
                    ShowWindow(handle, SwRestore);
                    return true;
                }
                catch (Exception) { }
                finally { process.Dispose(); }
            }
        }
        catch (Exception) { }
        return false;
    }
}
