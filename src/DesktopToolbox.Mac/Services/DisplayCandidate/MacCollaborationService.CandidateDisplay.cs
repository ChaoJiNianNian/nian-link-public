#if DISPLAY_LINK_CANDIDATE
using DesktopToolbox.DeskLink;
using DesktopToolbox.DeskLink.Collaboration;
using DesktopToolbox.DeskLink.Coordination;
using DesktopToolbox.Mac.Services.Display;

namespace DesktopToolbox.Mac.Services;

public sealed partial class MacCollaborationService
{
    // Research injection only. No production UI or consent model exists here.
    private readonly object researchDisplayGate = new();
    private Func<CollaborationClient, ResearchDisplayWorker>? researchDisplayFactory;
    private Func<bool>? researchDisplayPermission;
    private CollaborationClient? researchDisplayClient;
    private ResearchDisplayWorker? researchDisplayWorker;
    private ResearchDisplayJournal? researchDisplayJournal;
    private bool researchDisplayFault;
    private bool researchDisplayInFlight;
    private bool boundOfferPublicationInFlight;
    private Guid? boundOfferPublishingId;
    private long researchDisplayGeneration;
    private TaskCompletionSource<bool>? researchOfferStop;
    private BoundDisplayOffer? boundDisplayOffer;
    private sealed record BoundDisplayOffer(DeskLinkPairingBundle Pairing, IMacDisplayControl Bridge,
        string ScreenId, MacDisplayIdentity Identity, uint[] Inputs, Guid Epoch, long Generation, Func<bool> Visible, Guid? PublishedOfferId = null);
    internal Action? ResearchBeforeWorkerPoll { get; set; }
    internal bool ResearchAllowVolatileLegacy { get; set; }
    internal bool ResearchDisplayFault { get { lock (researchDisplayGate) return researchDisplayFault; } }

