using System.Security.Cryptography;
using System.IO;
using System.Reflection;
using DesktopToolbox.DeskLink;
using DesktopToolbox.DeskLink.Coordination;
using NianLink.Windows;

namespace MultiPeerTrust.Tests;

public sealed partial class VaultTests
{
    [Fact]
    public async Task LocalObservationWaitsForDriverAndCoordinatorThenConsumesCommand()
    {
        using var folder = new Fixture();
        await using var vault = await MultiDeviceCredentialVault.OpenAsync(folder.Path, new WindowsCredentialProtector());
        var token = Convert.FromBase64String(await vault.AddConfirmedAsync("peer", new string('2', 64)));
        var config = new MultiScreenConfiguration("host", [new("peer", Convert.ToHexString(SHA256.HashData(token)))],
            [new("shared", false, [new("host", "host-screen", 15), new("peer", "peer-screen", 17)]) { AutoSwitchEnabled = true }]);
        CryptographicOperations.ZeroMemory(token);
        var topology = MultiScreenTopology.Create("host", ["peer"], config.Screens);
        var screens = new MultiScreenDisplayState(topology);
        screens.ConfirmVisible("shared", "host");
        var command = screens.Begin("shared", "peer", "peer", 1)!;
        var device = new LocalObservationDevice();
        var guard = new MultiPeerDisplayCommandGuard("shared", [15u, 17u]);
        var router = new GrantBoundScreenRouter(vault, config, _ => new LocalScreenExecutor(guard.Epoch, "host-screen", new(guard, device)),
            new Dictionary<string, GrantBoundDisplayCandidate>());
        var operation = router.ExecuteAsync(command);
        await device.WriteEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await Assert.ThrowsAsync<InvalidOperationException>(() => router.ConfirmLocalVisibleAsync(router.SessionId, command.Id, "host", screens));
        device.ContinueWrite.TrySetResult();
        Assert.Equal("acceptedUnverified", (await operation).Status);
        await Assert.ThrowsAsync<InvalidOperationException>(() => router.ConfirmLocalVisibleAsync(router.SessionId, command.Id, "host", screens));
        screens.Complete(command.Id, "acceptedUnverified");
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => router.ConfirmLocalVisibleAsync(Guid.NewGuid(), command.Id, "peer", screens));
        Assert.Equal("peer", await router.ConfirmLocalVisibleAsync(router.SessionId, command.Id, "peer", screens));
        Assert.Equal("peer", screens.VisibleDevice("shared"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => router.ConfirmLocalVisibleAsync(router.SessionId, command.Id, "host", screens));
    }

