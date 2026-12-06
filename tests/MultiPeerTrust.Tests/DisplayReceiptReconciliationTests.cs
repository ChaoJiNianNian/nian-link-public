using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using DesktopToolbox.DeskLink;
using DesktopToolbox.DeskLink.Coordination;
using NianLink.Windows;

namespace MultiPeerTrust.Tests;

// Read-only in-memory receipt evidence. No physical monitor, native driver, real profile, or network is used.
public sealed class DisplayReceiptReconciliationTests
{
    [Fact]
    public async Task PeerClaimingVerifiedCannotAuthorizeScreenStateOrAnotherRoute()
    {
        await using var env = await TestEnvironment.CreateAsync();
        var topology = MultiScreenTopology.Create(env.Configuration.HostName,
            env.Configuration.Peers.Select(peer => peer.DeviceName), env.Configuration.Screens);
        var screens = new MultiScreenDisplayState(topology);
        screens.ConfirmVisible("shared", "mac");
        var active = "laptop";
        var router = new GrantBoundScreenRouter(env.Vault, env.Configuration, _ => null,
            new Dictionary<string, GrantBoundDisplayCandidate> { ["mac"] = env.Candidate });
        var coordinator = new MultiScreenDisplayCoordinator(topology, screens,
            _ => Task.FromResult(new DeskLinkState { ProcessState = DeskLinkProcessState.Running,
                NativeControlAvailable = true, ActiveComputer = active, Revision = 7 }), router, TimeSpan.FromSeconds(3));
        var operation = coordinator.ApplyAsync("laptop", default);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        MultiPeerDisplayRequest? command = null;
        while (command is null)
        {
            command = await env.Candidate.DeliverAsync(env.Session, env.Epoch, env.Source, deadline.Token);
            if (command is null) await Task.Delay(10, deadline.Token);
        }
        await env.Candidate.CompleteAsync(env.Session, command.Id, "verified", env.Source);
        // Raw receipt retry remains idempotent even though it is not trusted as physical evidence.
        await env.Candidate.CompleteAsync(env.Session, command.Id, "verified", env.Source);
        await Assert.ThrowsAsync<InvalidOperationException>(() => env.Candidate.CompleteAsync(env.Session, command.Id, "failed", env.Source));
        Assert.Equal("acceptedUnverified", (await operation.WaitAsync(deadline.Token)).Status);
        Assert.Null(screens.VisibleDevice("shared"));
        active = "desktop";
        Assert.Equal("failed", (await coordinator.ApplyAsync("desktop", deadline.Token)).Status);
        Assert.Equal("mac", await env.Candidate.ConfirmVisibleAsync(env.Session, command.Id, "mac", screens));
        Assert.Equal("mac", screens.VisibleDevice("shared"));
        await env.Candidate.CompleteAsync(env.Session, command.Id, "verified", env.Source);
        Assert.True(await env.Candidate.TryRetireAsync(env.Session));
    }

