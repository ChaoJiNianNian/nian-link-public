using System;
using System.Threading;

namespace NianLink.MultiDevice;

// A hidden WPF window has no discoverable MainWindowHandle. Signal the owner
// of this role in the current session, including when both roles are running.
[System.Runtime.Versioning.SupportedOSPlatform("windows")]
internal sealed class ProductActivation : IDisposable
{
    private readonly EventWaitHandle signal;
    private readonly RegisteredWaitHandle registration;

    private static string Name(string prefix, AutomaticPackageRole role) => $"{prefix}-{role}-Show";

    internal ProductActivation(string prefix, AutomaticPackageRole role, Action show)
    {
        signal = new EventWaitHandle(false, EventResetMode.AutoReset, Name(prefix, role));
        registration = ThreadPool.RegisterWaitForSingleObject(signal, (_, _) => show(), null, Timeout.Infinite, false);
    }

    internal static bool Request(string prefix, AutomaticPackageRole role)
    {
        if (!EventWaitHandle.TryOpenExisting(Name(prefix, role), out var existing)) return false;
        using (existing) return existing.Set();
    }

    public void Dispose()
    {
        registration.Unregister(null);
        signal.Dispose();
    }
}
