namespace DesktopToolbox.DeskLink.Collaboration;

public sealed partial class CollaborationClient
{
    private readonly object operationGate = new();
    private readonly CancellationTokenSource operationStop = new();
    private TaskCompletionSource? operationDrained;
    private int operationCount;
    private Task? shutdownTask;
    private static readonly TimeSpan DrainTimeout = TimeSpan.FromSeconds(5);

    // A lease spans the entire public operation, including streaming or local
    // transfer work between requests. It never grants authority on the peer.
    internal OperationLease BeginOperation(CancellationToken caller)
    {
        lock (operationGate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            var token = CancellationTokenSource.CreateLinkedTokenSource(caller, operationStop.Token);
            if (operationCount++ == 0) operationDrained = new(TaskCreationOptions.RunContinuationsAsynchronously);
            return new OperationLease(this, token);
        }
    }

    internal sealed class OperationLease : IDisposable
    {
        private CollaborationClient? owner;
        private readonly CancellationTokenSource token;
        internal OperationLease(CollaborationClient owner, CancellationTokenSource token) { this.owner = owner; this.token = token; }
        internal CancellationToken Token => token.Token;
        public void Dispose()
        {
            var current = Interlocked.Exchange(ref owner, null);
            if (current is null) return;
            token.Dispose();
            lock (current.operationGate)
                if (--current.operationCount == 0) current.operationDrained!.TrySetResult();
        }
    }

    public async ValueTask DisposeAsync()
    {
        Task shutdown;
        lock (operationGate)
        {
            if (shutdownTask is null)
            {
                disposed = true;
                var drain = operationCount == 0 ? Task.CompletedTask : operationDrained!.Task;
                // Do not invoke cancellation callbacks while holding operationGate.
                shutdownTask = Task.Run(async () =>
                {
                    List<Exception>? errors = null;
                    try { await operationStop.CancelAsync().ConfigureAwait(false); }
                    catch (Exception error) { (errors ??= []).Add(error); }
                    try { livePreview.Stop(); }
                    catch (Exception error) { (errors ??= []).Add(error); }
                    await drain.ConfigureAwait(false);
                    if (errors is not null) throw new AggregateException("协作连接停止未完成。", errors);
                });
            }
            shutdown = shutdownTask;
        }
        // A provider can ignore cancellation. Preserve the same pending task so
        // the owner can retry waiting; timeout is not proof of a completed stop.
        await shutdown.WaitAsync(DrainTimeout).ConfigureAwait(false);
    }
}
