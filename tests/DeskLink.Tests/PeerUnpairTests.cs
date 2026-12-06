using System.Security.Cryptography;
using DesktopToolbox.DeskLink;

namespace DeskLink.Tests;

public sealed class PeerUnpairTests
{
    private sealed class Protector : IMultiDeviceSecretProtector
    {
        public byte[] Protect(byte[] value) => value.ToArray();
        public byte[] Unprotect(byte[] value) => value.ToArray();
    }

    private static MultiPeerInvitation Invitation() => new()
    {
        Host = "127.0.0.1", Port = 24821, KeyboardPort = 24800, DataPort = 24822,
        HostName = "host", PeerName = "peer", CertificateSha256 = new string('A', 64),
        Token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
    };

    [Fact]
    public async Task UnpairRemovesOnlyActiveInvitationAndAllowsNewPairingAfterReopen()
    {
        using var folder = new TestFolder();
        var old = Invitation();
        await using (var store = await PeerInvitationStore.OpenAsync(folder.Path, new Protector()))
        {
            await store.SaveConfirmedAsync(old, old.CertificateSha256);
            Assert.True(await store.RemoveConfirmedAsync(old));
            Assert.Null(store.Get());
            Assert.False(File.Exists(Path.Combine(folder.Path, "peer-invitation.bin")));
        }
        await using var reopened = await PeerInvitationStore.OpenAsync(folder.Path, new Protector());
        Assert.Null(reopened.Get());
        Assert.Equal(PairingRecoveryPhase.None, (await reopened.GetPairingRecoveryStatusAsync()).Phase);
        var next = Invitation();
        await reopened.SaveConfirmedAsync(next, next.CertificateSha256);
        Assert.Equal(next, reopened.Get());
    }

    [Fact]
    public async Task EmptyOrChangedInvitationIsNotRemoved()
    {
        using var folder = new TestFolder();
        await using var store = await PeerInvitationStore.OpenAsync(folder.Path, new Protector());
        var old = Invitation();
        Assert.False(await store.RemoveConfirmedAsync(old));
        var current = Invitation();
        await store.SaveConfirmedAsync(current, current.CertificateSha256);
        Assert.False(await store.RemoveConfirmedAsync(old));
        Assert.Equal(current, store.Get());
    }

