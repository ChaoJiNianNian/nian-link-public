using System;
using System.Threading.Tasks;

namespace NianLink.MultiDevice;

// Detaches a client from active UI use, but retains it until disposal actually
// succeeds. The owner serializes installation with retirement via lifecycle.
internal sealed class PeerDataRetirement<T> where T : class
{
    private readonly object gate = new();
    private readonly AsyncSingleFlight flight = new();
    private T? pending;
    internal T? Pending { get { lock (gate) return pending; } }
    internal bool HasPending => Pending is not null;

    internal Task RetireAsync(Func<T?> detachActive, Func<T, Task> close) => flight.RunAsync(async () =>
    {
        var value = Pending ?? detachActive();
        if (value is null) return;
        lock (gate) pending = value;
        await close(value);
        lock (gate) if (ReferenceEquals(pending, value)) pending = null;
    });
}