    [Fact]
    public async Task ReceiptBeforeCoordinatorCompletionCannotUnblockCandidate()
    {
        await using var env = await TestEnvironment.CreateAsync();
        var (screens, request) = PrepareState(env);
        await env.Candidate.EnqueueAsync(env.Session, "laptop", "mac-screen", request);
        Assert.Equal(request, await env.Candidate.DeliverAsync(env.Session, env.Epoch, env.Source));
        await env.Candidate.CompleteAsync(env.Session, request.Id, "acceptedUnverified", env.Source);
        // The asynchronous receipt may arrive before the coordinator updates the screen.
        await Assert.ThrowsAsync<InvalidOperationException>(() => env.Candidate.ConfirmVisibleAsync(env.Session, request.Id, "laptop", screens));
        Assert.NotNull(screens.Pending);
        Assert.Null(screens.VisibleDevice("shared"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => env.Candidate.EnqueueAsync(env.Session, "laptop", "mac-screen", env.Request with { Id = Guid.NewGuid() }));
        screens.Complete(request.Id, "acceptedUnverified");
        Assert.Throws<InvalidOperationException>(() => screens.ConfirmVisible("shared", "laptop"));
        Assert.Null(screens.VisibleDevice("shared"));
        Assert.Equal("laptop", await env.Candidate.ConfirmVisibleAsync(env.Session, request.Id, "laptop", screens));
        Assert.Equal("laptop", screens.VisibleDevice("shared"));
    }

    [Fact]
    public async Task ExplicitObservationAfterCompletedCommandAllowsAnotherCommandAndOldAckIsHarmless()
    {
        await using var env = await TestEnvironment.CreateAsync();
        var (screens, request) = PrepareState(env);
        var pending = await env.Candidate.EnqueueAsync(env.Session, "laptop", "mac-screen", request);
        Assert.Equal(request, await env.Candidate.DeliverAsync(env.Session, env.Epoch, env.Source));
        await env.Candidate.CompleteAsync(env.Session, request.Id, "acceptedUnverified", env.Source);
        Assert.Equal("acceptedUnverified", (await pending.Completion).Status);
        screens.Complete(request.Id, "acceptedUnverified");
        // User observes the original source, so this peer remains the actual route for the next command.
        Assert.Equal("mac", await env.Candidate.ConfirmVisibleAsync(env.Session, request.Id, "mac", screens));
        var command = screens.Begin("shared", "laptop", "laptop", 8)!;
        var next = request with { Id = command.Id, Revision = 8, ExpiresUtc = DateTimeOffset.UtcNow.AddSeconds(10) };
        var nextPending = await env.Candidate.EnqueueAsync(env.Session, "laptop", "mac-screen", next);
        await env.Candidate.CompleteAsync(env.Session, request.Id, "acceptedUnverified", env.Source);
        Assert.Equal(next, await env.Candidate.DeliverAsync(env.Session, env.Epoch, env.Source));
        await env.Candidate.CompleteAsync(env.Session, next.Id, "acceptedUnverified", env.Source);
        Assert.Equal("acceptedUnverified", (await nextPending.Completion).Status);
        screens.Complete(next.Id, "acceptedUnverified");
        Assert.Equal("laptop", await env.Candidate.ConfirmVisibleAsync(env.Session, next.Id, "laptop", screens));
        Assert.Equal("laptop", screens.VisibleDevice("shared"));
        Assert.True(await env.Candidate.TryRetireAsync(env.Session));
    }

    [Fact]
    public async Task ObservationMustMatchLiveSessionCompletedCommandAndApprovedAttachment()
    {
        await using var env = await TestEnvironment.CreateAsync();
        var (screens, request) = PrepareState(env);
        await env.Candidate.EnqueueAsync(env.Session, "laptop", "mac-screen", request);
        await Assert.ThrowsAsync<InvalidOperationException>(() => env.Candidate.ConfirmVisibleAsync(env.Session, request.Id, "laptop", screens));
        Assert.Equal(request, await env.Candidate.DeliverAsync(env.Session, env.Epoch, env.Source));
        await Assert.ThrowsAsync<InvalidOperationException>(() => env.Candidate.ConfirmVisibleAsync(env.Session, request.Id, "laptop", screens));
        await env.Candidate.CompleteAsync(env.Session, request.Id, "acceptedUnverified", env.Source);
        screens.Complete(request.Id, "acceptedUnverified");
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => env.Candidate.ConfirmVisibleAsync(Guid.NewGuid(), request.Id, "laptop", screens));
        await Assert.ThrowsAsync<InvalidOperationException>(() => env.Candidate.ConfirmVisibleAsync(env.Session, Guid.NewGuid(), "laptop", screens));
        await Assert.ThrowsAsync<ArgumentException>(() => env.Candidate.ConfirmVisibleAsync(env.Session, request.Id, "unapproved", screens));
        Assert.Equal("desktop", await env.Candidate.ConfirmVisibleAsync(env.Session, request.Id, "desktop", screens));
        Assert.Equal("desktop", screens.VisibleDevice("shared"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => env.Candidate.ConfirmVisibleAsync(env.Session, request.Id, "laptop", screens));
    }

    [Fact]
    public async Task ObservationCannotOverrideRevokedGrantOrUnresolvedTransportClose()
    {
        await using var env = await TestEnvironment.CreateAsync();
        var (screens, request) = PrepareState(env);
        await env.Candidate.EnqueueAsync(env.Session, "laptop", "mac-screen", request);
        Assert.Equal(request, await env.Candidate.DeliverAsync(env.Session, env.Epoch, env.Source));
        Assert.False(await env.Candidate.CloseTransportAsync(env.Session));
        await Assert.ThrowsAsync<InvalidOperationException>(() => env.Candidate.ConfirmVisibleAsync(env.Session, request.Id, "laptop", screens));
        await using var another = await TestEnvironment.CreateAsync();
        var (otherScreens, otherRequest) = PrepareState(another);
        await another.Candidate.EnqueueAsync(another.Session, "laptop", "mac-screen", otherRequest);
        Assert.Equal(otherRequest, await another.Candidate.DeliverAsync(another.Session, another.Epoch, another.Source));
        await another.Candidate.CompleteAsync(another.Session, otherRequest.Id, "failed", another.Source);
        otherScreens.Complete(otherRequest.Id, "failed");
        await another.Vault.RevokeAsync("laptop");
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => another.Candidate.ConfirmVisibleAsync(another.Session, otherRequest.Id, "laptop", otherScreens));
        Assert.Null(otherScreens.VisibleDevice("shared"));
    }

