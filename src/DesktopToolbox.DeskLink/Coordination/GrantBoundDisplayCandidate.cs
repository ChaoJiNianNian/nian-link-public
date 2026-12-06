using System.Security.Cryptography;

namespace DesktopToolbox.DeskLink.Coordination;

// Internal candidate only. Its private queue has no direct LAN or hardware entry.
// SessionId identifies this object, not a verified transport or native session.
internal sealed class GrantBoundDisplayCandidate
{
    internal sealed record Pending(Task<DisplaySwitchOutcome> Completion);

    private readonly MultiDeviceCredentialVault vault;
    private readonly string peer, screen, localMonitor;
    private readonly string hostName;
    private readonly MultiScreenDefinition approvedScreen;
    private readonly uint sourceInput;
    private readonly IReadOnlyDictionary<string, uint> inputs;
    private readonly (string Name, string GrantKey)[] screenGrants;
    private readonly byte[] token;
    private readonly Guid peerEpoch;
    private readonly Func<bool>? operationCurrent;
    private readonly SemaphoreSlim gate = new(1, 1);
    // The runtime can synchronously stop new dispatch while still accepting
    // the final receipt for a command already delivered to the peer.
    private readonly object dispatchAdmission = new();
    private bool dispatchClosing;
    private readonly MultiPeerDisplayQueue queue = new();
    private readonly HashSet<Guid> used = [];
    private Guid? pendingId;
    private Guid? unconfirmedId;
    private bool retiring, retired, unknown;
    private bool transportClosed;
    private object? transportOwner;
    internal Guid SessionId { get; } = Guid.NewGuid();
    internal Guid PeerEpoch => peerEpoch;
    internal string ScreenId => screen;
    internal string LocalMonitorId => localMonitor;

    internal void BeginCloseDispatch()
    {
        lock (dispatchAdmission) dispatchClosing = true;
    }

    private void RequireOpenDispatch()
    {
        if (dispatchClosing || !IsOperationCurrent()) throw new InvalidOperationException("显示器会话正在停止或模式已变化。");
    }

    private bool IsOperationCurrent() { try { return operationCurrent?.Invoke() != false; } catch (Exception) { return false; } }

    internal bool IsBoundTo(MultiDeviceCredentialVault expectedVault, string expectedPeer) =>
        ReferenceEquals(vault, expectedVault) && string.Equals(peer, expectedPeer, StringComparison.Ordinal);

    // The endpoint's source grant alone is insufficient: the route can target
    // another device, so every attachment, input and corresponding grant for
    // this screen must match the immutable snapshot used to create this queue.
    internal bool MatchesScreenTopology(MultiDeviceCredentialVault expectedVault, MultiScreenConfiguration expected, string expectedPeer)
    {
        if (!IsBoundTo(expectedVault, expectedPeer) || !string.Equals(hostName, expected.HostName, StringComparison.Ordinal)) return false;
        var actual = expected.Screens.SingleOrDefault(item => string.Equals(item.ScreenId, screen, StringComparison.Ordinal));
        if (actual is null || actual.IsBuiltIn != approvedScreen.IsBuiltIn || actual.ManualSwitchOnly != approvedScreen.ManualSwitchOnly ||
            actual.AutoSwitchEnabled != approvedScreen.AutoSwitchEnabled || actual.Attachments.Count != approvedScreen.Attachments.Count) return false;
        foreach (var saved in approvedScreen.Attachments)
        {
            var attachment = actual.Attachments.SingleOrDefault(item => string.Equals(item.DeviceName, saved.DeviceName, StringComparison.Ordinal));
            if (attachment is null || attachment.LocalMonitorId != saved.LocalMonitorId || attachment.Input != saved.Input) return false;
            if (string.Equals(saved.DeviceName, hostName, StringComparison.Ordinal)) continue;
            var candidateGrant = screenGrants.SingleOrDefault(item => string.Equals(item.Name, saved.DeviceName, StringComparison.Ordinal));
            var actualGrant = expected.Peers.SingleOrDefault(item => string.Equals(item.DeviceName, saved.DeviceName, StringComparison.Ordinal));
            if (actualGrant is null || !string.Equals(candidateGrant.GrantKey, actualGrant.GrantKey, StringComparison.Ordinal)) return false;
        }
        return true;
    }

