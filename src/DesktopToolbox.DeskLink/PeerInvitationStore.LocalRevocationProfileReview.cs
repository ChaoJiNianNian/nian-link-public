#if PEER_LOCAL_REVOCATION_RESEARCH || PEER_LOCAL_REVOCATION_PRODUCT
namespace DesktopToolbox.DeskLink;

public sealed partial class PeerInvitationStore
{
    // Both a new revocation and a resumed marker must use the same trust and
    // keyboard profile. This check is observational; it is not a directory lease.
    internal async Task<bool> IsWindowsProfileForResearchAsync(string root, CancellationToken ct = default)
    {
        if (!OperatingSystem.IsWindows() || !Path.IsPathFullyQualified(root)) return false;
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            try
            {
                root = Path.GetFullPath(root);
                var trust = Path.Combine(root, "client", "trust");
                var keyboard = Path.Combine(root, "client", "keyboard");
                if (!string.Equals(Path.TrimEndingDirectorySeparator(directory), Path.TrimEndingDirectorySeparator(trust), StringComparison.OrdinalIgnoreCase)) return false;
                RejectLinks(trust); RejectLinks(keyboard);
                return (File.GetAttributes(trust) & FileAttributes.Directory) != 0 &&
                    (File.GetAttributes(keyboard) & FileAttributes.Directory) != 0;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            { return false; }
        }
        finally { gate.Release(); }
    }

    // Read-only evidence for research. This does not hold directory handles or a
    // lifecycle lease and therefore does not authorize archiving or cleanup.
    internal async Task<bool> IsCurrentWindowsProfileReviewForResearchAsync(string root, LocalRevocationReview reviewed, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(reviewed);
        if (!OperatingSystem.IsWindows() || !ReferenceEquals(reviewed.Owner, this) || !Path.IsPathFullyQualified(root)) return false;
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            try
            {
                root = Path.GetFullPath(root);
                var trust = Path.Combine(root, "client", "trust");
                var keyboard = Path.Combine(root, "client", "keyboard");
                if (!string.Equals(Path.TrimEndingDirectorySeparator(directory), Path.TrimEndingDirectorySeparator(trust), StringComparison.OrdinalIgnoreCase)) return false;
                RejectLinks(trust); RejectLinks(keyboard);
                if ((File.GetAttributes(trust) & FileAttributes.Directory) == 0 || (File.GetAttributes(keyboard) & FileAttributes.Directory) == 0) return false;
                return reviewed == await CaptureLocalRevocationReviewLockedAsync(ct).ConfigureAwait(false);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException or
                InvalidDataException or ArgumentException or FormatException or InvalidOperationException or System.Text.Json.JsonException)
            { return false; }
        }
        finally { gate.Release(); }
    }
}
#endif
