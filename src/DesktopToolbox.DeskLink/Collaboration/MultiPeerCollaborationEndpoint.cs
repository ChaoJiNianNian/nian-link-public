using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace DesktopToolbox.DeskLink.Collaboration;

/// <summary>Isolated, per-device data service prototype; not wired to the production UI.</summary>
public static class MultiPeerCollaborationEndpoint
{
    public static CollaborationServer Create(MultiDeviceCredentialVault vault, string peer, string root,
        string certificateFile, IPAddress bindAddress, int port, string? receiveDirectory = null,
        IReadOnlyList<SharedDirectory>? shares = null) =>
        CreateCore(vault, peer, root, certificateFile, bindAddress, port, receiveDirectory, shares, null, false);

    internal static CollaborationServer CreateForLan(MultiDeviceCredentialVault vault, string peer, string root,
        string certificateFile, VerifiedLanBinding binding, int port, string? receiveDirectory = null,
        IReadOnlyList<SharedDirectory>? shares = null) =>
        CreateCore(vault, peer, root, certificateFile, binding.Address, port, receiveDirectory, shares, binding, false);

    internal static CollaborationServer CreateForReverseShareTest(MultiDeviceCredentialVault vault, string peer, string root, string certificateFile) =>
        CreateCore(vault, peer, root, certificateFile, IPAddress.Loopback, 0, null, null, null, true);