    [Fact]
    public async Task UnfinishedTransactionAndOldInvitationRemainIntact()
    {
        using var folder = new TestFolder();
        await using var store = await PeerInvitationStore.OpenAsync(folder.Path, new Protector());
        var old = Invitation();
        await store.SaveConfirmedAsync(old, old.CertificateSha256);
        var next = Invitation();
        var identity = new PairingSessionIdentity(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            "host", "peer", next.CertificateSha256, new string('B', 64), DateTimeOffset.UtcNow.AddMinutes(2));
        await store.StagePendingAsync(identity, next, identity.PeerName, identity.HostFingerprint,
            PeerInvitationStore.ComputePendingDigest(next), DateTimeOffset.UtcNow);
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.RemoveConfirmedAsync(old));
        Assert.Equal(old, store.Get());
        Assert.Equal(PairingRecoveryPhase.Unsent, (await store.GetPairingRecoveryStatusAsync()).Phase);
    }

    [Fact]
    public async Task UnpairArchivesKeyboardTrustAndSameInvitationRequiresNewTrust()
    {
        using var folder = new TestFolder();
        var keyboard = Path.Combine(folder.Path, "keyboard");
        var tls = Path.Combine(keyboard, "tls"); Directory.CreateDirectory(tls);
        var trust = Path.Combine(tls, "trusted-servers");
        var certificate = Path.Combine(tls, "deskflow.pem");
        await File.WriteAllTextAsync(trust, "synthetic trusted fingerprint\n");
        await File.WriteAllTextAsync(certificate, "synthetic identity");
        await using var store = await PeerInvitationStore.OpenAsync(Path.Combine(folder.Path, "store"), new Protector());
        var old = Invitation(); await store.SaveConfirmedAsync(old, old.CertificateSha256);
        using (PeerKeyboardTrustArchive.AcquireAndArchive(keyboard))
            Assert.True(await store.RemoveConfirmedAsync(old));
        Assert.False(File.Exists(trust));
        Assert.Equal("synthetic identity", await File.ReadAllTextAsync(certificate));
        var archives = Directory.GetFiles(tls, "trusted-servers.unpaired-*");
        Assert.Single(archives);
        Assert.Equal("synthetic trusted fingerprint\n", await File.ReadAllTextAsync(archives[0]));
        await store.SaveConfirmedAsync(old, old.CertificateSha256);
        Assert.Equal(old, store.Get());
        Assert.False(File.Exists(trust));
    }

    [Fact]
    public async Task LockedProfileAndInvalidTrustPathDoNotRemoveInvitation()
    {
        using var folder = new TestFolder();
        var keyboard = Path.Combine(folder.Path, "keyboard");
        Directory.CreateDirectory(keyboard);
        await using var store = await PeerInvitationStore.OpenAsync(Path.Combine(folder.Path, "store"), new Protector());
        var old = Invitation(); await store.SaveConfirmedAsync(old, old.CertificateSha256);
        using (var occupied = new FileStream(Path.Combine(keyboard, ".session.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
            Assert.Throws<IOException>(() => PeerKeyboardTrustArchive.AcquireAndArchive(keyboard));
        Assert.Equal(old, store.Get());
        Directory.CreateDirectory(Path.Combine(keyboard, "tls", "trusted-servers"));
        Assert.Throws<IOException>(() => PeerKeyboardTrustArchive.AcquireAndArchive(keyboard));
        Assert.Equal(old, store.Get());
    }

    [Fact]
    public async Task RepeatedArchivesRetainEachPriorTrustAndMissingTrustIsSafe()
    {
        using var folder = new TestFolder();
        var keyboard = Path.Combine(folder.Path, "keyboard");
        var tls = Path.Combine(keyboard, "tls"); Directory.CreateDirectory(tls);
        var active = Path.Combine(tls, "trusted-servers");
        using (PeerKeyboardTrustArchive.AcquireAndArchive(keyboard)) { }
        await File.WriteAllTextAsync(active, "first");
        using (PeerKeyboardTrustArchive.AcquireAndArchive(keyboard)) { }
        await File.WriteAllTextAsync(active, "second");
        using (PeerKeyboardTrustArchive.AcquireAndArchive(keyboard)) { }
        var paths = Directory.GetFiles(tls, "trusted-servers.unpaired-*");
        Assert.Equal(2, paths.Length);
        var saved = await Task.WhenAll(paths.Select(path => File.ReadAllTextAsync(path)));
        Assert.Contains("first", saved); Assert.Contains("second", saved);
        Assert.False(File.Exists(active));
    }

    [Fact]
    public async Task UnmovableTrustLeavesInvitationAndTrustInPlace()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var folder = new TestFolder();
        var keyboard = Path.Combine(folder.Path, "keyboard");
        var tls = Path.Combine(keyboard, "tls"); Directory.CreateDirectory(tls);
        var active = Path.Combine(tls, "trusted-servers");
        await File.WriteAllTextAsync(active, "synthetic trust");
        await using var store = await PeerInvitationStore.OpenAsync(Path.Combine(folder.Path, "store"), new Protector());
        var old = Invitation(); await store.SaveConfirmedAsync(old, old.CertificateSha256);
        using (var held = new FileStream(active, FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.Throws<IOException>(() => PeerKeyboardTrustArchive.AcquireAndArchive(keyboard));
        Assert.Equal(old, store.Get());
        Assert.Equal("synthetic trust", await File.ReadAllTextAsync(active));
        Assert.Empty(Directory.GetFiles(tls, "trusted-servers.unpaired-*"));
    }
}