    [Fact]
    public async Task LocalObservationRejectsRevokedGrantAndExpiredSession()
    {
        using var folder = new Fixture();
        await using var vault = await MultiDeviceCredentialVault.OpenAsync(folder.Path, new WindowsCredentialProtector());
        var token = Convert.FromBase64String(await vault.AddConfirmedAsync("peer", new string('2', 64)));
        var config = new MultiScreenConfiguration("host", [new("peer", Convert.ToHexString(SHA256.HashData(token)))],
            [new("shared", false, [new("host", "host-screen", 15), new("peer", "peer-screen", 17)]) { AutoSwitchEnabled = true }]);
        CryptographicOperations.ZeroMemory(token);
        var topology = MultiScreenTopology.Create("host", ["peer"], config.Screens);
        var screens = new MultiScreenDisplayState(topology);
        screens.ConfirmVisible("shared", "host");
        var command = screens.Begin("shared", "peer", "peer", 1)!;
        var guard = new MultiPeerDisplayCommandGuard("shared", [15u, 17u]);
        var device = new LocalObservationDevice();
        device.ContinueWrite.TrySetResult();
        var router = new GrantBoundScreenRouter(vault, config, _ => new LocalScreenExecutor(guard.Epoch, "host-screen", new(guard, device)),
            new Dictionary<string, GrantBoundDisplayCandidate>());
        Assert.Equal("acceptedUnverified", (await router.ExecuteAsync(command)).Status);
        screens.Complete(command.Id, "acceptedUnverified");
        await vault.RevokeAsync("peer");
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => router.ConfirmLocalVisibleAsync(router.SessionId, command.Id, "peer", screens));
        Assert.Null(screens.VisibleDevice("shared"));
        await router.CloseLocalRecoveryAsync(router.SessionId);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => router.ConfirmLocalVisibleAsync(router.SessionId, command.Id, "peer", screens));
    }

    [Fact]
    public async Task LocalObservationRejectsWrongStateAndConsumesOnlyOneConcurrentAnswer()
    {
        using var folder = new Fixture();
        await using var vault = await MultiDeviceCredentialVault.OpenAsync(folder.Path, new WindowsCredentialProtector());
        var token = Convert.FromBase64String(await vault.AddConfirmedAsync("peer", new string('2', 64)));
        var config = new MultiScreenConfiguration("host", [new("peer", Convert.ToHexString(SHA256.HashData(token)))],
            [new("shared", false, [new("host", "host-screen", 15), new("peer", "peer-screen", 17)]) { AutoSwitchEnabled = true }]);
        CryptographicOperations.ZeroMemory(token);
        var topology = MultiScreenTopology.Create("host", ["peer"], config.Screens);
        var screens = new MultiScreenDisplayState(topology);
        screens.ConfirmVisible("shared", "host");
        var command = screens.Begin("shared", "peer", "peer", 1)!;
        var guard = new MultiPeerDisplayCommandGuard("shared", [15u, 17u]);
        var device = new LocalObservationDevice();
        device.ContinueWrite.TrySetResult();
        var router = new GrantBoundScreenRouter(vault, config, _ => new LocalScreenExecutor(guard.Epoch, "host-screen", new(guard, device)),
            new Dictionary<string, GrantBoundDisplayCandidate>());
        Assert.Equal("acceptedUnverified", (await router.ExecuteAsync(command)).Status);
        screens.Complete(command.Id, "acceptedUnverified");
        var changed = config.Screens.Single() with { Attachments =
            [new("host", "host-screen", 15), new("peer", "changed-screen", 17)] };
        var otherScreens = new MultiScreenDisplayState(MultiScreenTopology.Create("host", ["peer"], [changed]));
        otherScreens.ConfirmVisible("shared", "host");
        var other = otherScreens.Begin("shared", "peer", "peer", 1)!;
        otherScreens.Complete(other.Id, "acceptedUnverified");
        await Assert.ThrowsAsync<InvalidOperationException>(() => router.ConfirmLocalVisibleAsync(router.SessionId, command.Id, "peer", otherScreens));
        Assert.Null(screens.VisibleDevice("shared"));
        async Task<string> Confirm(string deviceName)
        {
            try { return await router.ConfirmLocalVisibleAsync(router.SessionId, command.Id, deviceName, screens); }
            catch (InvalidOperationException) { return "stale"; }
        }
        var results = await Task.WhenAll(Task.Run(() => Confirm("host")), Task.Run(() => Confirm("peer")));
        Assert.Single(results, value => value == "stale");
        Assert.Contains(screens.VisibleDevice("shared"), results);
    }

    [Fact]
    public async Task LocalObservationRejectsSameCommandWithDifferentAttachmentTopology()
    {
        using var folder = new Fixture();
        await using var vault = await MultiDeviceCredentialVault.OpenAsync(folder.Path, new WindowsCredentialProtector());
        var token = Convert.FromBase64String(await vault.AddConfirmedAsync("peer", new string('2', 64)));
        var config = new MultiScreenConfiguration("host", [new("peer", Convert.ToHexString(SHA256.HashData(token)))],
            [new("shared", false, [new("host", "host-screen", 15), new("peer", "peer-screen", 17)]) { AutoSwitchEnabled = true }]);
        CryptographicOperations.ZeroMemory(token);
        var changed = config.Screens.Single() with { Attachments =
            [new("host", "host-screen", 15), new("peer", "changed-screen", 17)] };
        var screens = new MultiScreenDisplayState(MultiScreenTopology.Create("host", ["peer"], [changed]));
        screens.ConfirmVisible("shared", "host");
        var command = screens.Begin("shared", "peer", "peer", 1)!;
        var guard = new MultiPeerDisplayCommandGuard("shared", [15u, 17u]);
        var device = new LocalObservationDevice(); device.ContinueWrite.TrySetResult();
        var router = new GrantBoundScreenRouter(vault, config, _ => new LocalScreenExecutor(guard.Epoch, "host-screen", new(guard, device)),
            new Dictionary<string, GrantBoundDisplayCandidate>());
        Assert.Equal("acceptedUnverified", (await router.ExecuteAsync(command)).Status);
        screens.Complete(command.Id, "acceptedUnverified");
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => router.ConfirmLocalVisibleAsync(router.SessionId, command.Id, "peer", screens));
        Assert.Null(screens.VisibleDevice("shared"));
    }

    [Fact]
    public async Task ClosingLocalSessionDuringWriteNeverReopensConfirmation()
    {
        using var folder = new Fixture();
        await using var vault = await MultiDeviceCredentialVault.OpenAsync(folder.Path, new WindowsCredentialProtector());
        var token = Convert.FromBase64String(await vault.AddConfirmedAsync("peer", new string('2', 64)));
        var config = new MultiScreenConfiguration("host", [new("peer", Convert.ToHexString(SHA256.HashData(token)))],
            [new("shared", false, [new("host", "host-screen", 15), new("peer", "peer-screen", 17)]) { AutoSwitchEnabled = true }]);
        CryptographicOperations.ZeroMemory(token);
        var topology = MultiScreenTopology.Create("host", ["peer"], config.Screens);
        var screens = new MultiScreenDisplayState(topology);
        screens.ConfirmVisible("shared", "host");
        var command = screens.Begin("shared", "peer", "peer", 1)!;
        var guard = new MultiPeerDisplayCommandGuard("shared", [15u, 17u]);
        var device = new LocalObservationDevice();
        var router = new GrantBoundScreenRouter(vault, config, _ => new LocalScreenExecutor(guard.Epoch, "host-screen", new(guard, device)),
            new Dictionary<string, GrantBoundDisplayCandidate>());
        var work = router.ExecuteAsync(command);
        await device.WriteEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await router.CloseLocalRecoveryAsync(router.SessionId);
        device.ContinueWrite.TrySetResult();
        Assert.Equal("acceptedUnverified", (await work).Status);
        screens.Complete(command.Id, "acceptedUnverified");
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => router.ConfirmLocalVisibleAsync(router.SessionId, command.Id, "peer", screens));
        Assert.Null(screens.VisibleDevice("shared"));
    }

    [Fact]
    public async Task LocalCandidateDoesNotTrustDriverClaimAsPhysicalObservation()
    {
        using var folder = new Fixture();
        await using var vault = await MultiDeviceCredentialVault.OpenAsync(folder.Path, new WindowsCredentialProtector());
        var token = Convert.FromBase64String(await vault.AddConfirmedAsync("peer", new string('2', 64)));
        var config = new MultiScreenConfiguration("host", [new("peer", Convert.ToHexString(SHA256.HashData(token)))],
            [new("shared", false, [new("host", "host-screen", 15), new("peer", "peer-screen", 17)]) { AutoSwitchEnabled = true }]);
        CryptographicOperations.ZeroMemory(token);
        var screens = new MultiScreenDisplayState(MultiScreenTopology.Create("host", ["peer"], config.Screens));
        screens.ConfirmVisible("shared", "host");
        var command = screens.Begin("shared", "peer", "peer", 1)!;
        var guard = new MultiPeerDisplayCommandGuard("shared", [15u, 17u]);
        var device = new LocalObservationDevice { Status = "verified" }; device.ContinueWrite.TrySetResult();
        var router = new GrantBoundScreenRouter(vault, config, _ => new LocalScreenExecutor(guard.Epoch, "host-screen", new(guard, device)),
            new Dictionary<string, GrantBoundDisplayCandidate>());
        var outcome = await router.ExecuteAsync(command);
        Assert.Equal("acceptedUnverified", outcome.Status);
        screens.Complete(command.Id, outcome.Status);
        Assert.Null(screens.VisibleDevice("shared"));
        Assert.Equal("peer", await router.ConfirmLocalVisibleAsync(router.SessionId, command.Id, "peer", screens));
    }

    [Fact]
    public async Task RuntimeStopInvalidatesLocalRecoveryForItsGraph()
    {
        using var folder = new Fixture();
        await using var vault = await MultiDeviceCredentialVault.OpenAsync(folder.Path, new WindowsCredentialProtector());
        var token = Convert.FromBase64String(await vault.AddConfirmedAsync("one", new string('2', 64)));
        var config = new MultiScreenConfiguration("host", [new("one", Convert.ToHexString(SHA256.HashData(token)))],
            [new("shared", false, [new("host", "host-screen", 15), new("one", "peer-screen", 17)]) { AutoSwitchEnabled = true }]);
        CryptographicOperations.ZeroMemory(token);
        var topology = MultiScreenTopology.Create("host", ["one"], config.Screens);
        var screens = new MultiScreenDisplayState(topology); screens.ConfirmVisible("shared", "host");
        var guard = new MultiPeerDisplayCommandGuard("shared", [15u, 17u]);
        var device = new LocalObservationDevice(); device.ContinueWrite.TrySetResult();
        var router = new GrantBoundScreenRouter(vault, config, _ => new LocalScreenExecutor(guard.Epoch, "host-screen", new(guard, device)),
            new Dictionary<string, GrantBoundDisplayCandidate>());
        await using var runtime = MultiPeerRuntime.CreateForLoopbackDisplayGraphCandidate(vault, Path.Combine(folder.Path, "runtime"), "host",
            _ => new StatefulKeyboard(), k => new CandidateDisplaySession(new MultiScreenDisplayCoordinator(topology, screens, k.GetStateAsync, router, TimeSpan.FromSeconds(2)), router));
        await runtime.StartAsync(vault.GetTrustedDevices(), default);
        var command = screens.Begin("shared", "one", "one", 1)!;
        var outcome = await router.ExecuteAsync(command);
        Assert.Equal("acceptedUnverified", outcome.Status); screens.Complete(command.Id, outcome.Status);
        await runtime.StopAsync(default);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => router.ConfirmLocalVisibleAsync(router.SessionId, command.Id, "one", screens));
        Assert.Null(screens.VisibleDevice("shared"));
    }

    [Fact]
    public async Task RuntimeStopFencesLocalConfirmationAlreadyWaitingForVault()
    {
        using var folder = new Fixture();
        await using var vault = await MultiDeviceCredentialVault.OpenAsync(folder.Path, new WindowsCredentialProtector());
        var token = Convert.FromBase64String(await vault.AddConfirmedAsync("one", new string('2', 64)));
        var config = new MultiScreenConfiguration("host", [new("one", Convert.ToHexString(SHA256.HashData(token)))],
            [new("shared", false, [new("host", "host-screen", 15), new("one", "peer-screen", 17)]) { AutoSwitchEnabled = true }]);
        CryptographicOperations.ZeroMemory(token);
        var topology = MultiScreenTopology.Create("host", ["one"], config.Screens);
        var screens = new MultiScreenDisplayState(topology); screens.ConfirmVisible("shared", "host");
        var guard = new MultiPeerDisplayCommandGuard("shared", [15u, 17u]);
        var device = new LocalObservationDevice(); device.ContinueWrite.TrySetResult();
        var router = new GrantBoundScreenRouter(vault, config, _ => new LocalScreenExecutor(guard.Epoch, "host-screen", new(guard, device)),
            new Dictionary<string, GrantBoundDisplayCandidate>());
        await using var runtime = MultiPeerRuntime.CreateForLoopbackDisplayGraphCandidate(vault, Path.Combine(folder.Path, "runtime"), "host",
            _ => new StatefulKeyboard(), k => new CandidateDisplaySession(new MultiScreenDisplayCoordinator(topology, screens, k.GetStateAsync, router, TimeSpan.FromSeconds(2)), router));
        await runtime.StartAsync(vault.GetTrustedDevices(), default);
        var command = screens.Begin("shared", "one", "one", 1)!;
        var outcome = await router.ExecuteAsync(command); screens.Complete(command.Id, outcome.Status);
        var vaultGate = (SemaphoreSlim)typeof(MultiDeviceCredentialVault).GetField("gate", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(vault)!;
        await vaultGate.WaitAsync();
        Task<string> confirmation;
        try
        {
            confirmation = router.ConfirmLocalVisibleAsync(router.SessionId, command.Id, "one", screens);
            Assert.False(confirmation.IsCompleted);
            await runtime.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally { vaultGate.Release(); }
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => confirmation);
        Assert.Null(screens.VisibleDevice("shared"));
    }

    [Fact]
    public async Task UnconfirmedLocalDriverCannotBeConfirmedOrReplayEvenAfterLateExit()
    {
        using var folder = new Fixture();
        await using var vault = await MultiDeviceCredentialVault.OpenAsync(folder.Path, new WindowsCredentialProtector());
        var token = Convert.FromBase64String(await vault.AddConfirmedAsync("peer", new string('2', 64)));
        var config = new MultiScreenConfiguration("host", [new("peer", Convert.ToHexString(SHA256.HashData(token)))],
            [new("shared", false, [new("host", "host-screen", 15), new("peer", "peer-screen", 17)]) { AutoSwitchEnabled = true }]);
        CryptographicOperations.ZeroMemory(token);
        var topology = MultiScreenTopology.Create("host", ["peer"], config.Screens);
        var screens = new MultiScreenDisplayState(topology); screens.ConfirmVisible("shared", "host");
        var guard = new MultiPeerDisplayCommandGuard("shared", [15u, 17u]);
        var device = new UnconfirmedLocalDevice();
        var router = new GrantBoundScreenRouter(vault, config, _ => new LocalScreenExecutor(guard.Epoch, "host-screen", new(guard, device)),
            new Dictionary<string, GrantBoundDisplayCandidate>());
        var keyboard = new DeskLinkState { ProcessState = DeskLinkProcessState.Running, NativeControlAvailable = true, ActiveComputer = "peer", Revision = 1 };
        var coordinator = new MultiScreenDisplayCoordinator(topology, screens, _ => Task.FromResult(keyboard), router, TimeSpan.FromSeconds(2));
        Assert.Equal("failed", (await coordinator.ApplyAsync("peer", default)).Status);
        var pending = Assert.IsType<MultiScreenPendingSwitch>(screens.Pending);
        await Assert.ThrowsAsync<InvalidOperationException>(() => router.ConfirmLocalVisibleAsync(router.SessionId, pending.Id, "peer", screens));
        device.ChildExited = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => router.ConfirmLocalVisibleAsync(router.SessionId, pending.Id, "peer", screens));
        Assert.Equal("failed", (await coordinator.ApplyAsync("peer", default)).Status);
        Assert.NotNull(screens.Pending); Assert.Equal(1, device.Writes);
    }

    private sealed class UnconfirmedLocalDevice : IMultiPeerDisplayDevice, IDisplayOperationLifetime
    {
        public bool ChildExited { get; set; }
        public bool HasUnresolvedOperation => Writes != 0 && !ChildExited;
        public int Writes { get; private set; }
        public Task<DisplayInputObservation> ReadAsync(string monitor, CancellationToken ct) => Task.FromResult(new DisplayInputObservation(15, true));
        public Task<DisplaySwitchOutcome> WriteAsync(string monitor, uint input, CancellationToken ct)
        { Writes++; throw new IOException("模拟 helper 退出尚未确认"); }
    }

    private sealed class LocalObservationDevice : IMultiPeerDisplayDevice
    {
        public string Status { get; init; } = "acceptedUnverified";
        public TaskCompletionSource WriteEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ContinueWrite { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<DisplayInputObservation> ReadAsync(string monitor, CancellationToken ct) => Task.FromResult(new DisplayInputObservation(15, true));
        public async Task<DisplaySwitchOutcome> WriteAsync(string monitor, uint input, CancellationToken ct)
        {
            WriteEntered.TrySetResult();
            await ContinueWrite.Task.WaitAsync(ct);
            return new(Status);
        }
    }
}
