#if PEER_LOCAL_REVOCATION_RESEARCH || PEER_LOCAL_REVOCATION_PRODUCT
using System.Security.Cryptography;

namespace DesktopToolbox.DeskLink;

public sealed partial class PeerInvitationStore
{
    // Deterministic fault injection for isolated tests; product callers never set it.
#if PEER_LOCAL_REVOCATION_RESEARCH
    internal Action? LocalRevocationReviewCheckpointForTesting { get; set; }
#endif
#if PEER_LOCAL_REVOCATION_RESEARCH
    internal Action<string>? LocalRevocationRetiredCheckpointForTesting { get; set; }
#endif
    // Read-only capability for a future explicit local revocation. It carries no
    // token and does not itself revoke trust, delete evidence or authorize a peer.
    internal sealed record LocalRevocationReview(
        object Owner, Guid TransactionId, Guid StageId, PairingHistoricalBinding Binding,
        string ActiveCipherHash, string CompletionCipherHash, string TokenHash, string? RetiredCipherHash)
    {
        public override string ToString() => "LocalRevocationReview { evidence = [redacted] }";
    }

    internal async Task<LocalRevocationReview?> CaptureLocalRevocationReviewAsync(CancellationToken ct = default)
    {
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try { ObjectDisposedException.ThrowIf(disposed, this); return await CaptureLocalRevocationReviewLockedAsync(ct).ConfigureAwait(false); }
        finally { gate.Release(); }
    }

    internal async Task<bool> IsCurrentLocalRevocationReviewAsync(LocalRevocationReview reviewed, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(reviewed);
        if (!ReferenceEquals(reviewed.Owner, this)) return false;
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            try { return reviewed == await CaptureLocalRevocationReviewLockedAsync(ct).ConfigureAwait(false); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or CryptographicException or
                InvalidDataException or ArgumentException or FormatException or InvalidOperationException or System.Text.Json.JsonException)
            { return false; }
        }
        finally { gate.Release(); }
    }

    private async Task<LocalRevocationReview?> CaptureLocalRevocationReviewLockedAsync(CancellationToken ct)
    {
        await VerifyPendingPreviousRotationLockedAsync(ct).ConfigureAwait(false);
        var state = await InspectPairingRecoveryLockedAsync(ct).ConfigureAwait(false);
        if (state.Phase != PairingRecoveryPhase.CompletedAwaitingHost) return null;
        var paths = Directory.EnumerateFileSystemEntries(directory, "peer-completed-*.bin").ToArray();
        if (paths.Length != 1) return null; // Never guess which completion a user meant to revoke.
        var completionPath = paths[0];
        var activeBytes = await ReadReadyEvidenceFileAsync(file, ct).ConfigureAwait(false);
        var completionBytes = await ReadReadyEvidenceFileAsync(completionPath, ct).ConfigureAwait(false);
        var active = ParseProtectedInvitation(activeBytes);
        var evidence = ParseFinalEvidence(completionBytes);
        if (active != Volatile.Read(ref invitation) ||
            !string.Equals(completionPath, CompletedPath(evidence.Identity.TransactionId), StringComparison.OrdinalIgnoreCase)) return null;
        ValidatePending(evidence.Identity, active, evidence.InvitationDigest);
        if (active.Host != evidence.Host || active.Port != evidence.ControlPort ||
            active.KeyboardPort != evidence.KeyboardPort || active.DataPort != evidence.DataPort) return null;
        var binding = new PairingHistoricalBinding(evidence.Identity, evidence.StageId, evidence.Slot, evidence.DataPortBase,
            evidence.Host, evidence.ControlPort, evidence.KeyboardPort, evidence.DataPort, evidence.InvitationDigest);
        PairingHistoricalRecoveryRules.ValidateBinding(binding);
        var retiredBytes = File.Exists(RetiredPath) ? await ReadRetiredFileAsync(ct).ConfigureAwait(false) : null;
#if PEER_LOCAL_REVOCATION_RESEARCH
        LocalRevocationRetiredCheckpointForTesting?.Invoke("read");
#endif
        var retired = retiredBytes is null ? [] : ParseRetired(retiredBytes);
#if PEER_LOCAL_REVOCATION_RESEARCH
        LocalRevocationRetiredCheckpointForTesting?.Invoke("parsed");
#endif
        var conflicts = retired.Where(x => x.TransactionId == evidence.Identity.TransactionId || x.SessionId == evidence.Identity.SessionId ||
            x.OfferNonce == evidence.Identity.OfferNonce).ToArray();
        if (conflicts.Length > 1 || conflicts.Length == 1 && conflicts[0] != RetiredOf(binding, RetiredCompleted)) return null;
        var tokenHash = HashLocalRevocationToken(active.Token);
        ct.ThrowIfCancellationRequested();
#if PEER_LOCAL_REVOCATION_RESEARCH
        LocalRevocationReviewCheckpointForTesting?.Invoke();
#endif
        var activeAgain = await ReadReadyEvidenceFileAsync(file, ct).ConfigureAwait(false);
        var completionAgain = await ReadReadyEvidenceFileAsync(completionPath, ct).ConfigureAwait(false);
        var retiredAgain = File.Exists(RetiredPath) ? await ReadRetiredFileAsync(ct).ConfigureAwait(false) : null;
        if (!CryptographicOperations.FixedTimeEquals(activeBytes, activeAgain) ||
            !CryptographicOperations.FixedTimeEquals(completionBytes, completionAgain) ||
            (retiredBytes is null ? retiredAgain is not null : retiredAgain is null ||
                !CryptographicOperations.FixedTimeEquals(retiredBytes, retiredAgain)) ||
            active != Volatile.Read(ref invitation) ||
            (await InspectPairingRecoveryLockedAsync(ct).ConfigureAwait(false)).Phase != PairingRecoveryPhase.CompletedAwaitingHost)
            return null;
        return new(this, evidence.Identity.TransactionId, evidence.StageId, binding,
            HashFinal(activeBytes), HashFinal(completionBytes), tokenHash, retiredBytes is null ? null : HashFinal(retiredBytes));
    }

    // Hash the decoded 256-bit token, not its textual encoding or endpoint.
    internal static string HashLocalRevocationToken(string token)
    {
        ArgumentNullException.ThrowIfNull(token);
        byte[] raw;
        try { raw = Convert.FromBase64String(token); }
        catch (FormatException error) { throw new ArgumentException("Invalid device token.", nameof(token), error); }
        try
        {
            if (raw.Length != 32) throw new ArgumentException("Invalid device token.", nameof(token));
            return Convert.ToHexString(SHA256.HashData(raw));
        }
        finally { CryptographicOperations.ZeroMemory(raw); }
    }
}
#endif