    internal void AttachTransport(object owner)
    {
        ArgumentNullException.ThrowIfNull(owner);
        if (Interlocked.CompareExchange(ref transportOwner, owner, null) is not null)
            throw new InvalidOperationException("显示器候选已绑定另一会话。");
    }

    private GrantBoundDisplayCandidate(MultiDeviceCredentialVault vault, string peer, string screen, string localMonitor,
        uint sourceInput, IReadOnlyDictionary<string, uint> inputs, (string Name, string GrantKey)[] screenGrants, byte[] token, Guid peerEpoch,
        string hostName, MultiScreenDefinition approvedScreen, Func<bool>? operationCurrent)
    { this.vault = vault; this.peer = peer; this.screen = screen; this.localMonitor = localMonitor;
      this.sourceInput = sourceInput; this.inputs = inputs; this.screenGrants = screenGrants; this.token = token; this.peerEpoch = peerEpoch;
      this.hostName = hostName; this.approvedScreen = approvedScreen; this.operationCurrent = operationCurrent; }

    internal static GrantBoundDisplayCandidate Create(MultiDeviceCredentialVault vault, MultiScreenConfiguration configuration,
        string screenId, string peerName, Guid peerEpoch, Func<bool>? operationCurrent = null)
    {
        ArgumentNullException.ThrowIfNull(vault); ArgumentNullException.ThrowIfNull(configuration);
        if (peerEpoch == Guid.Empty) throw new ArgumentException("显示器授权代次无效。", nameof(peerEpoch));
        var approved = configuration.ValidateAndCopy();
        var grant = approved.Peers.SingleOrDefault(item => string.Equals(item.DeviceName, peerName, StringComparison.Ordinal))
            ?? throw new UnauthorizedAccessException("设备未获得显示器授权。");
        var screen = approved.Screens.SingleOrDefault(item => string.Equals(item.ScreenId, screenId, StringComparison.Ordinal))
            ?? throw new UnauthorizedAccessException("显示器未获得授权。");
        var source = screen.Attachments.SingleOrDefault(item => string.Equals(item.DeviceName, grant.DeviceName, StringComparison.Ordinal));
        if (screen.IsBuiltIn || screen.ManualSwitchOnly || !screen.AutoSwitchEnabled || source?.LocalMonitorId is null || source.Input is null ||
            screen.Attachments.Any(item => item.Input is null))
            throw new UnauthorizedAccessException("显示器连接尚未确认。");
        var token = vault.ReadTokenForEndpoint(grant.DeviceName);
        var hash = SHA256.HashData(token);
        var expected = Convert.FromHexString(grant.GrantKey);
        try
        {
            if (!CryptographicOperations.FixedTimeEquals(hash, expected)) throw new UnauthorizedAccessException("设备授权已变化。");
            return new(vault, grant.DeviceName, screen.ScreenId, source.LocalMonitorId, source.Input.Value,
                screen.Attachments.ToDictionary(item => item.DeviceName, item => item.Input!.Value, StringComparer.Ordinal),
                screen.Attachments.Where(item => !string.Equals(item.DeviceName, approved.HostName, StringComparison.Ordinal))
                    .Select(item => approved.Peers.Single(saved => string.Equals(saved.DeviceName, item.DeviceName, StringComparison.Ordinal)))
                    .Select(saved => (saved.DeviceName, saved.GrantKey)).ToArray(), token, peerEpoch, approved.HostName, screen, operationCurrent);
        }
        catch { CryptographicOperations.ZeroMemory(token); throw; }
        finally { CryptographicOperations.ZeroMemory(hash); CryptographicOperations.ZeroMemory(expected); }
    }

#if DISPLAY_LINK_CANDIDATE
    // Read-only promotion proof: never deliver or consume a queued command.
    internal async Task VerifyExecutionRegistrationAsync(DisplayGuardRegistration registration, byte[] authenticatedToken,
        CancellationToken ct, Func<bool>? transportAdmission = null)
    {
        ArgumentNullException.ThrowIfNull(registration); ArgumentNullException.ThrowIfNull(authenticatedToken);
        var supplied = authenticatedToken.ToArray();
        try
        {
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                RequireSession(SessionId); RequireToken(supplied); RequireTransportAdmission(transportAdmission);
                var offer = registration.Offer;
                if (transportClosed || retiring || registration.Epoch != peerEpoch || offer.Host != hostName ||
                    offer.Peer != peer || offer.ScreenId != screen || offer.MonitorId != localMonitor ||
                    offer.PeerInput != sourceInput || !inputs.TryGetValue(hostName, out var hostInput) || offer.HostInput != hostInput ||
                    offer.Handoff.ScreenId != screen || offer.Handoff.LocalMonitorId != localMonitor || offer.Handoff.Input != sourceInput)
                    throw new UnauthorizedAccessException("显示器登记或授权代次不匹配。");
                if (!await vault.TryCommitAuthorizedGrantsAsync(screenGrants, peer, token, () =>
                    { lock (dispatchAdmission) { RequireOpenDispatch(); RequireTransportAdmission(transportAdmission); } }, ct).ConfigureAwait(false))
                    throw new UnauthorizedAccessException("设备授权已变化。");
            }
            finally { gate.Release(); }
        }
        finally { CryptographicOperations.ZeroMemory(supplied); }
    }
