using System.Security.Cryptography;

namespace DesktopToolbox.DeskLink;

public sealed partial class MultiDeviceCredentialVault
{
    // A short, in-memory comparison gives a single point in time for all
    // screen grants. Never perform settings I/O while holding this lock.
    internal async Task<bool> AreGrantKeysCurrentAsync(IReadOnlyList<(string Name, string GrantKey)> grants, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(grants);
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
            if (Volatile.Read(ref writeUncertain) != 0) return false;
            return GrantKeysCurrentInside(grants);
        }
        finally { gate.Release(); }
    }

    // Commit only a bounded in-memory state mutation while the same gate that
    // serializes grant changes is held. No I/O or callbacks from outside the
    // candidate's trusted state are permitted in commit.
    internal async Task<bool> TryCommitCurrentGrantKeysAsync(IReadOnlyList<(string Name, string GrantKey)> grants,
        Action commit, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(grants); ArgumentNullException.ThrowIfNull(commit);
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
            if (Volatile.Read(ref writeUncertain) != 0 || !GrantKeysCurrentInside(grants)) return false;
            commit();
            return true;
        }
        finally { gate.Release(); }
    }

    // The commit is a short, synchronous in-memory queue operation. It must not
    // perform I/O, wait on another session lock, or reenter this vault.
    internal async Task<bool> TryCommitAuthorizedGrantsAsync(IReadOnlyList<(string Name, string GrantKey)> grants,
        string source, byte[] expectedToken, Action commit, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(grants); ArgumentNullException.ThrowIfNull(expectedToken); ArgumentNullException.ThrowIfNull(commit);
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
            if (Volatile.Read(ref writeUncertain) != 0 || expectedToken.Length != 32 ||
                !grants.Any(item => string.Equals(item.Name, source, StringComparison.OrdinalIgnoreCase)) || !GrantKeysCurrentInside(grants)) return false;
            var entry = vaultSnapshot.Devices.FirstOrDefault(item => string.Equals(item.Name, source, StringComparison.OrdinalIgnoreCase));
            if (entry is null) return false;
            var current = Convert.FromBase64String(entry.Token);
            try
            {
                if (!CryptographicOperations.FixedTimeEquals(current, expectedToken)) return false;
                commit();
                return true;
            }
            finally { CryptographicOperations.ZeroMemory(current); }
        }
        finally { gate.Release(); }
    }

    // Caller holds the vault gate. No external calls or I/O are performed here.
    private bool GrantKeysCurrentInside(IReadOnlyList<(string Name, string GrantKey)> grants)
    {
        foreach (var (name, grantKey) in grants)
        {
            var entry = vaultSnapshot.Devices.FirstOrDefault(item => string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase));
            if (entry is null || grantKey is not { Length: 64 } || grantKey.Any(c => !char.IsAsciiHexDigitUpper(c))) return false;
            var token = Convert.FromBase64String(entry.Token);
            try
            {
                var expected = Convert.FromHexString(grantKey);
                try
                {
                    var actual = SHA256.HashData(token);
                    try { if (!CryptographicOperations.FixedTimeEquals(actual, expected)) return false; }
                    finally { CryptographicOperations.ZeroMemory(actual); }
                }
                finally { CryptographicOperations.ZeroMemory(expected); }
            }
            finally { CryptographicOperations.ZeroMemory(token); }
        }
        return true;
    }
}
