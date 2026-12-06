using System.Security.Cryptography;
using System.Text;

namespace DesktopToolbox.DeskLink;

/// <summary>Protected pairing evidence must be inspected before using the invitation.</summary>
public sealed class PairingRecoveryRequiredException : InvalidOperationException
{
    public PairingRecoveryRequiredException() : base("Pairing promotion requires recovery.") { }
}

/// <summary>Persists an explicitly approved peer invitation with platform-provided protection.</summary>
public sealed partial class PeerInvitationStore : IAsyncDisposable
{
    private const int MaximumBytes = 65536;
    private readonly string directory, file;
    private readonly IMultiDeviceSecretProtector protector;
    private readonly FileStream lease;
    private readonly SemaphoreSlim gate = new(1, 1);
    private MultiPeerInvitation? invitation;
    private int unsafePromotion;
    private int unfinishedPromotion;
    private long invitationRevision;
    private bool disposed;
#if PEER_LOCAL_REVOCATION_RESEARCH || PEER_LOCAL_REVOCATION_PRODUCT
    private DesktopToolbox.Core.DataDirectoryLease? researchDirectoryLease;
    internal bool HasResearchDirectoryLeaseForTesting => researchDirectoryLease is not null;
#endif
    // Internal deterministic synchronization for a concurrent-read regression test.
    internal Action? InvitationReadCheckpointForTesting { get; set; }

    private PeerInvitationStore(string directory, IMultiDeviceSecretProtector protector, FileStream lease)
    {
        this.directory = directory;
        file = Path.Combine(directory, "peer-invitation.bin");
        this.protector = protector;
        this.lease = lease;
    }

