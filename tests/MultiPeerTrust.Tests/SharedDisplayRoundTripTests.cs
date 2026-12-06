#if DISPLAY_LINK_CANDIDATE
using System.IO;
using System.Reflection;
using DesktopToolbox.DeskLink;
using DesktopToolbox.DeskLink.Collaboration;
using DesktopToolbox.DeskLink.Coordination;
using NianLink.Windows;

namespace MultiPeerTrust.Tests;

public sealed partial class VaultTests
{
    [Theory]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    public void PeerScreenObservationIsUnavailableOutsideIsolatedLoopback(bool loopback, bool hasBinding, bool allowed) =>
        Assert.Equal(allowed, CollaborationServer.AllowsDisplayObservationTransport(loopback, hasBinding));

    [Fact]
    public async Task ChangedDeviceModeCannotStartOrReuseExecutionGraph()
    {
        await using var env = await TransitionFixture.CreateAsync();
        var proposal = await env.Runtime.BeginCandidateGuardRegistrationAsync(env.Receipt, env.Handoff, default);
        var guard = await env.Peer.RegisterGuardAsync((_, _) => Task.FromResult(true));
        Assert.NotNull(guard);
        var registration = await env.Runtime.GetCandidateGuardRegistrationAsync(env.Receipt, env.Handoff, proposal, default);
        long current = 0;
        await Assert.ThrowsAsync<InvalidOperationException>(() => env.Runtime.BeginCandidateLinkedExecutionReviewAsync(env.Receipt, env.Handoff, registration, ["one"], () => 1, default));
        var review = await env.Runtime.BeginCandidateLinkedExecutionReviewAsync(env.Receipt, env.Handoff, registration, ["one"], () => Interlocked.Read(ref current), default);
        review.ConfirmVisible("host");
        var selection = await review.StopAndTakeAsync(default);
        Interlocked.Increment(ref current);
        Interlocked.Increment(ref current); // switched away and back before the next check
        var keyboard = new StatefulKeyboard();
        await Assert.ThrowsAsync<InvalidOperationException>(() => env.Runtime.ConsumeCandidateExecutionGraphAsync(selection, keyboard, _ => null, default));
        Interlocked.Increment(ref current);
        await Assert.ThrowsAsync<InvalidOperationException>(() => env.Runtime.ConsumeCandidateExecutionGraphAsync(selection, keyboard, _ => null, default));
    }

    [Fact]
    public async Task ChangedModeDuringReviewDoesNotStopSetupOrEnableTheDisplay()
    {
        await using var env = await TransitionFixture.CreateAsync();
        var offer = await env.Runtime.BeginCandidateGuardRegistrationAsync(env.Receipt, env.Handoff, default);
        Assert.NotNull(await env.Peer.RegisterGuardAsync((_, _) => Task.FromResult(true)));
        var registration = await env.Runtime.GetCandidateGuardRegistrationAsync(env.Receipt, env.Handoff, offer, default);
        long current = 0;
        var review = await env.Runtime.BeginCandidateLinkedExecutionReviewAsync(env.Receipt, env.Handoff, registration, ["one"], () => Interlocked.Read(ref current), default);
        review.ConfirmVisible("host");
        Interlocked.Increment(ref current);
        await Assert.ThrowsAsync<InvalidOperationException>(() => review.StopAndTakeAsync(default));
        Assert.False(Assert.Single(env.Settings.GetScreenConfiguration()!.Screens).AutoSwitchEnabled);
        Assert.NotEmpty(env.Runtime.Devices);
    }