    // Candidate only: bind this worker to the pairing object actually selected
    // by the collaboration service, and to one explicitly approved local display.
    // A caller must obtain user consent and verify the physical wiring first.
    internal async Task<Guid> ConfigureBoundDisplayCandidateAsync(DeskLinkPairingBundle approvedPairing,
        bool userConfirmed, IMacDisplayControl bridge, string monitor, MacDisplayIdentity identity,
        IReadOnlyCollection<uint> approvedInputs, Func<bool> visiblePathConfirmed,
        ResearchDisplayJournal journal, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(approvedPairing);
        ArgumentNullException.ThrowIfNull(bridge);
        ArgumentNullException.ThrowIfNull(visiblePathConfirmed);
        ArgumentNullException.ThrowIfNull(journal);
        if (!userConfirmed) throw new InvalidOperationException("请先确认显示器及其连接。");
        if (!DisplayOfferCandidate.IsValidScreenId(monitor)) throw new ArgumentException("显示器稳定标识无效。", nameof(monitor));
        approvedPairing.Validate();
        long generation;
        lock (researchDisplayGate)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
            generation = researchDisplayGeneration;
        }
        if (!ReferenceEquals(await getPairing(ct), approvedPairing))
            throw new InvalidOperationException("配对已发生变化，请重新确认。");
        ct.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(approvedInputs);
        var inputs = approvedInputs.ToArray();
        if (inputs.Distinct().Count() != inputs.Length) throw new ArgumentException("显示器接口不能重复。", nameof(approvedInputs));
        var guard = new MultiPeerDisplayCommandGuard(monitor, inputs);
        var admittedGeneration = unchecked(generation + 1);
        bool StillAllowed()
        {
            lock (researchDisplayGate)
                if (admittedGeneration != researchDisplayGeneration || researchDisplayFault || Volatile.Read(ref disposed) != 0)
                    return false;
            return ReferenceEquals(Volatile.Read(ref paired), approvedPairing) && visiblePathConfirmed();
        }
        // Re-check the same lifecycle admission inside the device immediately
        // before its write. This cannot revoke an already-entered native call.
        var device = new MacMultiDisplayDevice(bridge, monitor, identity, inputs, StillAllowed);
        ConfigureResearchDisplay(connection => new ResearchDisplayWorker(connection,
            new MultiPeerDisplayExecutor(guard, device), StillAllowed,
            replyOfferChallenge: (status, token) => RespondBoundDisplayChallengeAsync(connection, status, token)), StillAllowed, journal, generation);
        lock (researchDisplayGate)
        {
            if (researchDisplayGeneration != admittedGeneration || researchDisplayFault || Volatile.Read(ref disposed) != 0)
                throw new InvalidOperationException("显示操作状态已变化。");
            boundDisplayOffer = new(approvedPairing, bridge, monitor, identity, inputs, guard.Epoch, admittedGeneration, visiblePathConfirmed);
        }
        return guard.Epoch;
    }

    // Explicit local confirmation only. The proposal is data for host review,
    // not an authorization to write a display or proof of persistent consent.
    internal async Task<DisplayOfferRequest> PublishBoundDisplayOfferAsync(string localMonitorId, bool userConfirmed, CancellationToken ct = default)
    {
        if (!userConfirmed) throw new InvalidOperationException("请先确认本机显示器及其连接。");
        if (string.IsNullOrWhiteSpace(localMonitorId) || localMonitorId.Length > 256 || localMonitorId.Any(char.IsControl))
            throw new ArgumentException("本机显示器标识无效。", nameof(localMonitorId));
        BoundDisplayOffer offer;
        lock (researchDisplayGate)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
            offer = boundDisplayOffer ?? throw new InvalidOperationException("请先确认本机显示器及配对。");
            RequireBoundOffer(offer);
        }
        if (!ReferenceEquals(await getPairing(ct), offer.Pairing)) throw new InvalidOperationException("配对已发生变化，请重新确认。");
        var displays = await offer.Bridge.ListAsync(ct);
        if (displays.Count(display => display.Identity == offer.Identity) != 1)
            throw new InvalidOperationException("无法唯一确认本机显示器。");
        var connection = await RequireClientAsync(ct);
        lock (researchDisplayGate)
        {
            RequireBoundOffer(offer);
            if (!ReferenceEquals(Volatile.Read(ref paired), offer.Pairing)) throw new InvalidOperationException("配对已发生变化，请重新确认。");
        }
        if (!offer.Visible()) throw new InvalidOperationException("本机显示画面尚未确认。");
        // A user callback can stop or replace this candidate. Re-check before
        // beginning network I/O; an already-sent proposal cannot be recalled.
        var proposal = new DisplayOfferRequest(Guid.NewGuid(), offer.Epoch, offer.ScreenId, localMonitorId,
            offer.Identity.VendorId, offer.Identity.ProductId, Array.AsReadOnly(offer.Inputs.ToArray()));
        lock (researchDisplayGate)
        {
            RequireBoundOffer(offer);
            if (boundOfferPublicationInFlight) throw new InvalidOperationException("上一次显示器提议仍未确认。");
            boundOfferPublicationInFlight = true;
            boundOfferPublishingId = proposal.OfferId;
        }
        try
        {
            await connection.PublishDisplayOfferAsync(proposal, ct);
            lock (researchDisplayGate)
            {
                RequireBoundOffer(offer);
                boundDisplayOffer = offer with { PublishedOfferId = proposal.OfferId };
            }
            return proposal;
        }
        catch (Exception error)
        {
            // A transport failure or a concurrent Stop cannot prove that the
            // authenticated peer did not receive the offer. Do not retry it.
            lock (researchDisplayGate) { researchDisplayFault = true; researchDisplayFactory = null; boundDisplayOffer = null; }
            throw new InvalidOperationException("显示器提议可能已到达主控，结果未确认；请先在两端重新核对。", error);
        }
        finally { lock (researchDisplayGate) { boundOfferPublicationInFlight = false; boundOfferPublishingId = null; } }
    }

    private async Task<bool> RespondBoundDisplayChallengeAsync(CollaborationClient connection, CollaborationStatus status, CancellationToken ct)
    {
        if (status.DisplayOfferChallengeId is not { } id || status.DisplayOfferChallengeEpoch is not { } epoch ||
            status.DisplayOfferChallengeNonce is not { } nonce || id == Guid.Empty || epoch == Guid.Empty || nonce == Guid.Empty)
            throw new InvalidOperationException("显示器确认请求无效。");
        BoundDisplayOffer offer;
        lock (researchDisplayGate)
        {
            offer = boundDisplayOffer ?? throw new InvalidOperationException("显示器授权已停止。");
            RequireBoundOffer(offer);
            // The host may receive the offer before the publication response
            // reaches this Mac. Defer that exact challenge; do not answer it
            // until the offer is locally confirmed as published.
            if (boundOfferPublicationInFlight && boundOfferPublishingId == id && offer.Epoch == epoch &&
                ReferenceEquals(Volatile.Read(ref paired), offer.Pairing)) return false;
            if (offer.PublishedOfferId != id || offer.Epoch != epoch || !ReferenceEquals(Volatile.Read(ref paired), offer.Pairing))
                throw new InvalidOperationException("显示器确认请求与本机授权不一致。");
        }
        if (!ReferenceEquals(await getPairing(ct), offer.Pairing)) throw new InvalidOperationException("配对已变化，请重新确认。");
        var displays = await offer.Bridge.ListAsync(ct);
        if (displays.Count(display => display.Identity == offer.Identity) != 1 || !offer.Visible())
            throw new InvalidOperationException("本机显示器或当前画面尚未确认。");
        lock (researchDisplayGate)
        {
            RequireBoundOffer(offer);
            if (offer.PublishedOfferId != id || offer.Epoch != epoch || !ReferenceEquals(Volatile.Read(ref paired), offer.Pairing))
                throw new InvalidOperationException("显示器授权已变化。");
        }
        // This confirms a point in time only. Stop after this check can race the
        // network response; it cannot establish lasting authority to switch.
        await connection.RespondDisplayOfferChallengeAsync(new DisplayOfferChallenge(id, epoch, nonce), ct);
        return true;
    }

    // Call only under researchDisplayGate; do not perform network or driver I/O here.
    private void RequireBoundOffer(BoundDisplayOffer offer)
    {
        if (!ReferenceEquals(boundDisplayOffer, offer) || offer.Generation != researchDisplayGeneration || researchDisplayFault ||
            Volatile.Read(ref disposed) != 0 || researchDisplayFactory is null)
            throw new InvalidOperationException("显示器授权已变化，请重新确认。");
    }

    internal void ConfigureResearchDisplay(Func<CollaborationClient, ResearchDisplayWorker> factory, Func<bool>? permission = null, ResearchDisplayJournal? journal = null, long? expectedGeneration = null)
    {
        ArgumentNullException.ThrowIfNull(factory);
        long generation;
        lock (researchDisplayGate)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
            if (expectedGeneration is { } expected && expected != researchDisplayGeneration)
                throw new InvalidOperationException("显示操作状态已变化。");
            if (researchDisplayFault || researchDisplayInFlight || boundOfferPublicationInFlight || researchOfferStop is { Task.IsCompleted: false }) throw new InvalidOperationException("显示操作结果未确认。");
            if (journal is null && !ResearchAllowVolatileLegacy) throw new InvalidOperationException("缺少显示状态研究记录。");
            generation = researchDisplayGeneration;
        }
        // File access is deliberately outside the lifecycle monitor. BeginPoll
        // checks again under an exclusive file handle before any network I/O.
        journal?.RequireClean();
        lock (researchDisplayGate)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
            if (generation != researchDisplayGeneration || researchDisplayFault || researchDisplayInFlight || boundOfferPublicationInFlight || researchOfferStop is { Task.IsCompleted: false })
                throw new InvalidOperationException("显示操作状态已变化。");
            researchDisplayGeneration++;
            researchDisplayJournal = journal;
            boundDisplayOffer = null;
            researchDisplayFactory = factory; researchDisplayPermission = permission ?? (() => true); researchDisplayClient = null; researchDisplayWorker = null;
        }
    }

    internal bool StopResearchDisplay()
    {
        lock (researchDisplayGate)
        {
            var requiresWithdrawal = boundDisplayOffer?.PublishedOfferId is not null || boundOfferPublishingId is not null ||
                researchOfferStop is { Task.IsCompleted: false };
            researchDisplayGeneration++;
            boundDisplayOffer = null;
            if (researchDisplayInFlight || boundOfferPublicationInFlight || requiresWithdrawal) researchDisplayFault = true;
            researchDisplayFactory = null; researchDisplayPermission = null; researchDisplayClient = null; researchDisplayWorker = null;
            return !researchDisplayFault;
        }
    }

    // The caller may claim a clean stop only after the host acknowledges the
    // exact offer's withdrawal. A partition leaves the result uncertain.
    internal Task<bool> StopResearchDisplayAsync()
    {
        TaskCompletionSource<bool> completion;
        DisplayOfferWithdrawal? withdrawal;
        CollaborationClient? connection;
        bool localClean;
        lock (researchDisplayGate)
        {
            if (researchOfferStop is { Task.IsCompleted: false } existing) return existing.Task;
            var offer = boundDisplayOffer;
            var id = boundOfferPublishingId ?? offer?.PublishedOfferId;
            withdrawal = id is { } value && offer is not null ? new(value, offer.Epoch) : null;
            connection = Volatile.Read(ref client);
            researchDisplayGeneration++;
            boundDisplayOffer = null;
            if (researchDisplayInFlight || boundOfferPublicationInFlight) researchDisplayFault = true;
            localClean = !researchDisplayFault;
            researchDisplayFactory = null; researchDisplayPermission = null; researchDisplayClient = null; researchDisplayWorker = null;
            completion = researchOfferStop = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        _ = WithdrawAndFinishAsync();
        return completion.Task;

        async Task WithdrawAndFinishAsync()
        {
            var success = localClean;
            if (withdrawal is not null)
            {
                try
                {
                    if (connection is null) throw new InvalidOperationException("连接已断开。");
                    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                    await connection.WithdrawDisplayOfferAsync(withdrawal, deadline.Token).ConfigureAwait(false);
                }
                catch (Exception) { success = false; }
            }
            lock (researchDisplayGate)
            {
                if (!success) researchDisplayFault = true;
                success &= !researchDisplayFault;
                completion.TrySetResult(success);
            }
        }
    }

    private async Task PollResearchDisplayAsync(CollaborationClient connection, CancellationToken ct)
    {
        var admitted = false;
        ResearchDisplayJournal.PollLease? lease = null;
        try
        {
            ResearchDisplayWorker? worker;
            ResearchDisplayJournal? journal;
            long generation;
            lock (researchDisplayGate)
            {
                if (researchDisplayFactory is null || researchDisplayFault || researchDisplayInFlight) return;
                if (researchDisplayPermission?.Invoke() != true) return;
                if (!ReferenceEquals(connection, researchDisplayClient))
                {
                    researchDisplayWorker = researchDisplayFactory(connection);
                    researchDisplayClient = connection;
                }
                worker = researchDisplayWorker;
                researchDisplayInFlight = true;
                admitted = true;
                journal = researchDisplayJournal;
                generation = researchDisplayGeneration;
            }
            lease = journal?.BeginPoll();
            lock (researchDisplayGate)
            {
                if (generation != researchDisplayGeneration || researchDisplayFault || Volatile.Read(ref disposed) != 0)
                    return;
            }
            ResearchBeforeWorkerPoll?.Invoke();
            bool StillAdmitted()
            {
                lock (researchDisplayGate)
                    return generation == researchDisplayGeneration && !researchDisplayFault && Volatile.Read(ref disposed) == 0;
            }
            if (worker is not null && await worker.PollAsync(ct, StillAdmitted))
            {
                lock (researchDisplayGate) { researchDisplayFault = true; researchDisplayFactory = null; }
            }
            else lease?.MarkNoRequest();
        }
        catch (Exception error)
        {
            lock (researchDisplayGate) { researchDisplayFault = true; researchDisplayFactory = null; }
            if (error is OperationCanceledException && ct.IsCancellationRequested) throw;
        }
        finally { lease?.Dispose(); if (admitted) lock (researchDisplayGate) researchDisplayInFlight = false; }
    }
}

#endif
