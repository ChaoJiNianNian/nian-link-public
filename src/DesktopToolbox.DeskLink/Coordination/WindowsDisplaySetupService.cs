#if DISPLAY_LINK_CANDIDATE
using DesktopToolbox.DeskLink.Collaboration;

namespace DesktopToolbox.DeskLink.Coordination;

// Setup snapshots are display-only data, not proof of screen identity or permission to write.
internal sealed record WindowsDisplaySetupSelection(string MonitorId, uint Input, IReadOnlyList<uint> Inputs);

internal sealed class WindowsDisplaySetupHostService(DisplayOfferCandidate candidate, Func<bool> isCurrent)
{
    private readonly DisplayOfferCandidate candidate = candidate ?? throw new ArgumentNullException(nameof(candidate));
    private readonly Func<bool> isCurrent = isCurrent ?? throw new ArgumentNullException(nameof(isCurrent));
    private WindowsDisplaySetupInvitation? invitation;
    private readonly SemaphoreSlim beginGate = new(1, 1);
    private readonly object cancellationGate = new();
    private Guid? cancellationId;
    private bool cancellationCompleted;
    private int stopped;

    // This is only a one-use, short-lived provenance for a disabled draft.
    // The candidate must independently verify and claim the exact snapshot;
    // constructing another wrapper cannot invent or reuse a remote proposal.
    internal sealed class ConfirmedDraft
    {
        private readonly WindowsDisplaySetupHostService owner;
        internal DisplayOfferCandidate Candidate => owner.candidate;
        internal DisplayOfferSnapshot Offer { get; }
        internal bool BelongsTo(WindowsDisplaySetupHostService expected) => ReferenceEquals(owner, expected);
        private int consumed;
        internal ConfirmedDraft(WindowsDisplaySetupHostService owner, DisplayOfferSnapshot offer)
        { this.owner = owner; Offer = offer; }
        internal void Claim()
        {
            if (Interlocked.Exchange(ref consumed, 1) != 0)
                throw new InvalidOperationException("显示器核对结果已使用，请重新核对。");
        }
        internal async Task<bool> IsCurrentAsync(CancellationToken ct, bool claim = false)
        {
            try
            {
                owner.RequireCurrent();
                var invitation = owner.RequireInvitation();
                owner.RequireOffer(invitation, Offer);
                return await Candidate.IsConfirmedDraftCurrentAsync(Offer, ct, claim).ConfigureAwait(false);
            }
            catch (Exception error) when (error is InvalidOperationException or UnauthorizedAccessException or ObjectDisposedException)
            { return false; }
        }
    }

    private void RequireCurrent()
    {
        bool current;
        try { current = isCurrent(); } catch (Exception) { current = false; }
        if (Volatile.Read(ref stopped) != 0 || !current) throw new InvalidOperationException("显示器设置会话已变化，请重新确认。");
    }