    [Fact]
    public async Task ConcurrentObservationsConsumeOneConfirmationOnly()
    {
        await using var env = await TestEnvironment.CreateAsync();
        var (screens, request) = PrepareState(env);
        await env.Candidate.EnqueueAsync(env.Session, "laptop", "mac-screen", request);
        Assert.Equal(request, await env.Candidate.DeliverAsync(env.Session, env.Epoch, env.Source));
        await env.Candidate.CompleteAsync(env.Session, request.Id, "acceptedUnverified", env.Source);
        screens.Complete(request.Id, "acceptedUnverified");
        async Task<string> Observe(string visible)
        {
            try { return await env.Candidate.ConfirmVisibleAsync(env.Session, request.Id, visible, screens); }
            catch (InvalidOperationException) { return "stale"; }
        }
        var results = await Task.WhenAll(Task.Run(() => Observe("mac")), Task.Run(() => Observe("laptop")));
        Assert.Single(results, value => value == "stale");
        Assert.Single(results, value => value is "mac" or "laptop");
        Assert.Contains(screens.VisibleDevice("shared"), results);
    }

    [Fact]
    public async Task DifferentScreenTopologyCannotResolveCandidate()
    {
        await using var env = await TestEnvironment.CreateAsync();
        var screen = env.Configuration.Screens.Single();
        var modified = screen with { Attachments = screen.Attachments.Select(item =>
            item.DeviceName == "laptop" ? item with { LocalMonitorId = "different-screen" } : item).ToArray() };
        var topology = MultiScreenTopology.Create(env.Configuration.HostName,
            env.Configuration.Peers.Select(peer => peer.DeviceName), [modified]);
        var screens = new MultiScreenDisplayState(topology);
        screens.ConfirmVisible("shared", "mac");
        var command = screens.Begin("shared", "laptop", "laptop", 7)!;
        var request = env.Request with { Id = command.Id };
        await env.Candidate.EnqueueAsync(env.Session, "laptop", "mac-screen", request);
        Assert.Equal(request, await env.Candidate.DeliverAsync(env.Session, env.Epoch, env.Source));
        await env.Candidate.CompleteAsync(env.Session, request.Id, "acceptedUnverified", env.Source);
        screens.Complete(request.Id, "acceptedUnverified");
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => env.Candidate.ConfirmVisibleAsync(env.Session, request.Id, "laptop", screens));
        Assert.Null(screens.VisibleDevice("shared"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => env.Candidate.EnqueueAsync(env.Session, "laptop", "mac-screen", request with { Id = Guid.NewGuid() }));
    }

