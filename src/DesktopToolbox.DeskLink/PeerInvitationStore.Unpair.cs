namespace DesktopToolbox.DeskLink;

public sealed partial class PeerInvitationStore
{
    /// <summary>Remove the reviewed active invitation only when pairing recovery is settled.</summary>
    public async Task<bool> RemoveConfirmedAsync(MultiPeerInvitation reviewed, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(reviewed);
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
#if PEER_LOCAL_REVOCATION_RESEARCH || PEER_LOCAL_REVOCATION_PRODUCT
            await RejectResearchHistoryTokenLockedAsync(reviewed.Token, ct).ConfigureAwait(false);
#endif
            if (Volatile.Read(ref invitation) != reviewed) return false;
            var status = await InspectPairingRecoveryLockedAsync(ct).ConfigureAwait(false);
            if (status.Phase != PairingRecoveryPhase.None)
                throw new InvalidOperationException("存在未完成的配对，请先查看未完成的配对。");
            ct.ThrowIfCancellationRequested();
            RejectLinks(directory); RejectLinks(file);
            // Prevent lock-free readers from observing the old invitation after its file is removed.
            Interlocked.Increment(ref invitationRevision);
            try { File.Delete(file); Volatile.Write(ref invitation, null); }
            finally { Interlocked.Increment(ref invitationRevision); }
            return true;
        }
        finally { gate.Release(); }
    }
}
