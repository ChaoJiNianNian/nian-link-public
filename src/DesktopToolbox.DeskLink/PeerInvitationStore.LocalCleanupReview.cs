#if PEER_LOCAL_REVOCATION_RESEARCH || PEER_LOCAL_REVOCATION_PRODUCT
using System.Security.Cryptography;

namespace DesktopToolbox.DeskLink;

public sealed partial class PeerInvitationStore
{
    // Read-only snapshot. It does not authorize deletion or permit pairing.
    internal sealed record LocalCleanupPlan(object Owner, Guid TransactionId, string MarkerHash, string HistoryHash,
        string ActiveHash, string CompletionHash)
    {
        public override string ToString() => "LocalCleanupPlan { evidence = [redacted] }";
    }

    internal async Task<LocalCleanupPlan?> CaptureLocalCleanupPlanForResearchAsync(CancellationToken ct = default)
    {
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try { ObjectDisposedException.ThrowIf(disposed, this); return await CaptureLocalCleanupPlanLockedAsync(ct).ConfigureAwait(false); }
        finally { gate.Release(); }
    }

    internal async Task<bool> IsCurrentLocalCleanupPlanForResearchAsync(LocalCleanupPlan plan, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        if (!ReferenceEquals(plan.Owner, this)) return false;
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            try { return plan == await CaptureLocalCleanupPlanLockedAsync(ct).ConfigureAwait(false); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or CryptographicException or InvalidDataException or ArgumentException or InvalidOperationException)
            { return false; }
        }
        finally { gate.Release(); }
    }

    private async Task<LocalCleanupPlan?> CaptureLocalCleanupPlanLockedAsync(CancellationToken ct)
    {
        var markerBytes = await ReadResearchProtectedFileAsync(LocalRevocationMarkerPath, ct).ConfigureAwait(false);
        var historyBytes = await ReadResearchProtectedFileAsync(LocalRevocationHistoryPath, ct).ConfigureAwait(false);
        if (markerBytes is null || historyBytes is null) return null;
        var markerPlain = protector.Unprotect(markerBytes);
        LocalRevocationRecord marker;
        try { marker = LocalRevocationRecord.Decode(markerPlain); }
        finally { CryptographicOperations.ZeroMemory(markerPlain); }
        if (DecodeProtectedResearchHistory(historyBytes).Count(record => record == marker) != 1) return null;
        foreach (var path in new[] { Path.Combine(directory, PendingInvitationFile), ReadyEvidencePath, RecoveryPromotionPath, FinalizingPath, ReservationPath })
        {
            RejectLinks(path);
            if (File.Exists(path) || Directory.Exists(path)) return null;
        }
        var retiredBytes = await ReadResearchProtectedFileAsync(RetiredPath, ct).ConfigureAwait(false);
        if (marker.RetiredHash is null ? retiredBytes is not null : retiredBytes is null || !DigestMatches(HashFinal(retiredBytes), marker.RetiredHash)) return null;
        var completion = CompletedPath(marker.TransactionId);
        var completions = Directory.EnumerateFileSystemEntries(directory, "peer-completed-*.bin").ToArray();
        if (completions.Length != 1 || !string.Equals(completions[0], completion, StringComparison.OrdinalIgnoreCase)) return null;
        var activeBytes = await ReadResearchProtectedFileAsync(file, ct).ConfigureAwait(false);
        var completionBytes = await ReadResearchProtectedFileAsync(completion, ct).ConfigureAwait(false);
        if (activeBytes is null || completionBytes is null || !DigestMatches(HashFinal(activeBytes), marker.ActiveHash) ||
            !DigestMatches(HashFinal(completionBytes), marker.CompletionHash)) return null;
        var paths = new[] { LocalRevocationMarkerPath, LocalRevocationHistoryPath, file, completion };
        var snapshots = new[] { markerBytes, historyBytes, activeBytes, completionBytes };
        for (var i = 0; i < paths.Length; i++)
        {
            var again = await ReadResearchProtectedFileAsync(paths[i], ct).ConfigureAwait(false);
            if (again is null || !CryptographicOperations.FixedTimeEquals(snapshots[i], again)) return null;
        }
        var retiredAgain = await ReadResearchProtectedFileAsync(RetiredPath, ct).ConfigureAwait(false);
        if (retiredBytes is null ? retiredAgain is not null : retiredAgain is null || !CryptographicOperations.FixedTimeEquals(retiredBytes, retiredAgain)) return null;
        return new(this, marker.TransactionId, HashFinal(markerBytes), HashFinal(historyBytes), HashFinal(activeBytes), HashFinal(completionBytes));
    }
}
#endif
