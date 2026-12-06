using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

internal static class DpiBootstrap
{
    // Must run before WPF initializes so the window is laid out in real DIPs instead of being
    // bitmap-stretched by Windows (system scaling is 150% on the target laptop).
    [ModuleInitializer]
    internal static void Initialize()
    {
        try { SetProcessDpiAwarenessContext(new IntPtr(-4)); } catch (Exception) { }
    }

    [DllImport("user32.dll")]
    private static extern bool SetProcessDpiAwarenessContext(IntPtr value);
}
