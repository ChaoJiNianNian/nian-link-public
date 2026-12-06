#if PEER_LOCAL_REVOCATION_RESEARCH || PEER_LOCAL_REVOCATION_PRODUCT
using System.Security.Cryptography;

namespace DesktopToolbox.DeskLink;

public sealed partial class PeerInvitationStore
{
    private LocalRevocationRecord? logicalRevocation;
    private LocalRevocationRecord? pendingPreviousRotation;
    private string LogicalRevocationPath => Path.Combine(directory, "peer-local-revocation-complete.bin");
#if PEER_LOCAL_REVOCATION_RESEARCH
    internal Action<string>? LocalLogicalRevocationCheckpointForTesting { get; set; }
#endif

    internal async Task<bool> IsLogicalRevocationCompleteForResearchAsync(CancellationToken ct = default)
    {
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try { ObjectDisposedException.ThrowIf(disposed, this); return await ReadLogicalRevocationLockedAsync(ct).ConfigureAwait(false) is not null; }
        finally { gate.Release(); }
    }

    // Synthetic research only: production must bind explicit user consent and
    // real stopped/archived keyboard and collaboration owners before this call.
    internal async Task<bool> CompleteLogicalRevocationForResearchAsync(LocalCleanupPlan plan, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        if (!ReferenceEquals(plan.Owner, this)) return false;
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (plan != await CaptureLocalCleanupPlanLockedAsync(ct).ConfigureAwait(false)) return false;
            return await ResumeLogicalRevocationLockedAsync(commit => { commit(); return true; }, ct).ConfigureAwait(false);
        }
        finally { gate.Release(); }
    }

    internal async Task<bool> ResumeLogicalRevocationForResearchAsync(CancellationToken ct = default)
    {
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try { ObjectDisposedException.ThrowIf(disposed, this); return await ResumeLogicalRevocationLockedAsync(commit => { commit(); return true; }, ct).ConfigureAwait(false); }
        finally { gate.Release(); }
    }

    internal async Task<bool> ResumeLogicalRevocationWithCommitForResearchAsync(Func<Action, bool> tryCommit, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(tryCommit);
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try { ObjectDisposedException.ThrowIf(disposed, this); return await ResumeLogicalRevocationLockedAsync(tryCommit, ct).ConfigureAwait(false); }
        finally { gate.Release(); }
    }

    internal async Task<bool> ArchivePreviousLogicalRevocationForResearchAsync(LocalRevocationReview next, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(next);
        if (!ReferenceEquals(next.Owner, this)) return false;
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            var previous = await ReadLogicalRevocationLockedAsync(ct).ConfigureAwait(false);
            if (previous is null || previous == LocalRevocationRecord.FromReview(next) ||
                next != await CaptureLocalRevocationReviewLockedAsync(ct).ConfigureAwait(false)) return false;
            var donePath = RevokedArchivePath(previous.TransactionId, "complete");
            var markerPath = RevokedArchivePath(previous.TransactionId, "marker");
            var doneBytes = await ReadResearchProtectedFileAsync(LogicalRevocationPath, ct).ConfigureAwait(false)
                ?? await ReadResearchProtectedFileAsync(donePath, ct).ConfigureAwait(false)
                ?? throw new InvalidDataException("Previous completed revocation is missing.");
            var markerBytes = await ReadResearchProtectedFileAsync(LocalRevocationMarkerPath, ct).ConfigureAwait(false)
                ?? throw new InvalidDataException("Previous revocation marker is missing.");
            await ArchiveResearchEvidenceAsync(LogicalRevocationPath, donePath, HashFinal(doneBytes), ct).ConfigureAwait(false);
#if PEER_LOCAL_REVOCATION_RESEARCH
            LocalLogicalRevocationCheckpointForTesting?.Invoke("previous-completion-archived");
#endif
            await ArchiveResearchEvidenceAsync(LocalRevocationMarkerPath, markerPath, HashFinal(markerBytes), ct,
                () => { pendingPreviousRotation = previous; logicalRevocation = null; }).ConfigureAwait(false);
            pendingPreviousRotation = null;
#if PEER_LOCAL_REVOCATION_RESEARCH
            LocalLogicalRevocationCheckpointForTesting?.Invoke("previous-marker-archived");
#endif
            return true;
        }
        finally { gate.Release(); }
    }

    private async Task<bool> ResumeLogicalRevocationLockedAsync(Func<Action, bool> tryCommit, CancellationToken ct)
    {
        var markerBytes = await ReadResearchProtectedFileAsync(LocalRevocationMarkerPath, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("The revocation marker is missing.");
        var plain = protector.Unprotect(markerBytes);
        LocalRevocationRecord marker;
        try { marker = LocalRevocationRecord.Decode(plain); }
        finally { CryptographicOperations.ZeroMemory(plain); }
        var historyBytes = await ReadResearchProtectedFileAsync(LocalRevocationHistoryPath, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("The revocation history is missing.");
        if (DecodeProtectedResearchHistory(historyBytes).Count(record => record == marker) != 1)
            throw new InvalidDataException("The revocation history does not match the marker.");
        var alreadyDone = await ReadLogicalRevocationLockedAsync(ct).ConfigureAwait(false);
        if (alreadyDone is not null) { if (alreadyDone != marker) throw new InvalidDataException("Completed revocation differs."); ActivateLogicalRevocation(marker); return true; }
        foreach (var path in new[] { Path.Combine(directory, PendingInvitationFile), ReadyEvidencePath, RecoveryPromotionPath, FinalizingPath, ReservationPath })
        {
            RejectLinks(path);
            if (File.Exists(path) || Directory.Exists(path)) throw new InvalidOperationException("Other pairing evidence requires recovery.");
        }
        var activeArchive = RevokedArchivePath(marker.TransactionId, "invitation");
        var completionArchive = RevokedArchivePath(marker.TransactionId, "completion");
        await ArchiveResearchEvidenceAsync(file, activeArchive, marker.ActiveHash, ct).ConfigureAwait(false);
#if PEER_LOCAL_REVOCATION_RESEARCH
        LocalLogicalRevocationCheckpointForTesting?.Invoke("active-archived");
#endif
        await ArchiveResearchEvidenceAsync(CompletedPath(marker.TransactionId), completionArchive, marker.CompletionHash, ct).ConfigureAwait(false);
#if PEER_LOCAL_REVOCATION_RESEARCH
        LocalLogicalRevocationCheckpointForTesting?.Invoke("completion-archived");
#endif
        var markerAgain = await ReadResearchProtectedFileAsync(LocalRevocationMarkerPath, ct).ConfigureAwait(false);
        var historyAgain = await ReadResearchProtectedFileAsync(LocalRevocationHistoryPath, ct).ConfigureAwait(false);
        if (markerAgain is null || historyAgain is null || !CryptographicOperations.FixedTimeEquals(markerBytes, markerAgain) ||
            !CryptographicOperations.FixedTimeEquals(historyBytes, historyAgain)) throw new InvalidOperationException("Revocation evidence changed.");
        var encoded = marker.Encode(); var completedPlain = new byte[8 + encoded.Length];
        "NLRDONE1"u8.CopyTo(completedPlain); encoded.CopyTo(completedPlain, 8);
        byte[] encrypted;
        try { encrypted = protector.Protect(completedPlain); }
        finally { CryptographicOperations.ZeroMemory(completedPlain); }
        if (encrypted.Length is <= 0 or > MaximumBytes) throw new InvalidDataException("Completed revocation is invalid.");
        var temporary = LogicalRevocationPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await WriteNewFinalFileAsync(temporary, encrypted, ct).ConfigureAwait(false);
#if PEER_LOCAL_REVOCATION_RESEARCH
            LocalLogicalRevocationCheckpointForTesting?.Invoke("before-publish");
#endif
            ct.ThrowIfCancellationRequested(); RejectLinks(LogicalRevocationPath);
            var callerThread = Environment.CurrentManagedThreadId; var active = true; var moved = false;
            bool accepted;
            try
            {
                accepted = tryCommit(() =>
                {
                    if (Environment.CurrentManagedThreadId != callerThread || !active || moved)
                        throw new InvalidOperationException("A completion commit must run once synchronously.");
                    File.Move(temporary, LogicalRevocationPath, false); moved = true;
                });
            }
            finally { active = false; }
            if (accepted != moved) throw new InvalidOperationException("The completion commit result is inconsistent.");
            if (!moved) return false;
#if PEER_LOCAL_REVOCATION_RESEARCH
            LocalLogicalRevocationCheckpointForTesting?.Invoke("published");
#endif
            ActivateLogicalRevocation(marker);
            return true;
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    private void ActivateLogicalRevocation(LocalRevocationRecord marker)
    {
        Interlocked.Increment(ref invitationRevision);
        try
        {
            logicalRevocation = marker;
            var current = Volatile.Read(ref invitation);
            if (current is not null && marker.DeniesToken(current.Token)) Volatile.Write(ref invitation, null);
            Volatile.Write(ref unsafePromotion, 0);
        }
        finally { Interlocked.Increment(ref invitationRevision); }
    }

    private string RevokedArchivePath(Guid id, string kind) => Path.Combine(directory, $"peer-revoked-{id:N}-{kind}.bin");

    private async Task ArchiveResearchEvidenceAsync(string source, string archive, string expectedHash, CancellationToken ct, Action? afterMove = null)
    {
        var from = await ReadResearchProtectedFileAsync(source, ct).ConfigureAwait(false);
        var saved = await ReadResearchProtectedFileAsync(archive, ct).ConfigureAwait(false);
        if (from is not null && saved is not null || from is null && saved is null) throw new InvalidDataException("Revocation archive is ambiguous or missing.");
        var bytes = from ?? saved!;
        if (!DigestMatches(HashFinal(bytes), expectedHash)) throw new InvalidDataException("Revocation archive differs from reviewed evidence.");
        if (from is null) return;
        ct.ThrowIfCancellationRequested(); RejectLinks(source); RejectLinks(archive);
        File.Move(source, archive, false);
        afterMove?.Invoke();
#if PEER_LOCAL_REVOCATION_RESEARCH
        if (string.Equals(source, LocalRevocationMarkerPath, StringComparison.OrdinalIgnoreCase))
            LocalLogicalRevocationCheckpointForTesting?.Invoke("previous-marker-moved-before-verify");
#endif
        var confirmed = await ReadResearchProtectedFileAsync(archive, ct).ConfigureAwait(false);
        if (confirmed is null || !CryptographicOperations.FixedTimeEquals(from, confirmed)) throw new InvalidDataException("Revocation archive could not be verified.");
    }

    private async Task VerifyPendingPreviousRotationLockedAsync(CancellationToken ct)
    {
        var previous = pendingPreviousRotation;
        if (previous is null) return;
        var markerBytes = await ReadResearchProtectedFileAsync(RevokedArchivePath(previous.TransactionId, "marker"), ct).ConfigureAwait(false)
            ?? throw new InvalidDataException("Previous revocation marker archive is missing.");
        var doneBytes = await ReadResearchProtectedFileAsync(RevokedArchivePath(previous.TransactionId, "complete"), ct).ConfigureAwait(false)
            ?? throw new InvalidDataException("Previous revocation completion archive is missing.");
        var markerPlain = protector.Unprotect(markerBytes); var donePlain = protector.Unprotect(doneBytes);
        try
        {
            if (LocalRevocationRecord.Decode(markerPlain) != previous || donePlain.Length != 241 ||
                !donePlain.AsSpan(0, 8).SequenceEqual("NLRDONE1"u8) || LocalRevocationRecord.Decode(donePlain.AsSpan(8)) != previous)
                throw new InvalidDataException("Previous revocation archive differs.");
        }
        finally { CryptographicOperations.ZeroMemory(markerPlain); CryptographicOperations.ZeroMemory(donePlain); }
        var history = DecodeProtectedResearchHistory(await ReadResearchProtectedFileAsync(LocalRevocationHistoryPath, ct).ConfigureAwait(false));
        if (history.Count(record => record == previous) != 1) throw new InvalidDataException("Previous revocation history differs.");
        foreach (var (kind, hash) in new[] { ("invitation", previous.ActiveHash), ("completion", previous.CompletionHash) })
        {
            var archived = await ReadResearchProtectedFileAsync(RevokedArchivePath(previous.TransactionId, kind), ct).ConfigureAwait(false);
            if (archived is null || !DigestMatches(HashFinal(archived), hash)) throw new InvalidDataException("Previous revoked evidence differs.");
        }
        pendingPreviousRotation = null;
    }

    private async Task<LocalRevocationRecord?> ReadLogicalRevocationLockedAsync(CancellationToken ct)
    {
        var done = await ReadResearchProtectedFileAsync(LogicalRevocationPath, ct).ConfigureAwait(false);
        if (done is null)
        {
            var currentMarker = await ReadResearchProtectedFileAsync(LocalRevocationMarkerPath, ct).ConfigureAwait(false);
            if (currentMarker is null) return null;
            var currentPlain = protector.Unprotect(currentMarker);
            try
            {
                var current = LocalRevocationRecord.Decode(currentPlain);
                done = await ReadResearchProtectedFileAsync(RevokedArchivePath(current.TransactionId, "complete"), ct).ConfigureAwait(false);
            }
            finally { CryptographicOperations.ZeroMemory(currentPlain); }
            if (done is null) return null;
        }
        var plain = protector.Unprotect(done);
        LocalRevocationRecord completed;
        try
        {
            if (plain.Length != 241 || !plain.AsSpan(0, 8).SequenceEqual("NLRDONE1"u8)) throw new InvalidDataException("Completed revocation is invalid.");
            completed = LocalRevocationRecord.Decode(plain.AsSpan(8));
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
        var markerBytes = await ReadResearchProtectedFileAsync(LocalRevocationMarkerPath, ct).ConfigureAwait(false)
            ?? throw new InvalidDataException("The completed revocation marker is missing.");
        var markerPlain = protector.Unprotect(markerBytes);
        LocalRevocationRecord marker;
        try { marker = LocalRevocationRecord.Decode(markerPlain); }
        finally { CryptographicOperations.ZeroMemory(markerPlain); }
        var history = DecodeProtectedResearchHistory(await ReadResearchProtectedFileAsync(LocalRevocationHistoryPath, ct).ConfigureAwait(false));
        if (marker != completed || history.Count(record => record == marker) != 1) throw new InvalidDataException("Completed revocation history differs.");
        foreach (var (kind, hash) in new[] { ("invitation", marker.ActiveHash), ("completion", marker.CompletionHash) })
        {
            var archived = await ReadResearchProtectedFileAsync(RevokedArchivePath(marker.TransactionId, kind), ct).ConfigureAwait(false);
            if (archived is null || !DigestMatches(HashFinal(archived), hash)) throw new InvalidDataException("Completed revocation archive differs.");
        }
        return marker;
    }
}
#endif
