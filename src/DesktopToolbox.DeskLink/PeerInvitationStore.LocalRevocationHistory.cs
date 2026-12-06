#if PEER_LOCAL_REVOCATION_RESEARCH || PEER_LOCAL_REVOCATION_PRODUCT
using System.Buffers.Binary;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace DesktopToolbox.DeskLink;

public sealed partial class PeerInvitationStore
{
    private const int RevocationHistoryLimit = 128;
    private const int RevocationHistoryRecordLength = 233;
    private string LocalRevocationHistoryPath => Path.Combine(directory, "peer-local-revocation-history.bin");
#if PEER_LOCAL_REVOCATION_RESEARCH
    internal Action<string>? LocalRevocationHistoryCheckpointForTesting { get; set; }
#endif

    // Research only: marker remains in place and all original pairing evidence
    // remains untouched. This is not a cleanup or permission to pair again.
    internal async Task<bool> PersistLocalRevocationHistoryForResearchAsync(CancellationToken ct = default)
    {
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            var markerBytes = await ReadResearchProtectedFileAsync(LocalRevocationMarkerPath, ct).ConfigureAwait(false)
                ?? throw new InvalidOperationException("A protected revocation marker is required.");
            var markerPlain = protector.Unprotect(markerBytes);
            LocalRevocationRecord marker;
            try { marker = LocalRevocationRecord.Decode(markerPlain); }
            finally { CryptographicOperations.ZeroMemory(markerPlain); }
            var existingBytes = await ReadResearchProtectedFileAsync(LocalRevocationHistoryPath, ct).ConfigureAwait(false);
            var records = DecodeProtectedResearchHistory(existingBytes).ToList();
            if (records.Contains(marker))
            {
#if PEER_LOCAL_REVOCATION_RESEARCH
                LocalRevocationHistoryCheckpointForTesting?.Invoke("already-present");
#endif
                var markerAgain = await ReadResearchProtectedFileAsync(LocalRevocationMarkerPath, ct).ConfigureAwait(false);
                var historyAgain = await ReadResearchProtectedFileAsync(LocalRevocationHistoryPath, ct).ConfigureAwait(false);
                if (markerAgain is null || historyAgain is null || existingBytes is null ||
                    !CryptographicOperations.FixedTimeEquals(markerBytes, markerAgain) ||
                    !CryptographicOperations.FixedTimeEquals(existingBytes, historyAgain))
                    throw new InvalidOperationException("Revocation evidence changed during history confirmation.");
                return true;
            }
            records.Add(marker);
            var plain = EncodeLocalRevocationHistoryForResearch(records);
            byte[] encrypted;
            try { encrypted = protector.Protect(plain); }
            finally { CryptographicOperations.ZeroMemory(plain); }
            if (encrypted.Length is <= 0 or > MaximumBytes) throw new InvalidDataException("Protected revocation history is invalid.");
            var temporary = LocalRevocationHistoryPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                await WriteNewFinalFileAsync(temporary, encrypted, ct).ConfigureAwait(false);
#if PEER_LOCAL_REVOCATION_RESEARCH
                LocalRevocationHistoryCheckpointForTesting?.Invoke("before-publish");
#endif
                ct.ThrowIfCancellationRequested();
                var markerAgain = await ReadResearchProtectedFileAsync(LocalRevocationMarkerPath, ct).ConfigureAwait(false);
                var historyAgain = await ReadResearchProtectedFileAsync(LocalRevocationHistoryPath, ct).ConfigureAwait(false);
                if (markerAgain is null || !CryptographicOperations.FixedTimeEquals(markerBytes, markerAgain) ||
                    (existingBytes is null ? historyAgain is not null : historyAgain is null || !CryptographicOperations.FixedTimeEquals(existingBytes, historyAgain)))
                    throw new InvalidOperationException("Revocation evidence changed before history publication.");
                RejectLinks(LocalRevocationHistoryPath);
                File.Move(temporary, LocalRevocationHistoryPath, true);
#if PEER_LOCAL_REVOCATION_RESEARCH
                LocalRevocationHistoryCheckpointForTesting?.Invoke("published");
#endif
                return true;
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }
        finally { gate.Release(); }
    }

    internal async Task<IReadOnlyList<LocalRevocationRecord>> ReadLocalRevocationHistoryForResearchAsync(CancellationToken ct = default)
    {
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try { ObjectDisposedException.ThrowIf(disposed, this); return DecodeProtectedResearchHistory(await ReadResearchProtectedFileAsync(LocalRevocationHistoryPath, ct).ConfigureAwait(false)); }
        finally { gate.Release(); }
    }

    private IReadOnlyList<LocalRevocationRecord> DecodeProtectedResearchHistory(byte[]? bytes)
    {
        if (bytes is null) return [];
        var plain = protector.Unprotect(bytes);
        try { return DecodeLocalRevocationHistoryForResearch(plain); }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    private async Task RejectResearchHistoryTokenLockedAsync(string token, CancellationToken ct)
    {
        if (pendingPreviousRotation is not null) throw new PairingRecoveryRequiredException();
        var records = DecodeProtectedResearchHistory(await ReadResearchProtectedFileAsync(LocalRevocationHistoryPath, ct).ConfigureAwait(false));
        if (records.Any(record => record.DeniesToken(token))) throw new PairingRecoveryRequiredException();
    }

    private void RejectResearchHistoryGet(MultiPeerInvitation? value)
    {
        try
        {
            var bytes = ReadResearchProtectedFileAsync(LocalRevocationHistoryPath, CancellationToken.None).GetAwaiter().GetResult();
            var records = DecodeProtectedResearchHistory(bytes);
            if (value is not null && records.Any(record => record.DeniesToken(value.Token))) throw new PairingRecoveryRequiredException();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or CryptographicException or InvalidDataException or ArgumentException)
        { throw new PairingRecoveryRequiredException(); }
    }

    private async Task RejectResearchHistoryIdentityLockedAsync(PairingSessionIdentity identity, Guid? stage, CancellationToken ct)
    {
        if (pendingPreviousRotation is not null) throw new PairingRecoveryRequiredException();
        var records = DecodeProtectedResearchHistory(await ReadResearchProtectedFileAsync(LocalRevocationHistoryPath, ct).ConfigureAwait(false));
        if (records.Any(record => record.TransactionId == identity.TransactionId || record.SessionId == identity.SessionId ||
            record.OfferNonce == identity.OfferNonce || stage.HasValue && record.StageId == stage.Value))
            throw new PairingRecoveryRequiredException();
    }

    private async Task RejectResearchHistoryCommitmentLockedAsync(string commitment, CancellationToken ct)
    {
        if (pendingPreviousRotation is not null) throw new PairingRecoveryRequiredException();
        var records = DecodeProtectedResearchHistory(await ReadResearchProtectedFileAsync(LocalRevocationHistoryPath, ct).ConfigureAwait(false));
        if (records.Any(record => DigestMatches(record.BindingHash, commitment))) throw new PairingRecoveryRequiredException();
    }

    private static async Task<byte[]?> ReadResearchProtectedFileAsync(string path, CancellationToken ct)
    {
        RejectLinks(path);
        using var handle = CreateResearchFileW(path, 0x80000000, 0x00000001, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastWin32Error();
            if (error is 2 or 3) return null;
            throw new IOException("Unable to safely open protected revocation evidence.", new Win32Exception(error));
        }
        if (!GetResearchFileInformationByHandle(handle, out var information))
            throw new IOException("Unable to inspect protected revocation evidence.", new Win32Exception(Marshal.GetLastWin32Error()));
        if ((information.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw new InvalidDataException("Protected revocation evidence must be a regular file.");
        await using var input = new FileStream(handle, FileAccess.Read, 4096, false);
        if (input.Length is <= 0 or > MaximumBytes) throw new InvalidDataException("Protected revocation evidence is invalid.");
        var bytes = new byte[checked((int)input.Length)];
        await input.ReadExactlyAsync(bytes, ct).ConfigureAwait(false);
        return bytes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ResearchFileInformation
    {
        public FileAttributes Attributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME CreationTime, LastAccessTime, LastWriteTime;
        public uint VolumeSerialNumber, FileSizeHigh, FileSizeLow, NumberOfLinks, FileIndexHigh, FileIndexLow;
    }
    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateResearchFileW(string path, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);
    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandle", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetResearchFileInformationByHandle(SafeFileHandle handle, out ResearchFileInformation information);

    internal static byte[] EncodeLocalRevocationHistoryForResearch(IReadOnlyList<LocalRevocationRecord> records)
    {
        ArgumentNullException.ThrowIfNull(records);
        if (records.Count > RevocationHistoryLimit) throw new InvalidDataException("Local revocation history is full.");
        var output = new byte[12 + records.Count * RevocationHistoryRecordLength];
        "NLRHIS01"u8.CopyTo(output);
        BinaryPrimitives.WriteInt32LittleEndian(output.AsSpan(8), records.Count);
        var transactions = new HashSet<Guid>(); var sessions = new HashSet<Guid>();
        var nonces = new HashSet<Guid>(); var stages = new HashSet<Guid>(); var tokens = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < records.Count; i++)
        {
            var record = records[i] ?? throw new InvalidDataException("Local revocation history contains an empty record.");
            var bytes = record.Encode();
            if (!transactions.Add(record.TransactionId) || !sessions.Add(record.SessionId) || !nonces.Add(record.OfferNonce) ||
                !stages.Add(record.StageId) || !tokens.Add(record.TokenHash))
                throw new InvalidDataException("Local revocation history contains conflicting records.");
            bytes.CopyTo(output, 12 + i * RevocationHistoryRecordLength);
        }
        return output;
    }

    internal static IReadOnlyList<LocalRevocationRecord> DecodeLocalRevocationHistoryForResearch(ReadOnlySpan<byte> data)
    {
        if (data.Length < 12 || !data[..8].SequenceEqual("NLRHIS01"u8)) throw new InvalidDataException("Local revocation history is invalid.");
        var count = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(8, 4));
        if (count is < 0 or > RevocationHistoryLimit || data.Length != 12 + count * RevocationHistoryRecordLength)
            throw new InvalidDataException("Local revocation history is invalid or full.");
        var records = new LocalRevocationRecord[count];
        for (var i = 0; i < count; i++) records[i] = LocalRevocationRecord.Decode(data.Slice(12 + i * RevocationHistoryRecordLength, RevocationHistoryRecordLength));
        _ = EncodeLocalRevocationHistoryForResearch(records); // Enforce the same uniqueness rules on untrusted persisted bytes.
        return records;
    }
}
#endif
