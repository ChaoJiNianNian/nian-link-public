#if NIAN_EDGE_RESEARCH
using System.Reflection;
using System.Text.Json;
using DesktopToolbox.DeskLink;
using NianLink.TestSupport;

namespace DeskLink.Tests;

public sealed class EdgeCapabilitySessionResearchTests
{
    [Fact]
    public async Task CurrentOwnedConnectionCanReadDisabledCapability()
    {
        await using var fixture = await Fixture.StartAsync();
        var pending = fixture.Session.GetEdgeCapabilitiesForResearchAsync();
        var id = await fixture.ReadCapabilityRequestAsync();
        await fixture.ReplyAsync(id);
        var result = await pending.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.True(result.Supported);
        Assert.True(result.Research);
        Assert.False(result.Available);
        Assert.False(result.Active);
    }

    [Fact]
    public async Task LegacyUnsupportedReplyDoesNotEnableOrDisconnectSession()
    {
        await using var fixture = await Fixture.StartAsync();
        var pending = fixture.Session.GetEdgeCapabilitiesForResearchAsync();
        var id = await fixture.ReadCapabilityRequestAsync();
        await fixture.ReplyLegacyUnsupportedAsync(id);
        var result = await pending.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.False(result.Supported);
        Assert.False(result.Available);
        Assert.True(fixture.Session.CurrentState.NativeControlAvailable);
    }

    [Fact]
    public async Task UnexpectedEnabledCapabilityDisconnectsWithoutGranting()
    {
        await using var fixture = await Fixture.StartAsync();
        var lost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Session.StateChanged += (_, state) => { if (!state.NativeControlAvailable) lost.TrySetResult(); };
        var pending = fixture.Session.GetEdgeCapabilitiesForResearchAsync();
        var id = await fixture.ReadCapabilityRequestAsync();
        await fixture.ReplyUnexpectedEnabledAsync(id);
        await Assert.ThrowsAsync<IOException>(() => pending);
        await lost.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.False(fixture.Session.CurrentState.NativeControlAvailable);
    }

    [Fact]
    public async Task OwnerExitBeforeReplyCannotReturnCapability()
    {
        await using var fixture = await Fixture.StartAsync();
        var pending = fixture.Session.GetEdgeCapabilitiesForResearchAsync();
        var id = await fixture.ReadCapabilityRequestAsync();
        fixture.Process.MarkExitedWithoutCompletion();
        await fixture.ReplyAsync(id);
        await Assert.ThrowsAsync<IOException>(() => pending);
    }

    [Fact]
    public async Task ReplacedConnectionCannotReturnOldCapability()
    {
        await using var fixture = await Fixture.StartAsync();
        var pending = fixture.Session.GetEdgeCapabilitiesForResearchAsync();
        var id = await fixture.ReadCapabilityRequestAsync();
        var (replacementStream, replacementServer) = ControlProtocolTests.Duplex();
        await using var replacementPeer = replacementServer;
        var replacement = new NativeControlClient(replacementStream);
        var field = typeof(DeskflowSession).GetField("native", BindingFlags.Instance | BindingFlags.NonPublic)!;
        SetUnderStateLock(fixture.Session, field, replacement);
        try
        {
            await fixture.ReplyAsync(id);
            await Assert.ThrowsAsync<IOException>(() => pending);
        }
        finally
        {
            SetUnderStateLock(fixture.Session, field, fixture.Native);
            await replacement.DisposeAsync();
        }
    }

