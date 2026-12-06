using System.Text.Json;
using DesktopToolbox.DeskLink;
namespace DeskLink.Tests;

public sealed class NativeEofRegressionTests
{
    [Fact]
    public async Task ChannelEofDuringStopDoesNotPublishLateRunningDisconnect()
    {
        using var folder = new TestFolder();
        var (ipcClient, ipcServer) = ControlProtocolTests.Duplex();
        var (nativeClient, nativeServer) = ControlProtocolTests.Duplex();
        var process = new FakeProcess();
        NativeControlClient? channel = null;
        var deps = new DeskflowSessionDependencies
        {
            HasConflictingCore = _ => false,
            StartProcessAsync = (_, _) => Task.FromResult<IDeskflowOwnedProcess>(process),
            ConnectCoreIpcAsync = (_, _) => Task.FromResult(ipcClient),
            ConnectNativeAsync = (_, _) => Task.FromResult(channel = new NativeControlClient(nativeClient))
        };
        await using var session = new DeskflowSession(ProfileTests.Options(folder.Path) with { UseNativeControl = true }, deps);
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var errors = 0;
        session.StateChanged += (_, state) =>
        {
            if (state.NativeControlAvailable) ready.TrySetResult();
            if (state.ProcessState == DeskLinkProcessState.Stopping) stopped.TrySetResult();
            if (state.LastError?.StartsWith("Native control disconnected:", StringComparison.Ordinal) == true)
                Interlocked.Increment(ref errors);
        };
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        try
        {
            await session.StartAsync();
            using var request = JsonDocument.Parse((await JsonLineProtocol.ReadAsync(nativeServer, deadline.Token))!);
            await JsonLineProtocol.WriteAsync(nativeServer, new { version = 1, requestId = request.RootElement.GetProperty("requestId").GetString(),
                ok = true, activeComputer = "My-Mac", connectedComputers = new[] { "My-Mac" }, revision = 4 }, deadline.Token);
            await ready.Task.WaitAsync(deadline.Token);
            var stopping = session.StopAsync();
            await stopped.Task.WaitAsync(deadline.Token);
            var lifetime = (CancellationTokenSource)typeof(DeskflowSession)
                .GetField("running", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(session)!;
            if (!SpinWait.SpinUntil(() => lifetime.IsCancellationRequested, TimeSpan.FromSeconds(5)))
                throw new TimeoutException("Synthetic session did not revoke on stop.");
            await nativeServer.DisposeAsync();
            var terminal = typeof(NativeControlClient).GetField("terminalError", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
            if (!SpinWait.SpinUntil(() => terminal.GetValue(channel) is not null, TimeSpan.FromSeconds(5)))
                throw new TimeoutException("Synthetic EOF not observed during stop.");
            Assert.Equal(DeskLinkProcessState.Stopping, session.CurrentState.ProcessState);
            process.Exit();
            await stopping.WaitAsync(deadline.Token);
            Assert.Equal(DeskLinkProcessState.Stopped, session.CurrentState.ProcessState);
            Assert.Empty(session.CurrentState.ConnectedComputers);
            Assert.Equal(0, Volatile.Read(ref errors));
        }
        finally
        {
            process.Exit();
            await ipcServer.DisposeAsync();
            await nativeServer.DisposeAsync();
        }
    }

    [Fact]
    public async Task ChannelClosedBeforeSubscriptionStillReportsUnavailable()
    {
        using var folder = new TestFolder();
        var (ipcClient, ipcServer) = ControlProtocolTests.Duplex();
        var (nativeClient, nativeServer) = ControlProtocolTests.Duplex();
        var process = new FakeProcess();
        await nativeServer.DisposeAsync();
        var deps = new DeskflowSessionDependencies
        {
            HasConflictingCore = _ => false,
            StartProcessAsync = (_, _) => Task.FromResult<IDeskflowOwnedProcess>(process),
            ConnectCoreIpcAsync = (_, _) => Task.FromResult(ipcClient),
            ConnectNativeAsync = (_, _) =>
            {
                var client = new NativeControlClient(nativeClient);
                var field = typeof(NativeControlClient).GetField("terminalError", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
                if (!SpinWait.SpinUntil(() => field.GetValue(client) is not null, TimeSpan.FromSeconds(5)))
                    throw new TimeoutException("Synthetic EOF was not observed before session event subscription.");
                return Task.FromResult(client);
            }
        };
        await using var session = new DeskflowSession(ProfileTests.Options(folder.Path) with { UseNativeControl = true }, deps);
        try
        {
            await session.StartAsync();
            var field = typeof(DeskflowSession).GetField("connections", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
            await ((Task)field.GetValue(session)!).WaitAsync(TimeSpan.FromSeconds(5));
            var state = session.CurrentState;
            Assert.False(state.NativeControlAvailable);
            Assert.Empty(state.ConnectedComputers);
            Assert.NotNull(state.LastError);
        }
        finally
        {
            process.Exit();
            await ipcServer.DisposeAsync();
        }
    }

    [Fact]
    public async Task DisconnectNotificationMustNotContainOldPeerConnectionEvidence()
    {
        using var folder = new TestFolder();
        var (ipcClient, ipcServer) = ControlProtocolTests.Duplex();
        var (nativeClient, nativeServer) = ControlProtocolTests.Duplex();
        var process = new FakeProcess();
        var deps = new DeskflowSessionDependencies
        {
            HasConflictingCore = _ => false,
            StartProcessAsync = (_, _) => Task.FromResult<IDeskflowOwnedProcess>(process),
            ConnectCoreIpcAsync = (_, _) => Task.FromResult(ipcClient),
            ConnectNativeAsync = (_, _) => Task.FromResult(new NativeControlClient(nativeClient))
        };
        await using var session = new DeskflowSession(ProfileTests.Options(folder.Path) with { UseNativeControl = true }, deps);
        var ready = new TaskCompletionSource<DeskLinkState>(TaskCreationOptions.RunContinuationsAsynchronously);
        var disconnected = new TaskCompletionSource<DeskLinkState>(TaskCreationOptions.RunContinuationsAsynchronously);
        session.StateChanged += (_, state) =>
        {
            if (state.NativeControlAvailable && state.ConnectedComputers.Contains("My-Mac")) ready.TrySetResult(state);
            if (state.LastError?.StartsWith("Native control disconnected:", StringComparison.Ordinal) == true) disconnected.TrySetResult(state);
        };
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        try
        {
            await session.StartAsync();
            using var request = JsonDocument.Parse((await JsonLineProtocol.ReadAsync(nativeServer, deadline.Token))!);
            await JsonLineProtocol.WriteAsync(nativeServer, new { version = 1, requestId = request.RootElement.GetProperty("requestId").GetString(),
                ok = true, activeComputer = "My-Mac", connectedComputers = new[] { "My-Mac" }, revision = 4 }, deadline.Token);
            await ready.Task.WaitAsync(deadline.Token);
            await nativeServer.DisposeAsync();
            var lost = await disconnected.Task.WaitAsync(deadline.Token);
            Assert.False(lost.NativeControlAvailable);
            Assert.Empty(lost.ConnectedComputers);
        }
        finally
        {
            process.Exit();
            await ipcServer.DisposeAsync();
            await nativeServer.DisposeAsync();
        }
    }
    [Theory]
    [InlineData("Win-PC")]
    [InlineData("Untrusted")]
    public async Task OldNativeFocusDelayedUntilAfterProcessExitCannotChangeOrPublishSessionState(string target)
    {
        using var folder = new TestFolder();
        var (ipcClient, ipcServer) = ControlProtocolTests.Duplex();
        var (nativeClient, nativeServer) = ControlProtocolTests.Duplex();
        var process = new FakeProcess();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var drained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        NativeControlClient? channel = null;
        var deps = new DeskflowSessionDependencies
        {
            HasConflictingCore = _ => false,
            StartProcessAsync = (_, _) => Task.FromResult<IDeskflowOwnedProcess>(process),
            ConnectCoreIpcAsync = (_, _) => Task.FromResult(ipcClient),
            ConnectNativeAsync = (_, _) =>
            {
                channel = new NativeControlClient(nativeClient);
                channel.FocusChanged += (_, _) => { entered.TrySetResult(); release.Wait(deadline.Token); };
                return Task.FromResult(channel);
            }
        };
        await using var session = new DeskflowSession(ProfileTests.Options(folder.Path) with { UseNativeControl = true }, deps);
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var events = 0;
        session.StateChanged += (_, state) =>
        {
            if (state.NativeControlAvailable) ready.TrySetResult();
            if (ready.Task.IsCompleted && state.ProcessState == DeskLinkProcessState.Stopped) stopped.TrySetResult();
        };
        session.FocusChanged += (_, _) => Interlocked.Increment(ref events);
        try
        {
            await session.StartAsync();
            using (var request = JsonDocument.Parse((await JsonLineProtocol.ReadAsync(nativeServer, deadline.Token))!))
                await JsonLineProtocol.WriteAsync(nativeServer, new { version = 1, requestId = request.RootElement.GetProperty("requestId").GetString(),
                    ok = true, activeComputer = "My-Mac", connectedComputers = new[] { "My-Mac" }, revision = 4 }, deadline.Token);
            await ready.Task.WaitAsync(deadline.Token);
            channel!.FocusChanged += (_, _) => drained.TrySetResult();
            await JsonLineProtocol.WriteAsync(nativeServer, new { version = 1, @event = "focusChanged", activeComputer = target, revision = 5 }, deadline.Token);
            await entered.Task.WaitAsync(deadline.Token);
            process.Exit();
            await stopped.Task.WaitAsync(deadline.Token);
            var before = session.CurrentState;
            release.Set();
            await drained.Task.WaitAsync(deadline.Token);
            var after = session.CurrentState;
            Assert.Equal(before, after);
            Assert.Equal(0, Volatile.Read(ref events));
        }
        finally
        {
            release.Set(); process.Exit();
            await ipcServer.DisposeAsync(); await nativeServer.DisposeAsync();
        }
    }

    [Fact]
    public async Task FocusIsNotPublishedIfProcessExitsDuringItsStateNotification()
    {
        using var folder = new TestFolder();
        var (ipcClient, ipcServer) = ControlProtocolTests.Duplex();
        var (nativeClient, nativeServer) = ControlProtocolTests.Duplex();
        var process = new FakeProcess();
        var deps = new DeskflowSessionDependencies
        {
            HasConflictingCore = _ => false,
            StartProcessAsync = (_, _) => Task.FromResult<IDeskflowOwnedProcess>(process),
            ConnectCoreIpcAsync = (_, _) => Task.FromResult(ipcClient),
            ConnectNativeAsync = (_, _) => Task.FromResult(new NativeControlClient(nativeClient))
        };
        await using var session = new DeskflowSession(ProfileTests.Options(folder.Path) with { UseNativeControl = true }, deps);
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var drained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var events = 0;
        session.StateChanged += (_, state) =>
        {
            if (state.NativeControlAvailable) ready.TrySetResult();
            if (state.ProcessState == DeskLinkProcessState.Running && state.ActiveComputer == "Win-PC")
            { entered.TrySetResult(); release.Wait(deadline.Token); }
            if (ready.Task.IsCompleted && state.ProcessState == DeskLinkProcessState.Stopped) stopped.TrySetResult();
        };
        session.FocusChanged += (_, _) => Interlocked.Increment(ref events);
        try
        {
            await session.StartAsync();
            using (var request = JsonDocument.Parse((await JsonLineProtocol.ReadAsync(nativeServer, deadline.Token))!))
                await JsonLineProtocol.WriteAsync(nativeServer, new { version = 1, requestId = request.RootElement.GetProperty("requestId").GetString(),
                    ok = true, activeComputer = "My-Mac", connectedComputers = new[] { "My-Mac" }, revision = 4 }, deadline.Token);
            await ready.Task.WaitAsync(deadline.Token);
            var channel = (NativeControlClient)typeof(DeskflowSession).GetField("native", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(session)!;
            channel.FocusChanged += (_, _) => drained.TrySetResult();
            await JsonLineProtocol.WriteAsync(nativeServer, new { version = 1, @event = "focusChanged", activeComputer = "Win-PC", revision = 5 }, deadline.Token);
            await entered.Task.WaitAsync(deadline.Token);
            process.Exit(); await stopped.Task.WaitAsync(deadline.Token);
            release.Set(); await drained.Task.WaitAsync(deadline.Token);
            Assert.Equal(0, Volatile.Read(ref events));
            Assert.Equal(DeskLinkProcessState.Stopped, session.CurrentState.ProcessState);
            Assert.Null(session.CurrentState.ActiveComputer);
        }
        finally { release.Set(); process.Exit(); await ipcServer.DisposeAsync(); await nativeServer.DisposeAsync(); }
    }

    [Fact]
    public async Task ConflictingComputerAtAnAlreadyObservedRevisionCannotReplaceOrPublishFocus()
    {
        using var folder = new TestFolder();
        var (ipcClient, ipcServer) = ControlProtocolTests.Duplex();
        var (nativeClient, nativeServer) = ControlProtocolTests.Duplex();
        var process = new FakeProcess();
        NativeControlClient? channel = null;
        var deps = new DeskflowSessionDependencies
        {
            HasConflictingCore = _ => false,
            StartProcessAsync = (_, _) => Task.FromResult<IDeskflowOwnedProcess>(process),
            ConnectCoreIpcAsync = (_, _) => Task.FromResult(ipcClient),
            ConnectNativeAsync = (_, _) => Task.FromResult(channel = new NativeControlClient(nativeClient))
        };
        await using var session = new DeskflowSession(ProfileTests.Options(folder.Path) with { UseNativeControl = true }, deps);
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var drained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var events = 0;
        session.StateChanged += (_, state) => { if (state.NativeControlAvailable) ready.TrySetResult(); };
        session.FocusChanged += (_, _) => Interlocked.Increment(ref events);
        try
        {
            await session.StartAsync();
            using (var request = JsonDocument.Parse((await JsonLineProtocol.ReadAsync(nativeServer, deadline.Token))!))
                await JsonLineProtocol.WriteAsync(nativeServer, new { version = 1, requestId = request.RootElement.GetProperty("requestId").GetString(),
                    ok = true, activeComputer = "My-Mac", connectedComputers = new[] { "My-Mac" }, revision = 4 }, deadline.Token);
            await ready.Task.WaitAsync(deadline.Token);
            var before = session.CurrentState;
            channel!.FocusChanged += (_, _) => drained.TrySetResult();
            await JsonLineProtocol.WriteAsync(nativeServer, new { version = 1, @event = "focusChanged", activeComputer = "Win-PC", revision = 4 }, deadline.Token);
            await drained.Task.WaitAsync(deadline.Token);
            Assert.Equal(before, session.CurrentState);
            Assert.Equal(0, Volatile.Read(ref events));
        }
        finally { process.Exit(); await ipcServer.DisposeAsync(); await nativeServer.DisposeAsync(); }
    }

    [Fact]
    public async Task DelayedOldFocusIsDiscardedBeforeNewNativeConnectionPublishesItsOwnFocus()
    {
        using var folder = new TestFolder();
        var (ipc1, ipcServer1) = ControlProtocolTests.Duplex();
        var (native1, nativeServer1) = ControlProtocolTests.Duplex();
        var (ipc2, ipcServer2) = ControlProtocolTests.Duplex();
        var (native2, nativeServer2) = ControlProtocolTests.Duplex();
        var first = new FakeProcess(); var second = new FakeProcess();
        var starts = 0; var ipcs = 0; var natives = 0;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var oldDrained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        NativeControlClient? oldClient = null;
        var deps = new DeskflowSessionDependencies
        {
            HasConflictingCore = _ => false,
            StartProcessAsync = (_, _) => Task.FromResult<IDeskflowOwnedProcess>(Interlocked.Increment(ref starts) == 1 ? first : second),
            ConnectCoreIpcAsync = (_, _) => Task.FromResult(Interlocked.Increment(ref ipcs) == 1 ? ipc1 : ipc2),
            ConnectNativeAsync = (_, _) =>
            {
                var isFirst = Interlocked.Increment(ref natives) == 1;
                var channel = new NativeControlClient(isFirst ? native1 : native2);
                if (isFirst)
                {
                    oldClient = channel;
                    channel.FocusChanged += (_, _) => { entered.TrySetResult(); release.Wait(deadline.Token); };
                }
                return Task.FromResult(channel);
            }
        };
        await using var session = new DeskflowSession(ProfileTests.Options(folder.Path) with { UseNativeControl = true }, deps);
        var ready1 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ready2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var newFocus = new TaskCompletionSource<FocusChangedEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        var events = 0;
        session.StateChanged += (_, state) =>
        {
            if (state.NativeControlAvailable && Volatile.Read(ref starts) == 1) ready1.TrySetResult();
            if (state.NativeControlAvailable && Volatile.Read(ref starts) == 2) ready2.TrySetResult();
            if (ready1.Task.IsCompleted && state.ProcessState == DeskLinkProcessState.Stopped) stopped.TrySetResult();
        };
        session.FocusChanged += (_, item) => { Interlocked.Increment(ref events); newFocus.TrySetResult(item); };
        Task<DeskLinkState>? restart = null;
        try
        {
            await session.StartAsync();
            using (var request = JsonDocument.Parse((await JsonLineProtocol.ReadAsync(nativeServer1, deadline.Token))!))
                await JsonLineProtocol.WriteAsync(nativeServer1, new { version = 1, requestId = request.RootElement.GetProperty("requestId").GetString(),
                    ok = true, activeComputer = "My-Mac", connectedComputers = new[] { "My-Mac" }, revision = 4 }, deadline.Token);
            await ready1.Task.WaitAsync(deadline.Token);
            oldClient!.FocusChanged += (_, _) => oldDrained.TrySetResult();
            await JsonLineProtocol.WriteAsync(nativeServer1, new { version = 1, @event = "focusChanged", activeComputer = "Win-PC", revision = 5 }, deadline.Token);
            await entered.Task.WaitAsync(deadline.Token);
            first.Exit(); await stopped.Task.WaitAsync(deadline.Token);
            restart = session.StartAsync(deadline.Token);
            Assert.False(restart.IsCompleted);
            release.Set(); await oldDrained.Task.WaitAsync(deadline.Token);
            Assert.Equal(0, Volatile.Read(ref events));
            await restart.WaitAsync(deadline.Token);
            using (var request = JsonDocument.Parse((await JsonLineProtocol.ReadAsync(nativeServer2, deadline.Token))!))
                await JsonLineProtocol.WriteAsync(nativeServer2, new { version = 1, requestId = request.RootElement.GetProperty("requestId").GetString(),
                    ok = true, activeComputer = "My-Mac", connectedComputers = new[] { "My-Mac" }, revision = 4 }, deadline.Token);
            await ready2.Task.WaitAsync(deadline.Token);
            await JsonLineProtocol.WriteAsync(nativeServer2, new { version = 1, @event = "focusChanged", activeComputer = "Win-PC", revision = 5 }, deadline.Token);
            Assert.Equal("Win-PC", (await newFocus.Task.WaitAsync(deadline.Token)).ActiveComputer);
            Assert.Equal(1, Volatile.Read(ref events));
            Assert.Equal("Win-PC", session.CurrentState.ActiveComputer);
        }
        finally
        {
            release.Set(); first.Exit(); second.Exit();
            if (restart is not null) try { await restart.WaitAsync(TimeSpan.FromSeconds(5)); } catch (Exception) { }
            await ipcServer1.DisposeAsync(); await ipcServer2.DisposeAsync(); await nativeServer1.DisposeAsync(); await nativeServer2.DisposeAsync();
        }
    }

    private sealed class FakeProcess : IDeskflowOwnedProcess
    {
        private readonly TaskCompletionSource<int> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Id => 5678;
        public bool HasExited => completion.Task.IsCompleted;
        public Task<int> Completion => completion.Task;
        public void Exit() => completion.TrySetResult(0);
        public Task StopAsync(CancellationToken ct = default) { Exit(); return Task.CompletedTask; }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