#endif

    internal async Task<Pending> EnqueueAsync(Guid sessionId, string targetDevice, string sourceMonitor,
        MultiPeerDisplayRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            RequireSession(sessionId);
            if (retiring || unknown || used.Count >= 1024 || used.Contains(request.Id))
                throw new InvalidOperationException("显示器操作未确认或当前会话已停用。");
            if (request.Epoch != peerEpoch || request.MonitorId != screen || sourceMonitor != localMonitor ||
                !inputs.TryGetValue(targetDevice, out var targetInput) || request.TargetInput != targetInput ||
                request.ExpectedInput != sourceInput || request.TargetInput == sourceInput)
                throw new UnauthorizedAccessException("显示器连接不匹配。");
            Task<DisplaySwitchOutcome>? result = null;
            if (!await vault.TryCommitAuthorizedGrantsAsync(screenGrants, peer, token, () =>
                { lock (dispatchAdmission) { RequireOpenDispatch(); result = queue.Enqueue(request); } }, ct).ConfigureAwait(false))
                throw new UnauthorizedAccessException("设备授权已变化。");
            used.Add(request.Id); pendingId = request.Id;
            return new(DowngradeUnprovenRemoteResultAsync(result ?? throw new InvalidOperationException("显示器操作未开始。")));
        }
        finally { gate.Release(); }
    }

    // An authenticated peer can acknowledge that its driver operation has
    // stopped, but its status alone cannot prove what is physically visible.
    // The private queue retains the original status for exact ACK retries.
    private static async Task<DisplaySwitchOutcome> DowngradeUnprovenRemoteResultAsync(Task<DisplaySwitchOutcome> completion)
    {
        var outcome = await completion.ConfigureAwait(false);
        return outcome.Status == "verified" ? outcome with { Status = "acceptedUnverified" } : outcome;
    }

    internal async Task<MultiPeerDisplayRequest?> DeliverAsync(Guid sessionId, Guid epoch, byte[] authenticatedToken,
        CancellationToken ct = default, Func<bool>? transportAdmission = null)
    {
        ArgumentNullException.ThrowIfNull(authenticatedToken);
        var supplied = authenticatedToken.ToArray();
        try
        {
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                RequireSession(sessionId); RequireToken(supplied);
                if (retiring) throw new InvalidOperationException("显示器会话已停用。");
                if (epoch != peerEpoch) throw new UnauthorizedAccessException("显示器授权代次不匹配。");
                RequireTransportAdmission(transportAdmission);
                MultiPeerDisplayRequest? result = null;
                if (!await vault.TryCommitAuthorizedGrantsAsync(screenGrants, peer, token, () =>
                    {
                        lock (dispatchAdmission)
                        {
                            if (dispatchClosing) throw new InvalidOperationException("显示器会话正在停止。");
                            // The peer may keep polling while the user checks
                            // the physical screen. No further operation is
                            // admitted until that check; this is not a broken
                            // transport or an uncertain delivery.
                            result = unknown || !IsOperationCurrent() ? null : queue.Deliver(epoch);
                        }
                    }, ct).ConfigureAwait(false))
                    throw new UnauthorizedAccessException("设备授权已变化。");
                return result;
            }
            finally { gate.Release(); }
        }
        finally { CryptographicOperations.ZeroMemory(supplied); }
    }

    internal async Task CompleteAsync(Guid sessionId, Guid id, string status, byte[] authenticatedToken,
        CancellationToken ct = default, Func<bool>? transportAdmission = null)
    {
        ArgumentNullException.ThrowIfNull(authenticatedToken);
        var supplied = authenticatedToken.ToArray();
        try
        {
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                RequireSession(sessionId); RequireToken(supplied);
                if (transportClosed) throw new UnauthorizedAccessException("显示器传输会话已失效。");
                RequireTransportAdmission(transportAdmission);
                if (!await vault.TryCommitAuthorizedGrantsAsync(screenGrants, peer, token, () =>
                    {
                        queue.Complete(id, status);
                        // A retry of an older ACK is receipt evidence only. It must
                        // not invalidate an observation or erase a newer request.
                        if (pendingId == id)
                        { unknown = true; unconfirmedId = id; pendingId = null; }
                    }, ct).ConfigureAwait(false))
                    throw new UnauthorizedAccessException("设备授权已变化。");
            }
            finally { gate.Release(); }
        }
        finally { CryptographicOperations.ZeroMemory(supplied); }
    }

    // Local explicit user observation only; never infer this from a successful
    // DDC reply or keyboard focus. A receipt must already establish that the
    // worker's operation finished. This method neither sends nor retries a write.
    // Screen state and candidate are updated together while the candidate gate
    // and grant transaction are held; a pending or replaced screen operation
    // rejects the observation rather than opening the queue prematurely.
    internal async Task<string> ConfirmVisibleAsync(Guid sessionId, Guid commandId, string visibleDevice,
        MultiScreenDisplayState screens, CancellationToken ct = default, Func<bool>? observationAdmission = null, Func<Action, bool>? commitObserved = null)
    {
        ArgumentNullException.ThrowIfNull(screens);
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            RequireSession(sessionId);
            if (!unknown || unconfirmedId != commandId || queue.HasUnresolvedCommand)
                throw new InvalidOperationException("画面确认已过期，或切屏操作尚未结束。");
            if (visibleDevice is null || !inputs.ContainsKey(visibleDevice))
                throw new ArgumentException("该电脑未连接此屏幕。", nameof(visibleDevice));
            if (!await vault.TryCommitAuthorizedGrantsAsync(screenGrants, peer, token,
                () =>
                {
                    if (observationAdmission is not null && !observationAdmission())
                        throw new InvalidOperationException("显示器设置已变化，请重新核对。");
                    void Commit() { screens.ConfirmObservedAfterCompletion(commandId, approvedScreen, visibleDevice); unknown = false; unconfirmedId = null; }
                    if (commitObserved is null) Commit();
                    else if (!commitObserved(Commit)) throw new UnauthorizedAccessException("显示器连接或配对已变化。");
                }, ct).ConfigureAwait(false))
                throw new UnauthorizedAccessException("设备授权已变化。");
            return visibleDevice;
        }
        finally { gate.Release(); }
    }

    // In-memory receipt evidence for the same live candidate only. This does not
    // re-deliver a command, reopen a transport, or confirm a physical screen.
    internal async Task<string> InspectReceiptAsync(Guid sessionId, Guid id, byte[] authenticatedToken,
        CancellationToken ct = default, Func<bool>? transportAdmission = null)
    {
        ArgumentNullException.ThrowIfNull(authenticatedToken);
        var supplied = authenticatedToken.ToArray();
        try
        {
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                RequireSession(sessionId); RequireToken(supplied);
                if (transportClosed || retiring) throw new UnauthorizedAccessException("显示器传输会话已失效。");
                RequireTransportAdmission(transportAdmission);
                string? result = null;
                if (!await vault.TryCommitAuthorizedGrantsAsync(screenGrants, peer, token,
                    () =>
                    {
                        lock (dispatchAdmission)
                        {
                            result = queue.InspectReceipt(id);
                            // A delivered but unfinished request is no longer
                            // authorized for a new write after stop begins.
                            // A completed receipt remains readable for ACK retry.
                            if ((dispatchClosing || !IsOperationCurrent()) && result == "deliveredUnknown") result = "unknown";
                        }
                    }, ct).ConfigureAwait(false))
                    throw new UnauthorizedAccessException("设备授权已变化。");
                return result ?? "unknown";
            }
            finally { gate.Release(); }
        }
        finally { CryptographicOperations.ZeroMemory(supplied); }
    }

    // Retirement blocks new commands before checking the queue. A delivered
    // request may still ACK, but an ACK does not establish a safe physical state.
    internal async Task<bool> TryRetireAsync(Guid sessionId, CancellationToken ct = default)
    {
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (sessionId != SessionId) throw new UnauthorizedAccessException("显示器会话不匹配。");
            if (retired) return true;
            retiring = true;
            if (pendingId is { } id && queue.CancelBeforeDelivery(id)) pendingId = null;
            if (queue.HasUnresolvedCommand || unknown) return false;
            retired = true; CryptographicOperations.ZeroMemory(token);
            return true;
        }
        finally { gate.Release(); }
    }

    // A real transport reset first acquires the same async admission gate, so
    // already-admitted mutations finish before reset; later ones are rejected.
    // No session lock is taken inside the vault transaction.
    internal async Task<bool> CloseTransportAsync(Guid sessionId, CancellationToken ct = default)
    {
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (sessionId != SessionId) throw new UnauthorizedAccessException("显示器会话不匹配。");
            if (retired) return true;
            transportClosed = true; retiring = true;
            if (pendingId is { } id && queue.CancelBeforeDelivery(id)) pendingId = null;
            if (queue.HasUnresolvedCommand || unknown) return false;
            retired = true; CryptographicOperations.ZeroMemory(token);
            return true;
        }
        finally { gate.Release(); }
    }

    private void RequireSession(Guid value)
    { if (retired || value != SessionId) throw new UnauthorizedAccessException("显示器会话不匹配。"); }
    private void RequireToken(byte[] value)
    { if (value.Length != token.Length || !CryptographicOperations.FixedTimeEquals(token, value)) throw new UnauthorizedAccessException("设备授权不匹配。"); }

    private static void RequireTransportAdmission(Func<bool>? admission)
    {
        if (admission is null) return; // Internal loopback candidate only.
        bool allowed;
        try { allowed = admission(); } catch (Exception) { allowed = false; }
        if (!allowed) throw new UnauthorizedAccessException("已确认的局域网已不可用。");
    }
}