    [Fact]
    public async Task ChangedCoreEpochCannotReturnOldCapability()
    {
        await using var fixture = await Fixture.StartAsync();
        var pending = fixture.Session.GetEdgeCapabilitiesForResearchAsync();
        var id = await fixture.ReadCapabilityRequestAsync();
        var field = typeof(DeskflowSession).GetField("coreEpoch", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var sync = typeof(DeskflowSession).GetField("stateLock", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(fixture.Session)!;
        lock (sync) field.SetValue(fixture.Session, (long)field.GetValue(fixture.Session)! + 1);
        await fixture.ReplyAsync(id);
        await Assert.ThrowsAsync<IOException>(() => pending);
    }

    [Fact]
    public async Task NewerFocusEvidenceCannotReturnOldCapability()
    {
        await using var fixture = await Fixture.StartAsync();
        var focusChanged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Session.StateChanged += (_, state) => { if (state.Revision == 5) focusChanged.TrySetResult(); };
        var pending = fixture.Session.GetEdgeCapabilitiesForResearchAsync();
        var id = await fixture.ReadCapabilityRequestAsync();
        await fixture.FocusChangedAsync("My-Mac", 5);
        await focusChanged.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await fixture.ReplyAsync(id);
        await Assert.ThrowsAsync<IOException>(() => pending);
    }

    [Fact]
    public async Task ReadEvidenceExpiresWhenFocusChangesAfterReply()
    {
        await using var fixture = await Fixture.StartAsync();
        var pending = fixture.Session.CaptureEdgeCapabilitiesForResearchAsync();
        var id = await fixture.ReadCapabilityRequestAsync();
        await fixture.ReplyAsync(id);
        var evidence = await pending.WaitAsync(TimeSpan.FromSeconds(3));
        var before = fixture.Session.CurrentState;
        Assert.True(evidence.IsCurrent("Win-PC", "My-Mac", before.Revision, before.SessionStateVersion));
        var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Session.StateChanged += (_, state) => { if (state.Revision == 5) changed.TrySetResult(); };
        await fixture.FocusChangedAsync("My-Mac", 5);
        await changed.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.False(evidence.IsCurrent("Win-PC", "My-Mac", before.Revision, before.SessionStateVersion));
    }

    [Fact]
    public async Task ReadEvidenceExpiresWhenProcessOwnerChangesAfterReply()
    {
        await using var fixture = await Fixture.StartAsync();
        var pending = fixture.Session.CaptureEdgeCapabilitiesForResearchAsync();
        var id = await fixture.ReadCapabilityRequestAsync();
        await fixture.ReplyAsync(id);
        var evidence = await pending.WaitAsync(TimeSpan.FromSeconds(3));
        var before = fixture.Session.CurrentState;
        Assert.True(evidence.IsCurrent("Win-PC", "My-Mac", before.Revision, before.SessionStateVersion));
        var field = typeof(DeskflowSession).GetField("process", BindingFlags.Instance | BindingFlags.NonPublic)!;
        SetUnderStateLock(fixture.Session, field, new FakeProcess());
        try { Assert.False(evidence.IsCurrent("Win-PC", "My-Mac", before.Revision, before.SessionStateVersion)); }
        finally { SetUnderStateLock(fixture.Session, field, fixture.Process); }
    }

    [Fact]
    public async Task ReadEvidenceExpiresWhenNativeChannelClosesAfterReply()
    {
        await using var fixture = await Fixture.StartAsync();
        var pending = fixture.Session.CaptureEdgeCapabilitiesForResearchAsync();
        var id = await fixture.ReadCapabilityRequestAsync();
        await fixture.ReplyAsync(id);
        var evidence = await pending.WaitAsync(TimeSpan.FromSeconds(3));
        var before = fixture.Session.CurrentState;
        Assert.True(evidence.IsCurrent("Win-PC", "My-Mac", before.Revision, before.SessionStateVersion));
        var lost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Session.StateChanged += (_, state) => { if (!state.NativeControlAvailable) lost.TrySetResult(); };
        await fixture.CloseNativePeerAsync();
        await lost.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.False(evidence.IsCurrent("Win-PC", "My-Mac", before.Revision, before.SessionStateVersion));
    }

    [Fact]
    public async Task ReplacedOwnedProcessCannotReturnOldCapability()
    {
        await using var fixture = await Fixture.StartAsync();
        var pending = fixture.Session.GetEdgeCapabilitiesForResearchAsync();
        var id = await fixture.ReadCapabilityRequestAsync();
        var field = typeof(DeskflowSession).GetField("process", BindingFlags.Instance | BindingFlags.NonPublic)!;
        SetUnderStateLock(fixture.Session, field, new FakeProcess());
        try { await fixture.ReplyAsync(id); await Assert.ThrowsAsync<IOException>(() => pending); }
        finally { SetUnderStateLock(fixture.Session, field, fixture.Process); }
    }

    [Fact]
    public async Task ReplacedLifetimeCannotReturnOldCapability()
    {
        await using var fixture = await Fixture.StartAsync();
        var pending = fixture.Session.GetEdgeCapabilitiesForResearchAsync();
        var id = await fixture.ReadCapabilityRequestAsync();
        var field = typeof(DeskflowSession).GetField("running", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var old = (CancellationTokenSource)field.GetValue(fixture.Session)!;
        using var replacement = new CancellationTokenSource();
        SetUnderStateLock(fixture.Session, field, replacement);
        try { await fixture.ReplyAsync(id); await Assert.ThrowsAsync<IOException>(() => pending); }
        finally { SetUnderStateLock(fixture.Session, field, old); }
    }

    [Fact]
    public async Task CanceledLifetimeRejectsInFlightCapability()
    {
        await using var fixture = await Fixture.StartAsync();
        var pending = fixture.Session.GetEdgeCapabilitiesForResearchAsync();
        _ = await fixture.ReadCapabilityRequestAsync();
        var lifetime = (CancellationTokenSource)typeof(DeskflowSession)
            .GetField("running", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(fixture.Session)!;
        lifetime.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(TimeSpan.FromSeconds(3)));
    }

    [Fact]
    public async Task DisconnectedNativeChannelCannotReturnCapability()
    {
        await using var fixture = await Fixture.StartAsync();
        var pending = fixture.Session.GetEdgeCapabilitiesForResearchAsync();
        _ = await fixture.ReadCapabilityRequestAsync();
        await fixture.CloseNativePeerAsync();
        await Assert.ThrowsAnyAsync<IOException>(() => pending.WaitAsync(TimeSpan.FromSeconds(3)));
    }

    [Fact]
    public async Task TimedOutLateReplyCannotCompleteLaterQuery()
    {
        await using var fixture = await Fixture.StartAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));
        var old = fixture.Session.GetEdgeCapabilitiesForResearchAsync(timeout.Token);
        var oldId = await fixture.ReadCapabilityRequestAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => old);
        var current = fixture.Session.GetEdgeCapabilitiesForResearchAsync();
        var currentId = await fixture.ReadCapabilityRequestAsync();
        await fixture.ReplyAsync(oldId);
        await fixture.ReplyAsync(currentId);
        Assert.False((await current.WaitAsync(TimeSpan.FromSeconds(3))).Available);
    }