    // The displays and focus events are simulated. TLS, the coordinator, router,
    // runtime and the peer's registered guard/worker are the candidate code.
    [Theory]
    [InlineData(false, false, false, false, false, false, false, false, false)]
    [InlineData(true, false, false, false, false, false, false, false, false)]
    [InlineData(false, true, false, false, false, false, false, false, false)]
    [InlineData(false, false, true, false, false, false, false, false, false)]
    [InlineData(false, false, false, true, false, false, false, false, false)]
    [InlineData(false, false, false, false, true, false, false, false, false)]
    [InlineData(false, false, false, false, false, true, false, false, false)]
    [InlineData(false, false, false, false, false, false, true, false, false)]
    [InlineData(false, false, false, false, false, false, false, true, false)]
    [InlineData(false, false, false, false, false, false, false, false, true)]
    public async Task SharedPairAndIndependentPeerUseRegisteredGuardAndRequireObservedReturn(bool loseFirstAck, bool modeChanges, bool modeChangesBeforeReturn, bool modeChangesDuringRead, bool stopBeforeObservation, bool stopDuringPeerConfirm, bool revokeBeforePeerConfirm, bool revokeDuringObservationQuery, bool networkChangesBeforeConfirm)
    {
        using var folder = new Fixture();
        await using var vault = await MultiDeviceCredentialVault.OpenAsync(folder.Path, new WindowsCredentialProtector());
        var oneToken = await vault.AddConfirmedAsync("one", new string('1', 64));
        var twoToken = await vault.AddConfirmedAsync("two", new string('2', 64));
        await using var settings = await MultiPeerSettingsStore.OpenDisplayCandidateAsync(Path.Combine(folder.Path, "settings"), new WindowsCredentialProtector());
        var root = Path.Combine(folder.Path, "runtime");
        const int controlPort = 0, dataPort = 0;
        DisplayOfferCandidate? offer = null;
        await using var setup = MultiPeerRuntime.CreateForLoopbackDisplaySetupCandidate(vault, root, "host", _ => new StatefulKeyboard(),
            peer => { var candidate = DisplayOfferCandidate.Create(vault, peer.Name); if (peer.Name == "one") offer = candidate; return candidate; },
            settings, controlPort, dataPort);
        await setup.StartAsync(vault.GetTrustedDevices(), default);
        await setup.CreateScreenTopologyIfAbsentAsync([new("shared", false, [new("host", "host-monitor", 17), new("one", null, 15)])], default);
        var draft = (await setup.GetScreenTopologyAsync(default))!;
        await using var setupClient = Client(setup.ControlPort, setup.Devices.Single(d => d.Name == "one").DataPort, setup.CertificateSha256!, oneToken);
        var hostSetup = new WindowsDisplaySetupHostService(offer!, () => true);
        var peerSetup = new WindowsDisplaySetupPeerService(setupClient, () => true, (_, _) => Task.FromResult(true), () => false);
        await hostSetup.BeginAsync("shared", true);
        var sent = await peerSetup.PublishAsync(new("peer-monitor", 15, []), true);
        await hostSetup.BeginChallengeAsync(sent.OfferId, true);
        Assert.True(await peerSetup.RespondOnceAsync());
        var receipt = await hostSetup.ConfirmDraftAsync(sent.OfferId, true);
        await setup.BindDisabledPeerScreenDraftAsync(draft, receipt, "host-monitor", 17, true, default);
        var handoff = await hostSetup.BeginHandoffAsync(receipt);
        Assert.True(await peerSetup.PrepareHandoffAsync());
        var proposal = await setup.BeginCandidateGuardRegistrationAsync(receipt, handoff, default);
        var peerGuard = await peerSetup.RegisterGuardAsync((_, _) => Task.FromResult(true));
        Assert.NotNull(peerGuard);
        var registration = await setup.GetCandidateGuardRegistrationAsync(receipt, handoff, proposal, default);
        Assert.Equal(peerGuard!.Epoch, registration.Epoch);
        long sharedModeCurrent = 0;
        await Assert.ThrowsAsync<InvalidOperationException>(() => setup.BeginCandidateLinkedExecutionReviewAsync(
            receipt, handoff, registration, ["two"], () => 0, default));
        var review = await setup.BeginCandidateLinkedExecutionReviewAsync(receipt, handoff, registration,
            ["one"], () => Interlocked.Read(ref sharedModeCurrent), default);
        review.ConfirmVisible("host");
        var execution = await review.StopAndTakeAsync(default);

        var hostGuard = new MultiPeerDisplayCommandGuard("shared", [17u, 15u]);
        var keyboard = new StatefulKeyboard();
        MultiScreenDisplayState? runningScreens = null;
        var hostDevice = new RoundTripDevice(17, () => runningScreens!);
        var peerDevice = new RoundTripDevice(15, () => runningScreens!, "peer-monitor");
        await Assert.ThrowsAsync<InvalidOperationException>(() => setup.ConsumeCandidateExecutionGraphAsync(execution with { }, keyboard,
            _ => new LocalScreenExecutor(hostGuard.Epoch, "host-monitor", new(hostGuard, hostDevice)), default));
        var (graph, screens, router) = await setup.ConsumeCandidateExecutionGraphAsync(execution, keyboard,
            _ => new LocalScreenExecutor(hostGuard.Epoch, "host-monitor", new(hostGuard, hostDevice)), default);
        runningScreens = screens;
        var peerCandidate = graph.PeerEndpoints["one"];
        await Assert.ThrowsAsync<InvalidOperationException>(() => setup.ConsumeCandidateExecutionGraphAsync(execution, keyboard,
            _ => new LocalScreenExecutor(hostGuard.Epoch, "host-monitor", new(hostGuard, hostDevice)), default));
        await using var runtime = MultiPeerRuntime.CreateForLoopbackDisplayGraphCandidate(vault, root, "host", _ => keyboard,
            _ => graph,
            settings, controlPort, dataPort);
        await runtime.StartAsync(vault.GetTrustedDevices(), default);
        Assert.Empty(await runtime.GetCandidateDisplayStopObservationsAsync(default));
        await using var peerClient = Client(runtime.ControlPort, runtime.Devices.Single(d => d.Name == "one").DataPort, runtime.CertificateSha256!, oneToken);
        await using var otherClient = MultiPeerCollaborationClient.Open(new MultiPeerInvitation
        { Host = "127.0.0.1", Port = runtime.ControlPort, DataPort = runtime.Devices.Single(d => d.Name == "two").DataPort,
            HostName = "host", PeerName = "two", CertificateSha256 = runtime.CertificateSha256!, Token = twoToken }, true);
        var wrongGuard = new MultiPeerDisplayCommandGuard("shared", [17u, 15u]);
        await Assert.ThrowsAsync<InvalidOperationException>(() => peerSetup.CreateRegisteredExecutionWorkerAsync(peerClient, wrongGuard, peerDevice, () => true, TimeSpan.FromMilliseconds(20), default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => peerSetup.CreateRegisteredExecutionWorkerAsync(otherClient, peerGuard, peerDevice, () => true, TimeSpan.FromMilliseconds(20), default));
        var wrongScreen = new RoundTripDevice(15, () => runningScreens!, "unrelated-monitor");
        await Assert.ThrowsAsync<InvalidOperationException>(() => peerSetup.CreateRegisteredExecutionWorkerAsync(peerClient, peerGuard, wrongScreen, () => true, TimeSpan.FromMilliseconds(20), default));
        var worker = await peerSetup.CreateRegisteredExecutionWorkerAsync(peerClient, peerGuard, peerDevice, () => true, TimeSpan.FromMilliseconds(20), default);
        await Assert.ThrowsAsync<InvalidOperationException>(() => peerSetup.CreateRegisteredExecutionWorkerAsync(peerClient, peerGuard, peerDevice, () => true, TimeSpan.FromMilliseconds(20), default));
        var acknowledgements = 0;
        if (loseFirstAck)
        {
            var endpoints = (List<(MultiPeerDeviceEndpoint Endpoint, CollaborationServer Server)>)typeof(MultiPeerRuntime)
                .GetField("data", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(runtime)!;
            var server = endpoints.Single(item => item.Endpoint.Name == "one").Server;
            server.DisplayCandidateAfterCompletionForTest = () =>
            {
                if (Interlocked.Increment(ref acknowledgements) == 1) throw new IOException("simulated lost acknowledgement");
                return Task.CompletedTask;
            };
        }
        worker.Start();
        Guid? stoppedCleanupCommand = null;
        var workerStopped = false;
        try
        {
            if (modeChanges)
            {
                Interlocked.Increment(ref sharedModeCurrent);
                Interlocked.Increment(ref sharedModeCurrent);
                keyboard.ExternalFocus("one");
                await WaitForFocusHandlerAsync(runtime);
                Assert.Equal(0, hostDevice.Writes);
                Assert.Equal(0, peerDevice.Writes);
                Assert.Equal("host", screens.VisibleDevice("shared"));
                // A retired graph cannot become valid just because a callback
                // later returns true; it requires a new explicit setup.
                Interlocked.Increment(ref sharedModeCurrent);
                keyboard.ExternalFocus("host");
                await WaitForFocusHandlerAsync(runtime);
                keyboard.ExternalFocus("one");
                await WaitForFocusHandlerAsync(runtime);
                Assert.Equal(0, hostDevice.Writes);
                Assert.True(await worker.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(5)));
                return;
            }
            keyboard.ExternalFocus("one");
            var hostCommand = await hostDevice.Written.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await WaitUntilAsync(() => screens.Pending is null, TimeSpan.FromSeconds(5));
            Assert.Null(screens.VisibleDevice("shared"));
            Assert.Equal(15u, hostDevice.Target);
            var firstObservation = await runtime.GetCandidateDisplayObservationAsync("shared", default);
            Assert.NotNull(firstObservation);
            Assert.Equal(hostCommand, firstObservation!.Command.Id);
            Assert.Equal("host", firstObservation.Command.Plan.SourceDevice);
            Assert.Equal("one", firstObservation.Command.TargetDevice);
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => runtime.ConfirmCandidateDisplayObservationAsync(Guid.NewGuid(), "shared", hostCommand, "one", default));
            if (revokeDuringObservationQuery)
            {
                Assert.True(await worker.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(5)));
                workerStopped = true;
                var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                graph.PeerObservationAfterGrantForTest = () => { entered.TrySetResult(); return release.Task; };
                var query = peerClient.GetDisplayObservationsAsync(default);
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.True(await vault.RevokeAsync("one"));
                release.TrySetResult();
                try { Assert.Empty(await query.WaitAsync(TimeSpan.FromSeconds(5))); }
                catch (UnauthorizedAccessException) { }
                Assert.Null(screens.VisibleDevice("shared"));
                return;
            }
            if (networkChangesBeforeConfirm)
            {
                var endpoints = (List<(MultiPeerDeviceEndpoint Endpoint, CollaborationServer Server)>)typeof(MultiPeerRuntime)
                    .GetField("data", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(runtime)!;
                var server = endpoints.Single(item => item.Endpoint.Name == "one").Server;
                var available = true;
                server.DisplayObservationInterfaceForTest = () => available;
                var observation = Assert.Single(await peerClient.GetDisplayObservationsAsync(default));
                server.DisplayCandidateBeforeDispatchForTest = action => { if (action == "display-observation-confirm") available = false; return Task.CompletedTask; };
                await Assert.ThrowsAnyAsync<Exception>(() => peerClient.ConfirmDisplayObservationAsync(observation, "one", default));
                Assert.Null(screens.VisibleDevice("shared"));
                Assert.Equal(1, hostDevice.Writes);
                server.DisplayObservationInterfaceForTest = null;
                server.DisplayCandidateBeforeDispatchForTest = null;
                Assert.Equal("one", await runtime.ConfirmCandidateDisplayObservationAsync(firstObservation.SessionId, "shared", hostCommand, "one", default));
                Assert.True(await worker.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(5)));
                workerStopped = true;
                return;
            }
            if (revokeBeforePeerConfirm)
            {
                var observation = Assert.Single(await peerClient.GetDisplayObservationsAsync(default));
                Assert.True(await worker.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(5)));
                workerStopped = true;
                Assert.True(await vault.RevokeAsync("one"));
                await Assert.ThrowsAnyAsync<Exception>(() => peerClient.ConfirmDisplayObservationAsync(observation, "one", default));
                await Assert.ThrowsAnyAsync<Exception>(() => peerClient.GetDisplayObservationsAsync(default));
                Assert.Null(screens.VisibleDevice("shared"));
                Assert.Equal(1, hostDevice.Writes);
                return;
            }
            if (stopDuringPeerConfirm)
            {
                var observation = Assert.Single(await peerClient.GetDisplayObservationsAsync(default));
                var endpoints = (List<(MultiPeerDeviceEndpoint Endpoint, CollaborationServer Server)>)typeof(MultiPeerRuntime)
                    .GetField("data", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(runtime)!;
                var server = endpoints.Single(item => item.Endpoint.Name == "one").Server;
                var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                server.DisplayCandidateBeforeDispatchForTest = action =>
                {
                    if (action != "display-observation-confirm") return Task.CompletedTask;
                    entered.TrySetResult(); return release.Task;
                };
                var confirm = peerClient.ConfirmDisplayObservationAsync(observation, "one", default);
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                var stop = runtime.StopAsync(default);
                await WaitUntilAsync(() => router.IsClosing, TimeSpan.FromSeconds(5));
                release.TrySetResult();
                await Assert.ThrowsAnyAsync<Exception>(() => confirm.WaitAsync(TimeSpan.FromSeconds(5)));
                await stop.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Null(screens.VisibleDevice("shared"));
                workerStopped = true;
                return;
            }
            if (!loseFirstAck && !modeChangesBeforeReturn && !modeChangesDuringRead && !stopBeforeObservation)
            {
                var vaultGate = (SemaphoreSlim)typeof(MultiDeviceCredentialVault).GetField("gate", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(vault)!;
                var selectionGeneration = 0;
                await vaultGate.WaitAsync();
                Task<string> staleConfirmation;
                try
                {
                    staleConfirmation = runtime.ConfirmCandidateDisplayObservationAsync(firstObservation.SessionId, "shared", hostCommand, "one", default,
                        () => Volatile.Read(ref selectionGeneration) == 0);
                    Assert.False(staleConfirmation.IsCompleted);
                    Interlocked.Increment(ref selectionGeneration);
                }
                finally { vaultGate.Release(); }
                await Assert.ThrowsAsync<InvalidOperationException>(() => staleConfirmation);
                Assert.Null(screens.VisibleDevice("shared"));
            }
            keyboard.ExternalFocus("host");
            await WaitForFocusHandlerAsync(runtime);
            Assert.Equal(0, peerDevice.Writes);
            if (!loseFirstAck && !modeChangesBeforeReturn && !modeChangesDuringRead && !stopBeforeObservation)
            {
                var remote = Assert.Single(await peerClient.GetDisplayObservationsAsync(default));
                Assert.Equal(firstObservation.SessionId, remote.SessionId);
                Assert.Equal(hostCommand, remote.CommandId);
                Assert.Equal("shared", remote.ScreenId);
                await Assert.ThrowsAnyAsync<Exception>(() => otherClient.GetDisplayObservationsAsync(default));
                await Assert.ThrowsAnyAsync<Exception>(() => peerClient.ConfirmDisplayObservationAsync(remote with { CommandId = Guid.NewGuid() }, "one", default));
                await Assert.ThrowsAnyAsync<Exception>(() => peerClient.ConfirmDisplayObservationAsync(remote, "two", default));
                Assert.Null(screens.VisibleDevice("shared"));
                Assert.Equal("one", await peerClient.ConfirmDisplayObservationAsync(remote, "one", default));
                await Assert.ThrowsAnyAsync<Exception>(() => peerClient.ConfirmDisplayObservationAsync(remote, "one", default));
            }
            else Assert.Equal("one", await runtime.ConfirmCandidateDisplayObservationAsync(firstObservation.SessionId, "shared", hostCommand, "one", default));
            Assert.Null(await runtime.GetCandidateDisplayObservationAsync("shared", default));
            await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.ConfirmCandidateDisplayObservationAsync(firstObservation.SessionId, "shared", hostCommand, "one", default));

            // C has its own screen and is not an attachment of the shared one.
            keyboard.ExternalFocus("two");
            await WaitForFocusHandlerAsync(runtime);
            Assert.Equal(1, hostDevice.Writes);
            Assert.Equal(0, peerDevice.Writes);
            if (modeChangesBeforeReturn) Interlocked.Increment(ref sharedModeCurrent);
            if (modeChangesDuringRead) peerDevice.PauseRead = true;
            keyboard.ExternalFocus("host");
            if (modeChangesBeforeReturn)
            {
                await WaitForFocusHandlerAsync(runtime);
                Assert.Equal(0, peerDevice.Writes);
                Assert.Equal("one", screens.VisibleDevice("shared"));
                Assert.True(await worker.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(5)));
                return;
            }
            if (modeChangesDuringRead)
            {
                var pendingRead = await peerDevice.ReadEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Interlocked.Increment(ref sharedModeCurrent);
                peerDevice.ResumeRead.TrySetResult();
                await WaitUntilAsync(() => screens.Pending is null, TimeSpan.FromSeconds(5));
                Assert.Equal(0, peerDevice.Writes);
                Assert.Null(screens.VisibleDevice("shared"));
                Assert.Null(graph.GetUnconfirmedSwitch("shared"));
                await Assert.ThrowsAsync<InvalidOperationException>(() => graph.ConfirmObservedAsync(graph.SessionId, "shared", pendingRead, "one", default));
                Assert.Equal("one", await peerCandidate.ConfirmVisibleAsync(peerCandidate.SessionId, pendingRead, "one", screens));
                Assert.True(await worker.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(5)));
                return;
            }
            var peerCommand = await peerDevice.Written.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await WaitUntilAsync(() => screens.Pending is null, TimeSpan.FromSeconds(5));
            Assert.Null(screens.VisibleDevice("shared"));
            Assert.Equal(17u, peerDevice.Target);
            if (loseFirstAck) await WaitUntilAsync(() => Volatile.Read(ref acknowledgements) >= 2, TimeSpan.FromSeconds(5));
            if (stopBeforeObservation)
            {
                stoppedCleanupCommand = peerCommand;
                Assert.True(await worker.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(5)));
                workerStopped = true;
                await Assert.ThrowsAnyAsync<Exception>(() => runtime.StopAsync(default));
                Assert.Null(screens.Pending);
                var cleanup = Assert.Single(await runtime.GetCandidateDisplayStopObservationsAsync(default));
                Assert.Equal(graph.SessionId, cleanup.SessionId);
                Assert.Equal("shared", cleanup.Command.Plan.ScreenId);
                Assert.Equal(peerCommand, cleanup.Command.Id);
                Assert.Equal("one", cleanup.Command.Plan.SourceDevice);
            }
            var returnObservation = await runtime.GetCandidateDisplayObservationAsync("shared", default);
            Assert.NotNull(returnObservation);
            Assert.Equal(peerCommand, returnObservation!.Command.Id);
            Assert.Equal("one", returnObservation.Command.Plan.SourceDevice);
            Assert.Equal("host", returnObservation.Command.TargetDevice);
            await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.ConfirmCandidateDisplayObservationAsync(returnObservation.SessionId, "shared", hostCommand, "host", default));
            if (!loseFirstAck && !modeChangesBeforeReturn && !modeChangesDuringRead && !stopBeforeObservation)
            {
                var vaultGate = (SemaphoreSlim)typeof(MultiDeviceCredentialVault).GetField("gate", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(vault)!;
                var selectionGeneration = 0;
                await vaultGate.WaitAsync();
                Task<string> staleConfirmation;
                try
                {
                    staleConfirmation = runtime.ConfirmCandidateDisplayObservationAsync(returnObservation.SessionId, "shared", peerCommand, "host", default,
                        () => Volatile.Read(ref selectionGeneration) == 0);
                    Assert.False(staleConfirmation.IsCompleted);
                    Interlocked.Increment(ref selectionGeneration);
                }
                finally { vaultGate.Release(); }
                await Assert.ThrowsAsync<InvalidOperationException>(() => staleConfirmation);
                Assert.Null(screens.VisibleDevice("shared"));
            }
            Assert.Equal("host", await runtime.ConfirmCandidateDisplayObservationAsync(returnObservation.SessionId, "shared", peerCommand, "host", default));
            stoppedCleanupCommand = null;
            Assert.Null(await runtime.GetCandidateDisplayObservationAsync("shared", default));
            Assert.Empty(await runtime.GetCandidateDisplayStopObservationsAsync(default));
            Assert.Equal(1, peerDevice.Writes);
            // An ACK can have reached the server while its reply is still in
            // flight; stopping may need one more receipt-only reconciliation.
            if (!workerStopped)
            {
                workerStopped = await worker.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(5));
                if (!workerStopped) workerStopped = await worker.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(5));
                Assert.True(workerStopped);
            }
            await runtime.StopAsync(default);
            Assert.Null(await runtime.GetCandidateDisplayObservationAsync("shared", default));
            await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.ConfirmCandidateDisplayObservationAsync(returnObservation.SessionId, "shared", peerCommand, "host", default));
        }
        finally
        {
            if (!workerStopped) await worker.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(5));
            if (stoppedCleanupCommand is { } outstanding && screens.Pending is null && screens.VisibleDevice("shared") is null)
                await peerCandidate.ConfirmVisibleAsync(peerCandidate.SessionId, outstanding, "host", screens);
            if (screens.Pending is null) await runtime.StopAsync(default);
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        using var deadline = new CancellationTokenSource(timeout);
        while (!condition()) await Task.Delay(10, deadline.Token);
    }

    private static async Task WaitForFocusHandlerAsync(MultiPeerRuntime runtime)
    {
        var manager = typeof(MultiPeerRuntime).GetField("previewManager", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(runtime)!;
        var gate = (SemaphoreSlim)typeof(MultiPeerPreviewManager).GetField("gate", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(manager)!;
        await gate.WaitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        gate.Release();
    }

    private sealed class RoundTripDevice(uint current, Func<MultiScreenDisplayState> getScreens, string localMonitor = "host-monitor") : IMultiPeerDisplayDevice
    {
        internal readonly TaskCompletionSource<Guid> Written = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource<Guid> ReadEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource ResumeRead = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool PauseRead;
        internal int Writes;
        internal uint Target;
        public bool IsBoundToLocalScreen(string screen, string local) => screen == "shared" && local == localMonitor;
        public async Task<DisplayInputObservation> ReadAsync(string monitor, CancellationToken ct)
        {
            if (PauseRead)
            {
                ReadEntered.TrySetResult(getScreens().Pending?.Id ?? throw new InvalidOperationException("missing pending switch"));
                await ResumeRead.Task.WaitAsync(ct);
            }
            return new DisplayInputObservation(current, true);
        }
        public Task<DisplaySwitchOutcome> WriteAsync(string monitor, uint input, CancellationToken ct)
        {
            Interlocked.Increment(ref Writes); Target = input;
            Written.TrySetResult(getScreens().Pending?.Id ?? throw new InvalidOperationException("missing pending switch"));
            return Task.FromResult(new DisplaySwitchOutcome("acceptedUnverified"));
        }
    }
}
#endif
