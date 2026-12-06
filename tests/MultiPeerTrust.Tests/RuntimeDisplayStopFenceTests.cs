using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using DesktopToolbox.DeskLink;
using DesktopToolbox.DeskLink.Coordination;
using NianLink.Windows;

namespace MultiPeerTrust.Tests;

public sealed partial class VaultTests
{
    [Fact]
    public async Task RuntimeStopDuringLocalReadPreventsLaterWrite()
    {
        using var folder = new Fixture();
        await using var vault = await MultiDeviceCredentialVault.OpenAsync(folder.Path, new WindowsCredentialProtector());
        var token = Convert.FromBase64String(await vault.AddConfirmedAsync("one", new string('2', 64)));
        var config = StopFenceConfiguration(token); CryptographicOperations.ZeroMemory(token);
        var topology = MultiScreenTopology.Create("host", ["one"], config.Screens);
        var screens = new MultiScreenDisplayState(topology); screens.ConfirmVisible("shared", "host");
        var guard = new MultiPeerDisplayCommandGuard("shared", [15u, 17u]);
        var device = new StopFenceDevice();
        var router = new GrantBoundScreenRouter(vault, config, _ => new LocalScreenExecutor(guard.Epoch, "host-screen", new(guard, device)),
            new Dictionary<string, GrantBoundDisplayCandidate>());
        await using var runtime = MultiPeerRuntime.CreateForLoopbackDisplayGraphCandidate(vault, Path.Combine(folder.Path, "runtime"), "host",
            _ => new StatefulKeyboard(), k => new CandidateDisplaySession(new MultiScreenDisplayCoordinator(topology, screens, k.GetStateAsync, router, TimeSpan.FromSeconds(2)), router));
        await runtime.StartAsync(vault.GetTrustedDevices(), default);
        var command = screens.Begin("shared", "one", "one", 1)!;
        var operation = router.ExecuteAsync(command);
        await device.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.StopAsync(default));
        device.Resume.TrySetResult();
        var outcome = await operation.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal("failed", outcome.Status);
        Assert.Equal(0, device.Writes);
        screens.Complete(command.Id, outcome.Status);
    }

    [Fact]
    public async Task RuntimeStopBlocksQueuedRemoteDispatchButPreservesTerminalAck()
    {
        using var folder = new Fixture();
        await using var vault = await MultiDeviceCredentialVault.OpenAsync(folder.Path, new WindowsCredentialProtector());
        var token = Convert.FromBase64String(await vault.AddConfirmedAsync("one", new string('2', 64)));
        var config = StopFenceConfiguration(token);
        var topology = MultiScreenTopology.Create("host", ["one"], config.Screens);
        var screens = new MultiScreenDisplayState(topology); screens.ConfirmVisible("shared", "one");
        var epoch = Guid.NewGuid();
        var candidate = GrantBoundDisplayCandidate.Create(vault, config, "shared", "one", epoch);
        var router = new GrantBoundScreenRouter(vault, config, _ => null,
            new Dictionary<string, GrantBoundDisplayCandidate> { ["one"] = candidate });
        await using var runtime = MultiPeerRuntime.CreateForLoopbackDisplayGraphCandidate(vault, Path.Combine(folder.Path, "runtime"), "host",
            _ => new StatefulKeyboard(), k => new CandidateDisplaySession(new MultiScreenDisplayCoordinator(topology, screens, k.GetStateAsync, router, TimeSpan.FromSeconds(2)), router));
        await runtime.StartAsync(vault.GetTrustedDevices(), default);
        var command = screens.Begin("shared", "host", "host", 1)!;
        var operation = router.ExecuteAsync(command);
        var delivered = await candidate.DeliverAsync(candidate.SessionId, epoch, token);
        Assert.NotNull(delivered);
        await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.StopAsync(default));
        Assert.Equal("unknown", await candidate.InspectReceiptAsync(candidate.SessionId, command.Id, token));
        await candidate.CompleteAsync(candidate.SessionId, command.Id, "failed", token);
        var outcome = await operation.WaitAsync(TimeSpan.FromSeconds(3));
        screens.Complete(command.Id, outcome.Status);
        Assert.Equal("acknowledged", await candidate.InspectReceiptAsync(candidate.SessionId, command.Id, token));
        await candidate.ConfirmVisibleAsync(candidate.SessionId, command.Id, "one", screens);
        CryptographicOperations.ZeroMemory(token);
    }

    [Fact]
    public async Task RuntimeStopFencesRemoteDispatchWaitingForVault()
    {
        using var folder = new Fixture();
        await using var vault = await MultiDeviceCredentialVault.OpenAsync(folder.Path, new WindowsCredentialProtector());
        var token = Convert.FromBase64String(await vault.AddConfirmedAsync("one", new string('2', 64)));
        var config = StopFenceConfiguration(token);
        var topology = MultiScreenTopology.Create("host", ["one"], config.Screens);
        var screens = new MultiScreenDisplayState(topology); screens.ConfirmVisible("shared", "one");
        var candidate = GrantBoundDisplayCandidate.Create(vault, config, "shared", "one", Guid.NewGuid());
        var router = new GrantBoundScreenRouter(vault, config, _ => null, new Dictionary<string, GrantBoundDisplayCandidate> { ["one"] = candidate });
        await using var runtime = MultiPeerRuntime.CreateForLoopbackDisplayGraphCandidate(vault, Path.Combine(folder.Path, "runtime"), "host",
            _ => new StatefulKeyboard(), k => new CandidateDisplaySession(new MultiScreenDisplayCoordinator(topology, screens, k.GetStateAsync, router, TimeSpan.FromSeconds(2)), router));
        await runtime.StartAsync(vault.GetTrustedDevices(), default);
        var command = screens.Begin("shared", "host", "host", 1)!;
        var vaultGate = (SemaphoreSlim)typeof(MultiDeviceCredentialVault).GetField("gate", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(vault)!;
        await vaultGate.WaitAsync();
        Task<DisplaySwitchOutcome> operation;
        try
        {
            operation = router.ExecuteAsync(command);
            Assert.False(operation.IsCompleted);
            await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.StopAsync(default));
        }
        finally { vaultGate.Release(); }
        Assert.Equal("notAttempted", (await operation.WaitAsync(TimeSpan.FromSeconds(3))).Status);
        screens.CancelBeforeDispatch(command.Id);
        CryptographicOperations.ZeroMemory(token);
    }

    [Fact]
    public async Task RuntimeStopBlocksAlreadyQueuedButUndeliveredRequest()
    {
        using var folder = new Fixture();
        await using var vault = await MultiDeviceCredentialVault.OpenAsync(folder.Path, new WindowsCredentialProtector());
        var token = Convert.FromBase64String(await vault.AddConfirmedAsync("one", new string('2', 64)));
        var config = StopFenceConfiguration(token);
        var topology = MultiScreenTopology.Create("host", ["one"], config.Screens);
        var screens = new MultiScreenDisplayState(topology); screens.ConfirmVisible("shared", "one");
        var epoch = Guid.NewGuid();
        var candidate = GrantBoundDisplayCandidate.Create(vault, config, "shared", "one", epoch);
        var router = new GrantBoundScreenRouter(vault, config, _ => null, new Dictionary<string, GrantBoundDisplayCandidate> { ["one"] = candidate });
        await using var runtime = MultiPeerRuntime.CreateForLoopbackDisplayGraphCandidate(vault, Path.Combine(folder.Path, "runtime"), "host",
            _ => new StatefulKeyboard(), k => new CandidateDisplaySession(new MultiScreenDisplayCoordinator(topology, screens, k.GetStateAsync, router, TimeSpan.FromSeconds(2)), router));
        await runtime.StartAsync(vault.GetTrustedDevices(), default);
        var command = screens.Begin("shared", "host", "host", 1)!;
        var operation = router.ExecuteAsync(command);
        Assert.False(operation.IsCompleted);
        await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.StopAsync(default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => candidate.DeliverAsync(candidate.SessionId, epoch, token));
        Assert.True(await candidate.TryRetireAsync(candidate.SessionId));
        Assert.Equal("notAttempted", (await operation.WaitAsync(TimeSpan.FromSeconds(3))).Status);
        screens.CancelBeforeDispatch(command.Id);
        CryptographicOperations.ZeroMemory(token);
    }

    private static MultiScreenConfiguration StopFenceConfiguration(byte[] token) =>
        new("host", [new("one", Convert.ToHexString(SHA256.HashData(token)))],
            [new("shared", false, [new("host", "host-screen", 15), new("one", "peer-screen", 17)]) { AutoSwitchEnabled = true }]);

    private sealed class StopFenceDevice : IMultiPeerDisplayDevice
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Writes { get; private set; }
        public async Task<DisplayInputObservation> ReadAsync(string monitor, CancellationToken ct)
        { Entered.TrySetResult(); await Resume.Task.WaitAsync(ct); return new(15, true); }
        public Task<DisplaySwitchOutcome> WriteAsync(string monitor, uint input, CancellationToken ct)
        { Writes++; return Task.FromResult(new DisplaySwitchOutcome("acceptedUnverified")); }
    }
}
