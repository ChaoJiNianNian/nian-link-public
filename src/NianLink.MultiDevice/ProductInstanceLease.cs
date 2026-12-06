using System;
using System.Threading;

namespace NianLink.MultiDevice;

internal sealed class ProductInstanceLease : IDisposable
{
    private readonly Mutex mutex;
    private ProductInstanceLease(Mutex mutex) => this.mutex = mutex;

    internal static bool TryAcquire(string prefix, AutomaticPackageRole role, out ProductInstanceLease? lease)
    {
        lease = null;
        if (role is not (AutomaticPackageRole.Host or AutomaticPackageRole.Peer)) return false;
        var mutex = new Mutex(initiallyOwned: true, prefix + "-" + role, out var created);
        if (!created) { mutex.Dispose(); return false; }
        lease = new ProductInstanceLease(mutex);
        return true;
    }

    public void Dispose() { mutex.ReleaseMutex(); mutex.Dispose(); }
}