    [Fact]
    public async Task SilentEndpointHasBoundedInternalTimeout()
    {
        await using var fixture = await Fixture.StartAsync();
        var pending = fixture.Session.GetEdgeCapabilitiesForResearchAsync();
        _ = await fixture.ReadCapabilityRequestAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    private static void SetUnderStateLock(DeskflowSession session, FieldInfo field, object value)
    {
        var sync = typeof(DeskflowSession).GetField("stateLock", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(session)!;
        lock (sync) field.SetValue(session, value);
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly Stream originalPeer, nativePeer;
        private readonly CancellationTokenSource deadline = new(TimeSpan.FromSeconds(12));
        public DeskflowSession Session { get; }
        public FakeProcess Process { get; }
        public NativeControlClient Native { get; }
        private Fixture(DeskflowSession session, FakeProcess process, NativeControlClient native, Stream originalPeer, Stream nativePeer)
        { Session = session; Process = process; Native = native; this.originalPeer = originalPeer; this.nativePeer = nativePeer; }

        public static async Task<Fixture> StartAsync()
        {
            var folder = Path.Combine(TestWorkRoot.Directory, "edge-session-data-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            var (originalClient, originalPeer) = ControlProtocolTests.Duplex();
            var (nativeClient, nativePeer) = ControlProtocolTests.Duplex();
            var process = new FakeProcess();
            var native = new NativeControlClient(nativeClient);
            var deps = new DeskflowSessionDependencies
            {
                HasConflictingCore = _ => false,
                StartProcessAsync = (_, _) => Task.FromResult<IDeskflowOwnedProcess>(process),
                ConnectCoreIpcAsync = (_, _) => Task.FromResult(originalClient),
                ConnectNativeAsync = (_, _) => Task.FromResult(native)
            };
            var session = new DeskflowSession(ProfileTests.Options(folder) with { UseNativeControl = true }, deps);
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            session.StateChanged += (_, state) => { if (state.NativeControlAvailable) ready.TrySetResult(); };
            var fixture = new Fixture(session, process, native, originalPeer, nativePeer);
            try
            {
                await session.StartAsync(fixture.deadline.Token);
                using var request = JsonDocument.Parse((await JsonLineProtocol.ReadAsync(nativePeer, fixture.deadline.Token))!);
                await JsonLineProtocol.WriteAsync(nativePeer, new { version = 1, requestId = request.RootElement.GetProperty("requestId").GetString(),
                    ok = true, activeComputer = "Win-PC", connectedComputers = new[] { "My-Mac" }, revision = 4 }, fixture.deadline.Token);
                await ready.Task.WaitAsync(fixture.deadline.Token);
                return fixture;
            }
            catch { await fixture.DisposeAsync(); throw; }
        }
        public async Task<string> ReadCapabilityRequestAsync()
        {
            using var request = JsonDocument.Parse((await JsonLineProtocol.ReadAsync(nativePeer, deadline.Token))!);
            Assert.Equal(2, request.RootElement.GetProperty("version").GetInt32());
            Assert.Equal("edge-capabilities", request.RootElement.GetProperty("action").GetString());
            return request.RootElement.GetProperty("requestId").GetString()!;
        }
        public Task ReplyAsync(string id) => JsonLineProtocol.WriteAsync(nativePeer,
            new { version = 2, requestId = id, ok = true, research = true, available = false, active = false }, deadline.Token);
        public Task ReplyLegacyUnsupportedAsync(string id) => JsonLineProtocol.WriteAsync(nativePeer,
            new { version = 1, requestId = id, ok = false, revision = 0, activeComputer = "", connectedComputers = Array.Empty<string>(), error = "unsupported_version" }, deadline.Token);
        public Task ReplyUnexpectedEnabledAsync(string id) => JsonLineProtocol.WriteAsync(nativePeer,
            new { version = 2, requestId = id, ok = true, research = true, available = true, active = false }, deadline.Token);
        public Task FocusChangedAsync(string target, long revision) => JsonLineProtocol.WriteAsync(nativePeer,
            new { version = 1, @event = "focusChanged", activeComputer = target, revision }, deadline.Token);
        public ValueTask CloseNativePeerAsync() => nativePeer.DisposeAsync();
        public async ValueTask DisposeAsync()
        {
            Process.Exit();
            await originalPeer.DisposeAsync(); await nativePeer.DisposeAsync();
            await Session.DisposeAsync();
            await Native.DisposeAsync();
            deadline.Dispose();
        }
    }
    private sealed class FakeProcess : IDeskflowOwnedProcess
    {
        private readonly TaskCompletionSource<int> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int markedExited;
        public int Id => 5678;
        public bool HasExited => Volatile.Read(ref markedExited) != 0 || completion.Task.IsCompleted;
        public Task<int> Completion => completion.Task;
        public void MarkExitedWithoutCompletion() => Interlocked.Exchange(ref markedExited, 1);
        public void Exit() => completion.TrySetResult(0);
        public Task StopAsync(CancellationToken ct = default) { Exit(); return Task.CompletedTask; }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
#else
using System.Reflection;
using DesktopToolbox.DeskLink;

namespace DeskLink.Tests;

public sealed class EdgeCapabilityDefaultIsolationTests
{
    [Fact]
    public void DefaultAssemblyContainsNoEdgeResearchApi()
    {
        const BindingFlags all = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
        Assert.Null(typeof(DeskflowSession).GetMethod("GetEdgeCapabilitiesForResearchAsync", all));
        Assert.Null(typeof(NativeControlClient).GetMethod("GetEdgeCapabilitiesAsync", all));
        Assert.Null(typeof(NativeControlClient).Assembly.GetType("DesktopToolbox.DeskLink.EdgeCapabilities"));
    }
}
#endif
