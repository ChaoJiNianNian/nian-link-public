#if DISPLAY_LINK_CANDIDATE
namespace DesktopToolbox.DeskLink.Coordination;

// Candidate handshake data, not a durable authorization to write a monitor.
internal sealed record DisplayGuardOffer(Guid Id, DisplaySetupHandoff Handoff, string Host, string Peer,
    string ScreenId, string MonitorId, uint HostInput, uint PeerInput);
internal sealed record DisplayGuardOfferReply(DisplayGuardOffer? Offer);
internal sealed record DisplayGuardRegistration(DisplayGuardOffer Offer, Guid Epoch)
{
    internal string ScreenId => Offer.ScreenId;
    internal uint HostInput => Offer.HostInput;
    internal uint PeerInput => Offer.PeerInput;
}
internal sealed record DisplayGuardRegistrationReply(DisplayGuardRegistration? Registration);

internal sealed partial class DisplayOfferCandidate
{
    private DisplayGuardOffer? guardOffer;
    private DisplayGuardRegistration? guardRegistration;

    private bool GuardOfferCurrent(DisplayGuardOffer? value) => value is not null && guardOffer == value && handoffReady &&
        HandoffCurrent(value.Handoff) && value.Handoff.ScreenId == value.ScreenId &&
        value.Handoff.LocalMonitorId == value.MonitorId && value.Handoff.Input == value.PeerInput;

    internal async Task<DisplayGuardOffer> BeginGuardOfferAsync(DisplaySetupHandoff proof, string host, string peerName,
        uint hostInput, CancellationToken ct)
    {
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            RequireOpen();
            if (!HandoffOwnerCurrent() || !handoffReady || !HandoffCurrent(proof) || peerName != peer ||
                string.IsNullOrWhiteSpace(host) || host == peerName || hostInput is 0 or > 255 || hostInput == proof.Input || guardOffer is not null)
                throw new InvalidOperationException("执行代次提议无效或设置会话已变化。");
            DisplayGuardOffer? result = null;
            if (!await vault.TryCommitAuthorizedAsync(peer, token, () =>
                {
                    if (Volatile.Read(ref closeRequested) == 0 && !HasHostSetupCancellation() && handoffReady && HandoffCurrent(proof))
                        guardOffer = result = new(Guid.NewGuid(), proof, host, peerName, proof.ScreenId, proof.LocalMonitorId, hostInput, proof.Input);
                }, ct).ConfigureAwait(false)) throw new UnauthorizedAccessException("设备授权已变化。");
            RequireOpen();
            return result is not null && HandoffOwnerCurrent() && GuardOfferCurrent(result) ? result
                : throw new InvalidOperationException("执行代次提议已失效。");
        }
        finally { gate.Release(); }
    }

    internal async Task<DisplayGuardOffer?> GetGuardOfferAsync(byte[] authenticatedToken, CancellationToken ct)
    {
        var supplied = authenticatedToken.ToArray();
        try
        {
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                RequireOpen(); RequireToken(supplied);
                if (!HandoffOwnerCurrent()) return null;
                DisplayGuardOffer? result = null;
                if (!await vault.TryCommitAuthorizedAsync(peer, token, () =>
                    { if (Volatile.Read(ref closeRequested) == 0 && !HasHostSetupCancellation() && guardOffer is { } value && GuardOfferCurrent(value)) result = value; }, ct).ConfigureAwait(false))
                    throw new UnauthorizedAccessException("设备授权已变化。");
                RequireOpen(); return result is not null && HandoffOwnerCurrent() && GuardOfferCurrent(result) ? result : null;
            }
            finally { gate.Release(); }
        }
        finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(supplied); }
    }

    internal async Task<bool> CompleteGuardRegistrationAsync(DisplayGuardRegistration registration, byte[] authenticatedToken, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(registration);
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
                    {
                        if (Volatile.Read(ref closeRequested) != 0 || HasHostSetupCancellation() || registration.Epoch == Guid.Empty ||
                            !GuardOfferCurrent(registration.Offer) || guardRegistration is not null && guardRegistration != registration) return;
                        guardRegistration = registration; accepted = true;
                    }, ct).ConfigureAwait(false)) throw new UnauthorizedAccessException("设备授权已变化。");
                RequireOpen();
                if (!accepted || !HandoffOwnerCurrent() || !GuardOfferCurrent(registration.Offer))
                    throw new InvalidOperationException("执行代次登记已失效或不匹配。");
                return true;
            }
            finally { gate.Release(); }
        }
        finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(supplied); }
    }

    internal async Task<DisplayGuardRegistration?> InspectGuardRegistrationAsync(DisplayGuardOffer offer, CancellationToken ct)
    {
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            RequireOpen(); if (!HandoffOwnerCurrent()) return null;
            DisplayGuardRegistration? result = null;
            if (!await vault.TryCommitAuthorizedAsync(peer, token, () =>
                { if (Volatile.Read(ref closeRequested) == 0 && !HasHostSetupCancellation() && GuardOfferCurrent(offer)) result = guardRegistration; }, ct).ConfigureAwait(false))
                throw new UnauthorizedAccessException("设备授权已变化。");
            RequireOpen(); return result is not null && HandoffOwnerCurrent() && GuardOfferCurrent(offer) ? result : null;
        }
        finally { gate.Release(); }
    }

    internal async Task<bool> IsGuardRegistrationReadyAsync(DisplayGuardRegistration registration, byte[] authenticatedToken, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(registration);
        var supplied = authenticatedToken.ToArray();
        try
        {
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                RequireOpen(); RequireToken(supplied);
                if (!HandoffOwnerCurrent()) return false;
                var result = false;
                if (!await vault.TryCommitAuthorizedAsync(peer, token, () =>
                    { result = Volatile.Read(ref closeRequested) == 0 && !HasHostSetupCancellation() && GuardOfferCurrent(registration.Offer) && guardRegistration == registration; }, ct).ConfigureAwait(false))
                    throw new UnauthorizedAccessException("设备授权已变化。");
                RequireOpen(); return result && HandoffOwnerCurrent() && GuardOfferCurrent(registration.Offer);
            }
            finally { gate.Release(); }
        }
        finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(supplied); }
    }
}
#endif
