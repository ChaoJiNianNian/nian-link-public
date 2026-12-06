#if PEER_LOCAL_REVOCATION_RESEARCH || PEER_LOCAL_REVOCATION_PRODUCT
using System.Security.Cryptography;

namespace DesktopToolbox.DeskLink;

public sealed partial class PeerInvitationStore
{
    private string LocalRevocationMarkerPath => Path.Combine(directory, "peer-local-revocation.bin");
#if PEER_LOCAL_REVOCATION_RESEARCH
    internal Action<string>? LocalRevocationMarkerCheckpointForTesting { get; set; }
#endif

    private void RejectLocalRevocationMarker()
    {
        if (Volatile.Read(ref pendingPreviousRotation) is not null) throw new PairingRecoveryRequiredException();
        RejectLinks(LocalRevocationMarkerPath);
        if (logicalRevocation is not null)
        {
            try
            {
                if (ReadLogicalRevocationLockedAsync(CancellationToken.None).GetAwaiter().GetResult() == logicalRevocation) return;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or CryptographicException or InvalidDataException or ArgumentException)
            { }
            throw new PairingRecoveryRequiredException();
        }
        if (File.Exists(LocalRevocationMarkerPath) || Directory.Exists(LocalRevocationMarkerPath))
            throw new PairingRecoveryRequiredException();
    }

    // Research only: publish a protected fail-closed marker, without deleting
    // or archiving any credential. No user-facing operation calls this method.
    internal Task<bool> PublishLocalRevocationMarkerForResearchAsync(LocalRevocationReview reviewed, CancellationToken ct = default) =>
        PublishLocalRevocationMarkerWithCommitForResearchAsync(reviewed, commit => { commit(); return true; }, ct);

    internal async Task<bool> PublishLocalRevocationMarkerWithCommitForResearchAsync(LocalRevocationReview reviewed, Func<Action, bool> tryCommit, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(reviewed);
        ArgumentNullException.ThrowIfNull(tryCommit);
        if (!ReferenceEquals(reviewed.Owner, this)) return false;
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            RejectLocalRevocationMarker();
            if (reviewed != await CaptureLocalRevocationReviewLockedAsync(ct).ConfigureAwait(false)) return false;
            var plain = LocalRevocationRecord.FromReview(reviewed).Encode();
            byte[] encrypted;
            try { encrypted = protector.Protect(plain); }
            finally { CryptographicOperations.ZeroMemory(plain); }
            if (encrypted.Length is <= 0 or > MaximumBytes) throw new InvalidDataException("Protected local revocation marker is invalid.");
            var temporary = LocalRevocationMarkerPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                await WriteNewFinalFileAsync(temporary, encrypted, ct).ConfigureAwait(false);
                if (reviewed != await CaptureLocalRevocationReviewLockedAsync(ct).ConfigureAwait(false)) return false;
#if PEER_LOCAL_REVOCATION_RESEARCH
                LocalRevocationMarkerCheckpointForTesting?.Invoke("before-publish");
#endif
                ct.ThrowIfCancellationRequested(); RejectLocalRevocationMarker();
                // Readers racing with publication cannot return the old invitation.
                Interlocked.Increment(ref invitationRevision);
                Volatile.Write(ref unsafePromotion, 1);
                try
                {
                    var callerThread = Environment.CurrentManagedThreadId;
                    var activeCommit = true;
                    var moved = false;
                    bool accepted;
                    try
                    {
                        accepted = tryCommit(() =>
                        {
                            if (Environment.CurrentManagedThreadId != callerThread || !activeCommit || moved)
                                throw new InvalidOperationException("A marker commit must run once synchronously.");
                            File.Move(temporary, LocalRevocationMarkerPath, false);
                            moved = true;
                        });
                    }
                    finally { activeCommit = false; }
                    if (accepted != moved) throw new InvalidOperationException("The marker commit result is inconsistent.");
                    if (!moved) { Volatile.Write(ref unsafePromotion, 0); return false; }
#if PEER_LOCAL_REVOCATION_RESEARCH
                    LocalRevocationMarkerCheckpointForTesting?.Invoke("published");
#endif
                }
                catch
                {
                    if (!File.Exists(LocalRevocationMarkerPath) && !Directory.Exists(LocalRevocationMarkerPath))
                        Volatile.Write(ref unsafePromotion, 0);
                    throw;
                }
                finally { Interlocked.Increment(ref invitationRevision); }
                return true;
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }
        finally { gate.Release(); }
    }

    internal async Task<LocalRevocationRecord?> ReadLocalRevocationMarkerForResearchAsync(CancellationToken ct = default)
    {
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            RejectLinks(LocalRevocationMarkerPath);
            if (Directory.Exists(LocalRevocationMarkerPath)) throw new InvalidDataException("Local revocation marker path is invalid.");
            if (!File.Exists(LocalRevocationMarkerPath)) return null;
            await using var input = new FileStream(LocalRevocationMarkerPath, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, true);
            if (input.Length is <= 0 or > MaximumBytes) throw new InvalidDataException("Protected local revocation marker is invalid.");
            var encrypted = new byte[checked((int)input.Length)];
            await input.ReadExactlyAsync(encrypted, ct).ConfigureAwait(false);
            var plain = protector.Unprotect(encrypted);
            try { return LocalRevocationRecord.Decode(plain); }
            finally { CryptographicOperations.ZeroMemory(plain); }
        }
        finally { gate.Release(); }
    }
}
#endif
