using System.Security.Cryptography;

namespace DesktopToolbox.DeskLink.Coordination;

// Candidate-only untrusted proposal. An offer is not permission to operate a screen.
internal sealed record DisplayOfferRequest(Guid OfferId, Guid Epoch, string ScreenId, string LocalMonitorId,
    uint VendorId, uint ProductId, IReadOnlyList<uint> Inputs)
{
    public Guid? SetupNonce { get; init; }
    public uint? SelectedInput { get; init; }
}

internal sealed record DisplayOfferSnapshot(Guid OfferId, Guid Epoch, string ScreenId, string LocalMonitorId,
    uint VendorId, uint ProductId, IReadOnlyList<uint> Inputs, DateTimeOffset ReceivedUtc, DateTimeOffset ExpiresUtc)
{
    public Guid? SetupNonce { get; init; }
    public uint? SelectedInput { get; init; }
}

// Host-issued values are only valid for this in-memory, authenticated offer
// candidate. They are not a persistent pairing credential or screen identity.
internal sealed record WindowsDisplaySetupInvitation(Guid Nonce, Guid Epoch, string ScreenId, DateTimeOffset ExpiresUtc);
internal sealed record WindowsDisplaySetupReply(WindowsDisplaySetupInvitation? Invitation);

// A recent response is only a liveness observation, never lasting permission.
internal sealed record DisplayOfferChallenge(Guid OfferId, Guid Epoch, Guid Nonce);
internal sealed record DisplayOfferWithdrawal(Guid OfferId, Guid Epoch);

/// <summary>
/// Holds at most one short-lived proposal for one existing source grant. It does
/// not create a display command or persist/transfer user consent.
/// </summary>
internal sealed partial class DisplayOfferCandidate
{
    private const int MaximumIdsPerSession = 1024;
    private static readonly TimeSpan Validity = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ChallengeValidity = TimeSpan.FromSeconds(5);
    private readonly MultiDeviceCredentialVault vault;
    private readonly string peer;
    private readonly byte[] token;
    private readonly TimeProvider clock;
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly object transportGate = new();
#if DISPLAY_LINK_CANDIDATE
    private readonly HashSet<Guid> hostSetupCancellations = [];
#endif
    private readonly HashSet<Guid> used = [];
    private object? transport;
    private bool closed;
    private int closeRequested;
    private DisplayOfferSnapshot? pending;
    private WindowsDisplaySetupInvitation? windowsSetup;
    private DateTimeOffset windowsSetupCreated;
    private long windowsSetupTimestamp;
    private Func<bool>? transportAdmission;
    private long pendingTimestamp;
    private DisplayOfferChallenge? challenge;
    private DateTimeOffset challengeIssuedUtc;
    private long challengeTimestamp;
    private bool challengeAnswered;
#if DISPLAY_LINK_CANDIDATE
    private DisplayOfferSnapshot? confirmedDraft;
    private WindowsDisplaySetupInvitation? confirmedDraftSetup;
    private DateTimeOffset confirmedDraftSetupCreated;
    private long confirmedDraftSetupTimestamp;
    private bool confirmedDraftClaimed;
#endif

    private DisplayOfferCandidate(MultiDeviceCredentialVault vault, string peer, byte[] token, TimeProvider clock)
    { this.vault = vault; this.peer = peer; this.token = token; this.clock = clock; }

    internal static DisplayOfferCandidate Create(MultiDeviceCredentialVault vault, string peer, TimeProvider? clock = null)
    {
        ArgumentNullException.ThrowIfNull(vault);
        DeskflowProfile.ValidateName(peer);
        return new(vault, peer, vault.ReadTokenForEndpoint(peer), clock ?? TimeProvider.System);
    }

    internal bool IsBoundTo(MultiDeviceCredentialVault expectedVault, string expectedPeer) =>
        ReferenceEquals(vault, expectedVault) && string.Equals(peer, expectedPeer, StringComparison.Ordinal);

    internal void AttachTransport(object owner, Func<bool>? admission = null)
    {
        ArgumentNullException.ThrowIfNull(owner);
        lock (transportGate)
        {
            if (Volatile.Read(ref closeRequested) != 0 || closed || transport is not null) throw new InvalidOperationException("显示器提议会话已结束或已绑定。");
            transport = owner;
            transportAdmission = admission;
        }
    }

