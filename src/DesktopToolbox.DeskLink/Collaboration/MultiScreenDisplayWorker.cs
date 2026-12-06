using DesktopToolbox.DeskLink.Coordination;

namespace DesktopToolbox.DeskLink.Collaboration;

/// <summary>Paired peer polls only while explicitly allowed; acknowledgements may be retried without repeating a write.</summary>
public sealed class MultiScreenDisplayWorker
{
    private readonly CollaborationClient client;
    private readonly MultiPeerDisplayExecutor executor;
    private readonly Func<bool> permitted;
    private readonly Func<MultiPeerDisplayRequest, CancellationToken, Task<bool>>? authorizeCandidate;
    private readonly TimeSpan? candidateNetworkTimeout;
    private readonly SemaphoreSlim gate = new(1, 1);
    private (Guid Id, string Status)? pendingAcknowledgement;

    // The candidate session reads this only after PollAsync has returned or thrown.
    // A pending result can be retried without executing the physical operation again.
    internal bool HasPendingAcknowledgement => pendingAcknowledgement is not null;

    public MultiScreenDisplayWorker(CollaborationClient client, MultiPeerDisplayExecutor executor, Func<bool> permitted)
    {
        this.client = client ?? throw new ArgumentNullException(nameof(client));
        this.executor = executor ?? throw new ArgumentNullException(nameof(executor));
        this.permitted = permitted ?? throw new ArgumentNullException(nameof(permitted));
    }

    // Only the isolated candidate opts into fresh remote authorization.
    internal MultiScreenDisplayWorker(CollaborationClient client, MultiPeerDisplayExecutor executor, Func<bool> permitted,
        Func<MultiPeerDisplayRequest, CancellationToken, Task<bool>> authorizeCandidate, TimeSpan networkTimeout) : this(client, executor, permitted)
    {
        this.authorizeCandidate = authorizeCandidate ?? throw new ArgumentNullException(nameof(authorizeCandidate));
        if (networkTimeout <= TimeSpan.Zero || networkTimeout > TimeSpan.FromSeconds(30)) throw new ArgumentOutOfRangeException(nameof(networkTimeout));
        candidateNetworkTimeout = networkTimeout;
    }

    public async Task PollAsync(CancellationToken ct = default)
    {
        if (!await gate.WaitAsync(0, ct)) return;
        try
        {
            await AcknowledgeAsync(ct);
            var status = await NetworkAsync(token => client.GetStatusAsync(token, displayEpoch: IsPermitted() ? executor.Epoch : Guid.Empty), ct);
            var request = status.DisplayRequest;
            if (request is null) return;
            try
            {
                var result = authorizeCandidate is null
                    ? await executor.ExecuteAsync(request, ct, IsPermitted)
                    : await executor.ExecuteAuthorizedAsync(request, async token =>
                        IsPermitted() && await authorizeCandidate(request, token).ConfigureAwait(false) && IsPermitted(), ct);
                pendingAcknowledgement = (request.Id, result.Status);
            }
            catch (OperationCanceledException)
            {
                pendingAcknowledgement = (request.Id, "failed");
                throw;
            }
            await AcknowledgeAsync(ct);
        }
        finally { gate.Release(); }
    }

    public async Task DisableAsync(CancellationToken ct = default)
    {
        await gate.WaitAsync(ct);
        try { await AcknowledgeAsync(ct); await NetworkAsync(token => client.GetStatusAsync(token, displayEpoch: Guid.Empty), ct); }
        finally { gate.Release(); }
    }

    private async Task AcknowledgeAsync(CancellationToken ct)
    {
        if (pendingAcknowledgement is not { } acknowledgement) return;
        await NetworkAsync(async token => { await client.CompleteDisplayRequestAsync(acknowledgement.Id, acknowledgement.Status, token); return true; }, ct);
        pendingAcknowledgement = null;
    }

    // Only network operations get a deadline. In particular, this token must
    // not reach the physical display driver, which must be awaited to stop.
    private async Task<T> NetworkAsync<T>(Func<CancellationToken, Task<T>> action, CancellationToken ct)
    {
        if (candidateNetworkTimeout is not { } timeout) return await action(ct).ConfigureAwait(false);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(timeout);
        return await action(deadline.Token).ConfigureAwait(false);
    }
    private bool IsPermitted() { try { return !executor.HasUnresolvedOperation && permitted(); } catch (Exception) { return false; } }
}