    public static async Task<PeerInvitationStore> OpenAsync(string directory, IMultiDeviceSecretProtector protector,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(protector);
        if (!Path.IsPathFullyQualified(directory)) throw new ArgumentException("An absolute private directory is required.", nameof(directory));
        directory = Path.GetFullPath(directory);
        RejectLinks(directory);
        Directory.CreateDirectory(directory);
        RejectLinks(directory);
#if PEER_LOCAL_REVOCATION_RESEARCH || PEER_LOCAL_REVOCATION_PRODUCT
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Peer revocation research requires Windows directory leases.");
        var directoryLease = DesktopToolbox.Core.DataDirectoryLease.Acquire(directory);
        if (!directoryLease.Exists) { directoryLease.Dispose(); throw new IOException("The research store directory is unavailable."); }
        FileStream lease;
        try
        {
            var lockFile = Path.Combine(directory, ".peer-invitation.lock");
            RejectLinks(lockFile);
            lease = new FileStream(lockFile, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch { directoryLease.Dispose(); throw; }
        var store = new PeerInvitationStore(directory, protector, lease) { researchDirectoryLease = directoryLease };
#else
        var lockFile = Path.Combine(directory, ".peer-invitation.lock");
        RejectLinks(lockFile);
        var lease = new FileStream(lockFile, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var store = new PeerInvitationStore(directory, protector, lease);
#endif
        try
        {
#if PEER_LOCAL_REVOCATION_RESEARCH || PEER_LOCAL_REVOCATION_PRODUCT
            // A marker always wins over any older promotion/finalization journal.
            // Until cleanup is implemented, reopen remains fail-closed.
            RejectLinks(store.LocalRevocationMarkerPath);
            if (File.Exists(store.LocalRevocationMarkerPath) || Directory.Exists(store.LocalRevocationMarkerPath))
            {
                try { store.logicalRevocation = await store.ReadLogicalRevocationLockedAsync(ct).ConfigureAwait(false); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or CryptographicException or InvalidDataException or ArgumentException)
                { Volatile.Write(ref store.unsafePromotion, 1); return store; }
                if (store.logicalRevocation is null) { Volatile.Write(ref store.unsafePromotion, 1); return store; }
            }
#endif
            RejectLinks(store.file);
            if (File.Exists(store.file))
            {
                var info = new FileInfo(store.file);
                if (info.Length is <= 0 or > MaximumBytes) throw new InvalidDataException("Protected invitation is invalid or oversized.");
                var encrypted = await File.ReadAllBytesAsync(store.file, ct);
                var plain = protector.Unprotect(encrypted);
                try
                {
                    if (plain.Length > MaximumBytes) throw new InvalidDataException("Invitation is oversized.");
                    store.invitation = MultiPeerInvitation.Parse(Encoding.UTF8.GetString(plain));
                }
                finally { CryptographicOperations.ZeroMemory(plain); }
            }
#if PEER_LOCAL_REVOCATION_RESEARCH || PEER_LOCAL_REVOCATION_PRODUCT
            // Until replay checks can be bound to every recovery write, do not
            // resume a journal when a retained revocation history exists.
            try
            {
                var historyBytes = await ReadResearchProtectedFileAsync(store.LocalRevocationHistoryPath, ct).ConfigureAwait(false);
                if (historyBytes is not null)
                {
                    var history = store.DecodeProtectedResearchHistory(historyBytes);
                    if (store.invitation is not null && history.Any(record => record.DeniesToken(store.invitation.Token)) ||
                        File.Exists(store.FinalizingPath) || Directory.Exists(store.FinalizingPath) ||
                        File.Exists(store.RecoveryPromotionPath) || Directory.Exists(store.RecoveryPromotionPath))
                    { Volatile.Write(ref store.unsafePromotion, 1); return store; }
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or CryptographicException or InvalidDataException or ArgumentException)
            { Volatile.Write(ref store.unsafePromotion, 1); return store; }
#endif
            try
            {
                await store.ResumeFinalizationLockedAsync(ct).ConfigureAwait(false);
                var promoted = await store.ReadPromotedInvitationAsync(ct).ConfigureAwait(false);
                if (promoted is not null) { store.invitation = promoted; Volatile.Write(ref store.unfinishedPromotion, 1); }
            }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or
                CryptographicException or System.Text.Json.JsonException or ArgumentException or FormatException or InvalidOperationException or DecoderFallbackException)
            {
                // Keep the store available for its recovery UI, but never fall back to
                // an old invitation when promotion evidence cannot be verified.
                Volatile.Write(ref store.unsafePromotion, 1);
            }
            return store;
        }
        catch
        {
            try { await lease.DisposeAsync(); }
            finally
            {
#if PEER_LOCAL_REVOCATION_RESEARCH || PEER_LOCAL_REVOCATION_PRODUCT
                store.researchDirectoryLease?.Dispose(); store.researchDirectoryLease = null;
#endif
            }
            throw;
        }
    }

    public MultiPeerInvitation? Get()
    {
        while (true)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            var revision = Interlocked.Read(ref invitationRevision);
            if ((revision & 1) != 0) continue;
            var current = Volatile.Read(ref invitation);
            InvitationReadCheckpointForTesting?.Invoke();
#if PEER_LOCAL_REVOCATION_RESEARCH || PEER_LOCAL_REVOCATION_PRODUCT
            if (Volatile.Read(ref pendingPreviousRotation) is not null) throw new PairingRecoveryRequiredException();
            RejectLocalRevocationMarker();
            RejectResearchHistoryGet(current);
#endif
            RejectLinks(RecoveryPromotionPath);
            if (Volatile.Read(ref unsafePromotion) != 0 || Volatile.Read(ref unfinishedPromotion) != 0 ||
                File.Exists(RecoveryPromotionPath) || Directory.Exists(RecoveryPromotionPath))
                throw new PairingRecoveryRequiredException();
            ObjectDisposedException.ThrowIf(disposed, this);
            // A writer increments before and after publishing any invitation. An
            // entire promotion/finalization between reads cannot return stale trust.
            if (revision == Interlocked.Read(ref invitationRevision)) return current;
        }
    }

    private void SetInvitation(MultiPeerInvitation? value)
    {
        Interlocked.Increment(ref invitationRevision);
        Volatile.Write(ref invitation, value);
        Interlocked.Increment(ref invitationRevision);
    }

    public async Task SaveConfirmedAsync(MultiPeerInvitation value, string confirmedFingerprint, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(value);
        value.Validate();
        if (!DeskLinkFingerprint.Matches(value.CertificateSha256, confirmedFingerprint))
            throw new InvalidOperationException("The host fingerprint was not confirmed.");
        await gate.WaitAsync(ct);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
#if PEER_LOCAL_REVOCATION_RESEARCH || PEER_LOCAL_REVOCATION_PRODUCT
            await RejectResearchHistoryTokenLockedAsync(value.Token, ct).ConfigureAwait(false);
#endif
            // A pending exchange preserves its reviewed active baseline until it is
            // either safely abandoned before READY or resolved by authenticated recovery.
            RejectExistingPendingForManualSave();
            var plain = Encoding.UTF8.GetBytes(value.ToJson());
            byte[] encrypted;
            try { encrypted = protector.Protect(plain); }
            finally { CryptographicOperations.ZeroMemory(plain); }
            if (encrypted.Length is <= 0 or > MaximumBytes) throw new InvalidDataException("Protected invitation is invalid or oversized.");
            var temporary = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                RejectLinks(directory); RejectLinks(file); RejectLinks(temporary);
                await File.WriteAllBytesAsync(temporary, encrypted, ct);
                RejectLinks(file);
                File.Move(temporary, file, true);
                SetInvitation(value);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }
        finally { gate.Release(); }
    }

    private static void RejectLinks(string path)
    {
        for (var current = Path.GetFullPath(path); current is not null; current = Path.GetDirectoryName(current))
        {
            try { if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) throw new IOException("Invitation path cannot contain links."); }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await gate.WaitAsync();
        try
        {
            if (!disposed)
            {
                disposed = true; SetInvitation(null);
                try { await lease.DisposeAsync(); }
                finally
                {
#if PEER_LOCAL_REVOCATION_RESEARCH || PEER_LOCAL_REVOCATION_PRODUCT
                    researchDirectoryLease?.Dispose(); researchDirectoryLease = null;
#endif
                }
            }
        }
        finally { gate.Release(); }
    }
}
