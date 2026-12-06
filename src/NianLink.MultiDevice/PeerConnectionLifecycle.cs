using System;
using System.Threading;
using System.Threading.Tasks;

namespace NianLink.MultiDevice;

// Serializes session changes while letting stop invalidate an in-flight start immediately.
internal sealed class PeerConnectionLifecycle
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly object pairingGate = new();
    private int starts;
    private bool pairing;
    private long generation;
    private int closing;
#if PEER_LIFECYCLE_TESTS
    internal Action? StartRegisteredForTesting { get; set; }
    internal Action? StopInvalidatedForTesting { get; set; }
#endif

    internal Task StartAsync(Func<Func<bool>, Task> start) => StartWithResultAsync(async current => { await start(current); return current(); });

    internal async Task<bool> StartWithResultAsync(Func<Func<bool>, Task<bool>> start)
    {
        long observed;
        lock (pairingGate)
        {
            if (pairing || Volatile.Read(ref closing) != 0) return false;
            starts++;
#if PEER_LIFECYCLE_TESTS
            StartRegisteredForTesting?.Invoke();
#endif
            observed = Interlocked.Read(ref generation);
        }
        try
        {
            await gate.WaitAsync();
            try
            {
                bool Current() => Volatile.Read(ref closing) == 0 && Interlocked.Read(ref generation) == observed;
                return Current() && await start(Current) && Current();
            }
            finally { gate.Release(); }
        }
        finally { lock (pairingGate) starts--; }
    }

    internal IDisposable? TryBeginPairing()
    {
        lock (pairingGate)
        {
            if (pairing || starts != 0 || Volatile.Read(ref closing) != 0) return null;
            pairing = true;
            return new PairingLease(this);
        }
    }

#if PEER_LOCAL_REVOCATION_RESEARCH || PEER_LOCAL_REVOCATION_PRODUCT
#if PEER_LOCAL_REVOCATION_RESEARCH
    internal Action? BeforeResearchGateReleaseForTesting { get; set; }
    internal Action? BeforeResearchCloseLockForTesting { get; set; }
    // Isolated experiment: the final synchronous commit is serialized with
    // StopAsync's generation increment, while the lifecycle gate excludes owner
    // start/stop work. It does not itself bind a UI owner or authorize cleanup.
    internal async Task<bool> RunPairingCommitResearchAsync(Func<Func<Action, bool>, Task<bool>> work)
    {
        long observed;
        lock (pairingGate)
        {
            if (pairing || starts != 0 || Volatile.Read(ref closing) != 0) return false;
            pairing = true;
            observed = Interlocked.Read(ref generation);
        }
        var active = true;
        var committed = false;
        try
        {
            await gate.WaitAsync();
            try
            {
                bool TryCommit(Action commit)
                {
                    ArgumentNullException.ThrowIfNull(commit);
                    lock (pairingGate)
                    {
                        if (!active || committed || Volatile.Read(ref closing) != 0 || Interlocked.Read(ref generation) != observed) return false;
                        committed = true;
                        commit();
                        return true;
                    }
                }
                return await work(TryCommit);
            }
            finally
            {
                lock (pairingGate) active = false;
                try { BeforeResearchGateReleaseForTesting?.Invoke(); }
                finally { gate.Release(); }
            }
        }
        finally { lock (pairingGate) { active = false; pairing = false; } }
    }
#endif

    // Two ordered, synchronous commit points: publishing the fail-closed marker
    // and publishing completion. Stop/close is linearized against each point.
    internal async Task<bool> RunPairingTransactionResearchAsync(Func<Func<Action, bool>, Func<Action, bool>, Task<bool>> work)
    {
        long observed;
        lock (pairingGate)
        {
            if (pairing || starts != 0 || Volatile.Read(ref closing) != 0) return false;
            pairing = true; observed = Interlocked.Read(ref generation);
        }
        var active = true; var phase = 0;
        try
        {
            await gate.WaitAsync();
            try
            {
                bool Commit(int expected, Action action)
                {
                    ArgumentNullException.ThrowIfNull(action);
                    lock (pairingGate)
                    {
                        if (!active || phase != expected || Volatile.Read(ref closing) != 0 || Interlocked.Read(ref generation) != observed) return false;
                        phase++; action(); return true;
                    }
                }
                return await work(action => Commit(0, action), action => Commit(1, action));
            }
            finally { lock (pairingGate) active = false; gate.Release(); }
        }
        finally { lock (pairingGate) { active = false; pairing = false; } }
    }
#endif

    private sealed class PairingLease(PeerConnectionLifecycle owner) : IDisposable
    {
        private PeerConnectionLifecycle? current = owner;
        public void Dispose()
        {
            var target = Interlocked.Exchange(ref current, null);
            if (target is not null) lock (target.pairingGate) target.pairing = false;
        }
    }

    internal async Task StopAsync(Func<Task> stop)
    {
        lock (pairingGate) Interlocked.Increment(ref generation);
#if PEER_LIFECYCLE_TESTS
        StopInvalidatedForTesting?.Invoke();
#endif
        await gate.WaitAsync();
        try { await stop(); }
        finally { gate.Release(); }
    }

    internal Task CloseAsync(Func<Task> close)
    {
#if PEER_LOCAL_REVOCATION_RESEARCH || PEER_LOCAL_REVOCATION_PRODUCT
#if PEER_LOCAL_REVOCATION_RESEARCH
        BeforeResearchCloseLockForTesting?.Invoke();
#endif
        lock (pairingGate) Interlocked.Exchange(ref closing, 1);
#else
        Interlocked.Exchange(ref closing, 1);
#endif
        return StopAsync(close);
    }

    internal void CancelClose()
    {
#if PEER_LOCAL_REVOCATION_RESEARCH || PEER_LOCAL_REVOCATION_PRODUCT
        lock (pairingGate) Interlocked.Exchange(ref closing, 0);
#else
        Interlocked.Exchange(ref closing, 0);
#endif
    }
}

internal static class PeerStartFailureCleanup
{
    internal static async Task RunAsync(Func<Task> disposeUpload, Func<Task> disposeData, Func<Task> disposeCandidate)
    {
        try
        {
            try { await disposeUpload(); }
            finally { await disposeData(); }
        }
        finally { await disposeCandidate(); }
    }
}
