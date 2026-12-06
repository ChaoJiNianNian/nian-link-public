#if DISPLAY_LINK_CANDIDATE
using System.Reflection;
using System.IO;
using DesktopToolbox.DeskLink;
using DesktopToolbox.DeskLink.Collaboration;
using DesktopToolbox.DeskLink.Coordination;

namespace MultiPeerTrust.Tests;

public sealed partial class VaultTests
{
    [Fact]
    public async Task SetupCanBecomeDisplayGraphWithoutRestartingKeyboardOrDataService()
    {
        await using var env = await TransitionFixture.CreateAsync();
        var proposal = await env.Runtime.BeginCandidateGuardRegistrationAsync(env.Receipt, env.Handoff, default);
        var peerGuard = Assert.IsType<MultiPeerDisplayCommandGuard>(await env.Peer.RegisterGuardAsync((_, _) => Task.FromResult(true)));
        var registration = await env.Runtime.GetCandidateGuardRegistrationAsync(env.Receipt, env.Handoff, proposal, default);
        var review = await env.Runtime.BeginCandidateLinkedExecutionReviewAsync(env.Receipt, env.Handoff, registration, ["one"], () => 0, default);
        review.ConfirmVisible("host");

        var beforePort = env.Runtime.ControlPort;
        var beforeDevice = Assert.Single(env.Runtime.Devices);
        var keyboard = (StatefulKeyboard)typeof(MultiPeerRuntime).GetField("keyboard", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(env.Runtime)!;
        var client = (CollaborationClient)typeof(TransitionFixture).GetField("client", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(env)!;
        var guard = new MultiPeerDisplayCommandGuard("shared", [17u, 15u]);
        var screen = new SameServiceScreen();

        var graph = await review.InstallOnCurrentRuntimeAsync(_ => new LocalScreenExecutor(guard.Epoch, "host-monitor", new(guard, screen)), default);

        Assert.Equal(beforePort, env.Runtime.ControlPort);
        Assert.Equal(beforeDevice, Assert.Single(env.Runtime.Devices));
        Assert.Same(keyboard, typeof(MultiPeerRuntime).GetField("keyboard", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(env.Runtime));
        Assert.NotNull(await client.GetStatusAsync());
        Assert.False(Assert.Single(env.Settings.GetScreenConfiguration()!.Screens).AutoSwitchEnabled);
        var folder = (Fixture)typeof(TransitionFixture).GetField("folder", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(env)!;
        var shared = Path.Combine(folder.Path, "same-service-share");
        Directory.CreateDirectory(shared);
        await File.WriteAllTextAsync(Path.Combine(shared, "visible.txt"), "synthetic share");
        await env.Runtime.SetSharedDirectoriesAsync("one", [new("share", "share", shared)], default);
        await env.Runtime.SetClipboardEnabledAsync("one", true, default);
        Assert.Equal("visible.txt", Assert.Single((await client.ListSharedAsync("share")).Items).Name);
        await client.SetClipboardEnabledAsync(true);
        await client.PublishClipboardAsync(new(Guid.NewGuid().ToString("N"), "one", DateTimeOffset.UtcNow, "synthetic clipboard"));
        Assert.Equal("synthetic clipboard", (await env.Runtime.GetClipboardAsync("one", default))?.Text);
        keyboard.ExternalFocus("one");
        await screen.Written.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, screen.Writes);
        var observation = await env.Runtime.GetCandidateDisplayObservationAsync("shared", default);
        Assert.NotNull(observation);
        Assert.Equal(graph.SessionId, observation!.SessionId);
        Assert.Equal("one", observation.Command.TargetDevice);
        var peerObservation = Assert.Single(await client.GetDisplayObservationsAsync(default));
        Assert.Equal("peer-monitor", peerObservation.LocalMonitorId);
        Assert.Equal(observation.Command.Id, peerObservation.CommandId);
        Assert.Equal("one", await client.ConfirmDisplayObservationAsync(peerObservation, "one", default));

        var peerScreen = new SameServiceScreen("peer-monitor", 15);
        var worker = await env.Peer.CreateRegisteredExecutionWorkerAsync(client, peerGuard, peerScreen, () => true, TimeSpan.FromMilliseconds(20), default);
        worker.Start();
        try
        {
            keyboard.ExternalFocus("host");
            await peerScreen.Written.Task.WaitAsync(TimeSpan.FromSeconds(5));
            CandidateDisplaySession.Observation? returned = null;
            for (var i = 0; i < 250 && returned is null; i++)
            {
                returned = await env.Runtime.GetCandidateDisplayObservationAsync("shared", default);
                if (returned is null) await Task.Delay(20);
            }
            Assert.NotNull(returned);
            Assert.Equal("host", returned!.Command.TargetDevice);
            Assert.Equal(1, peerScreen.Writes);
            var peerReturn = Assert.Single(await client.GetDisplayObservationsAsync(default));
            Assert.Equal(returned.Command.Id, peerReturn.CommandId);
            Assert.Equal("host", await client.ConfirmDisplayObservationAsync(peerReturn, "host", default));
        }
        finally { Assert.True(await worker.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(5))); }
    }

    [Theory]
    [InlineData(false, false, true, false, false, false)]
    [InlineData(true, false, true, false, false, false)]
    [InlineData(false, true, true, false, false, false)]
    [InlineData(false, false, false, false, false, false)]
    [InlineData(true, false, false, false, false, false)]
    [InlineData(false, false, false, true, false, false)]
    [InlineData(false, false, false, false, true, false)]
    [InlineData(true, false, false, false, true, false)]
    [InlineData(false, false, false, false, true, true)]
    public async Task FocusChangedWhileDisplayWasBlockedIsReevaluatedAfterObservedCompletion(bool peerConfirms, bool cancelAfterCommit, bool lateDriver, bool buttonSwitch, bool socketFailure, bool slowFailure)
    {
        await using var env = await TransitionFixture.CreateAsync();
        var proposal = await env.Runtime.BeginCandidateGuardRegistrationAsync(env.Receipt, env.Handoff, default);
        var peerGuard = Assert.IsType<MultiPeerDisplayCommandGuard>(await env.Peer.RegisterGuardAsync((_, _) => Task.FromResult(true)));
        var registration = await env.Runtime.GetCandidateGuardRegistrationAsync(env.Receipt, env.Handoff, proposal, default);
        var review = await env.Runtime.BeginCandidateLinkedExecutionReviewAsync(env.Receipt, env.Handoff, registration, ["one"], () => 0, default);
        review.ConfirmVisible("host");
        var keyboard = (StatefulKeyboard)typeof(MultiPeerRuntime).GetField("keyboard", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(env.Runtime)!;
        var client = (CollaborationClient)typeof(TransitionFixture).GetField("client", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(env)!;
        var guard = new MultiPeerDisplayCommandGuard("shared", [17u, 15u]);
        var hostScreen = new LateScreen();
        var graph = await review.InstallOnCurrentRuntimeAsync(_ => new LocalScreenExecutor(guard.Epoch, "host-monitor", new(guard, hostScreen)), default);
        var peerScreen = new SameServiceScreen("peer-monitor", 15);
        var worker = await env.Peer.CreateRegisteredExecutionWorkerAsync(client, peerGuard, peerScreen, () => true, TimeSpan.FromMilliseconds(20), default);
        worker.Start();
        try
        {
            keyboard.ExternalFocus("one");
            await hostScreen.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (lateDriver)
            {
                // The coordinator's bounded wait expires while the driver is still active.
                await Task.Delay(TimeSpan.FromSeconds(4.5));
            }
            else
            {
                hostScreen.Finish.TrySetResult();
                for (var i = 0; i < 250 && await env.Runtime.GetCandidateDisplayObservationAsync("shared", default) is null; i++)
                    await Task.Delay(20);
                Assert.NotNull(await env.Runtime.GetCandidateDisplayObservationAsync("shared", default));
            }
            if (buttonSwitch)
            {
                var result = await env.Runtime.SwitchKeyboardAsync("host", default);
                Assert.True(result.InputTransferred);
            }
            else
            {
                keyboard.ExternalFocus("host");
                await WaitForFocusHandlerAsync(env.Runtime);
            }
            Assert.Equal(0, peerScreen.Writes);
            hostScreen.Finish.TrySetResult();
            CandidateDisplaySession.Observation? observed = null;
            for (var i = 0; i < 250 && observed is null; i++)
            {
                observed = await env.Runtime.GetCandidateDisplayObservationAsync("shared", default);
                if (observed is null) await Task.Delay(20);
            }
            Assert.NotNull(observed);
            if (socketFailure) keyboard.NextStateError = new System.Net.Sockets.SocketException(10054);
            if (peerConfirms)
            {
                var remoteObservation = Assert.Single(await client.GetDisplayObservationsAsync(default));
                Assert.Equal("one", await client.ConfirmDisplayObservationAsync(remoteObservation, "one", default));
            }
            else if (cancelAfterCommit)
            {
                var manager = typeof(MultiPeerRuntime).GetField("previewManager", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(env.Runtime)!;
                var managerGate = (SemaphoreSlim)typeof(MultiPeerPreviewManager).GetField("gate", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(manager)!;
                using var cancelled = new CancellationTokenSource();
                await managerGate.WaitAsync();
                Task<string> confirmation;
                try
                {
                    confirmation = env.Runtime.ConfirmCandidateDisplayObservationAsync(graph.SessionId, "shared", observed!.Command.Id, "one", cancelled.Token);
                    for (var i = 0; i < 250 && await env.Runtime.GetCandidateDisplayObservationAsync("shared", default) is not null; i++)
                        await Task.Delay(20);
                    Assert.Null(await env.Runtime.GetCandidateDisplayObservationAsync("shared", default));
                    cancelled.Cancel();
                }
                finally { managerGate.Release(); }
                Assert.Equal("one", await confirmation);
            }
            else
                await env.Runtime.ConfirmCandidateDisplayObservationAsync(graph.SessionId, "shared", observed!.Command.Id, "one", default);
            if (socketFailure)
            {
                Assert.Contains("键鼠目标无法重新核对", env.Runtime.LastError);
                Assert.Equal(0, peerScreen.Writes);
                if (slowFailure) peerScreen.Pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
                var retry = await env.Runtime.SwitchKeyboardAsync("host", default);
                Assert.True(retry.InputTransferred);
                await peerScreen.Written.Task.WaitAsync(TimeSpan.FromSeconds(3));
                if (slowFailure)
                {
                    Assert.NotNull(env.Runtime.LastError);
                    peerScreen.Pending!.TrySetResult(new DisplaySwitchOutcome("failed"));
                }
                else Assert.Null(env.Runtime.LastError);
                return;
            }
            await peerScreen.Written.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal(1, peerScreen.Writes);
        }
        finally
        {
            hostScreen.Finish.TrySetResult();
            peerScreen.Pending?.TrySetResult(new DisplaySwitchOutcome("failed"));
            CandidateDisplaySession.Observation? pending = null;
            for (var i = 0; i < 250 && pending is null; i++)
            {
                pending = await env.Runtime.GetCandidateDisplayObservationAsync("shared", default);
                if (pending is null) await Task.Delay(20);
            }
            if (pending is not null)
                await env.Runtime.ConfirmCandidateDisplayObservationAsync(graph.SessionId, "shared", pending.Command.Id, pending.Command.TargetDevice, default);
            Assert.True(await worker.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(5)));
        }
    }

    private sealed class LateScreen : IMultiPeerDisplayDevice
    {
        internal readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Finish = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool IsBoundToLocalScreen(string screenId, string localMonitorId) => screenId == "shared" && localMonitorId == "host-monitor";
        public Task<DisplayInputObservation> ReadAsync(string monitor, CancellationToken ct) => Task.FromResult(new DisplayInputObservation(17, true));
        public async Task<DisplaySwitchOutcome> WriteAsync(string monitor, uint input, CancellationToken ct)
        {
            Started.TrySetResult();
            await Finish.Task;
            return new("acceptedUnverified");
        }
    }

    [Fact]
    public async Task ClosingPromotedEndpointFencesSubsequentLocalSwitches()
    {
        await using var env = await TransitionFixture.CreateAsync();
        var proposal = await env.Runtime.BeginCandidateGuardRegistrationAsync(env.Receipt, env.Handoff, default);
        Assert.NotNull(await env.Peer.RegisterGuardAsync((_, _) => Task.FromResult(true)));
        var registration = await env.Runtime.GetCandidateGuardRegistrationAsync(env.Receipt, env.Handoff, proposal, default);
        var review = await env.Runtime.BeginCandidateLinkedExecutionReviewAsync(env.Receipt, env.Handoff, registration, ["one"], () => 0, default);
        review.ConfirmVisible("host");
        var keyboard = (StatefulKeyboard)typeof(MultiPeerRuntime).GetField("keyboard", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(env.Runtime)!;
        var guard = new MultiPeerDisplayCommandGuard("shared", [17u, 15u]);
        var screen = new SameServiceScreen();
        await review.InstallOnCurrentRuntimeAsync(_ => new LocalScreenExecutor(guard.Epoch, "host-monitor", new(guard, screen)), default);
        var data = (List<(MultiPeerDeviceEndpoint Endpoint, CollaborationServer Server)>)typeof(MultiPeerRuntime)
            .GetField("data", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(env.Runtime)!;
        await Assert.Single(data).Server.StopAsync();
        keyboard.ExternalFocus("one");
        await WaitForFocusHandlerAsync(env.Runtime);
        Assert.Equal(0, screen.Writes);
    }

    [Fact]
    public async Task ClosedEndpointDuringPromotionCannotReportInstalled()
    {
        await using var env = await TransitionFixture.CreateAsync();
        var proposal = await env.Runtime.BeginCandidateGuardRegistrationAsync(env.Receipt, env.Handoff, default);
        Assert.NotNull(await env.Peer.RegisterGuardAsync((_, _) => Task.FromResult(true)));
        var registration = await env.Runtime.GetCandidateGuardRegistrationAsync(env.Receipt, env.Handoff, proposal, default);
        var review = await env.Runtime.BeginCandidateLinkedExecutionReviewAsync(env.Receipt, env.Handoff, registration, ["one"], () => 0, default);
        review.ConfirmVisible("host");
        var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        env.Runtime.SameServiceAfterPromotionForTest = () => { arrived.TrySetResult(); return resume.Task; };
        var work = review.InstallOnCurrentRuntimeAsync(_ => null, default);
        await arrived.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var data = (List<(MultiPeerDeviceEndpoint Endpoint, CollaborationServer Server)>)typeof(MultiPeerRuntime)
            .GetField("data", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(env.Runtime)!;
        try { await Assert.Single(data).Server.StopAsync().WaitAsync(TimeSpan.FromSeconds(5)); }
        finally { resume.TrySetResult(); }
        await Assert.ThrowsAnyAsync<Exception>(() => work);
        Assert.Null(typeof(MultiPeerRuntime).GetField("activeDisplayGraph", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(env.Runtime));
    }

    [Fact]
    public async Task ModeChangeRejectsPromotionWithoutStoppingKeyboardOrData()
    {
        await using var env = await TransitionFixture.CreateAsync();
        var proposal = await env.Runtime.BeginCandidateGuardRegistrationAsync(env.Receipt, env.Handoff, default);
        Assert.NotNull(await env.Peer.RegisterGuardAsync((_, _) => Task.FromResult(true)));
        var registration = await env.Runtime.GetCandidateGuardRegistrationAsync(env.Receipt, env.Handoff, proposal, default);
        var mode = 0;
        var review = await env.Runtime.BeginCandidateLinkedExecutionReviewAsync(env.Receipt, env.Handoff, registration, ["one"], () => mode, default);
        review.ConfirmVisible("host");
        var keyboard = typeof(MultiPeerRuntime).GetField("keyboard", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(env.Runtime);
        var client = (CollaborationClient)typeof(TransitionFixture).GetField("client", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(env)!;
        var port = env.Runtime.ControlPort;
        mode++;
        await Assert.ThrowsAnyAsync<Exception>(() => review.InstallOnCurrentRuntimeAsync(_ => null, default));
        Assert.Equal(port, env.Runtime.ControlPort);
        Assert.Same(keyboard, typeof(MultiPeerRuntime).GetField("keyboard", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(env.Runtime));
        Assert.NotNull(await client.GetStatusAsync());
        Assert.False(Assert.Single(env.Settings.GetScreenConfiguration()!.Screens).AutoSwitchEnabled);
    }

    private sealed class SameServiceScreen : IMultiPeerDisplayDevice
    {
        private readonly string monitor;
        private readonly uint input;
        internal SameServiceScreen(string monitor = "host-monitor", uint input = 17) { this.monitor = monitor; this.input = input; }
        internal int Writes;
        internal TaskCompletionSource Written = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<DisplaySwitchOutcome>? Pending;
        public bool IsBoundToLocalScreen(string screenId, string localMonitorId) => screenId == "shared" && localMonitorId == monitor;
        public Task<DisplayInputObservation> ReadAsync(string monitor, CancellationToken ct) => Task.FromResult(new DisplayInputObservation(input, true));
        public Task<DisplaySwitchOutcome> WriteAsync(string monitor, uint input, CancellationToken ct)
        {
            Interlocked.Increment(ref Writes); Written.TrySetResult();
            return Pending?.Task ?? Task.FromResult(new DisplaySwitchOutcome("acceptedUnverified"));
        }
    }
}
#endif