    internal async Task<WindowsDisplaySetupInvitation> BeginAsync(string screenId, bool userApproved, CancellationToken ct = default)
    {
        RequireCurrent();
        await beginGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            RequireCurrent();
            var result = await candidate.BeginWindowsSetupAsync(screenId, userApproved, ct).ConfigureAwait(false);
            // Keep the exact invitation even if an owner concurrently stops;
            // cancellation must be able to remove a successfully issued invite.
            Volatile.Write(ref invitation, result);
            RequireCurrent(); return result;
        }
        finally { beginGate.Release(); }
    }

    // Invalidate synchronously even when the UI's current callback is already
    // false. A canceled wait leaves the candidate fenced until retry completes.
    internal async Task<bool> CancelAsync(CancellationToken ct = default)
    {
        Guid id;
        lock (cancellationGate)
        {
            if (cancellationCompleted) return true;
            Volatile.Write(ref stopped, 1);
            cancellationId ??= candidate.RegisterHostSetupCancellation();
            id = cancellationId.Value;
        }
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(2));
        try { await beginGate.WaitAsync(timeout.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) { return false; }
        try
        {
            lock (cancellationGate) if (cancellationId != id) return true;
            try { await candidate.CompleteHostSetupCancellationAsync(id, Volatile.Read(ref invitation), timeout.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return false; }
            lock (cancellationGate) if (cancellationId == id) { cancellationId = null; cancellationCompleted = true; }
            return true;
        }
        finally { beginGate.Release(); }
    }

    private WindowsDisplaySetupInvitation RequireInvitation() => Volatile.Read(ref invitation)
        ?? throw new InvalidOperationException("尚未发起显示器设置。");

    private void RequireOffer(WindowsDisplaySetupInvitation expected, DisplayOfferSnapshot? offer)
    {
        RequireCurrent();
        if (!ReferenceEquals(Volatile.Read(ref invitation), expected) || offer is null || offer.SetupNonce != expected.Nonce ||
            offer.Epoch != expected.Epoch || offer.ScreenId != expected.ScreenId || offer.SelectedInput is null)
            throw new InvalidOperationException("显示器设置邀请或提议已变化。");
    }

    internal async Task<DisplayOfferSnapshot?> InspectAsync(CancellationToken ct = default)
    {
        RequireCurrent(); var expected = RequireInvitation(); var result = await candidate.InspectAsync(ct).ConfigureAwait(false);
        RequireCurrent();
        if (result is not null) RequireOffer(expected, result);
        else if (!ReferenceEquals(Volatile.Read(ref invitation), expected)) throw new InvalidOperationException("显示器设置邀请已变化。");
        return result;
    }

    internal async Task BeginChallengeAsync(Guid offerId, bool userApproved, CancellationToken ct = default)
    {
        RequireCurrent(); var expected = RequireInvitation(); var offer = await candidate.InspectAsync(ct).ConfigureAwait(false);
        RequireOffer(expected, offer);
        if (offer!.OfferId != offerId) throw new InvalidOperationException("显示器提议已变化。");
        await candidate.BeginChallengeAsync(offerId, userApproved, ct).ConfigureAwait(false);
        RequireOffer(expected, offer);
    }

    internal async Task<DisplayOfferSnapshot> ConfirmAsync(Guid offerId, bool userApproved, CancellationToken ct = default)
    {
        RequireCurrent(); var expected = RequireInvitation(); var offer = await candidate.InspectAsync(ct).ConfigureAwait(false);
        RequireOffer(expected, offer);
        if (offer!.OfferId != offerId) throw new InvalidOperationException("显示器提议已变化。");
        var result = await candidate.ConfirmOnceAsync(offerId, userApproved, ct).ConfigureAwait(false);
        RequireOffer(expected, result); return result;
    }

    internal async Task<ConfirmedDraft> ConfirmDraftAsync(Guid offerId, bool userApproved, CancellationToken ct = default)
    {
        var confirmed = await ConfirmAsync(offerId, userApproved, ct).ConfigureAwait(false);
        return new ConfirmedDraft(this, confirmed);
    }

    // Only a live, exactly confirmed setup may initiate this readiness probe.
    // Readiness is not durable consent or an authorization to write a display.
    internal async Task<DisplaySetupHandoff> BeginHandoffAsync(ConfirmedDraft receipt, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        RequireCurrent();
        if (!receipt.BelongsTo(this) || !ReferenceEquals(receipt.Candidate, candidate) || !await receipt.IsCurrentAsync(ct).ConfigureAwait(false))
            throw new InvalidOperationException("显示器设置核对已失效。");
        var result = await candidate.BeginHandoffAsync(receipt.Offer, Current, ct).ConfigureAwait(false);
        RequireCurrent();
        if (!await receipt.IsCurrentAsync(ct).ConfigureAwait(false)) throw new InvalidOperationException("显示器设置核对已失效。");
        return result;
        bool Current() { try { RequireCurrent(); return true; } catch (Exception) { return false; } }
    }

    internal async Task<bool> IsHandoffReadyAsync(DisplaySetupHandoff handoff, CancellationToken ct = default)
    {
        try { RequireCurrent(); return await candidate.IsHandoffReadyAsync(handoff, ct).ConfigureAwait(false); }
        catch (Exception error) when (error is InvalidOperationException or UnauthorizedAccessException or ObjectDisposedException) { return false; }
    }

    // Coordinates the existing short-lived setup exchanges; this does not
    // enable a display or authorize any hardware operation.
    internal async Task<(DisplaySetupHandoff Handoff, DisplayGuardRegistration Registration)> PrepareRegisteredExecutionAsync(
        MultiPeerRuntime runtime, ConfirmedDraft receipt, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(25));
        var handoff = await BeginHandoffAsync(receipt, timeout.Token).ConfigureAwait(false);
        while (!await IsHandoffReadyAsync(handoff, timeout.Token).ConfigureAwait(false))
        {
            RequireCurrent();
            await Task.Delay(200, timeout.Token).ConfigureAwait(false);
        }
        var offer = await runtime.BeginCandidateGuardRegistrationAsync(receipt, handoff, timeout.Token).ConfigureAwait(false);
        while (true)
        {
            RequireCurrent();
            try
            {
                var result = await runtime.GetCandidateGuardRegistrationAsync(receipt, handoff, offer, timeout.Token).ConfigureAwait(false);
                RequireCurrent();
                return (handoff, result);
            }
            catch (InvalidOperationException)
            {
                RequireCurrent();
                await Task.Delay(200, timeout.Token).ConfigureAwait(false);
            }
        }
    }
}

