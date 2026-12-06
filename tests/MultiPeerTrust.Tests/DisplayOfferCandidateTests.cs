using System.Security.Cryptography;
using System.IO;
using System.Reflection;
using DesktopToolbox.DeskLink;
using DesktopToolbox.DeskLink.Coordination;
using NianLink.Windows;

namespace MultiPeerTrust.Tests;

public sealed class DisplayOfferCandidateTests
{
    [Fact]
    public async Task OfferCannotBeConfirmedUntilMatchingLiveChallengeIsAnswered()
    {
        using var folder = new Fixture();
        await using var vault = await MultiDeviceCredentialVault.OpenAsync(folder.Path, new WindowsCredentialProtector());
        var token = Convert.FromBase64String(await vault.AddConfirmedAsync("mac", new string('2', 64)));
        try
        {
            var candidate = DisplayOfferCandidate.Create(vault, "mac");
            var offer = Offer(); await candidate.PublishAsync(offer, token);
            await Assert.ThrowsAsync<InvalidOperationException>(() => candidate.ConfirmOnceAsync(offer.OfferId, true));
            await Assert.ThrowsAsync<InvalidOperationException>(() => candidate.BeginChallengeAsync(offer.OfferId, false));
            var challenge = await candidate.BeginChallengeAsync(offer.OfferId, true);
            Assert.Equal(offer.OfferId, challenge.OfferId);
            Assert.Equal(offer.Epoch, challenge.Epoch);
            Assert.Null(await candidate.GetChallengeAsync(Guid.NewGuid(), token));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => candidate.GetChallengeAsync(offer.Epoch, new byte[32]));
            Assert.Equal(challenge, await candidate.GetChallengeAsync(offer.Epoch, token));
            await Assert.ThrowsAsync<InvalidOperationException>(() => candidate.CompleteChallengeAsync(challenge with { Nonce = Guid.NewGuid() }, token));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => candidate.CompleteChallengeAsync(challenge, new byte[32]));
            await candidate.CompleteChallengeAsync(challenge, token);
            await Assert.ThrowsAsync<InvalidOperationException>(() => candidate.CompleteChallengeAsync(challenge, token));
            Assert.Equal(offer.OfferId, (await candidate.ConfirmOnceAsync(offer.OfferId, true)).OfferId);
            await Assert.ThrowsAsync<InvalidOperationException>(() => candidate.ConfirmOnceAsync(offer.OfferId, true));
            Assert.True(await candidate.CloseTransportAsync());
        }
        finally { CryptographicOperations.ZeroMemory(token); }
    }

    [Fact]
    public async Task OldReplacedOrExpiredChallengeCannotAuthorizeConfirmation()
    {
        using var folder = new Fixture();
        await using var vault = await MultiDeviceCredentialVault.OpenAsync(folder.Path, new WindowsCredentialProtector());
        var token = Convert.FromBase64String(await vault.AddConfirmedAsync("mac", new string('2', 64)));
        try
        {
            var clock = new Clock(); var candidate = DisplayOfferCandidate.Create(vault, "mac", clock);
            var first = Offer(); await candidate.PublishAsync(first, token);
            var firstChallenge = await candidate.BeginChallengeAsync(first.OfferId, true);
            var secondChallenge = await candidate.BeginChallengeAsync(first.OfferId, true);
            await Assert.ThrowsAsync<InvalidOperationException>(() => candidate.CompleteChallengeAsync(firstChallenge, token));
            var replacement = Offer(); await candidate.PublishAsync(replacement, token);
            await Assert.ThrowsAsync<InvalidOperationException>(() => candidate.CompleteChallengeAsync(secondChallenge, token));
            var fresh = await candidate.BeginChallengeAsync(replacement.OfferId, true);
            clock.Advance(TimeSpan.FromSeconds(6));
            await Assert.ThrowsAsync<InvalidOperationException>(() => candidate.CompleteChallengeAsync(fresh, token));
            await Assert.ThrowsAsync<InvalidOperationException>(() => candidate.ConfirmOnceAsync(replacement.OfferId, true));
            Assert.True(await candidate.CloseTransportAsync());
        }
        finally { CryptographicOperations.ZeroMemory(token); }
    }

    [Fact]
    public async Task AnsweredChallengeStillCannotBeUsedAfterItsShortValidity()
    {
        using var folder = new Fixture();
        await using var vault = await MultiDeviceCredentialVault.OpenAsync(folder.Path, new WindowsCredentialProtector());
        var token = Convert.FromBase64String(await vault.AddConfirmedAsync("mac", new string('2', 64)));
        try
        {
            var clock = new Clock(); var candidate = DisplayOfferCandidate.Create(vault, "mac", clock);
            var offer = Offer(); await candidate.PublishAsync(offer, token);
            var challenge = await candidate.BeginChallengeAsync(offer.OfferId, true);
            await candidate.CompleteChallengeAsync(challenge, token);
            clock.Advance(TimeSpan.FromSeconds(6));
            await Assert.ThrowsAsync<InvalidOperationException>(() => candidate.ConfirmOnceAsync(offer.OfferId, true));
            Assert.NotNull(await candidate.InspectAsync()); // The longer-lived offer still needs a fresh challenge.
            var refreshed = await candidate.BeginChallengeAsync(offer.OfferId, true);
            await candidate.CompleteChallengeAsync(refreshed, token);
            Assert.Equal(offer.OfferId, (await candidate.ConfirmOnceAsync(offer.OfferId, true)).OfferId);
            Assert.True(await candidate.CloseTransportAsync());
        }
        finally { CryptographicOperations.ZeroMemory(token); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BeginCloseWhileWaitingForVaultCannotPublishOrConfirm(bool confirm)
    {
        using var folder = new Fixture();
        await using var vault = await MultiDeviceCredentialVault.OpenAsync(folder.Path, new WindowsCredentialProtector());
        var token = Convert.FromBase64String(await vault.AddConfirmedAsync("mac", new string('2', 64)));
        try
        {
            var candidate = DisplayOfferCandidate.Create(vault, "mac");
            var proposal = Offer();
            if (confirm) await candidate.PublishAsync(proposal, token);
            var vaultGate = Assert.IsType<SemaphoreSlim>(typeof(MultiDeviceCredentialVault)
                .GetField("gate", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(vault));
            await vaultGate.WaitAsync();
            Task<DisplayOfferSnapshot> work;
            try
            {
                work = confirm ? candidate.ConfirmOnceAsync(proposal.OfferId, true) : candidate.PublishAsync(proposal, token);
                Assert.False(work.IsCompleted);
                candidate.BeginClose();
            }
            finally { vaultGate.Release(); }
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => work);
            Assert.True(await candidate.CloseTransportAsync());
        }
        finally { CryptographicOperations.ZeroMemory(token); }
    }

    [Fact]
    public async Task OfferExpiringWhileWaitingForVaultCannotBeConfirmed()
    {
        using var folder = new Fixture();
        await using var vault = await MultiDeviceCredentialVault.OpenAsync(folder.Path, new WindowsCredentialProtector());
        var token = Convert.FromBase64String(await vault.AddConfirmedAsync("mac", new string('2', 64)));
        try
        {
            var clock = new Clock(); var candidate = DisplayOfferCandidate.Create(vault, "mac", clock);
            var proposal = Offer(); await candidate.PublishAsync(proposal, token);
            var vaultGate = Assert.IsType<SemaphoreSlim>(typeof(MultiDeviceCredentialVault)
                .GetField("gate", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(vault));
            await vaultGate.WaitAsync();
            Task<DisplayOfferSnapshot> confirmation;
            try
            {
                confirmation = candidate.ConfirmOnceAsync(proposal.OfferId, true);
                Assert.False(confirmation.IsCompleted);
                clock.Advance(TimeSpan.FromSeconds(31));
            }
            finally { vaultGate.Release(); }
            await Assert.ThrowsAsync<InvalidOperationException>(() => confirmation);
            Assert.Null(await candidate.InspectAsync());
            await Assert.ThrowsAsync<InvalidOperationException>(() => candidate.PublishAsync(proposal, token));
            Assert.True(await candidate.CloseTransportAsync());
        }
        finally { CryptographicOperations.ZeroMemory(token); }
    }

    [Fact]
    public async Task ConcurrentHostConfirmationsConsumeOnlyOnce()
    {
        using var folder = new Fixture();
        await using var vault = await MultiDeviceCredentialVault.OpenAsync(folder.Path, new WindowsCredentialProtector());
        var token = Convert.FromBase64String(await vault.AddConfirmedAsync("mac", new string('2', 64)));
        try
        {
            var candidate = DisplayOfferCandidate.Create(vault, "mac");
            var proposal = Offer(); await candidate.PublishAsync(proposal, token);
            var proof = await candidate.BeginChallengeAsync(proposal.OfferId, true);
            await candidate.CompleteChallengeAsync(proof, token);
            async Task<bool> Confirm()
            {
                try { await candidate.ConfirmOnceAsync(proposal.OfferId, true); return true; }
                catch (InvalidOperationException) { return false; }
            }
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var tasks = Enumerable.Range(0, 2).Select(async _ => { await gate.Task; return await Confirm(); }).ToArray();
            gate.SetResult();
            var results = await Task.WhenAll(tasks);
            Assert.Single(results, value => value);
            Assert.Null(await candidate.InspectAsync());
            Assert.True(await candidate.CloseTransportAsync());
        }
        finally { CryptographicOperations.ZeroMemory(token); }
    }

    [Fact]
    public async Task InvalidInputIsRejectedAndAcceptedSnapshotDoesNotAliasCallerArray()
    {
        using var folder = new Fixture();
        await using var vault = await MultiDeviceCredentialVault.OpenAsync(folder.Path, new WindowsCredentialProtector());
        var token = Convert.FromBase64String(await vault.AddConfirmedAsync("mac", new string('2', 64)));
        try
        {
            var candidate = DisplayOfferCandidate.Create(vault, "mac");
            var offer = Offer();
            await Assert.ThrowsAsync<ArgumentException>(() => candidate.PublishAsync(offer with { Epoch = Guid.Empty }, token));
            await Assert.ThrowsAsync<ArgumentException>(() => candidate.PublishAsync(offer with { ScreenId = "bad/name" }, token));
            await Assert.ThrowsAsync<ArgumentException>(() => candidate.PublishAsync(offer with { LocalMonitorId = "bad\nname" }, token));
            await Assert.ThrowsAsync<ArgumentException>(() => candidate.PublishAsync(offer with { VendorId = 0 }, token));
            await Assert.ThrowsAsync<ArgumentException>(() => candidate.PublishAsync(offer with { Inputs = [15, 15] }, token));
            await Assert.ThrowsAsync<ArgumentException>(() => candidate.PublishAsync(offer with { Inputs = Enumerable.Range(1, 17).Select(x => (uint)x).ToArray() }, token));
            Assert.Null(await candidate.InspectAsync());
            uint[] supplied = [15, 16];
            var accepted = await candidate.PublishAsync(offer with { Inputs = supplied }, token);
            supplied[0] = 99;
            Assert.Equal(new uint[] { 15, 16 }, accepted.Inputs);
            Assert.True(await candidate.CloseTransportAsync());
        }
        finally { CryptographicOperations.ZeroMemory(token); }
    }

    [Fact]
    public async Task OfferCannotBeReboundAndTransportDenialPreventsPublishAndConfirm()
    {
        using var folder = new Fixture();
        await using var vault = await MultiDeviceCredentialVault.OpenAsync(folder.Path, new WindowsCredentialProtector());
        var token = Convert.FromBase64String(await vault.AddConfirmedAsync("mac", new string('2', 64)));
        try
        {
            var candidate = DisplayOfferCandidate.Create(vault, "mac");
            Assert.True(candidate.IsBoundTo(vault, "mac"));
            Assert.False(candidate.IsBoundTo(vault, "other"));
            candidate.AttachTransport(new object());
            Assert.Throws<InvalidOperationException>(() => candidate.AttachTransport(new object()));
            var offer = Offer();
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => candidate.PublishAsync(offer, token, default, () => false));
            await candidate.PublishAsync(offer, token, default, () => true);
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => candidate.ConfirmOnceAsync(offer.OfferId, true, default, () => false));
            Assert.NotNull(await candidate.InspectAsync());
            Assert.True(await candidate.CloseTransportAsync());
            Assert.Throws<InvalidOperationException>(() => candidate.AttachTransport(new object()));
        }
        finally { CryptographicOperations.ZeroMemory(token); }
    }

    [Fact]
    public async Task OfferRequiresMatchingGrantAndLocalConfirmationAndCanBeConsumedOnlyOnce()
    {
        using var folder = new Fixture();
        await using var vault = await MultiDeviceCredentialVault.OpenAsync(folder.Path, new WindowsCredentialProtector());
        var token = Convert.FromBase64String(await vault.AddConfirmedAsync("mac", new string('2', 64)));
        try
        {
            var candidate = DisplayOfferCandidate.Create(vault, "mac");
            var proposal = Offer();
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => candidate.PublishAsync(proposal, new byte[32]));
            var recorded = await candidate.PublishAsync(proposal, token);
            Assert.Equal(proposal.OfferId, recorded.OfferId);
            await Assert.ThrowsAsync<InvalidOperationException>(() => candidate.ConfirmOnceAsync(proposal.OfferId, false));
            Assert.Equal(proposal.OfferId, (await candidate.InspectAsync())!.OfferId);
            var proof = await candidate.BeginChallengeAsync(proposal.OfferId, true);
            await candidate.CompleteChallengeAsync(proof, token);
            Assert.Equal(recorded, await candidate.ConfirmOnceAsync(proposal.OfferId, true));
            Assert.Null(await candidate.InspectAsync());
            await Assert.ThrowsAsync<InvalidOperationException>(() => candidate.ConfirmOnceAsync(proposal.OfferId, true));
            await Assert.ThrowsAsync<InvalidOperationException>(() => candidate.PublishAsync(proposal, token));
            Assert.True(await candidate.CloseTransportAsync());
        }
        finally { CryptographicOperations.ZeroMemory(token); }
    }

    [Fact]
    public async Task ReplacementExpiryClockRollbackAndSessionClosureCannotReviveAnOldOffer()
    {
        using var folder = new Fixture();
        await using var vault = await MultiDeviceCredentialVault.OpenAsync(folder.Path, new WindowsCredentialProtector());
        var token = Convert.FromBase64String(await vault.AddConfirmedAsync("mac", new string('2', 64)));
        try
        {
            var clock = new Clock();
            var candidate = DisplayOfferCandidate.Create(vault, "mac", clock);
            var first = Offer(); var second = Offer();
            await candidate.PublishAsync(first, token);
            await candidate.PublishAsync(second, token);
            await Assert.ThrowsAsync<InvalidOperationException>(() => candidate.ConfirmOnceAsync(first.OfferId, true));
            await Assert.ThrowsAsync<InvalidOperationException>(() => candidate.PublishAsync(first, token));
            clock.MoveWall(TimeSpan.FromSeconds(-1));
            Assert.Null(await candidate.InspectAsync());
            await Assert.ThrowsAsync<InvalidOperationException>(() => candidate.ConfirmOnceAsync(second.OfferId, true));
            var third = Offer();
            clock.MoveWall(TimeSpan.FromSeconds(1));
            await candidate.PublishAsync(third, token);
            clock.Advance(TimeSpan.FromSeconds(31));
            Assert.Null(await candidate.InspectAsync());
            await Assert.ThrowsAsync<InvalidOperationException>(() => candidate.ConfirmOnceAsync(third.OfferId, true));
            var fourth = Offer(); await candidate.PublishAsync(fourth, token);
            Assert.True(await candidate.CloseTransportAsync());
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => candidate.ConfirmOnceAsync(fourth.OfferId, true));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => candidate.PublishAsync(Offer(), token));
        }
        finally { CryptographicOperations.ZeroMemory(token); }
    }

    [Fact]
    public async Task RevokedAndRepairedSourceCannotInspectOrConfirmOldOffer()
    {
        using var folder = new Fixture();
        await using var vault = await MultiDeviceCredentialVault.OpenAsync(folder.Path, new WindowsCredentialProtector());
        var token = Convert.FromBase64String(await vault.AddConfirmedAsync("mac", new string('2', 64)));
        try
        {
            var candidate = DisplayOfferCandidate.Create(vault, "mac");
            var proposal = Offer(); await candidate.PublishAsync(proposal, token);
            await vault.RevokeAsync("mac");
            await vault.AddConfirmedAsync("mac", new string('2', 64));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => candidate.InspectAsync());
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => candidate.ConfirmOnceAsync(proposal.OfferId, true));
            Assert.True(await candidate.CloseTransportAsync());
        }
        finally { CryptographicOperations.ZeroMemory(token); }
    }

    private static DisplayOfferRequest Offer() => new(Guid.NewGuid(), Guid.NewGuid(), "shared", "mac-screen", 1, 2, [15u, 16u]);
    private sealed class Clock : TimeProvider
    {
        private DateTimeOffset utc = DateTimeOffset.UtcNow;
        private long ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => ticks;
        public override DateTimeOffset GetUtcNow() => utc;
        public void Advance(TimeSpan amount) { utc += amount; ticks += amount.Ticks; }
        public void MoveWall(TimeSpan amount) => utc += amount;
    }
    private sealed class Fixture : IDisposable
    {
        private static readonly string Root = System.IO.Path.GetFullPath(System.IO.Path.Combine(AppContext.BaseDirectory, "../../../../.work/display-offer-tests"));
        public string Path { get; } = System.IO.Path.Combine(Root, Guid.NewGuid().ToString("N"));
        public Fixture() { EnsureNoLinks(Root); Directory.CreateDirectory(Path); }
        public void Dispose()
        {
            if (!Path.StartsWith(Root + System.IO.Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) throw new IOException("Invalid test path.");
            EnsureNoLinks(Path);
            if (!Directory.Exists(Path)) return;
            var pending = new Stack<string>(); pending.Push(Path);
            while (pending.TryPop(out var directory))
                foreach (var child in Directory.EnumerateFileSystemEntries(directory))
                {
                    var attributes = File.GetAttributes(child);
                    if ((attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("Fixture contains a link; it was retained.");
                    if ((attributes & FileAttributes.Directory) != 0) pending.Push(child);
                }
            Directory.Delete(Path, true);
        }
        private static void EnsureNoLinks(string path)
        {
            for (var current = System.IO.Path.GetFullPath(path); current is not null; current = System.IO.Path.GetDirectoryName(current))
                if ((Directory.Exists(current) || File.Exists(current)) && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("Test path contains a link.");
        }
    }
}