    [Fact]
    public async Task ObservationAfterClosedTransportCanRetireButCannotReopenSession()
    {
        await using var env = await TestEnvironment.CreateAsync();
        var (screens, request) = PrepareState(env);
        await env.Candidate.EnqueueAsync(env.Session, "laptop", "mac-screen", request);
        Assert.Equal(request, await env.Candidate.DeliverAsync(env.Session, env.Epoch, env.Source));
        await env.Candidate.CompleteAsync(env.Session, request.Id, "acceptedUnverified", env.Source);
        screens.Complete(request.Id, "acceptedUnverified");
        Assert.False(await env.Candidate.CloseTransportAsync(env.Session));
        Assert.Equal("laptop", await env.Candidate.ConfirmVisibleAsync(env.Session, request.Id, "laptop", screens));
        await Assert.ThrowsAsync<InvalidOperationException>(() => env.Candidate.EnqueueAsync(env.Session, "laptop", "mac-screen", request with { Id = Guid.NewGuid() }));
        Assert.True(await env.Candidate.TryRetireAsync(env.Session));
    }

    private static (MultiScreenDisplayState Screens, MultiPeerDisplayRequest Request) PrepareState(TestEnvironment env)
    {
        var topology = MultiScreenTopology.Create(env.Configuration.HostName,
            env.Configuration.Peers.Select(peer => peer.DeviceName), env.Configuration.Screens);
        var screens = new MultiScreenDisplayState(topology);
        screens.ConfirmVisible("shared", "mac");
        var command = screens.Begin("shared", "laptop", "laptop", 7)!;
        return (screens, env.Request with { Id = command.Id });
    }

    [Fact]
    public async Task LostAckResponseCanBeCheckedWithoutResendingOrUnblockingScreen()
    {
        await using var env = await TestEnvironment.CreateAsync();
        var pending = await env.Candidate.EnqueueAsync(env.Session, "laptop", "mac-screen", env.Request);
        Assert.Equal("notDelivered", await Inspect(env, env.Session, env.Request.Id, env.Source));
        Assert.Equal(env.Request, await env.Candidate.DeliverAsync(env.Session, env.Epoch, env.Source));
        Assert.Equal("deliveredUnknown", await Inspect(env, env.Session, env.Request.Id, env.Source));
        Assert.Null(await env.Candidate.DeliverAsync(env.Session, env.Epoch, env.Source));
        // The ACK reached the candidate; simulate loss of only the response, not a hardware write.
        await env.Candidate.CompleteAsync(env.Session, env.Request.Id, "acceptedUnverified", env.Source);
        Assert.Equal("acknowledged", await Inspect(env, env.Session, env.Request.Id, env.Source));
        await env.Candidate.CompleteAsync(env.Session, env.Request.Id, "acceptedUnverified", env.Source);
        Assert.Equal("acknowledged", await Inspect(env, env.Session, env.Request.Id, env.Source));
        Assert.Equal("acceptedUnverified", (await pending.Completion).Status);
        Assert.False(await env.Candidate.TryRetireAsync(env.Session));
        await Assert.ThrowsAsync<InvalidOperationException>(() => env.Candidate.EnqueueAsync(env.Session, "laptop", "mac-screen", env.Request with { Id = Guid.NewGuid() }));
    }