// The owner must make isCurrent false synchronously on disconnect, re-pair,
// redetection or any edit. verifySelection must re-enumerate the actual screen,
// be safe to invoke off the UI thread, and share a single-owner hardware fence.
// A fresh TLS connection may be used for each request: the setup epoch is not a TLS connection ID.
internal sealed class WindowsDisplaySetupPeerService
{
    private static readonly TimeSpan NetworkTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan EnumerationTimeout = TimeSpan.FromSeconds(6);
    private static readonly TimeSpan ChallengeEnumerationTimeout = TimeSpan.FromSeconds(4.5);
    private static readonly TimeSpan HelperProbeTimeout = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan StopGateTimeout = TimeSpan.FromSeconds(2);
    private readonly CollaborationClient client;
    private readonly Func<bool> isCurrent;
    private readonly Func<WindowsDisplaySetupSelection, CancellationToken, Task<bool>> verifySelection;
    private readonly Func<bool>? hasUnfinishedHelper;
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly CancellationTokenSource stopSignal = new();
    private readonly CancellationTokenSource handoffStopSignal = new();
    private Task<bool>? verification;
    private Task<bool>? helperProbe;
    private int helperKnownClear;
    private WindowsDisplaySetupSelection? selection;
    private DisplayOfferRequest? publishedOrInFlight;
    private bool publicationConfirmed;
    private int invalidated;
    private int handoffStopRequested;
    private MultiPeerDisplayCommandGuard? pendingExecutionGuard;
    private DisplayGuardRegistration? pendingExecutionRegistration;
    private bool guardRegistrationConfirmed;
    private bool executionWorkerCreated;
    private bool executionPromotionObserved;
    private CandidateDisplayWorkerSession? executionWorker;
    private bool handoffPrepared;
    private MultiPeerDisplayCommandGuard? preparedGuard;
    private int advancingPreparation;

