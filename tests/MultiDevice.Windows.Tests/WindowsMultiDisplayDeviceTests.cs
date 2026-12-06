using System.IO;
using System.Text.Json;
using DesktopToolbox.Windows.DeskSwitch;
using DesktopToolbox.DeskLink.Coordination;
using DesktopToolbox.DeskLink;

namespace MultiDevice.Windows.Tests;

public sealed class WindowsMultiDisplayDeviceTests
{
    [Fact]
    public async Task ConcurrentRequestDuringHealthyHelperDoesNotPermanentlyBlockExecutor()
    {
        var root = Path.Combine(Path.GetTempPath(), "nian-display-active-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        var path = Path.Combine(root, "desk-switch.json");
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(new DeskSwitchSettings { MonitorId = "monitor", LocalInput = 15, RemoteInput = 16, LinkDisplay = true }, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        try
        {
            var bridge = new BlockingHealthyBridge();
            var device = new WindowsMultiDisplayDevice(bridge, "shared", "monitor", (_, _, _) => Task.FromResult(path), () => true);
            var guard = new MultiPeerDisplayCommandGuard("shared", [15u, 16u]);
            var executor = new MultiPeerDisplayExecutor(guard, device);
            var command = new MultiPeerDisplayRequest(Guid.NewGuid(), guard.Epoch, "shared", 15, 16, 1, DateTimeOffset.UtcNow.AddSeconds(8));
            var first = executor.ExecuteAsync(command);
            await bridge.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal("failed", (await executor.ExecuteAsync(command with { Id = Guid.NewGuid(), Revision = 2 })).Status);
            bridge.Release.TrySetResult();
            Assert.Equal("acceptedUnverified", (await first).Status);
            Assert.False(executor.HasUnresolvedOperation);
            Assert.Equal("acceptedUnverified", (await executor.ExecuteAsync(command with { Id = Guid.NewGuid(), Revision = 3 })).Status);
            Assert.Equal(2, bridge.Writes);
        }
        finally { File.Delete(path); Directory.Delete(root); }
    }

    private sealed class BlockingHealthyBridge : IDisplayBridge, IDisplayOperationLifetime
    {
        private int active;
        public bool HasUnresolvedOperation => Volatile.Read(ref active) != 0;
        public int Writes { get; private set; }
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<DisplayMonitorInfo[]> ListAsync(CancellationToken ct) => Task.FromResult(new[]
            { new DisplayMonitorInfo("monitor", "Monitor", 15, [new(15, "DP 1"), new(16, "DP 2")], true, "") });
        public async Task ApplyAsync(string path, string target, bool test, CancellationToken ct)
        {
            Writes++; Interlocked.Exchange(ref active, 1); Entered.TrySetResult();
            try { await Release.Task.WaitAsync(ct); }
            finally { Interlocked.Exchange(ref active, 0); }
        }
    }

    [Fact]
    public async Task UnconfirmedOwnedBridgeExitKeepsLocalScreenPendingAndPreventsAnotherWrite()
    {
        var root = Path.Combine(Path.GetTempPath(), "nian-display-exit-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        var path = Path.Combine(root, "desk-switch.json");
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(new DeskSwitchSettings { MonitorId = "monitor", LocalInput = 15, RemoteInput = 16, LinkDisplay = true }, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        try
        {
            var bridge = new PendingExitBridge();
            var device = new WindowsMultiDisplayDevice(bridge, "shared", "monitor", (_, _, _) => Task.FromResult(path), () => true);
            var guard = new MultiPeerDisplayCommandGuard("shared", [15u, 16u]);
            var executor = new MultiPeerDisplayExecutor(guard, device);
            var topology = MultiScreenTopology.Create("host", ["peer"], [new MultiScreenDefinition("shared", false,
                [new("host", "monitor", 15), new("peer", "peer-monitor", 16)]) { AutoSwitchEnabled = true }]);
            var state = new MultiScreenDisplayState(topology); state.ConfirmVisible("shared", "host");
            var router = new MultiScreenDeviceRouter("host", _ => new LocalScreenExecutor(guard.Epoch, "monitor", executor), _ => null);
            var keyboard = new DeskLinkState { ProcessState = DeskLinkProcessState.Running, NativeControlAvailable = true, ActiveComputer = "peer", Revision = 1 };
            var coordinator = new MultiScreenDisplayCoordinator(topology, state, _ => Task.FromResult(keyboard), router, TimeSpan.FromSeconds(2));
            Assert.Equal("failed", (await coordinator.ApplyAsync("peer", default)).Status);
            Assert.NotNull(state.Pending); Assert.True(coordinator.HasUnresolvedOperation);
            Assert.Throws<InvalidOperationException>(() => state.ConfirmVisible("shared", "peer"));
            bridge.ChildExited = true;
            Assert.Equal("failed", (await coordinator.ApplyAsync("peer", default)).Status);
            Assert.Equal(1, bridge.Writes);
        }
        finally { File.Delete(path); Directory.Delete(root); }
    }

    private sealed class PendingExitBridge : IDisplayBridge, IDisplayOperationLifetime
    {
        public bool ChildExited { get; set; }
        public bool HasUnresolvedOperation => Writes != 0 && !ChildExited;
        public int Writes { get; private set; }
        public Task<DisplayMonitorInfo[]> ListAsync(CancellationToken ct) => Task.FromResult(new[]
            { new DisplayMonitorInfo("monitor", "Monitor", 15, [new(15, "DP 1"), new(16, "DP 2")], true, "") });
        public Task ApplyAsync(string path, string target, bool test, CancellationToken ct)
        { Writes++; throw new IOException("模拟 helper 退出尚未确认"); }
    }

    [Fact]
    public async Task ExecutorChecksPermissionBeforeUsingTheWindowsBridge()
    {
        var root = Path.Combine(Path.GetTempPath(), "nian-display-executor-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        var path = Path.Combine(root, "desk-switch.json");
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(new DeskSwitchSettings { MonitorId = "local-monitor", LocalInput = 15, RemoteInput = 16, LinkDisplay = true }, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        try
        {
            var bridge = new FakeBridge { MonitorId = "local-monitor" };
            var device = new WindowsMultiDisplayDevice(bridge, "host-monitor", "local-monitor", (_, _, _) => Task.FromResult(path), () => true);
            var guard = new MultiPeerDisplayCommandGuard("host-monitor", [15u, 16u]);
            var executor = new MultiPeerDisplayExecutor(guard, device);
            var command = new MultiPeerDisplayRequest(Guid.NewGuid(), guard.Epoch, "host-monitor", 15, 16, 1, DateTimeOffset.UtcNow.AddSeconds(8));
            Assert.Equal("acceptedUnverified", (await executor.ExecuteAsync(command)).Status);
            Assert.Equal("failed", (await executor.ExecuteAsync(command)).Status);
            Assert.Equal(1, bridge.Writes);
        }
        finally { File.Delete(path); Directory.Delete(root); }
    }

    [Fact]
    public async Task OnlyAConfirmedCurrentVideoPathAndMatchingConfigurationCanSwitch()
    {
        var root = Path.Combine(Path.GetTempPath(), "nian-display-config-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        var path = Path.Combine(root, "desk-switch.json");
        var settings = new DeskSwitchSettings { MonitorId = "monitor", LocalInput = 15, RemoteInput = 16, LinkDisplay = true };
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(settings, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        try
        {
            var bridge = new FakeBridge();
            var trusted = false;
            var device = new WindowsMultiDisplayDevice(bridge, "monitor", "monitor", (_, _, _) => Task.FromResult(path), () => trusted);
            Assert.False((await device.ReadAsync("monitor", default)).Reliable);
            trusted = true;
            var input = await device.ReadAsync("monitor", default);
            Assert.True(input.Reliable); Assert.Equal(15u, input.CurrentInput);
            Assert.Equal("acceptedUnverified", (await device.WriteAsync("monitor", 16, default)).Status);
            Assert.Equal(1, bridge.Writes);
            await Assert.ThrowsAsync<InvalidOperationException>(() => device.WriteAsync("other", 16, default));
            await Assert.ThrowsAsync<InvalidOperationException>(() => device.WriteAsync("monitor", 17, default));
            Assert.Equal(1, bridge.Writes);
        }
        finally { File.Delete(path); Directory.Delete(root); }
    }

    private sealed class FakeBridge : IDisplayBridge
    {
        public int Writes { get; private set; }
        public string MonitorId { get; init; } = "monitor";
        public Task<DisplayMonitorInfo[]> ListAsync(CancellationToken cancellationToken) => Task.FromResult(new[]
        { new DisplayMonitorInfo(MonitorId, "Monitor", 15, [new(15, "DP 1"), new(16, "DP 2")], true, "") });
        public Task ApplyAsync(string configurationFile, string target, bool test, CancellationToken cancellationToken)
        { Writes++; return Task.CompletedTask; }
    }
}