    [Fact]
    public async Task QueryRejectsWrongIdentitySessionAndGrantChange()
    {
        await using var env = await TestEnvironment.CreateAsync();
        await env.Candidate.EnqueueAsync(env.Session, "laptop", "mac-screen", env.Request);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Inspect(env, Guid.NewGuid(), env.Request.Id, env.Source));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Inspect(env, env.Session, env.Request.Id, new byte[32]));
        await env.Vault.RevokeAsync("laptop");
        await env.Vault.AddConfirmedAsync("laptop", new string('3', 64));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Inspect(env, env.Session, env.Request.Id, env.Source));
    }

    [Fact]
    public async Task ClosedTransportAndUnknownCommandDoNotManufactureEvidence()
    {
        await using var env = await TestEnvironment.CreateAsync();
        await env.Candidate.EnqueueAsync(env.Session, "laptop", "mac-screen", env.Request);
        Assert.Equal("unknown", await Inspect(env, env.Session, Guid.NewGuid(), env.Source));
        Assert.Equal(env.Request, await env.Candidate.DeliverAsync(env.Session, env.Epoch, env.Source));
        Assert.False(await env.Candidate.CloseTransportAsync(env.Session));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Inspect(env, env.Session, env.Request.Id, env.Source));
    }

    [Fact]
    public async Task RecreatedCandidateCannotClaimPriorReceiptEvidence()
    {
        await using var env = await TestEnvironment.CreateAsync();
        await env.Candidate.EnqueueAsync(env.Session, "laptop", "mac-screen", env.Request);
        Assert.Equal(env.Request, await env.Candidate.DeliverAsync(env.Session, env.Epoch, env.Source));
        var recreated = GrantBoundDisplayCandidate.Create(env.Vault, env.Configuration, "shared", "mac", env.Epoch);
        Assert.NotEqual(env.Session, recreated.SessionId);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => InspectCandidate(recreated, env.Session, env.Request.Id, env.Source));
        Assert.Equal("unknown", await InspectCandidate(recreated, recreated.SessionId, env.Request.Id, env.Source));
        Assert.True(await recreated.TryRetireAsync(recreated.SessionId));
        // A new object does not inherit a persistent lock or prove the prior write stopped.
    }

    [Fact]
    public async Task OwnedFixtureCleanupRemovesOnlyItsSyntheticDirectory()
    {
        var env = await TestEnvironment.CreateAsync();
        var root = env.OwnedRoot;
        await env.DisposeAsync();
        Assert.False(Directory.Exists(root));
    }

    [Fact]
    public async Task UnexpectedFileCausesCleanupToRetainDirectory()
    {
        var env = await TestEnvironment.CreateAsync();
        var extra = Path.Combine(env.OwnedRoot, "unexpected-synthetic.txt");
        try
        {
            await File.WriteAllTextAsync(extra, "synthetic");
            await Assert.ThrowsAsync<IOException>(async () => await env.DisposeAsync());
            Assert.True(File.Exists(extra));
            Assert.True(File.Exists(Path.Combine(env.OwnedRoot, "multi-device-trust.bin")));
        }
        finally
        {
            File.Delete(extra); // This test created this exact synthetic file.
            await env.DisposeAsync();
        }
    }

    private static Task<string> Inspect(TestEnvironment env, Guid session, Guid id, byte[] token)
        => InspectCandidate(env.Candidate, session, id, token);

    private static Task<string> InspectCandidate(GrantBoundDisplayCandidate candidate, Guid session, Guid id, byte[] token)
        => candidate.InspectReceiptAsync(session, id, token);

    private sealed class TestEnvironment : IAsyncDisposable
    {
        public required MultiDeviceCredentialVault Vault { get; init; }
        public required GrantBoundDisplayCandidate Candidate { get; init; }
        public required byte[] Source { get; init; }
        public required Guid Epoch { get; init; }
        public required MultiScreenConfiguration Configuration { get; init; }
        public required MultiPeerDisplayRequest Request { get; init; }
        public required string OwnedRoot { get; init; }
        public required string OwnerId { get; init; }
        public Guid Session => Candidate.SessionId;
        public static async Task<TestEnvironment> CreateAsync()
        {
            const string work = "D:\\Projects\\nian-link\\tests\\.work";
            RejectLinks(work);
            var owner = Guid.NewGuid().ToString("N");
            var root = Path.Combine(work, "receipt-evidence-" + owner);
            if (!CreateDirectory(root, IntPtr.Zero)) throw new IOException("Could not create an exclusive test directory.");
            var marker = Path.Combine(root, ".receipt-test-owner");
            var marked = false;
            MultiDeviceCredentialVault? vault = null;
            byte[]? source = null;
            byte[]? target = null;
            try
            {
                RejectLinks(root);
                await using (var markerStream = new FileStream(marker, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                await using (var writer = new StreamWriter(markerStream)) await writer.WriteAsync(owner);
                marked = true;
                vault = await MultiDeviceCredentialVault.OpenAsync(root, new WindowsCredentialProtector());
                source = Convert.FromBase64String(await vault.AddConfirmedAsync("mac", new string('2',64)));
                target = Convert.FromBase64String(await vault.AddConfirmedAsync("laptop", new string('3',64)));
                var config = new MultiScreenConfiguration("desktop", [new("mac", Convert.ToHexString(SHA256.HashData(source))), new("laptop", Convert.ToHexString(SHA256.HashData(target)))],
                    [new("shared", false, [new("desktop", "desktop-screen", 15), new("mac", "mac-screen", 16), new("laptop", "laptop-screen", 17)]) { AutoSwitchEnabled = true }]);
                var epoch = Guid.NewGuid();
                return new() { Vault = vault, Source = source, Epoch = epoch, Configuration = config, OwnedRoot = root, OwnerId = owner,
                    Candidate = GrantBoundDisplayCandidate.Create(vault, config, "shared", "mac", epoch),
                    Request = new(Guid.NewGuid(), epoch, "shared", 16, 17, 7, DateTimeOffset.UtcNow.AddSeconds(10)) };
            }
            catch
            {
                if (source is not null) CryptographicOperations.ZeroMemory(source);
                if (vault is not null) await vault.DisposeAsync();
                if (marked) RemoveOwnedTestDirectory(root, owner);
                else { RejectLinks(root); Directory.Delete(root, false); }
                throw;
            }
            finally { if (target is not null) CryptographicOperations.ZeroMemory(target); }
        }
        public async ValueTask DisposeAsync()
        {
            CryptographicOperations.ZeroMemory(Source);
            // The production candidate intentionally retains its private copy while
            // an operation is unresolved. This is a synthetic, no-worker fixture;
            // clear only that fixture copy after its test completes.
            var candidateToken = (byte[]?)typeof(GrantBoundDisplayCandidate)
                .GetField("token", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(Candidate)
                ?? throw new InvalidOperationException("Synthetic candidate token was unavailable for cleanup.");
            CryptographicOperations.ZeroMemory(candidateToken);
            await Vault.DisposeAsync();
            RemoveOwnedTestDirectory(OwnedRoot, OwnerId);
        }

        [DllImport("kernel32.dll", EntryPoint = "CreateDirectoryW", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CreateDirectory(string path, IntPtr securityAttributes);

        private static void RejectLinks(string path)
        {
            for (var current = Path.GetFullPath(path); current is not null; current = Path.GetDirectoryName(current))
            {
                try { if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) throw new IOException("Linked test path is not allowed."); }
                catch (FileNotFoundException) { } catch (DirectoryNotFoundException) { }
            }
        }

        private static void RemoveOwnedTestDirectory(string root, string owner)
        {
            const string work = "D:\\Projects\\nian-link\\tests\\.work";
            var full = Path.GetFullPath(root);
            if (!Guid.TryParseExact(owner, "N", out _) ||
                !string.Equals(Path.GetDirectoryName(full), Path.GetFullPath(work), StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(Path.GetFileName(full), "receipt-evidence-" + owner, StringComparison.Ordinal))
                throw new IOException("Test directory ownership is invalid.");
            RejectLinks(full);
            var marker = Path.Combine(full, ".receipt-test-owner");
            RejectLinks(marker);
            if (File.ReadAllText(marker) != owner) throw new IOException("Test directory owner does not match.");
            var allowed = new HashSet<string>(StringComparer.Ordinal) { ".receipt-test-owner", ".multi-device-trust.lock", "multi-device-trust.bin" };
            var files = Directory.GetFileSystemEntries(full);
            if (files.Any(path => !allowed.Contains(Path.GetFileName(path)))) throw new IOException("Unexpected test data was retained.");
            foreach (var path in files) { RejectLinks(path); if (Directory.Exists(path)) throw new IOException("Unexpected test directory was retained."); }
            foreach (var path in files.Where(path => !string.Equals(path, marker, StringComparison.OrdinalIgnoreCase))) File.Delete(path);
            File.Delete(marker);
            Directory.Delete(full, false);
        }
    }
}
