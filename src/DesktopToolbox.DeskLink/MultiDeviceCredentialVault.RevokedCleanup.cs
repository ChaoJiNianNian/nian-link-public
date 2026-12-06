namespace DesktopToolbox.DeskLink;

public sealed partial class MultiDeviceCredentialVault
{
    /// <summary>Finish only the reviewed, already durably revoked transaction's local cleanup.</summary>
    public async Task<bool> CleanupRevokedPairingAsync(PairingRecoveryStatus reviewed, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(reviewed);
        await SessionChangeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                ThrowIfDisposed();
                var current = await InspectPairingRecoveryLockedAsync(ct).ConfigureAwait(false);
                if (!reviewed.MatchesRevokedCleanup(current)) return false;
                RejectLinks(directory); RejectLinks(PrepareMarkerPath); RejectLinks(PendingGrantPath);
                ct.ThrowIfCancellationRequested();
                // The protected pending record and revoked ledger remain after the
                // first deletion, so interruption can be reviewed and retried.
                if (File.Exists(PrepareMarkerPath)) File.Delete(PrepareMarkerPath);
                ct.ThrowIfCancellationRequested();
                File.Delete(PendingGrantPath);
                return true;
            }
            finally { gate.Release(); }
        }
        finally { SessionChangeGate.Release(); }
    }
}