    // Host action only. Replacing an invitation invalidates any earlier UI
    // prompt and offer; the host chooses the screen, never the remote peer.
    internal async Task<WindowsDisplaySetupInvitation> BeginWindowsSetupAsync(string screenId, bool userApproved, CancellationToken ct = default)
    {
        if (!userApproved) throw new InvalidOperationException("请先确认主控显示器。");
        if (!IsValidScreenId(screenId)) throw new ArgumentException("主控显示器标识无效。", nameof(screenId));
        RequireOpen();
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            RequireOpen();
            var now = clock.GetUtcNow(); var timestamp = clock.GetTimestamp();
            var next = new WindowsDisplaySetupInvitation(Guid.NewGuid(), Guid.NewGuid(), screenId, now.Add(Validity));
            var accepted = false;
            if (!await vault.TryCommitAuthorizedAsync(peer, token, () =>
                {
                    if (Volatile.Read(ref closeRequested) != 0 || HasHostSetupCancellation()) return;
                    windowsSetup = next; windowsSetupCreated = now; windowsSetupTimestamp = timestamp;
#if DISPLAY_LINK_CANDIDATE
                    confirmedDraft = null; confirmedDraftSetup = null; InvalidateHandoffInside();
#endif
                    pending = null; challenge = null; challengeAnswered = false; accepted = true;
                }, ct).ConfigureAwait(false)) throw new UnauthorizedAccessException("设备授权已变化。");
            if (HasHostSetupCancellation())
            {
                if (windowsSetup == next) { windowsSetup = null; pending = null; challenge = null; challengeAnswered = false; }
                throw new InvalidOperationException("显示器设置正在取消，请等待结束。");
            }
            RequireOpen();
            if (!accepted || !IsWindowsSetupCurrent()) throw new InvalidOperationException("显示器设置邀请已失效。");
            return next;
        }
        finally { gate.Release(); }
    }

#if DISPLAY_LINK_CANDIDATE
    // The local owner fences the candidate synchronously before awaiting any
    // in-flight operation. Registrations remain on cancellation/failure until
    // that exact owner retries and completes, or the transport is closed.
    internal Guid RegisterHostSetupCancellation()
    {
        var id = Guid.NewGuid();
        lock (transportGate) hostSetupCancellations.Add(id);
        return id;
    }

    internal async Task CompleteHostSetupCancellationAsync(Guid id, WindowsDisplaySetupInvitation? expected, CancellationToken ct = default)
    {
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            lock (transportGate)
            {
                if (!hostSetupCancellations.Contains(id)) return;
                // An old cancel must never clear a newer invitation.
                if (expected is not null && windowsSetup == expected)
                {
                    windowsSetup = null; pending = null; challenge = null; challengeAnswered = false;
                }
                if (expected is not null && confirmedDraftSetup == expected)
                { confirmedDraft = null; confirmedDraftSetup = null; InvalidateHandoffInside(); }
                hostSetupCancellations.Remove(id);
            }
        }
        finally { gate.Release(); }
    }