    // Internal loopback candidate only. The verified grant must be the same
    // vault and peer that back this data endpoint's token provider.
    internal static CollaborationServer CreateForDisplayCandidate(MultiDeviceCredentialVault vault, string peer, string root,
        string certificateFile, Coordination.GrantBoundDisplayCandidate candidate, int port = 0,
        string? receiveDirectory = null, IReadOnlyList<SharedDirectory>? shares = null)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        if (!candidate.IsBoundTo(vault, peer)) throw new UnauthorizedAccessException("显示器授权与连接设备不匹配。");
        return CreateCore(vault, peer, root, certificateFile, IPAddress.Loopback, port, receiveDirectory, shares, null, false, candidate);
    }

    // Bootstrap only: accepting an offer neither approves nor enables a display command.
    internal static CollaborationServer CreateForDisplayOfferCandidate(MultiDeviceCredentialVault vault, string peer, string root,
        string certificateFile, Coordination.DisplayOfferCandidate candidate, int port = 0,
        string? receiveDirectory = null, IReadOnlyList<SharedDirectory>? shares = null)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        if (!candidate.IsBoundTo(vault, peer)) throw new UnauthorizedAccessException("显示器提议与连接设备不匹配。");
        return CreateCore(vault, peer, root, certificateFile, IPAddress.Loopback, port, receiveDirectory, shares, null, false, null, candidate);
    }

    // An offer is merely configuration data. This endpoint requires the same
    // pair grant and explicitly approved live LAN binding as display commands.
    internal static CollaborationServer CreateForLanDisplayOfferCandidate(MultiDeviceCredentialVault vault, string peer, string root,
        string certificateFile, VerifiedLanBinding binding, int port, Coordination.DisplayOfferCandidate candidate,
        string? receiveDirectory = null, IReadOnlyList<SharedDirectory>? shares = null)
    {
        ArgumentNullException.ThrowIfNull(binding); ArgumentNullException.ThrowIfNull(candidate);
        if (!candidate.IsBoundTo(vault, peer)) throw new UnauthorizedAccessException("显示器提议与连接设备不匹配。");
        return CreateCore(vault, peer, root, certificateFile, binding.Address, port, receiveDirectory, shares, binding, false, null, candidate);
    }

    // Candidate only: both the peer grant and an explicitly approved, currently
    // active private physical LAN interface are required. No public entry point
    // may turn this on implicitly.
    internal static CollaborationServer CreateForLanDisplayCandidate(MultiDeviceCredentialVault vault, string peer, string root,
        string certificateFile, VerifiedLanBinding binding, int port, Coordination.GrantBoundDisplayCandidate candidate,
        string? receiveDirectory = null, IReadOnlyList<SharedDirectory>? shares = null)
    {
        ArgumentNullException.ThrowIfNull(binding); ArgumentNullException.ThrowIfNull(candidate);
        if (!candidate.IsBoundTo(vault, peer)) throw new UnauthorizedAccessException("显示器授权与连接设备不匹配。");
        return CreateCore(vault, peer, root, certificateFile, binding.Address, port, receiveDirectory, shares, binding, false, candidate);
    }

    private static CollaborationServer CreateCore(MultiDeviceCredentialVault vault, string peer, string root,
        string certificateFile, IPAddress bindAddress, int port, string? receiveDirectory,
        IReadOnlyList<SharedDirectory>? shares, VerifiedLanBinding? binding, bool reverseShareTest,
        Coordination.GrantBoundDisplayCandidate? displayCandidate = null, Coordination.DisplayOfferCandidate? displayOfferCandidate = null)
    {
        ArgumentNullException.ThrowIfNull(vault);
        DeskflowProfile.ValidateName(peer);
        if (!Path.IsPathFullyQualified(root) || !Path.IsPathFullyQualified(certificateFile))
            throw new ArgumentException("Absolute private paths are required.");
        if (bindAddress is null || !IPAddress.IsLoopback(bindAddress) && (binding is null || !binding.Address.Equals(bindAddress)))
            throw new ArgumentException("A verified LAN interface is required.", nameof(bindAddress));
        if (binding is not null && !binding.IsStillAvailable())
            throw new InvalidOperationException("The approved LAN interface is unavailable.");
        // Each grant owns its own persisted queue. Re-pairing the same name
        // must never expose a previous grant's pending files.
        var initialToken = vault.ReadTokenForEndpoint(peer);
        byte[] tokenHash;
        string identifier;
        try
        {
            tokenHash = SHA256.HashData(initialToken);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            hash.AppendData(Encoding.UTF8.GetBytes("nian-link-data-v1:" + peer.ToUpperInvariant() + ":"));
            hash.AppendData(initialToken);
            identifier = Convert.ToHexString(hash.GetHashAndReset());
        }
        finally { CryptographicOperations.ZeroMemory(initialToken); }
        var profile = Path.Combine(Path.GetFullPath(root), identifier);
        RejectLinks(profile);
        RejectLinks(certificateFile);
        Directory.CreateDirectory(profile);
        RejectLinks(profile);
        return new CollaborationServer(new()
        {
            ProfileDirectory = profile,
            CertificateFile = certificateFile,
            AuthenticatedGrantKey = Convert.ToHexString(tokenHash),
            DisplayCandidate = displayCandidate,
            DisplayOfferCandidate = displayOfferCandidate,
            DisplayCandidateBinding = displayCandidate is null ? null : binding,
            DisplayOfferBinding = displayOfferCandidate is null ? null : binding,
            TokenProvider = ct =>
            {
                ct.ThrowIfCancellationRequested();
                if (binding is not null && !binding.IsStillAvailable())
                    throw new UnauthorizedAccessException("The approved LAN interface is unavailable.");
                try
                {
                    var current = vault.ReadTokenForEndpoint(peer);
                    var currentHash = SHA256.HashData(current);
                    if (!CryptographicOperations.FixedTimeEquals(currentHash, tokenHash))
                    {
                        CryptographicOperations.ZeroMemory(current);
                        throw new UnauthorizedAccessException("The device pairing has changed.");
                    }
                    return Task.FromResult(current);
                }
                catch (ObjectDisposedException error) { throw new UnauthorizedAccessException("Device trust is unavailable.", error); }
            },
            ReverseShareTestVault = reverseShareTest ? vault : null,
            ReverseShareTestPeer = reverseShareTest ? peer : null,
            BindAddress = bindAddress,
            Port = port,
            ReceiveDirectory = receiveDirectory,
            SharedDirectories = shares ?? []
        });
    }

    private static void RejectLinks(string path)
    {
        for (var current = Path.GetFullPath(path); current is not null; current = Path.GetDirectoryName(current))
        {
            try { if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) throw new IOException("Data endpoint paths cannot contain links."); }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
    }
}
