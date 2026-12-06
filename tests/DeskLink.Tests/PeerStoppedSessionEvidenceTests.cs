#if PEER_LOCAL_REVOCATION_RESEARCH
using DesktopToolbox.DeskLink;

namespace DeskLink.Tests;

public sealed class PeerStoppedSessionEvidenceTests
{
    [Fact]
    public async Task PeerLeaseIsNotIssuedIfOwnedProcessRemainsAlive()
    {
        using var folder = new TestFolder();
        var process = new Process { RefusesStop = true };
        var dependencies = new DeskflowSessionDependencies
        {
            HasConflictingCore = _ => false,
            StartProcessAsync = (_, _) => Task.FromResult<IDeskflowOwnedProcess>(process),
            ConnectCoreIpcAsync = (_, _) => Task.FromException<Stream>(new IOException("synthetic absent IPC"))
        };
        var profile = Path.Combine(folder.Path, "client", "keyboard");
        var invitation = new MultiPeerInvitation { Host = "127.0.0.1", Port = 32001, HostName = "Host", PeerName = "Peer",
            CertificateSha256 = new string('A', 64), Token = Convert.ToBase64String(new byte[32]) };
        var peer = new WindowsPeerLink(profile, Path.Combine(folder.Path, "engine.exe"), invitation, true, dependencies);
        try
        {
            await peer.StartAsync();
            await Assert.ThrowsAsync<InvalidOperationException>(() => peer.AcquireStoppedResearchLeaseAsync(profile));
            Assert.False(process.HasExited);
            await peer.GetStateAsync().WaitAsync(TimeSpan.FromSeconds(2));
        }
        finally { process.Exit(); await peer.DisposeAsync(); }
    }

    [Fact]
    public async Task PeerLeaseStopsOwnedProcessBindsProfileAndBlocksRestartUntilReleased()
    {
        using var folder = new TestFolder();
        var process = new Process();
        var processes = new Queue<Process>([process, new Process()]);
        var dependencies = new DeskflowSessionDependencies
        {
            HasConflictingCore = _ => false,
            StartProcessAsync = (_, _) => Task.FromResult<IDeskflowOwnedProcess>(processes.Dequeue()),
            ConnectCoreIpcAsync = (_, _) => Task.FromException<Stream>(new IOException("synthetic absent IPC"))
        };
        var profile = Path.Combine(folder.Path, "client", "keyboard");
        var invitation = new MultiPeerInvitation { Host = "127.0.0.1", Port = 32001, HostName = "Host", PeerName = "Peer",
            CertificateSha256 = new string('A', 64), Token = Convert.ToBase64String(new byte[32]) };
        await using var peer = new WindowsPeerLink(profile, Path.Combine(folder.Path, "engine.exe"), invitation, true, dependencies);
        await peer.StartAsync();
        Assert.Null(await peer.AcquireStoppedResearchLeaseAsync(Path.Combine(folder.Path, "other")));
        Assert.False(process.HasExited);
        var lease = await peer.AcquireStoppedResearchLeaseAsync(profile);
        Assert.NotNull(lease);
        Assert.True(process.HasExited);
        var waitingStart = peer.StartAsync();
        Assert.False(waitingStart.IsCompleted);
        await lease.DisposeAsync();
        await waitingStart;
    }

    [Fact]
    public async Task EvidenceRequiresExitedOwnedProcessAndIsInvalidatedByRestart()
    {
        using var folder = new TestFolder();
        var first = new Process(); var second = new Process();
        var processes = new Queue<Process>([first, second]);
        var dependencies = new DeskflowSessionDependencies
        {
            HasConflictingCore = _ => false,
            StartProcessAsync = (_, _) => Task.FromResult<IDeskflowOwnedProcess>(processes.Dequeue()),
            ConnectCoreIpcAsync = (_, _) => Task.FromException<Stream>(new IOException("synthetic absent IPC"))
        };
        await using var session = new DeskflowSession(ProfileTests.Options(folder.Path) with { UseNativeControl = false }, dependencies);
        await session.StartAsync();
        var evidence = await session.StopWithExitEvidenceForResearchAsync();
        Assert.True(first.HasExited);
        Assert.True(await session.IsCurrentStoppedEvidenceForResearchAsync(evidence));
        Assert.False(await session.IsCurrentStoppedEvidenceForResearchAsync(DeskflowSession.StoppedSessionEvidence.FromStopped(session, 0, new object())));
        await using (var other = new DeskflowSession(ProfileTests.Options(Path.Combine(folder.Path, "other")) with { UseNativeControl = false }, dependencies))
            Assert.False(await other.IsCurrentStoppedEvidenceForResearchAsync(evidence));
        await session.StartAsync();
        Assert.False(await session.IsCurrentStoppedEvidenceForResearchAsync(evidence));
        await session.StopAsync();
    }

    [Fact]
    public async Task ProcessThatDoesNotExitCannotIssueEvidence()
    {
        using var folder = new TestFolder();
        var process = new Process { RefusesStop = true };
        var dependencies = new DeskflowSessionDependencies
        {
            HasConflictingCore = _ => false,
            StartProcessAsync = (_, _) => Task.FromResult<IDeskflowOwnedProcess>(process),
            ConnectCoreIpcAsync = (_, _) => Task.FromException<Stream>(new IOException("synthetic absent IPC"))
        };
        var session = new DeskflowSession(ProfileTests.Options(folder.Path) with { UseNativeControl = false }, dependencies);
        try
        {
            await session.StartAsync();
            await Assert.ThrowsAsync<InvalidOperationException>(() => session.StopWithExitEvidenceForResearchAsync());
            Assert.False(process.HasExited);
        }
        finally { process.Exit(); await session.DisposeAsync(); }
    }

    private sealed class Process : IDeskflowOwnedProcess
    {
        private readonly TaskCompletionSource<int> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool RefusesStop { get; init; }
        public int Id => 5678;
        public bool HasExited => completion.Task.IsCompleted;
        public Task<int> Completion => completion.Task;
        public void Exit() => completion.TrySetResult(0);
        public Task StopAsync(CancellationToken ct = default) { if (!RefusesStop) Exit(); return Task.CompletedTask; }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
#endif
