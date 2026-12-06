#if DISPLAY_LINK_CANDIDATE
namespace DesktopToolbox.DeskLink.Coordination;

// These values are scoped to one live candidate and one confirmed setup offer.
// Ready is peer-reported setup quiescence, never permission to operate hardware.
internal sealed record DisplaySetupHandoff(Guid Id, Guid OfferId, Guid Epoch, Guid Nonce,
    string ScreenId, string LocalMonitorId, uint Input, DateTimeOffset ExpiresUtc);
internal sealed record DisplaySetupHandoffReply(DisplaySetupHandoff? Handoff);

internal sealed partial class DisplayOfferCandidate
{
    private DisplaySetupHandoff? handoff;
    private bool handoffReady;
    private Func<bool>? handoffOwnerCurrent;
    internal bool IsClosing => Volatile.Read(ref closeRequested) != 0;

    // Time evidence only: after shutdown the setup identity is intentionally
    // gone, but its original monotonic and wall-clock deadline still matters.
    internal bool IsHandoffTimeCurrentAfterClose(DisplaySetupHandoff value)
    {
        var now = clock.GetUtcNow();
        var elapsed = clock.GetElapsedTime(confirmedDraftSetupTimestamp, clock.GetTimestamp());
        return now >= confirmedDraftSetupCreated && now < value.ExpiresUtc && elapsed >= TimeSpan.Zero && elapsed < Validity;
    }

    private void InvalidateHandoffInside() { handoff = null; handoffReady = false; handoffOwnerCurrent = null; guardOffer = null; guardRegistration = null; }

    private bool HandoffOwnerCurrent()
    {
        bool valid;
        try { valid = handoffOwnerCurrent?.Invoke() == true; }
        catch (Exception) { valid = false; }
        if (!valid) InvalidateHandoffInside();
        return valid;
    }

    private bool HandoffCurrent(DisplaySetupHandoff value) =>
        handoff == value && confirmedDraft is { } offer && confirmedDraftSetup is { } setup &&
        offer.OfferId == value.OfferId && offer.Epoch == value.Epoch && offer.ScreenId == value.ScreenId &&
        offer.LocalMonitorId == value.LocalMonitorId && offer.SelectedInput == value.Input &&
        IsWindowsSetupCurrent(setup, confirmedDraftSetupCreated, confirmedDraftSetupTimestamp);