    // Return only the already-confirmed immutable mapping belonging to this
    // exact guard and still-current setup owner; this does not enable a worker.
    internal async Task<DisplayGuardOffer?> GetRegisteredExecutionOfferAsync(MultiPeerDisplayCommandGuard guard, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(guard);
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            bool current;
            try { current = isCurrent() && Volatile.Read(ref handoffStopRequested) == 0; }
            catch (Exception) { current = false; }
            if (!current || !guardRegistrationConfirmed || !ReferenceEquals(pendingExecutionGuard, guard) ||
                pendingExecutionRegistration is not { } registration || registration.Epoch != guard.Epoch ||
                selection is not { } selected || registration.Offer.MonitorId != selected.MonitorId ||
                registration.Offer.PeerInput != selected.Input) return null;
            return registration.Offer;
        }
        finally { gate.Release(); }
    }

    // A displayed ready state must not outlive the offer, paired session or
    // original setup deadline. This check never starts a display operation.
    internal async Task<bool> IsExecutionPreparationCurrentAsync(CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct, handoffStopSignal.Token);
        timeout.CancelAfter(NetworkTimeout);
        var entered = false;
        try
        {
            await gate.WaitAsync(timeout.Token).ConfigureAwait(false);
            entered = true;
            bool Current() { try { return isCurrent() && Volatile.Read(ref handoffStopRequested) == 0; } catch (Exception) { return false; } }
            if (!Current() || !guardRegistrationConfirmed || pendingExecutionGuard is null || pendingExecutionRegistration is not { } registered ||
                registered.Epoch != pendingExecutionGuard.Epoch) return false;
            if (executionPromotionObserved) return Current() && await client.IsDisplayExecutionReadyAsync(registered, timeout.Token).ConfigureAwait(false);
            try
            {
                var offer = await client.GetDisplayGuardOfferAsync(timeout.Token).ConfigureAwait(false);
                if (Current() && offer == registered.Offer) return true;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or NotSupportedException or System.Net.Sockets.SocketException) { }
            // A successful false reply is an authenticated, still-pending
            // registration, not an expired setup or a committed display graph.
            await client.IsDisplayExecutionReadyAsync(registered, timeout.Token).ConfigureAwait(false);
            return Current();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or OperationCanceledException or
            ObjectDisposedException or InvalidOperationException or NotSupportedException or System.Net.Sockets.SocketException) { return false; }
        finally { if (entered) gate.Release(); }
    }

    // The host must prove the exact registered guard is committed before the
    // peer starts a worker. A missing response is never treated as promotion.
    internal async Task<CandidateDisplayWorkerSession?> TryEnterExecutionAsync(
        CollaborationClient executionClient, MultiPeerDisplayCommandGuard guard, IMultiPeerDisplayDevice device,
        Func<bool> connectionCurrent, TimeSpan interval, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(executionClient); ArgumentNullException.ThrowIfNull(guard);
        ArgumentNullException.ThrowIfNull(device); ArgumentNullException.ThrowIfNull(connectionCurrent);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct, handoffStopSignal.Token);
        timeout.CancelAfter(NetworkTimeout);
        var entered = false;
        try
        {
            await gate.WaitAsync(timeout.Token).ConfigureAwait(false); entered = true;
            bool Current() { try { return isCurrent() && connectionCurrent() && Volatile.Read(ref handoffStopRequested) == 0; } catch (Exception) { return false; } }
            if (executionWorkerCreated || !guardRegistrationConfirmed || !ReferenceEquals(pendingExecutionGuard, guard) ||
                pendingExecutionRegistration is not { } registered || registered.Epoch != guard.Epoch ||
                selection is not { } selected || registered.Offer.Handoff.LocalMonitorId != selected.MonitorId ||
                !device.IsBoundToLocalScreen(registered.Offer.ScreenId, selected.MonitorId) || !Current() ||
                !client.HasSamePairedIdentity(executionClient) || HasUnfinishedVerification ||
                await ProbeHelperUnfinishedAsync(timeout.Token).ConfigureAwait(false) || !Current()) return null;
            if (!await executionClient.IsDisplayExecutionReadyAsync(registered, timeout.Token).ConfigureAwait(false)) return null;
            executionPromotionObserved = true;
            if (!Current()) return null;
            executionWorker = new CandidateDisplayWorkerSession(executionClient, new MultiPeerDisplayExecutor(guard, device), Current, interval);
            executionWorkerCreated = true;
            return executionWorker;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or OperationCanceledException or ObjectDisposedException or InvalidOperationException or NotSupportedException or System.Net.Sockets.SocketException) { return null; }
        finally { if (entered) gate.Release(); }
    }

    // A single UI timer can call this while setup is active. It waits until
    // the host has actually issued each proposal before consuming that stage.
    internal async Task<MultiPeerDisplayCommandGuard?> AdvanceExecutionPreparationAsync(
        Func<DisplayGuardOffer, CancellationToken, Task<bool>> confirmMapping, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(confirmMapping);
        if (Interlocked.Exchange(ref advancingPreparation, 1) != 0) return null;
        try
        {
            bool Current() { try { return isCurrent() && Volatile.Read(ref handoffStopRequested) == 0; } catch (Exception) { return false; } }
            if (!Current()) throw new InvalidOperationException("显示器设置会话已失效。");
            if (preparedGuard is not null) return preparedGuard;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct, handoffStopSignal.Token);
            timeout.CancelAfter(NetworkTimeout);
            if (!handoffPrepared)
            {
                if (await client.GetDisplayHandoffAsync(timeout.Token).ConfigureAwait(false) is null) return null;
                if (!Current() || !await PrepareHandoffAsync(ct).ConfigureAwait(false) || !Current())
                    throw new InvalidOperationException("显示器设置交接未完成，请重新核对。");
                handoffPrepared = true;
            }
            using var guardTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct, handoffStopSignal.Token);
            guardTimeout.CancelAfter(NetworkTimeout);
            if (await client.GetDisplayGuardOfferAsync(guardTimeout.Token).ConfigureAwait(false) is null) return null;
            var guard = await RegisterGuardAsync(confirmMapping, ct).ConfigureAwait(false);
            if (guard is null || !Current()) throw new InvalidOperationException("显示器接口核对未完成，请重新设置。");
            return preparedGuard = guard;
        }
        finally { Interlocked.Exchange(ref advancingPreparation, 0); }
    }

    // Reuse exactly the guard registered by this peer, never a copied epoch.
    // The caller must keep both the paired execution connection and this
    // service alive until the worker is stopped and the result reconciled.
    internal async Task<CandidateDisplayWorkerSession> CreateRegisteredExecutionWorkerAsync(
        CollaborationClient executionClient, MultiPeerDisplayCommandGuard guard, IMultiPeerDisplayDevice device,
        Func<bool> connectionCurrent, TimeSpan interval, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(executionClient); ArgumentNullException.ThrowIfNull(guard);
        ArgumentNullException.ThrowIfNull(device); ArgumentNullException.ThrowIfNull(connectionCurrent);
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            bool Current() { try { return isCurrent() && connectionCurrent() && Volatile.Read(ref handoffStopRequested) == 0; } catch (Exception) { return false; } }
            bool DeviceMatches()
            {
                try { return selection is { } selected && pendingExecutionRegistration is { } registered &&
                    registered.Offer.Handoff.LocalMonitorId == selected.MonitorId &&
                    device.IsBoundToLocalScreen(registered.Offer.ScreenId, selected.MonitorId); }
                catch (Exception) { return false; }
            }
            if (executionWorkerCreated || !guardRegistrationConfirmed || !ReferenceEquals(pendingExecutionGuard, guard) ||
                pendingExecutionRegistration?.Epoch != guard.Epoch || !DeviceMatches() || !Current() || !client.HasSamePairedIdentity(executionClient) ||
                HasUnfinishedVerification || await ProbeHelperUnfinishedAsync(ct).ConfigureAwait(false) || !Current())
                throw new InvalidOperationException("显示器连接或设备登记已变化，请重新核对。");
            var worker = new CandidateDisplayWorkerSession(executionClient, new MultiPeerDisplayExecutor(guard, device), Current, interval);
            executionWorkerCreated = true;
            return worker;
        }
        finally { gate.Release(); }
    }

    // Candidate-only simulated confirmation. The caller must present the exact
    // mapping to the user and own this guard for the future worker session.
    // Failure after sending registration keeps the guard fenced, never reissues.
    internal async Task<MultiPeerDisplayCommandGuard?> RegisterGuardAsync(
        Func<DisplayGuardOffer, CancellationToken, Task<bool>> confirmMapping, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(confirmMapping);
        bool acquired;
        try { acquired = await gate.WaitAsync(StopGateTimeout, ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { return null; }
        if (!acquired) return null;
        try
        {
            bool Current() { try { return isCurrent() && Volatile.Read(ref handoffStopRequested) == 0; } catch (Exception) { return false; } }
            if (!Current() || HasUnfinishedVerification || selection is not { } selected ||
                publishedOrInFlight is not { } prior || !publicationConfirmed) return null;
            async Task<MultiPeerDisplayCommandGuard?> InspectPendingAsync()
            {
                if (guardRegistrationConfirmed || pendingExecutionRegistration is not { } pending || pendingExecutionGuard is not { } guard) return null;
                using var query = CancellationTokenSource.CreateLinkedTokenSource(ct, handoffStopSignal.Token);
                query.CancelAfter(NetworkTimeout);
                try
                {
                    var accepted = await client.InspectDisplayGuardRegistrationAsync(pending, query.Token).ConfigureAwait(false);
                    if (!accepted || !Current()) return null;
                    guardRegistrationConfirmed = true;
                    return guard;
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or OperationCanceledException or ObjectDisposedException or InvalidOperationException or System.Net.Sockets.SocketException) { return null; }
            }
            if (pendingExecutionGuard is not null) return await InspectPendingAsync().ConfigureAwait(false);
            try
            {
                using var getTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct, handoffStopSignal.Token);
                getTimeout.CancelAfter(NetworkTimeout);
                var offer = await client.GetDisplayGuardOfferAsync(getTimeout.Token).ConfigureAwait(false);
                if (offer is null || offer.Handoff.OfferId != prior.OfferId || offer.Handoff.Epoch != prior.Epoch ||
                    offer.ScreenId != prior.ScreenId || offer.MonitorId != selected.MonitorId || offer.PeerInput != selected.Input ||
                    offer.HostInput is 0 or > 255 || offer.HostInput == offer.PeerInput || !Current()) return null;
                using var confirmTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct, handoffStopSignal.Token);
                confirmTimeout.CancelAfter(TimeSpan.FromSeconds(20));
                var confirmationToken = confirmTimeout.Token;
                var confirmation = Task.Run(() => confirmMapping(offer, confirmationToken), CancellationToken.None);
                Volatile.Write(ref verification, confirmation);
                _ = confirmation.ContinueWith(t => { _ = t.Exception; }, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                if (!await confirmation.WaitAsync(confirmTimeout.Token).ConfigureAwait(false) || !Current()) return null;
                using var detectionTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct, handoffStopSignal.Token);
                detectionTimeout.CancelAfter(EnumerationTimeout);
                if (await ProbeHelperUnfinishedAsync(detectionTimeout.Token).ConfigureAwait(false)) return null;
                var operationToken = detectionTimeout.Token;
                var detection = Task.Run(() => verifySelection(selected, operationToken), CancellationToken.None);
                Volatile.Write(ref verification, detection);
                _ = detection.ContinueWith(t => { _ = t.Exception; }, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                if (!await detection.WaitAsync(detectionTimeout.Token).ConfigureAwait(false) || !Current() || HasUnfinishedVerification ||
                    await ProbeHelperUnfinishedAsync(detectionTimeout.Token).ConfigureAwait(false)) return null;
                var guard = new MultiPeerDisplayCommandGuard(offer.ScreenId, [offer.HostInput, offer.PeerInput]);
                pendingExecutionGuard = guard;
                var registration = pendingExecutionRegistration = new(offer, guard.Epoch);
                using var network = CancellationTokenSource.CreateLinkedTokenSource(ct, handoffStopSignal.Token);
                network.CancelAfter(NetworkTimeout);
                try
                {
                    var accepted = await client.CompleteDisplayGuardRegistrationAsync(registration, network.Token).ConfigureAwait(false);
                    if (!accepted || !Current()) return null;
                    guardRegistrationConfirmed = true;
                    return guard;
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or OperationCanceledException or ObjectDisposedException or InvalidOperationException or System.Net.Sockets.SocketException)
                { return Current() ? await InspectPendingAsync().ConfigureAwait(false) : null; }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or OperationCanceledException or ObjectDisposedException or InvalidOperationException or ArgumentException or System.Net.Sockets.SocketException) { return null; }
        }
        finally { gate.Release(); }
    }

    // Fence new setup work, wait for the existing helper to finish, and then
    // acknowledge only the host's exact live challenge. This is a point-in-time
    // peer assertion; the execution worker must establish its own authority.
    internal async Task<bool> PrepareHandoffAsync(CancellationToken ct = default)
    {
        if (Volatile.Read(ref handoffStopRequested) != 0 || Interlocked.Exchange(ref invalidated, 1) != 0) return false;
        var cancellation = stopSignal.CancelAsync();
        _ = cancellation.ContinueWith(t => { _ = t.Exception; }, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        bool acquired;
        try { acquired = await gate.WaitAsync(StopGateTimeout, ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { return false; }
        if (!acquired) return false;
        try
        {
            bool Current() { try { return isCurrent(); } catch (Exception) { return false; } }
            if (!Current() || HasUnfinishedVerification || publishedOrInFlight is not { } offer || !publicationConfirmed || selection is not { } selected)
                return false;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct, handoffStopSignal.Token);
            timeout.CancelAfter(EnumerationTimeout);
            try
            {
                if (await ProbeHelperUnfinishedAsync(timeout.Token).ConfigureAwait(false) || !Current()) return false;
                using var getTimeout = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
                getTimeout.CancelAfter(NetworkTimeout);
                var proposal = await client.GetDisplayHandoffAsync(getTimeout.Token).ConfigureAwait(false);
                if (proposal is null || proposal.OfferId != offer.OfferId || proposal.Epoch != offer.Epoch ||
                    proposal.ScreenId != offer.ScreenId || proposal.LocalMonitorId != selected.MonitorId || proposal.Input != selected.Input || !Current()) return false;
                // The original setup may have been confirmed before a cable or
                // display changed. Re-enumerate under the same helper fence.
                var operationToken = timeout.Token;
                var detection = Task.Run(() => verifySelection(selected, operationToken), CancellationToken.None);
                Volatile.Write(ref verification, detection);
                bool stillDetected;
                try { stillDetected = await detection.WaitAsync(timeout.Token).ConfigureAwait(false); }
                catch (Exception)
                {
                    _ = detection.ContinueWith(t => { _ = t.Exception; }, CancellationToken.None,
                        TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                    return false;
                }
                if (!stillDetected || !Current() || HasUnfinishedVerification || await ProbeHelperUnfinishedAsync(timeout.Token).ConfigureAwait(false)) return false;
                if (!Current() || Volatile.Read(ref handoffStopRequested) != 0) return false;
                try
                {
                    using var readyTimeout = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
                    readyTimeout.CancelAfter(NetworkTimeout);
                    var result = await client.CompleteDisplayHandoffAsync(proposal, readyTimeout.Token).ConfigureAwait(false);
                    return Volatile.Read(ref handoffStopRequested) == 0 && Current() && result;
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or OperationCanceledException or ObjectDisposedException or InvalidOperationException or System.Net.Sockets.SocketException)
                {
                    if (Volatile.Read(ref handoffStopRequested) != 0) return false;
                    // The response may be lost after the host committed. Query
                    // the same handoff only; never repeat setup or the ack here.
                    using var inspectTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct, handoffStopSignal.Token);
                    inspectTimeout.CancelAfter(NetworkTimeout);
                    try
                    {
                        var result = await client.InspectDisplayHandoffAsync(proposal, inspectTimeout.Token).ConfigureAwait(false);
                        return Volatile.Read(ref handoffStopRequested) == 0 && Current() && result;
                    }
                    catch (Exception nested) when (nested is IOException or UnauthorizedAccessException or OperationCanceledException or ObjectDisposedException or InvalidOperationException or System.Net.Sockets.SocketException) { return false; }
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or OperationCanceledException or ObjectDisposedException or InvalidOperationException or System.Net.Sockets.SocketException) { return false; }
        }
        finally { gate.Release(); }
    }

    internal WindowsDisplaySetupPeerService(CollaborationClient client, Func<bool> isCurrent,
        Func<WindowsDisplaySetupSelection, CancellationToken, Task<bool>> verifySelection, Func<bool>? hasUnfinishedHelper = null)
    {
        this.client = client ?? throw new ArgumentNullException(nameof(client));
        this.isCurrent = isCurrent ?? throw new ArgumentNullException(nameof(isCurrent));
        this.verifySelection = verifySelection ?? throw new ArgumentNullException(nameof(verifySelection));
        this.hasUnfinishedHelper = hasUnfinishedHelper;
    }

    private void RequireCurrent()
    {
        bool current;
        try { current = isCurrent(); } catch (Exception) { current = false; }
        if (Volatile.Read(ref invalidated) != 0 || !current)
            throw new InvalidOperationException("本机显示器或配对已变化，请重新确认。");
    }

    // A callback may ignore cancellation; owners must not start a new service
    // using the same monitor helper while this reports unfinished.
    internal bool HasUnfinishedVerification => Volatile.Read(ref verification) is { IsCompleted: false };
    // These nonblocking properties do not themselves invoke the helper probe.
    internal bool HasUnfinishedHelperProbe => Volatile.Read(ref helperProbe) is { IsCompleted: false };
    internal bool HasUnfinishedHelper => HasUnfinishedHelperProbe || Volatile.Read(ref helperKnownClear) == 0;
    internal async Task WaitForHelperProbeAsync()
    {
        var task = Volatile.Read(ref helperProbe);
        if (task is null) return;
        try { await task.ConfigureAwait(false); } catch (Exception) { /* observe late callback failure */ }
    }

    private async Task<bool> ProbeHelperUnfinishedAsync(CancellationToken ct)
    {
        Volatile.Write(ref helperKnownClear, 0);
        if (hasUnfinishedHelper is null || HasUnfinishedHelperProbe) return true;
        var task = Task.Run(hasUnfinishedHelper, CancellationToken.None);
        Volatile.Write(ref helperProbe, task);
        try
        {
            var unfinished = await task.WaitAsync(HelperProbeTimeout, ct).ConfigureAwait(false);
            if (!unfinished) Volatile.Write(ref helperKnownClear, 1);
            return unfinished;
        }
        catch (Exception)
        {
            _ = task.ContinueWith(t => { _ = t.Exception; }, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            return true;
        }
    }
    internal async Task WaitForVerificationAsync()
    {
        var task = Volatile.Read(ref verification);
        if (task is null) return;
        try { await task.ConfigureAwait(false); } catch (Exception) { /* observe late callback failure */ }
    }

    private async Task VerifyAsync(WindowsDisplaySetupSelection value, TimeSpan limit, CancellationToken ct)
    {
        RequireCurrent();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct, stopSignal.Token);
        timeout.CancelAfter(limit);
        if (await ProbeHelperUnfinishedAsync(timeout.Token).ConfigureAwait(false))
        {
            Interlocked.Exchange(ref invalidated, 1);
            throw new InvalidOperationException("显示器检测组件尚未确认退出。");
        }
        RequireCurrent();
        // Scheduling also bounds a callback that blocks synchronously before
        // returning a Task. A timed-out callback itself may still be running.
        var operationToken = timeout.Token;
        var task = Task.Run(() => verifySelection(value, operationToken), CancellationToken.None);
        Volatile.Write(ref verification, task);
        try
        {
            if (!await task.WaitAsync(timeout.Token).ConfigureAwait(false))
                throw new InvalidOperationException("本机显示器无法重新确认。");
            if (await ProbeHelperUnfinishedAsync(timeout.Token).ConfigureAwait(false))
                throw new InvalidOperationException("显示器检测组件尚未确认退出。");
            RequireCurrent();
        }
        catch (Exception)
        {
            Interlocked.Exchange(ref invalidated, 1);
            // Ensure a late failure is observed even if the owner never waits.
            _ = task.ContinueWith(t => { _ = t.Exception; }, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            throw;
        }
    }

    private async Task<T> NetworkAsync<T>(Func<CancellationToken, Task<T>> action, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct, stopSignal.Token);
        timeout.CancelAfter(NetworkTimeout);
        return await action(timeout.Token).ConfigureAwait(false);
    }

    private async Task NetworkAsync(Func<CancellationToken, Task> action, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct, stopSignal.Token);
        timeout.CancelAfter(NetworkTimeout);
        await action(timeout.Token).ConfigureAwait(false);
    }

    internal async Task<DisplayOfferRequest> PublishAsync(WindowsDisplaySetupSelection selected, bool userApproved, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(selected);
        if (!userApproved) throw new InvalidOperationException("请先确认本机显示器及接口。");
        if (string.IsNullOrWhiteSpace(selected.MonitorId) || selected.Input is 0 or > 255 || selected.Inputs is null)
            throw new ArgumentException("本机显示器选择无效。", nameof(selected));
        var snapshot = selected with { Inputs = Array.AsReadOnly(selected.Inputs.ToArray()) };
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            RequireCurrent();
            if (publishedOrInFlight is not null) throw new InvalidOperationException("本次显示器设置已提交，请先停止并重新确认。");
            await VerifyAsync(snapshot, EnumerationTimeout, ct).ConfigureAwait(false);
            var invite = await NetworkAsync(client.GetWindowsDisplaySetupAsync, ct).ConfigureAwait(false)
                ?? throw new InvalidOperationException("主控尚未发起显示器设置或邀请已过期。");
            RequireCurrent();
            var offer = new DisplayOfferRequest(Guid.NewGuid(), invite.Epoch, invite.ScreenId, snapshot.MonitorId, 0, 0, snapshot.Inputs)
                { SetupNonce = invite.Nonce, SelectedInput = snapshot.Input };
            // Record before sending: a lost response cannot prove the host did not receive it.
            selection = snapshot; publishedOrInFlight = offer;
            await NetworkAsync(token => client.PublishDisplayOfferAsync(offer, token), ct).ConfigureAwait(false);
            RequireCurrent();
            publicationConfirmed = true;
            return offer;
        }
        finally { gate.Release(); }
    }

    internal async Task<bool> RespondOnceAsync(CancellationToken ct = default)
    {
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            RequireCurrent();
            var offer = publishedOrInFlight ?? throw new InvalidOperationException("尚未提交显示器设置。");
            if (!publicationConfirmed) throw new InvalidOperationException("显示器提议结果尚未确认，请先停止并重新设置。");
            var selected = selection ?? throw new InvalidOperationException("本机显示器设置已失效。");
            var status = await NetworkAsync(token => client.GetStatusAsync(token, displayEpoch: offer.Epoch), ct).ConfigureAwait(false);
            RequireCurrent();
            if (status.DisplayOfferChallengeId is null) return false;
            if (status.DisplayOfferChallengeId != offer.OfferId || status.DisplayOfferChallengeEpoch != offer.Epoch ||
                status.DisplayOfferChallengeNonce is not { } nonce || nonce == Guid.Empty)
                throw new InvalidOperationException("显示器核对请求已变化。");
            await VerifyAsync(selected, ChallengeEnumerationTimeout, ct).ConfigureAwait(false);
            await NetworkAsync(token => client.RespondDisplayOfferChallengeAsync(new(offer.OfferId, offer.Epoch, nonce), token), ct).ConfigureAwait(false);
            RequireCurrent();
            return true;
        }
        finally { gate.Release(); }
    }

    // Set the local fence before waiting. An unacknowledged request is withdrawn
    // by the same ID, never republished. False means the remote result is unknown.
    internal async Task<bool> StopAsync(CancellationToken ct = default)
    {
        Interlocked.Exchange(ref handoffStopRequested, 1);
        var stopHandoff = handoffStopSignal.CancelAsync();
        _ = stopHandoff.ContinueWith(t => { _ = t.Exception; }, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        Interlocked.Exchange(ref invalidated, 1);
        // Cancellation callbacks belong to the supplied detector and may block.
        // Signal without waiting for those callbacks; unfinished work remains fenced.
        var cancellation = stopSignal.CancelAsync();
        _ = cancellation.ContinueWith(t => { _ = t.Exception; }, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        bool acquired;
        try { acquired = await gate.WaitAsync(StopGateTimeout, ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { return false; }
        if (!acquired) return false;
        try
        {
            if (executionPromotionObserved)
            {
                if (executionWorker is null) return false;
                try { if (!await executionWorker.StopAsync(ct).ConfigureAwait(false)) return false; }
                catch (Exception error) when (error is OperationCanceledException or ObjectDisposedException or InvalidOperationException) { return false; }
                if (HasUnfinishedVerification || await ProbeHelperUnfinishedAsync(ct).ConfigureAwait(false)) return false;
                publishedOrInFlight = null; selection = null; publicationConfirmed = false;
                return true;
            }
            if (publishedOrInFlight is not { } offer)
                return !HasUnfinishedVerification && !await ProbeHelperUnfinishedAsync(ct).ConfigureAwait(false);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(NetworkTimeout);
            try { await client.WithdrawDisplayOfferAsync(new(offer.OfferId, offer.Epoch), timeout.Token).ConfigureAwait(false); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or OperationCanceledException or ObjectDisposedException or InvalidOperationException or System.Net.Sockets.SocketException) { return false; }
            publishedOrInFlight = null; selection = null; publicationConfirmed = false;
            return !HasUnfinishedVerification && !await ProbeHelperUnfinishedAsync(ct).ConfigureAwait(false);
        }
        finally { gate.Release(); }
    }
}
#endif