#endif

    private bool HasHostSetupCancellation()
    {
#if DISPLAY_LINK_CANDIDATE
        lock (transportGate) return hostSetupCancellations.Count != 0;
#else
        return false;
#endif
    }

    internal async Task<WindowsDisplaySetupInvitation?> GetWindowsSetupAsync(byte[] authenticatedToken, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(authenticatedToken);
        var supplied = authenticatedToken.ToArray();
        try
        {
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                RequireOpen(); RequireToken(supplied);
                WindowsDisplaySetupInvitation? result = null;
                if (!await vault.TryCommitAuthorizedAsync(peer, token, () =>
                    { if (Volatile.Read(ref closeRequested) == 0 && IsWindowsSetupCurrent()) result = windowsSetup; }, ct).ConfigureAwait(false))
                    throw new UnauthorizedAccessException("设备授权已变化。");
                RequireOpen();
                return result is not null && IsWindowsSetupCurrent() ? result : null;
            }
            finally { gate.Release(); }
        }
        finally { CryptographicOperations.ZeroMemory(supplied); }
    }

    internal async Task<DisplayOfferSnapshot> PublishAsync(DisplayOfferRequest proposal, byte[] authenticatedToken,
        CancellationToken ct = default, Func<bool>? transportAdmission = null)
    {
        ArgumentNullException.ThrowIfNull(proposal);
        ArgumentNullException.ThrowIfNull(authenticatedToken);
        // Take an immutable copy before using untrusted request values.
        var inputs = proposal.Inputs?.Take(17).ToArray() ?? throw new ArgumentException("显示器输入信息无效。", nameof(proposal));
        Validate(proposal, inputs);
        var supplied = authenticatedToken.ToArray();
        try
        {
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                RequireOpen(); RequireToken(supplied); RequireTransportAdmission(transportAdmission);
                if (IsWindowsSetupCurrent() && proposal.SetupNonce is null)
                    throw new InvalidOperationException("当前正在核对 Windows 显示器设置。");
                if (proposal.SetupNonce is { } nonce && (!IsWindowsSetupCurrent() || windowsSetup!.Nonce != nonce ||
                    windowsSetup.Epoch != proposal.Epoch || windowsSetup.ScreenId != proposal.ScreenId))
                    throw new InvalidOperationException("显示器设置邀请已变化或失效。");
                if (used.Count >= MaximumIdsPerSession || used.Contains(proposal.OfferId))
                    throw new InvalidOperationException("显示器提议已使用或会话已满。");
                var received = clock.GetUtcNow();
                var timestamp = clock.GetTimestamp();
                var snapshot = new DisplayOfferSnapshot(proposal.OfferId, proposal.Epoch, proposal.ScreenId, proposal.LocalMonitorId,
                    proposal.VendorId, proposal.ProductId, Array.AsReadOnly(inputs), received, received.Add(Validity))
                    { SetupNonce = proposal.SetupNonce, SelectedInput = proposal.SelectedInput };
                var admitted = false;
                if (!await vault.TryCommitAuthorizedAsync(peer, token, () =>
                    {
                        if (Volatile.Read(ref closeRequested) != 0) return;
                        used.Add(proposal.OfferId); pending = snapshot; pendingTimestamp = timestamp;
#if DISPLAY_LINK_CANDIDATE
                        confirmedDraft = null; confirmedDraftSetup = null; InvalidateHandoffInside();
#endif
                        challenge = null; challengeAnswered = false; admitted = true;
                    }, ct).ConfigureAwait(false))
                    throw new UnauthorizedAccessException("设备授权已变化。");
                RequireOpen();
                if (!admitted) throw new UnauthorizedAccessException("显示器提议会话已结束。");
                if (!IsCurrent()) { pending = null; throw new InvalidOperationException("显示器提议已过期。"); }
                return snapshot;
            }
            finally { gate.Release(); }
        }
        finally { CryptographicOperations.ZeroMemory(supplied); }
    }

    // Only local host code may issue a challenge after the user explicitly
    // reviews this exact offer. Creating one invalidates every earlier nonce.
    internal async Task<DisplayOfferChallenge> BeginChallengeAsync(Guid id, bool userApproved,
        CancellationToken ct = default, Func<bool>? transportAdmission = null)
    {
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            RequireOpen(); RequireTransportAdmission(transportAdmission);
            if (!userApproved || id == Guid.Empty || !IsCurrent() || pending!.OfferId != id)
                throw new InvalidOperationException("显示器提议未确认、已过期或已被替换。");
            var request = new DisplayOfferChallenge(id, pending.Epoch, Guid.NewGuid());
            var issued = clock.GetUtcNow(); var timestamp = clock.GetTimestamp(); var accepted = false;
            if (!await vault.TryCommitAuthorizedAsync(peer, token, () =>
                {
                    if (Volatile.Read(ref closeRequested) != 0) return;
                    challenge = request; challengeAnswered = false; challengeIssuedUtc = issued;
                    challengeTimestamp = timestamp; accepted = true;
                }, ct).ConfigureAwait(false)) throw new UnauthorizedAccessException("设备授权已变化。");
            RequireOpen();
            if (!accepted || !IsCurrent() || !IsChallengeCurrent())
            { challenge = null; throw new InvalidOperationException("显示器活性核对已过期。"); }
            return request;
        }
        finally { gate.Release(); }
    }

    // Only the currently authenticated peer with the exact candidate epoch can
    // receive a pending challenge. This doesn't itself approve the offer.
    internal async Task<DisplayOfferChallenge?> GetChallengeAsync(Guid epoch, byte[] authenticatedToken,
        CancellationToken ct = default, Func<bool>? transportAdmission = null)
    {
        ArgumentNullException.ThrowIfNull(authenticatedToken);
        var supplied = authenticatedToken.ToArray();
        try
        {
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                RequireOpen(); RequireToken(supplied); RequireTransportAdmission(transportAdmission);
                DisplayOfferChallenge? result = null;
                var current = IsCurrent() && IsChallengeCurrent() && !challengeAnswered && challenge!.Epoch == epoch;
                if (!await vault.TryCommitAuthorizedAsync(peer, token, () =>
                    { if (Volatile.Read(ref closeRequested) == 0 && current) result = challenge; }, ct).ConfigureAwait(false))
                    throw new UnauthorizedAccessException("设备授权已变化。");
                RequireOpen();
                return result is not null && IsCurrent() && IsChallengeCurrent() ? result : null;
            }
            finally { gate.Release(); }
        }
        finally { CryptographicOperations.ZeroMemory(supplied); }
    }

    // A response is one-time and grant-bound; it still does not prove that a
    // later command will execute before a subsequent Stop or network failure.
    internal async Task CompleteChallengeAsync(DisplayOfferChallenge response, byte[] authenticatedToken,
        CancellationToken ct = default, Func<bool>? transportAdmission = null)
    {
        ArgumentNullException.ThrowIfNull(response); ArgumentNullException.ThrowIfNull(authenticatedToken);
        var supplied = authenticatedToken.ToArray();
        try
        {
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                RequireOpen(); RequireToken(supplied); RequireTransportAdmission(transportAdmission);
                var current = IsCurrent() && IsChallengeCurrent() && !challengeAnswered && challenge == response;
                var accepted = false;
                if (!await vault.TryCommitAuthorizedAsync(peer, token, () =>
                    { if (Volatile.Read(ref closeRequested) == 0 && current) { challengeAnswered = true; accepted = true; } }, ct).ConfigureAwait(false))
                    throw new UnauthorizedAccessException("设备授权已变化。");
                RequireOpen();
                if (!accepted) throw new InvalidOperationException("显示器活性核对不匹配或已完成。");
                if (!IsCurrent() || !IsChallengeCurrent())
                { challenge = null; challengeAnswered = false; throw new InvalidOperationException("显示器活性核对已失效。"); }
            }
            finally { gate.Release(); }
        }
        finally { CryptographicOperations.ZeroMemory(supplied); }
    }

    internal async Task<DisplayOfferSnapshot?> InspectAsync(CancellationToken ct = default, Func<bool>? transportAdmission = null)
    {
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            RequireOpen(); RequireTransportAdmission(transportAdmission);
            DisplayOfferSnapshot? snapshot = null;
            var current = IsCurrent();
            if (!await vault.TryCommitAuthorizedAsync(peer, token, () =>
                { if (Volatile.Read(ref closeRequested) != 0) return; if (current) snapshot = pending; else pending = null; }, ct).ConfigureAwait(false))
                throw new UnauthorizedAccessException("设备授权已变化。");
            RequireOpen();
            if (snapshot is not null && !IsCurrent()) { pending = null; return null; }
            return snapshot;
        }
        finally { gate.Release(); }
    }

    // A successful withdrawal blocks an already received or still in-flight
    // publication of this exact offer. It cannot recall a snapshot confirmed
    // before the withdrawal reached the host.
    internal async Task WithdrawAsync(DisplayOfferWithdrawal withdrawal, byte[] authenticatedToken, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(withdrawal);
        ArgumentNullException.ThrowIfNull(authenticatedToken);
        if (withdrawal.OfferId == Guid.Empty || withdrawal.Epoch == Guid.Empty)
            throw new ArgumentException("显示器提议标识无效。", nameof(withdrawal));
        var supplied = authenticatedToken.ToArray();
        try
        {
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                RequireOpen(); RequireToken(supplied);
                if (pending is { } existing && existing.OfferId == withdrawal.OfferId && existing.Epoch != withdrawal.Epoch)
                    throw new UnauthorizedAccessException("显示器提议代次不匹配。");
                if (!used.Contains(withdrawal.OfferId) && used.Count >= MaximumIdsPerSession)
                    throw new InvalidOperationException("显示器提议会话已满。");
                var withdrawn = false;
                if (!await vault.TryCommitAuthorizedAsync(peer, token, () =>
                    {
                        if (Volatile.Read(ref closeRequested) != 0) return;
                        used.Add(withdrawal.OfferId);
                        if (pending is { } item && item.OfferId == withdrawal.OfferId && item.Epoch == withdrawal.Epoch)
                        { pending = null; challenge = null; challengeAnswered = false; }
                        if (windowsSetup?.Epoch == withdrawal.Epoch) windowsSetup = null;
#if DISPLAY_LINK_CANDIDATE
                        if (confirmedDraft is { } confirmed && confirmed.OfferId == withdrawal.OfferId && confirmed.Epoch == withdrawal.Epoch)
                        { confirmedDraft = null; confirmedDraftSetup = null; InvalidateHandoffInside(); }
#endif
                        withdrawn = true;
                    }, ct).ConfigureAwait(false)) throw new UnauthorizedAccessException("设备授权已变化。");
                RequireOpen();
                if (!withdrawn) throw new UnauthorizedAccessException("显示器提议会话已结束。");
            }
            finally { gate.Release(); }
        }
        finally { CryptographicOperations.ZeroMemory(supplied); }
    }

    // Only local host code may call this with userApproved=true. It returns a
    // snapshot for review; it does not start a worker or authorize a command.
    internal async Task<DisplayOfferSnapshot> ConfirmOnceAsync(Guid id, bool userApproved,
        CancellationToken ct = default, Func<bool>? transportAdmission = null)
    {
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            RequireOpen(); RequireTransportAdmission(transportAdmission);
            DisplayOfferSnapshot? snapshot = null;
            var accepted = false;
            var current = IsCurrent();
            var proofCurrent = current && IsChallengeCurrent() && challengeAnswered && challenge!.OfferId == id;
            var issuedUtc = challengeIssuedUtc; var issuedTimestamp = challengeTimestamp;
            var setupSnapshot = windowsSetup; var setupCreated = windowsSetupCreated; var setupTimestamp = windowsSetupTimestamp;
            if (!await vault.TryCommitAuthorizedAsync(peer, token, () =>
                {
                    if (Volatile.Read(ref closeRequested) != 0) return;
                    if (!current) { pending = null; return; }
                    if (!userApproved || !proofCurrent || id == Guid.Empty || pending!.OfferId != id) return;
                    snapshot = pending; pending = null; challenge = null; challengeAnswered = false; accepted = true;
                    if (snapshot.SetupNonce is not null) windowsSetup = null;
                }, ct).ConfigureAwait(false))
                throw new UnauthorizedAccessException("设备授权已变化。");
            RequireOpen();
            if (!accepted || snapshot is null) throw new InvalidOperationException("显示器提议未确认、已过期或已被替换。");
            if (!IsCurrent(snapshot, pendingTimestamp) || !IsChallengeTimeCurrent(issuedUtc, issuedTimestamp))
                throw new InvalidOperationException("显示器提议或活性核对已过期。");
            if (snapshot.SetupNonce is { } setupNonce &&
                (setupSnapshot is null || setupSnapshot.Nonce != setupNonce || !IsWindowsSetupCurrent(setupSnapshot, setupCreated, setupTimestamp)))
                throw new InvalidOperationException("显示器设置邀请已过期。");
#if DISPLAY_LINK_CANDIDATE
            if (snapshot.SetupNonce is not null)
            {
                confirmedDraft = snapshot; confirmedDraftSetup = setupSnapshot;
                confirmedDraftSetupCreated = setupCreated; confirmedDraftSetupTimestamp = setupTimestamp;
                confirmedDraftClaimed = false;
            }
#endif
            return snapshot;
        }
        finally { gate.Release(); }
    }

