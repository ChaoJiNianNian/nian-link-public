#if NIAN_EDGE_RESEARCH && DISPLAY_LINK_CANDIDATE && NIAN_EDGE_SYNTHETIC_FIXTURE
namespace DesktopToolbox.DeskLink;

public sealed partial class MultiPeerRuntime
{
    private SyntheticEdgeLease? activeSyntheticEdge;

    // Fixture-only state. Locally closed is distinct from a remote seal ACK.
    internal sealed class SyntheticEdgeLease
    {
        private readonly EdgeCapabilityReadEvidence evidence;
        private readonly Func<string, long, long, bool> currentUnderGate;
        private readonly Func<bool> transitionContextUnderGate;
        private readonly string operation;
        internal string Host { get; }
        internal string Peer { get; }
        private sealed record Position(string Focus, long Revision, long StateVersion);
        private Position position;
        private readonly TaskCompletionSource<bool> revoked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int locallyOpen = 1, revokeStarted, inFlight;
        internal SyntheticEdgeLease(EdgeCapabilityReadEvidence evidence, string operation, Func<string, long, long, bool> currentUnderGate,
            Func<bool> transitionContextUnderGate,
            string host, string peer, long revision, long stateVersion)
        { this.evidence = evidence; this.operation = operation; this.currentUnderGate = currentUnderGate; this.transitionContextUnderGate = transitionContextUnderGate; Host = host; Peer = peer; position = new(host, revision, stateVersion); }
        internal bool IsLocallyOpen => Volatile.Read(ref locallyOpen) != 0;
        internal Task<bool> RevocationConfirmed => revoked.Task;
        internal long Session { get; set; }
        internal bool InFlight => Volatile.Read(ref inFlight) != 0;
        internal string CurrentFocus => Volatile.Read(ref position).Focus;
        internal long ExpectedRevision => Volatile.Read(ref position).Revision;
        internal bool CurrentUnderGate() { var p = Volatile.Read(ref position); return currentUnderGate(p.Focus, p.Revision, p.StateVersion); }
        internal bool CurrentDuringTransitionUnderGate() => transitionContextUnderGate() && evidence.IsFixtureConnectionCurrent();
        internal bool CurrentAtManagerGate() { var p = Volatile.Read(ref position); return IsLocallyOpen && evidence.IsCurrent(p.Focus, Peer, p.Revision, p.StateVersion); }
        internal bool RefreshForCommit(long version)
        {
            var p = Volatile.Read(ref position);
            if (!IsLocallyOpen || !evidence.IsCurrent(p.Focus, Peer, p.Revision, version)) return false;
            Volatile.Write(ref position, p with { StateVersion = version });
            return IsLocallyOpen;
        }
        internal bool BeginTransition() => Interlocked.CompareExchange(ref inFlight, 1, 0) == 0;
        internal void EndTransition() => Volatile.Write(ref inFlight, 0);
        internal bool FinishTransition(string focus, long revision, long version)
        {
            if (!IsLocallyOpen || !evidence.IsCurrent(focus, Peer, revision, version)) return false;
            Volatile.Write(ref position, new Position(focus, revision, version));
            return IsLocallyOpen;
        }
        internal Task<SyntheticEdgeReply> SendAsync(SyntheticEdgeRequest request, CancellationToken ct) => evidence.SendFixtureAsync(request, ct);
        internal void RequestRevoke()
        {
            Interlocked.Exchange(ref locallyOpen, 0);
            if (Interlocked.Exchange(ref revokeStarted, 1) != 0) return;
            _ = Task.Run(async () =>
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                try
                {
                    var reply = await evidence.SendFixtureAsync(new SyntheticEdgeRequest("fixture-revoke", OperationId: operation), timeout.Token).ConfigureAwait(false);
                    revoked.TrySetResult(reply.Ok && !reply.Active);
                }
                catch (Exception) { revoked.TrySetResult(false); }
            });
        }
    }

    // This sample uses polling for passive fixture changes. It cannot make
    // real cross-process revocation atomic and must never enable real input.
    internal async Task<SyntheticEdgeLease> BeginSyntheticEdgeForResearchAsync(string peer, string operation, CancellationToken ct = default)
    {
        if (operation is not { Length: 32 } || operation.All(c => c == '0') ||
            operation.Any(c => c is not (>= '0' and <= '9') and not (>= 'a' and <= 'f')))
            throw new ArgumentException("Invalid synthetic operation identifier.", nameof(operation));
        var snapshot = await CaptureConfirmedEdgeReadAsync(peer, ct).ConfigureAwait(false);
        if (!snapshot.Capabilities.Supported || !snapshot.Capabilities.Research || snapshot.Capabilities.Available || snapshot.Capabilities.Active)
            throw new InvalidOperationException("Synthetic edge fixture is unavailable.");
        var lease = new SyntheticEdgeLease(snapshot.Evidence, operation, snapshot.CurrentUnderGate, snapshot.ContextDuringTransitionUnderGate,
            hostName, peer, snapshot.Revision, snapshot.StateVersion);
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (activeSyntheticEdge is { } previous &&
                (previous.IsLocallyOpen || !previous.RevocationConfirmed.IsCompletedSuccessfully || !previous.RevocationConfirmed.Result))
                throw new InvalidOperationException("Previous synthetic revocation is not confirmed.");
            if (!lease.CurrentUnderGate()) throw new InvalidOperationException("Synthetic authority changed before begin.");
            activeSyntheticEdge = lease;
        }
        finally { gate.Release(); }
        // The begin reply itself may be delayed while the fixture has already
        // accepted it, so watch immediately after registering this lease.
        _ = WatchSyntheticEdgeAsync(lease, snapshot);
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, snapshot.Lifetime.Token);
            var reply = await snapshot.Evidence.SendFixtureAsync(new SyntheticEdgeRequest("fixture-begin", OperationId: operation, Target: peer), linked.Token).ConfigureAwait(false);
            if (!reply.Ok || !reply.Active || reply.Session <= 0) throw new InvalidOperationException("Synthetic begin was refused.");
            await gate.WaitAsync(linked.Token).ConfigureAwait(false);
            try
            {
                if (!ReferenceEquals(activeSyntheticEdge, lease) || !lease.IsLocallyOpen || !lease.CurrentUnderGate())
                    throw new InvalidOperationException("Synthetic authority changed during begin.");
                lease.Session = reply.Session;
            }
            finally { gate.Release(); }
            return lease;
        }
        catch { lease.RequestRevoke(); throw; }
    }

    // No actual keyboard event is generated. This fixture-only command is
    // bound to the same captured connection and fences stale local proof.
    internal async Task<bool> ArmSyntheticEdgeForResearchAsync(SyntheticEdgeLease lease, long ticket, string from, string to, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(lease);
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!ReferenceEquals(activeSyntheticEdge, lease) || !lease.IsLocallyOpen || lease.Session <= 0 || lease.InFlight ||
                from != lease.CurrentFocus || to != (from == lease.Host ? lease.Peer : lease.Host) || !lease.CurrentUnderGate())
            { lease.RequestRevoke(); return false; }
        }
        finally { gate.Release(); }
        try
        {
            var reply = await lease.SendAsync(new SyntheticEdgeRequest("fixture-arm", Session: lease.Session, Ticket: ticket, From: from, To: to), ct).ConfigureAwait(false);
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (!ReferenceEquals(activeSyntheticEdge, lease) || !lease.IsLocallyOpen || !lease.CurrentUnderGate())
                { lease.RequestRevoke(); return false; }
                return reply.Ok;
            }
            finally { gate.Release(); }
        }
        catch { lease.RequestRevoke(); throw; }
    }

    // Fixture-only: the native queue atomically removes an owner-bound event;
    // the real manager then performs its existing conditional switch path.
    internal async Task<DeskLinkSwitchResult?> DispatchSyntheticEdgeForResearchAsync(SyntheticEdgeLease lease, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(lease);
        SyntheticEdgeReply request;
        try { request = await lease.SendAsync(new SyntheticEdgeRequest("edge-poll", Session: lease.Session), ct).ConfigureAwait(false); }
        catch { lease.RequestRevoke(); throw; }
        if (!request.Ok) { lease.RequestRevoke(); return null; }
        if (!request.HasEvent) return null;
        var completed = false;
        try
        {
            await gate.WaitAsync(ct).ConfigureAwait(false);
            Coordination.MultiPeerPreviewManager manager;
            CandidateExecutionReview.GrantCheckedAnchor display;
            IMultiPeerKeyboard capturedKeyboard;
            long displayGeneration;
            string source, target;
            long expectedRevision;
            try
            {
                source = lease.CurrentFocus;
                target = source == lease.Host ? lease.Peer : lease.Host;
                expectedRevision = lease.ExpectedRevision;
                if (!ReferenceEquals(activeSyntheticEdge, lease) || !lease.IsLocallyOpen || !lease.CurrentUnderGate() ||
                    !request.Active || request.Session != lease.Session || request.Focus != source || request.Revision != expectedRevision ||
                    request.From != source || request.To != target || request.Ticket <= 0 || previewManager is null ||
                    activeHostAnchorDisplay is not CandidateExecutionReview.GrantCheckedAnchor checkedDisplay || keyboard is null ||
                    !lease.BeginTransition())
                { lease.RequestRevoke(); return null; }
                manager = previewManager;
                display = checkedDisplay;
                capturedKeyboard = keyboard;
                displayGeneration = display.CompletedGeneration;
            }
            finally { gate.Release(); }
            long committedRevision = -1;
            var result = await manager.SwitchEdgeFixtureAsync(lease.Host, target, source, expectedRevision,
                lease.CurrentAtManagerGate, ct, CommitSyntheticAsync).ConfigureAwait(false);
            if (!result.InputTransferred || result.VideoStatus is not ("acceptedUnverified" or "verified")) return result;
            var state = await capturedKeyboard.GetStateAsync(ct).ConfigureAwait(false);
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (!ReferenceEquals(activeSyntheticEdge, lease) || !ReferenceEquals(activeHostAnchorDisplay, display) ||
                    !ReferenceEquals(keyboard, capturedKeyboard) || !lease.IsLocallyOpen || !lease.CurrentDuringTransitionUnderGate() ||
                    display.HasUnresolvedOperation || display.CompletedGeneration <= displayGeneration || display.LastCompletedTarget != target ||
                    state.ActiveComputer != target || state.Revision != committedRevision ||
                    !lease.FinishTransition(target, state.Revision, state.SessionStateVersion)) return null;
            }
            finally { gate.Release(); }
            // This fixture-only acknowledgment represents a completed fake display
            // operation, never proof that real video is visible.
            var settled = await lease.SendAsync(new SyntheticEdgeRequest("fixture-confirm-display", Session: lease.Session, Ticket: request.Ticket), ct).ConfigureAwait(false);
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (!settled.Ok || !settled.Active || !ReferenceEquals(activeSyntheticEdge, lease) ||
                    !lease.IsLocallyOpen || !lease.CurrentUnderGate()) return null;
                completed = true;
                return result;
            }
            finally { gate.Release(); }

            async Task<DeskLinkSwitchResult> CommitSyntheticAsync(string destination, string expected, long revision, long version, CancellationToken token)
            {
                if (!lease.RefreshForCommit(version) || destination != target || expected != source || revision != expectedRevision)
                    throw new InvalidOperationException("Synthetic edge authorization changed before commit.");
                var reply = await lease.SendAsync(new SyntheticEdgeRequest("edge-commit", Session: lease.Session, Ticket: request.Ticket,
                    From: expected, To: destination, ExpectedRevision: revision), token).ConfigureAwait(false);
                var confirmed = reply.Ok && reply.Active && reply.Session == lease.Session && reply.Focus == destination && reply.Revision > revision;
                if (confirmed) committedRevision = reply.Revision;
                return new DeskLinkSwitchResult { Ok = confirmed, InputTransferred = confirmed, ActiveComputer = reply.Focus,
                    Target = destination, Error = confirmed ? null : "Synthetic edge commit was not confirmed." };
            }
        }
        finally { if (!completed) lease.RequestRevoke(); lease.EndTransition(); }
    }

    private async Task WatchSyntheticEdgeAsync(SyntheticEdgeLease lease, ConfirmedEdgeRead snapshot)
    {
        try
        {
            while (lease.IsLocallyOpen)
            {
                await Task.Delay(50, snapshot.Lifetime.Token).ConfigureAwait(false);
                await gate.WaitAsync(snapshot.Lifetime.Token).ConfigureAwait(false);
                try
                {
                    if (!ReferenceEquals(activeSyntheticEdge, lease) ||
                        !(lease.InFlight ? lease.CurrentDuringTransitionUnderGate() : lease.CurrentUnderGate())) lease.RequestRevoke();
                }
                finally { gate.Release(); }
            }
        }
        catch (Exception)
        { lease.RequestRevoke(); }
    }

    // Caller already holds the runtime gate. No IPC is awaited under the gate.
    private void FenceSyntheticEdgeUnderGate() => activeSyntheticEdge?.RequestRevoke();
}
#endif