    internal async Task<DisplaySetupHandoff> BeginHandoffAsync(DisplayOfferSnapshot snapshot, Func<bool> ownerCurrent, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot); ArgumentNullException.ThrowIfNull(ownerCurrent);
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            RequireOpen();
            DisplaySetupHandoff? result = null;
            if (!await vault.TryCommitAuthorizedAsync(peer, token, () =>
                {
                    if (Volatile.Read(ref closeRequested) != 0 || HasHostSetupCancellation() || handoff is not null ||
                        !ReferenceEquals(confirmedDraft, snapshot) || confirmedDraftSetup is not { } setup ||
                        snapshot.SelectedInput is not { } selected || !IsWindowsSetupCurrent(setup, confirmedDraftSetupCreated, confirmedDraftSetupTimestamp)) return;
                    result = new(Guid.NewGuid(), snapshot.OfferId, snapshot.Epoch, Guid.NewGuid(), snapshot.ScreenId,
                        snapshot.LocalMonitorId, selected, setup.ExpiresUtc);
                    handoff = result; handoffReady = false; handoffOwnerCurrent = ownerCurrent;
                }, ct).ConfigureAwait(false)) throw new UnauthorizedAccessException("设备授权已变化。");
            RequireOpen();
            if (result is null || !HandoffOwnerCurrent() || !HandoffCurrent(result)) throw new InvalidOperationException("设置核对已失效，无法准备交接。");
            return result;
        }
        finally { gate.Release(); }
    }

    internal async Task<DisplaySetupHandoff?> GetHandoffAsync(byte[] authenticatedToken, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(authenticatedToken);
        var supplied = authenticatedToken.ToArray();
        try
        {
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                RequireOpen(); RequireToken(supplied);
                if (!HandoffOwnerCurrent()) return null;
                DisplaySetupHandoff? result = null;
                if (!await vault.TryCommitAuthorizedAsync(peer, token, () =>
                    { if (Volatile.Read(ref closeRequested) == 0 && !HasHostSetupCancellation() && handoff is { } value && HandoffCurrent(value)) result = value; }, ct).ConfigureAwait(false))
                    throw new UnauthorizedAccessException("设备授权已变化。");
                RequireOpen(); return result is not null && HandoffOwnerCurrent() && HandoffCurrent(result) ? result : null;
            }
            finally { gate.Release(); }
        }
        finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(supplied); }
    }

    internal async Task<bool> CompleteHandoffAsync(DisplaySetupHandoff proof, byte[] authenticatedToken, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(proof); ArgumentNullException.ThrowIfNull(authenticatedToken);
        var supplied = authenticatedToken.ToArray();
        try
        {
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                RequireOpen(); RequireToken(supplied);
                if (!HandoffOwnerCurrent()) throw new InvalidOperationException("显示器设置会话已失效。");
                var accepted = false;
                if (!await vault.TryCommitAuthorizedAsync(peer, token, () =>
                    { if (Volatile.Read(ref closeRequested) == 0 && !HasHostSetupCancellation() && HandoffCurrent(proof)) { handoffReady = true; accepted = true; } }, ct).ConfigureAwait(false))
                    throw new UnauthorizedAccessException("设备授权已变化。");
                RequireOpen();
                if (!accepted || !HandoffOwnerCurrent() || !HandoffCurrent(proof)) throw new InvalidOperationException("显示器交接已失效或不匹配。");
                return true; // Repeated identical acknowledgements are idempotent.
            }
            finally { gate.Release(); }
        }
        finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(supplied); }
    }

    internal async Task<bool> IsHandoffReadyAsync(DisplaySetupHandoff proof, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(proof);
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            RequireOpen(); if (!HandoffOwnerCurrent()) return false; var result = false;
            if (!await vault.TryCommitAuthorizedAsync(peer, token, () =>
                { result = Volatile.Read(ref closeRequested) == 0 && !HasHostSetupCancellation() && handoffReady && HandoffCurrent(proof); }, ct).ConfigureAwait(false))
                throw new UnauthorizedAccessException("设备授权已变化。");
            RequireOpen(); return result && HandoffOwnerCurrent() && HandoffCurrent(proof);
        }
        finally { gate.Release(); }
    }

    // Irreversibly fence this setup transport only if the exact ready and grant
    // are still current. This is not itself authorization to issue DDC writes.
    internal async Task ClaimHandoffForTransitionAsync(DisplaySetupHandoff proof, DisplayOfferSnapshot snapshot, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(proof); ArgumentNullException.ThrowIfNull(snapshot);
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            RequireOpen();
            if (!HandoffOwnerCurrent() || !ReferenceEquals(confirmedDraft, snapshot))
                throw new InvalidOperationException("显示器设置核对已失效。");
            var claimed = false;
            if (!await vault.TryCommitAuthorizedAsync(peer, token, () =>
                {
                    if (Volatile.Read(ref closeRequested) != 0 || HasHostSetupCancellation() || !handoffReady ||
                        !ReferenceEquals(confirmedDraft, snapshot) || !HandoffCurrent(proof)) return;
                    Interlocked.Exchange(ref closeRequested, 1); claimed = true;
                }, ct).ConfigureAwait(false)) throw new UnauthorizedAccessException("设备授权已变化。");
            if (!claimed || !HandoffOwnerCurrent() || !HandoffCurrent(proof))
                throw new InvalidOperationException("显示器交接已失效或未完成。");
        }
        finally { gate.Release(); }
    }
}
#endif
