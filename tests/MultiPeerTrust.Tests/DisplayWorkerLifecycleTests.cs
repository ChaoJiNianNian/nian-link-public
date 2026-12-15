using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using DesktopToolbox.DeskLink;
using DesktopToolbox.DeskLink.Collaboration;
using DesktopToolbox.DeskLink.Coordination;
using NianLink.Windows;
using NianLink.TestSupport;

namespace MultiPeerTrust.Tests;

// Synthetic identities, loopback TLS, and simulated hardware only.
public sealed class DisplayWorkerLifecycleTests
{
    [Fact]
    public async Task UnconfirmedChildExitNeverAcknowledgesOrReplaysRemoteDisplayCommand()
    {
        await using var env = await Environment.CreateAsync();
        var device = new UnconfirmedChildDevice();
        await using var client = env.OpenClient();
        var session = new CandidateDisplayWorkerSession(client, new MultiPeerDisplayExecutor(env.Guard, device), () => true, TimeSpan.FromMilliseconds(20));
        var pending = await env.EnqueueAsync();
        session.Start();
        await device.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(await session.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.False(pending.Completion.IsCompleted);
        Assert.Equal("deliveredUnknown", await client.InspectDisplayReceiptAsync(env.RequestId));
        Assert.False(await env.Candidate.TryRetireAsync(env.Candidate.SessionId));
        device.ChildExited = true;
        Assert.False(await session.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.False(pending.Completion.IsCompleted);
        Assert.Equal(1, device.Writes);
    }

    private sealed class UnconfirmedChildDevice : IMultiPeerDisplayDevice, IDisplayOperationLifetime
    {
        public bool ChildExited { get; set; }
        public bool HasUnresolvedOperation => Writes != 0 && !ChildExited;
        public int Writes { get; private set; }
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<DisplayInputObservation> ReadAsync(string monitor, CancellationToken ct) => Task.FromResult(new DisplayInputObservation(16, true));
        public Task<DisplaySwitchOutcome> WriteAsync(string monitor, uint input, CancellationToken ct)
        { Writes++; Entered.TrySetResult(); throw new IOException("模拟 helper 退出尚未确认"); }
    }

    [Fact]
    public async Task SessionExecutesOneAuthorizedRequestAndStopsWithoutRepeatingIt()
    {
        await using var env = await Environment.CreateAsync();
        var device = new Device();
        await using var client = env.OpenClient();
        var session = new CandidateDisplayWorkerSession(client, new MultiPeerDisplayExecutor(env.Guard, device), () => true, TimeSpan.FromMilliseconds(20));
        var pending = await env.EnqueueAsync();
        session.Start();
        Assert.Equal("acceptedUnverified", (await pending.Completion.WaitAsync(TimeSpan.FromSeconds(5))).Status);
        Assert.True(await session.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(1, device.Writes);
    }

    [Fact]
    public async Task StopWaitsForAnAlreadyStartedWriteAndNeverStartsAnother()
    {
        await using var env = await Environment.CreateAsync();
        var device = new Device { PauseWrite = true };
        await using var client = env.OpenClient();
        var session = new CandidateDisplayWorkerSession(client, new MultiPeerDisplayExecutor(env.Guard, device), () => true, TimeSpan.FromMilliseconds(20));
        var pending = await env.EnqueueAsync();
        session.Start();
        await device.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        using var stopTimeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => session.StopAsync(stopTimeout.Token));
        Assert.False(pending.Completion.IsCompleted);
        device.Release.TrySetResult();
        Assert.Equal("acceptedUnverified", (await pending.Completion.WaitAsync(TimeSpan.FromSeconds(5))).Status);
        Assert.True(await session.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(1, device.Writes);
    }

    [Fact]
    public async Task StopDuringReadPreventsTheWriteAndDuplicateStartsAreRejected()
    {
        await using var env = await Environment.CreateAsync();
        var device = new Device { PauseRead = true };
        await using var client = env.OpenClient();
        var session = new CandidateDisplayWorkerSession(client, new MultiPeerDisplayExecutor(env.Guard, device), () => true, TimeSpan.FromMilliseconds(20));
        var pending = await env.EnqueueAsync();
        session.Start();
        Assert.Throws<InvalidOperationException>(() => session.Start());
        await device.ReadEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var stop = session.StopAsync(CancellationToken.None);
        Assert.False(stop.IsCompleted);
        device.ReadRelease.TrySetResult();
        Assert.Equal("failed", (await pending.Completion.WaitAsync(TimeSpan.FromSeconds(5))).Status);
        Assert.True(await stop.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(0, device.Writes);
        Assert.Throws<InvalidOperationException>(() => session.Start());
    }

    [Fact]
    public async Task LostAcknowledgementRetriesOnlyReceiptWithoutRepeatingDeviceWrite()
    {
        await using var env = await Environment.CreateAsync();
        var device = new Device();
        var lost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var count = 0;
        env.Server.DisplayCandidateAfterCompletionForTest = () =>
        {
            if (Interlocked.Increment(ref count) == 1) { lost.TrySetResult(); throw new IOException("simulated lost response"); }
            return Task.CompletedTask;
        };
        await using var client = env.OpenClient();
        var session = new CandidateDisplayWorkerSession(client, new MultiPeerDisplayExecutor(env.Guard, device), () => true, TimeSpan.FromMilliseconds(20));
        var pending = await env.EnqueueAsync();
        session.Start();
        await lost.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("acceptedUnverified", (await pending.Completion.WaitAsync(TimeSpan.FromSeconds(5))).Status);
        Assert.True(await session.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.True(count >= 2);
        Assert.Equal(1, device.Writes);
    }

    [Fact]
    public async Task UnreachableAcknowledgementMakesStopUnconfirmedUntilReceiptCanBeRetried()
    {
        await using var env = await Environment.CreateAsync();
        var device = new Device();
        var lost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        env.Server.DisplayCandidateAfterCompletionForTest = () => { lost.TrySetResult(); throw new IOException("simulated connection loss"); };
        await using var client = env.OpenClient();
        var session = new CandidateDisplayWorkerSession(client, new MultiPeerDisplayExecutor(env.Guard, device), () => true, TimeSpan.FromMilliseconds(20));
        var pending = await env.EnqueueAsync();
        session.Start();
        await lost.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("acceptedUnverified", (await pending.Completion.WaitAsync(TimeSpan.FromSeconds(5))).Status);
        Assert.False(await session.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(1, device.Writes);
        env.Server.DisplayCandidateAfterCompletionForTest = null;
        Assert.True(await session.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(1, device.Writes);
    }

    [Fact]
    public async Task RevokedGrantDuringWriteKeepsStopUnconfirmedAndDoesNotReplay()
    {
        await using var env = await Environment.CreateAsync();
        var device = new Device { PauseWrite = true };
        await using var client = env.OpenClient();
        var session = new CandidateDisplayWorkerSession(client, new MultiPeerDisplayExecutor(env.Guard, device), () => true, TimeSpan.FromMilliseconds(20));
        var pending = await env.EnqueueAsync();
        session.Start();
        await device.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await env.RevokePeerAsync();
        var stop = session.StopAsync(CancellationToken.None);
        device.Release.TrySetResult();
        Assert.False(await stop.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.False(pending.Completion.IsCompleted);
        Assert.Equal(1, device.Writes);
    }

    [Fact]
    public async Task RevocationDuringReadIsObservedBeforeWrite()
    {
        await using var env = await Environment.CreateAsync();
        var device = new Device { PauseRead = true };
        await using var client = env.OpenClient();
        var session = new CandidateDisplayWorkerSession(client, new MultiPeerDisplayExecutor(env.Guard, device), () => true, TimeSpan.FromMilliseconds(20));
        var pending = await env.EnqueueAsync();
        session.Start();
        await device.ReadEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await env.RevokePeerAsync();
        device.ReadRelease.TrySetResult();
        // The revoked peer cannot acknowledge to the host. Give the worker
        // a chance to perform its final authorization before stopping it.
        await Task.WhenAny(device.Entered.Task, Task.Delay(800));
        Assert.False(await session.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(0, device.Writes);
        Assert.False(pending.Completion.IsCompleted);
    }

    [Fact]
    public async Task ExpiredDuringFinalAuthorizationCannotWrite()
    {
        var now = DateTimeOffset.UtcNow;
        var expiry = now.AddSeconds(5);
        var guard = new MultiPeerDisplayCommandGuard("shared", [15u, 16u], () => now);
        var device = new Device();
        var executor = new MultiPeerDisplayExecutor(guard, device);
        var request = new MultiPeerDisplayRequest(Guid.NewGuid(), guard.Epoch, "shared", 16, 15, 1, expiry);
        var checks = 0;
        var result = await executor.ExecuteAuthorizedAsync(request, _ =>
        {
            if (++checks == 3) now = expiry;
            return Task.FromResult(true);
        });
        Assert.Equal(3, checks);
        Assert.Equal("failed", result.Status);
        Assert.Equal(0, device.Writes);
    }

    [Fact]
    public async Task StopDuringRemoteAuthorizationPreventsReadAndWrite()
    {
        await using var env = await Environment.CreateAsync();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        env.Server.DisplayCandidateBeforeDispatchForTest = async action =>
        {
            if (action == "display-receipt") { entered.TrySetResult(); await release.Task; }
        };
        var device = new Device();
        await using var client = env.OpenClient();
        var session = new CandidateDisplayWorkerSession(client, new MultiPeerDisplayExecutor(env.Guard, device), () => true, TimeSpan.FromMilliseconds(20));
        var pending = await env.EnqueueAsync();
        session.Start();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var stop = session.StopAsync(CancellationToken.None);
        release.TrySetResult();
        Assert.Equal("failed", (await pending.Completion.WaitAsync(TimeSpan.FromSeconds(5))).Status);
        Assert.True(await stop.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.False(device.ReadEntered.Task.IsCompleted);
        Assert.Equal(0, device.Writes);
    }

    [Fact]
    public async Task AReceiptCompletedDuringReadCannotAuthorizeAWrite()
    {
        await using var env = await Environment.CreateAsync();
        var device = new Device { PauseRead = true };
        var acknowledged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        env.Server.DisplayCandidateAfterCompletionForTest = () => { acknowledged.TrySetResult(); return Task.CompletedTask; };
        await using var client = env.OpenClient();
        var session = new CandidateDisplayWorkerSession(client, new MultiPeerDisplayExecutor(env.Guard, device), () => true, TimeSpan.FromMilliseconds(20));
        var pending = await env.EnqueueAsync();
        session.Start();
        await device.ReadEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await env.CompleteFailedAsync();
        device.ReadRelease.TrySetResult();
        Assert.Equal("failed", (await pending.Completion.WaitAsync(TimeSpan.FromSeconds(5))).Status);
        // Wait until the worker has processed and retried its idempotent receipt.
        await acknowledged.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await session.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, device.Writes);
    }

    [Fact]
    public async Task LostStatusAfterDeliveryCannotBeTreatedAsSafeShutdown()
    {
        await using var env = await Environment.CreateAsync();
        var failed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        env.Server.DisplayCandidateAfterDeliveryForTest = () =>
        { failed.TrySetResult(); throw new IOException("simulated lost status"); };
        var device = new Device();
        await using var client = env.OpenClient();
        var session = new CandidateDisplayWorkerSession(client, new MultiPeerDisplayExecutor(env.Guard, device), () => true, TimeSpan.FromMilliseconds(20));
        await env.EnqueueAsync();
        session.Start();
        await failed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(await session.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(0, device.Writes);
        Assert.Equal("deliveredUnknown", await client.InspectDisplayReceiptAsync(env.RequestId));
        Assert.False(await env.Candidate.TryRetireAsync(env.Candidate.SessionId));
    }

    [Fact]
    public async Task NoStatusResponseAfterDeliveryStopsPromptlyAndRemainsUnknown()
    {
        await using var env = await Environment.CreateAsync();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        env.Server.DisplayCandidateAfterDeliveryForTest = async () => { entered.TrySetResult(); await release.Task; };
        var device = new Device();
        await using var client = env.OpenClient();
        var session = new CandidateDisplayWorkerSession(client, new MultiPeerDisplayExecutor(env.Guard, device), () => true, TimeSpan.FromMilliseconds(20));
        await env.EnqueueAsync();
        session.Start();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var stop = session.StopAsync(CancellationToken.None);
        try
        {
            Assert.False(await stop.WaitAsync(TimeSpan.FromSeconds(3.5)));
            Assert.Equal(0, device.Writes);
            Assert.Equal("deliveredUnknown", await client.InspectDisplayReceiptAsync(env.RequestId));
            Assert.False(await env.Candidate.TryRetireAsync(env.Candidate.SessionId));
        }
        finally { release.TrySetResult(); await stop.WaitAsync(TimeSpan.FromSeconds(5)); }
    }

    [Fact]
    public async Task NoAcknowledgementResponseStopsPromptlyThenRetriesOnlyReceipt()
    {
        await using var env = await Environment.CreateAsync();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        env.Server.DisplayCandidateAfterCompletionForTest = async () => { entered.TrySetResult(); await release.Task; };
        var device = new Device();
        await using var client = env.OpenClient();
        var session = new CandidateDisplayWorkerSession(client, new MultiPeerDisplayExecutor(env.Guard, device), () => true, TimeSpan.FromMilliseconds(20));
        var pending = await env.EnqueueAsync();
        session.Start();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var stop = session.StopAsync(CancellationToken.None);
        try
        {
            Assert.False(await stop.WaitAsync(TimeSpan.FromSeconds(5.5)));
            Assert.Equal("acceptedUnverified", (await pending.Completion.WaitAsync(TimeSpan.FromSeconds(1))).Status);
            Assert.Equal(1, device.Writes);
        }
        finally { release.TrySetResult(); await stop.WaitAsync(TimeSpan.FromSeconds(5)); }
        env.Server.DisplayCandidateAfterCompletionForTest = null;
        Assert.True(await session.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(1, device.Writes);
    }

    private sealed class Device : IMultiPeerDisplayDevice
    {
        public int Writes;
        public bool PauseWrite;
        public bool PauseRead;
        public TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReadEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReadRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<DisplayInputObservation> ReadAsync(string monitor, CancellationToken ct)
        { ReadEntered.TrySetResult(); if (PauseRead) await ReadRelease.Task; return new(16, true); }
        public async Task<DisplaySwitchOutcome> WriteAsync(string monitor, uint input, CancellationToken ct)
        { Interlocked.Increment(ref Writes); Entered.TrySetResult(); if (PauseWrite) await Release.Task; return new("acceptedUnverified"); }
    }

    private sealed class Environment : IAsyncDisposable
    {
        private readonly string path, token, fingerprint;
        private readonly MultiPeerRuntime identity;
        private readonly MultiDeviceCredentialVault vault;
        public CollaborationServer Server { get; }
        public GrantBoundDisplayCandidate Candidate { get; }
        public MultiPeerDisplayCommandGuard Guard { get; }
        public Guid RequestId { get; private set; }

        private Environment(string path, string token, string fingerprint, MultiPeerRuntime identity, MultiDeviceCredentialVault vault,
            CollaborationServer server, GrantBoundDisplayCandidate candidate, MultiPeerDisplayCommandGuard guard)
        { this.path = path; this.token = token; this.fingerprint = fingerprint; this.identity = identity; this.vault = vault; Server = server; Candidate = candidate; Guard = guard; }

        public static async Task<Environment> CreateAsync()
        {
            var work = TestWorkRoot.Directory;
            Directory.CreateDirectory(work);
            for (var current = work; current is not null; current = Path.GetDirectoryName(current))
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) throw new IOException("Linked test path is not allowed.");
            var name = "worker-lifecycle-" + Guid.NewGuid().ToString("N");
            var path = Path.Combine(work, name);
            if (!CreateDirectory(path, IntPtr.Zero)) throw new IOException("Could not create an exclusive test directory.");
            using (var marker = new FileStream(Path.Combine(path, ".owner"), FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(marker)) await writer.WriteAsync(name);
            var vault = await MultiDeviceCredentialVault.OpenAsync(Path.Combine(path, "vault"), new WindowsCredentialProtector());
            var token = await vault.AddConfirmedAsync("peer", new string('2', 64));
            var bytes = Convert.FromBase64String(token);
            var config = new MultiScreenConfiguration("host", [new("peer", Convert.ToHexString(SHA256.HashData(bytes)))],
                [new("shared", false, [new("host", "host-screen", 15), new("peer", "peer-screen", 16)]) { AutoSwitchEnabled = true }]);
            CryptographicOperations.ZeroMemory(bytes);
            var guard = new MultiPeerDisplayCommandGuard("shared", [15u, 16u]);
            var candidate = GrantBoundDisplayCandidate.Create(vault, config, "shared", "peer", guard.Epoch);
            var identityRoot = Path.Combine(path, "identity");
            var identity = new MultiPeerRuntime(vault, identityRoot, "host", System.Net.IPAddress.Loopback, 0, 0, _ => throw new InvalidOperationException());
            var fingerprint = await identity.PrepareControlIdentityAsync(default);
            var server = MultiPeerCollaborationEndpoint.CreateForDisplayCandidate(vault, "peer", Path.Combine(path, "data"), Path.Combine(identityRoot, "control", "multi-control.pem"), candidate);
            await server.StartAsync();
            return new(path, token, fingerprint, identity, vault, server, candidate, guard);
        }

        public CollaborationClient OpenClient() => MultiPeerCollaborationClient.Open(new MultiPeerInvitation
        { Host = "127.0.0.1", Port = 24801, DataPort = Server.Port, HostName = "host", PeerName = "peer", CertificateSha256 = fingerprint, Token = token }, true);

        public Task<GrantBoundDisplayCandidate.Pending> EnqueueAsync()
        {
            RequestId = Guid.NewGuid();
            return Candidate.EnqueueAsync(Candidate.SessionId, "host", "peer-screen",
                new(RequestId, Guard.Epoch, "shared", 16, 15, 1, DateTimeOffset.UtcNow.AddSeconds(8)));
        }

        public Task RevokePeerAsync() => vault.RevokeAsync("peer");

        public async Task CompleteFailedAsync()
        {
            var bytes = Convert.FromBase64String(token);
            try { await Candidate.CompleteAsync(Candidate.SessionId, RequestId, "failed", bytes); }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }

        [DllImport("kernel32.dll", EntryPoint = "CreateDirectoryW", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CreateDirectory(string path, IntPtr securityAttributes);

        public async ValueTask DisposeAsync()
        {
            try { await Server.DisposeAsync(); } catch (InvalidOperationException) { }
            await identity.DisposeAsync(); await vault.DisposeAsync();
            var root = Path.GetFullPath(TestWorkRoot.Directory);
            var full = Path.GetFullPath(path); var name = Path.GetFileName(full);
            if (!string.Equals(Path.GetDirectoryName(full), root, StringComparison.OrdinalIgnoreCase) ||
                !name.StartsWith("worker-lifecycle-", StringComparison.Ordinal) || !Guid.TryParseExact(name[17..], "N", out _))
                throw new IOException("Test directory ownership mismatch.");
            for (var current = full; current is not null; current = Path.GetDirectoryName(current))
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) throw new IOException("Linked test path is not allowed.");
            var markerPath = Path.Combine(full, ".owner");
            if ((File.GetAttributes(markerPath) & FileAttributes.ReparsePoint) != 0 || File.ReadAllText(markerPath) != name)
                throw new IOException("Test directory ownership mismatch.");
            var directories = new Stack<string>(); directories.Push(full);
            while (directories.TryPop(out var directory))
                foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
                {
                    var attributes = File.GetAttributes(entry);
                    if ((attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("Linked test data retained.");
                    if ((attributes & FileAttributes.Directory) != 0) directories.Push(entry);
                }
            Directory.Delete(full, recursive: true);
        }
    }
}