#if DISPLAY_LINK_CANDIDATE
    // A confirmation may only support saving a disabled draft. It is invalidated
    // by the next setup, withdrawal or transport closure; it is never authorization.
    internal async Task<bool> IsConfirmedDraftCurrentAsync(DisplayOfferSnapshot snapshot, CancellationToken ct, bool claim = false)
    {
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            RequireOpen();
            var current = false;
            if (!await vault.TryCommitAuthorizedAsync(peer, token, () =>
                {
                    current = ReferenceEquals(confirmedDraft, snapshot) && confirmedDraftSetup is { } setup &&
                        IsWindowsSetupCurrent(setup, confirmedDraftSetupCreated, confirmedDraftSetupTimestamp) && (!claim || !confirmedDraftClaimed);
                    if (current && claim) confirmedDraftClaimed = true;
                }, ct).ConfigureAwait(false)) return false;
            RequireOpen();
            return current;
        }
        finally { gate.Release(); }
    }
#endif

    internal async Task<bool> CloseTransportAsync(CancellationToken ct = default)
    {
        BeginClose();
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            lock (transportGate)
            {
                if (closed) return true;
                closed = true;
            }
            pending = null;
            windowsSetup = null;
#if DISPLAY_LINK_CANDIDATE
            confirmedDraft = null; confirmedDraftSetup = null; InvalidateHandoffInside();
#endif
            challenge = null; challengeAnswered = false;
            CryptographicOperations.ZeroMemory(token);
            return true;
        }
        finally { gate.Release(); }
    }

    // Revocation cannot wait for an async gate before making future admissions
    // fail. Cleanup may still be canceled and retried separately.
    internal void BeginClose() => Interlocked.Exchange(ref closeRequested, 1);

    private void RequireOpen()
    { if (Volatile.Read(ref closeRequested) != 0 || closed) throw new UnauthorizedAccessException("显示器提议会话已结束。"); if (HasHostSetupCancellation()) throw new InvalidOperationException("显示器设置正在取消，请等待结束。"); RequireTransportAdmission(transportAdmission); }
    private void RequireToken(byte[] supplied)
    { if (supplied.Length != token.Length || !CryptographicOperations.FixedTimeEquals(supplied, token)) throw new UnauthorizedAccessException("设备授权不匹配。"); }
    private bool IsCurrent()
    {
        if (pending is null) return false;
        return IsCurrent(pending, pendingTimestamp) && (pending.SetupNonce is null || IsWindowsSetupCurrent() && windowsSetup!.Nonce == pending.SetupNonce);
    }
    private bool IsWindowsSetupCurrent()
    {
        if (windowsSetup is null) return false;
        return IsWindowsSetupCurrent(windowsSetup, windowsSetupCreated, windowsSetupTimestamp);
    }
    private bool IsWindowsSetupCurrent(WindowsDisplaySetupInvitation setup, DateTimeOffset created, long timestamp)
    {
        var now = clock.GetUtcNow(); var elapsed = clock.GetElapsedTime(timestamp, clock.GetTimestamp());
        return now >= created && now < setup.ExpiresUtc && elapsed >= TimeSpan.Zero && elapsed < Validity;
    }
    private bool IsCurrent(DisplayOfferSnapshot snapshot, long timestamp)
    {
        var now = clock.GetUtcNow();
        var elapsed = clock.GetElapsedTime(timestamp, clock.GetTimestamp());
        return now >= snapshot.ReceivedUtc && now < snapshot.ExpiresUtc && elapsed >= TimeSpan.Zero && elapsed < Validity;
    }
    private bool IsChallengeCurrent()
    {
        if (challenge is null || pending is null || challenge.OfferId != pending.OfferId || challenge.Epoch != pending.Epoch) return false;
        return IsChallengeTimeCurrent(challengeIssuedUtc, challengeTimestamp);
    }
    private bool IsChallengeTimeCurrent(DateTimeOffset issued, long timestamp)
    {
        var now = clock.GetUtcNow(); var elapsed = clock.GetElapsedTime(timestamp, clock.GetTimestamp());
        return now >= issued && now - issued < ChallengeValidity && elapsed >= TimeSpan.Zero && elapsed < ChallengeValidity;
    }
    private static void Validate(DisplayOfferRequest value, IReadOnlyList<uint> inputs)
    {
        var windows = value.SetupNonce is { } nonce && nonce != Guid.Empty && value.SelectedInput is > 0 and <= 255 &&
            value.VendorId == 0 && value.ProductId == 0 && inputs.Count <= 16 &&
            value.LocalMonitorId is not null && !value.LocalMonitorId.StartsWith(@"\\.\DISPLAY", StringComparison.OrdinalIgnoreCase);
        var mac = value.SetupNonce is null && value.SelectedInput is null &&
            value.VendorId is > 0 and <= ushort.MaxValue && value.ProductId is > 0 and <= ushort.MaxValue && inputs.Count is >= 2 and <= 16;
        if (value.OfferId == Guid.Empty || value.Epoch == Guid.Empty ||
            !IsValidScreenId(value.ScreenId) ||
            string.IsNullOrWhiteSpace(value.LocalMonitorId) || value.LocalMonitorId.Length > 256 || value.LocalMonitorId.Any(char.IsControl) ||
            (!windows && !mac) || inputs.Any(input => input is 0 or > 255) || inputs.Distinct().Count() != inputs.Count)
            throw new ArgumentException("显示器提议无效。", nameof(value));
    }
    // This is the stable protocol identifier, not the user-facing screen name.
    internal static bool IsValidScreenId(string? value) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= 64 &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
    private static void RequireTransportAdmission(Func<bool>? admission)
    {
        if (admission is null) return; // Internal candidate may use loopback.
        bool allowed;
        try { allowed = admission(); } catch (Exception) { allowed = false; }
        if (!allowed) throw new UnauthorizedAccessException("已确认的局域网已不可用。");
    }
}
