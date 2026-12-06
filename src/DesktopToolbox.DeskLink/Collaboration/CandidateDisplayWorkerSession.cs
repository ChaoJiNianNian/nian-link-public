using DesktopToolbox.DeskLink.Coordination;

namespace DesktopToolbox.DeskLink.Collaboration;

// Isolated candidate only. A fresh session is required for every approved peer
// connection. The caller owns the client and may dispose it only after StopAsync.
// Successful stop does not assert that the physical screen was observed.
internal sealed class CandidateDisplayWorkerSession
{
    private readonly MultiScreenDisplayWorker worker;
    private readonly TimeSpan interval;
    private readonly SemaphoreSlim stopGate = new(1, 1);
    private readonly TaskCompletionSource stopSignal = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly object sync = new();
    private Task? loop;
    private bool uncertain;
    private int stopping;

    internal CandidateDisplayWorkerSession(CollaborationClient client, MultiPeerDisplayExecutor executor,
        Func<bool> permitted, TimeSpan interval)
    {
        ArgumentNullException.ThrowIfNull(permitted);
        if (interval <= TimeSpan.Zero || interval > TimeSpan.FromSeconds(30)) throw new ArgumentOutOfRangeException(nameof(interval));
        this.interval = interval;
        worker = new MultiScreenDisplayWorker(client, executor, () => Volatile.Read(ref stopping) == 0 && permitted(),
            async (request, ct) =>
            {
                // The receipt query is authenticated and bound to the same
                // candidate's queue. Any failure is denied by the executor.
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                deadline.CancelAfter(TimeSpan.FromSeconds(2));
                return await client.InspectDisplayReceiptAsync(request.Id, deadline.Token).ConfigureAwait(false) == "deliveredUnknown";
            }, TimeSpan.FromSeconds(2));
    }

    internal void Start()
    {
        lock (sync)
        {
            if (loop is not null || Volatile.Read(ref stopping) != 0) throw new InvalidOperationException("显示器会话已启动或已停止。");
            loop = RunAsync();
        }
    }

    // Cancellation limits only the caller's wait: it must not abandon an in-flight driver write.
    internal async Task<bool> StopAsync(CancellationToken ct)
    {
        Interlocked.Exchange(ref stopping, 1);
        stopSignal.TrySetResult();
        await stopGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            Task? active;
            lock (sync) active = loop;
            if (active is not null) await active.WaitAsync(ct).ConfigureAwait(false);
            // A lost status response may have delivered a command. A second
            // network request cannot make that unknown delivery safe.
            if (uncertain) return false;
            try { await worker.DisableAsync(ct).ConfigureAwait(false); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception) { return false; }
            return !uncertain && !worker.HasPendingAcknowledgement;
        }
        finally { stopGate.Release(); }
    }

    private async Task RunAsync()
    {
        while (Volatile.Read(ref stopping) == 0)
        {
            try { await worker.PollAsync().ConfigureAwait(false); }
            catch (Exception)
            {
                // A known completed write may retry its ACK. Any other transport
                // failure could have hidden a delivered command; fail closed.
                if (!worker.HasPendingAcknowledgement) { uncertain = true; return; }
            }
            if (Volatile.Read(ref stopping) != 0) break;
            await Task.WhenAny(Task.Delay(interval), stopSignal.Task).ConfigureAwait(false);
        }
    }
}
