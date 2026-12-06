using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DesktopToolbox.Mac.Models;
using DesktopToolbox.Mac.Services;

namespace DesktopToolbox.Mac.Tests;

/// <summary>
/// 无线顺畅模式：守护任务常驻 + 用户标记文件即时切换。
/// 这些测试用内存实现替换真实文件与系统命令，不触碰本机无线设置。
/// </summary>
public sealed class MacWirelessModeTests
{
    private static MacWirelessCommandResult State(bool up) => new(0,
        $"awdl0: flags={(up ? "8863<UP," : "8862<")}BROADCAST,SMART,RUNNING,SIMPLEX,MULTICAST> mtu 1500\n\tstatus: {(up ? "inactive" : "active")}\n");

    private static MacWirelessCommandResult Policy(bool keep, bool installed, bool loaded, bool disabled = false, string error = "")
        => new(0, $"NIAN_WIRELESS_KEEP_V3:{(keep ? 1 : 0)}:{(installed ? 1 : 0)}:{(loaded ? 1 : 0)}:{(disabled ? 1 : 0)}\n", Error: error);

    private static (MacWirelessModeService Service, World World) Create(bool installed = true, bool loaded = true,
        bool keep = false, bool up = true, bool disabled = false)
    {
        var world = new World { Installed = installed, Loaded = loaded, Up = up, Disabled = disabled };
        world.Flags.Enabled = keep;
        world.Flags.Changed += world.ApplyDaemonState;
        return (new MacWirelessModeService(new WorldRunner(world), world.Flags, _ => Task.CompletedTask), world);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RefreshReadsPolicyAndInterfaceWithoutMutating(bool up)
    {
        var (service, world) = Create(keep: false, up: up);
        var snapshot = await service.RefreshAsync();
        Assert.Equal(up ? MacAwdlState.Enabled : MacAwdlState.Disabled, snapshot.State);
        Assert.False(snapshot.IsSmoothEnabled);
        Assert.Equal(false, snapshot.KeepEnabled);
        Assert.True(snapshot.CanChange);
        Assert.Empty(snapshot.Error);
        Assert.Equal(0, world.EnableCalls);
        Assert.Equal([MacWirelessCommand.ReadKeepState, MacWirelessCommand.ReadState], world.Commands);
    }

    [Fact]
    public async Task EnablingAnInstalledKeeperOnlyWritesTheFlagAndNeedsNoAuthorization()
    {
        var (service, world) = Create(installed: true, loaded: true, keep: false, up: true);
        var snapshot = await service.SetSmoothModeAsync(true);
        Assert.True(snapshot.IsSmoothEnabled);
        Assert.Equal(MacAwdlState.Disabled, snapshot.State);
        Assert.Empty(snapshot.Error);
        Assert.Equal(0, world.EnableCalls);
        Assert.Equal(1, world.Flags.Nudges);
        Assert.DoesNotContain(MacWirelessCommand.EnableKeep, world.Commands);
    }

    [Fact]
    public async Task FirstEnableAsksOnceThenAppliesTheChoice()
    {
        var (service, world) = Create(installed: false, loaded: false, keep: false, up: true);
        var snapshot = await service.SetSmoothModeAsync(true);
        Assert.Equal(1, world.EnableCalls);
        Assert.True(snapshot.IsSmoothEnabled);
        Assert.Equal(MacAwdlState.Disabled, snapshot.State);
        Assert.Empty(snapshot.Error);
    }

    [Fact]
    public async Task DisablingAnInstalledKeeperRestoresAwdlWithoutAuthorization()
    {
        var (service, world) = Create(installed: true, loaded: true, keep: true, up: false);
        var snapshot = await service.SetSmoothModeAsync(false);
        Assert.False(snapshot.IsSmoothEnabled);
        Assert.Equal(MacAwdlState.Enabled, snapshot.State);
        Assert.Empty(snapshot.Error);
        Assert.Equal(0, world.EnableCalls);
        Assert.DoesNotContain(MacWirelessCommand.EnableKeep, world.Commands);
    }

    [Fact]
    public async Task LegacyKeeperIsMigratedOnFirstToggleWithOneAuthorization()
    {
        var (service, world) = Create(installed: false, loaded: true, keep: true, up: false);
        var refreshed = await service.RefreshAsync();
        Assert.True(refreshed.IsSmoothEnabled);
        Assert.True(refreshed.CanChange);
        Assert.Contains("旧版", refreshed.Error);

        var snapshot = await service.SetSmoothModeAsync(false);
        Assert.Equal(1, world.EnableCalls);
        Assert.False(snapshot.IsSmoothEnabled);
        Assert.Equal(MacAwdlState.Enabled, snapshot.State);
        Assert.Empty(snapshot.Error);
    }

    [Fact]
    public async Task DisabledSystemJobIsRepairedOnTheNextToggle()
    {
        var (service, world) = Create(installed: true, loaded: true, disabled: true, keep: true, up: false);
        var snapshot = await service.SetSmoothModeAsync(true);
        Assert.Equal(1, world.EnableCalls);
        Assert.True(snapshot.IsSmoothEnabled);
        Assert.Empty(snapshot.Error);
    }

    [Theory]
    [InlineData(-128, "取消")]
    [InlineData(1, "失败")]
    public async Task AuthorizationFailureIsVisibleAndKeepsTheActualState(int code, string expected)
    {
        var (service, world) = Create(installed: false, loaded: false, keep: false, up: true);
        world.EnableResult = new(code, Error: code == -128 ? "用户已取消。 (-128)" : "permission denied");
        var snapshot = await service.SetSmoothModeAsync(true);
        Assert.Contains(expected, snapshot.Error);
        Assert.Equal(1, world.EnableCalls);
        Assert.Equal(MacAwdlState.Enabled, snapshot.State);
    }

    [Fact]
    public async Task UnreadableInterfaceIsReportedAndDoesNotLookEnabled()
    {
        var (service, world) = Create(installed: true, keep: false, up: true);
        world.InterfaceResult = new(1, Error: "permission denied");
        var snapshot = await service.RefreshAsync();
        Assert.Equal(MacAwdlState.Unknown, snapshot.State);
        Assert.False(snapshot.CanChange);
        Assert.NotEmpty(snapshot.Error);
    }

    [Fact]
    public async Task MalformedPolicyIsNotTreatedAsAnOffChoice()
    {
        var (service, world) = Create(installed: true, keep: false);
        world.PolicyOverride = new(0, "not-a-policy\n");
        var snapshot = await service.RefreshAsync();
        Assert.Null(snapshot.KeepEnabled);
        Assert.NotEmpty(snapshot.Error);
    }

    [Fact]
    public async Task RepeatedClicksAreSerializedAndReuseTheInstalledKeeper()
    {
        var (service, world) = Create(installed: true, loaded: true, keep: false, up: true);
        var results = await Task.WhenAll(service.SetSmoothModeAsync(true), service.SetSmoothModeAsync(true));
        Assert.All(results, result => Assert.True(result.IsSmoothEnabled));
        Assert.Equal(0, world.EnableCalls);
        Assert.Equal(1, world.MaxConcurrent);
        Assert.True(world.Flags.Enabled);
    }

    [Fact]
    public async Task PreCancelledRequestDoesNotStartCommands()
    {
        using var stop = new CancellationTokenSource(); stop.Cancel();
        var (service, world) = Create();
        var snapshot = await service.SetSmoothModeAsync(true, stop.Token);
        Assert.Equal(MacAwdlState.Unknown, snapshot.State);
        Assert.Contains("取消", snapshot.Error);
        Assert.Empty(world.Commands);
    }

    [Fact]
    public void PolicyParserMapsInstalledLoadedAndDisabledFlags()
    {
        var parsed = MacWirelessKeepDefinition.ParseReadResult(new(0, "NIAN_WIRELESS_KEEP_V3:1:1:0:0\n"));
        Assert.Equal(true, parsed.KeepEnabled);
        Assert.Equal(true, parsed.SmoothKeep);
        Assert.Equal(true, parsed.SmoothInstalled);
        Assert.Equal(false, parsed.SmoothLoaded);
        Assert.Equal(false, parsed.SmoothDisabled);
        Assert.Empty(parsed.Error);
    }

    [Fact]
    public void KeeperDefinitionKeepsTheFlagBasedContract()
    {
        Assert.Contains("niandesklink-wireless-smooth", MacWirelessKeepDefinition.Plist);
        Assert.Contains("WatchPaths", MacWirelessKeepDefinition.Plist);
        Assert.Contains("awdl0 down", MacWirelessKeepDefinition.Plist);
        Assert.Contains("awdl0 up", MacWirelessKeepDefinition.Plist);
        Assert.Contains("NIAN_WIRELESS_KEEP_V3", MacWirelessKeepDefinition.ReadScript);
        Assert.Equal("/Users/Shared/niandesklink-wireless-smooth", MacWirelessKeepDefinition.FlagPath);
    }

    [Fact]
    public void ReadUsesOnlyTheFixedInterfaceAndUnknownOperationsAreRejected()
    {
        var read = MacWirelessCommandRunner.CreateStartInfo(MacWirelessCommand.ReadState);
        Assert.Equal("/sbin/ifconfig", read.FileName);
        Assert.Equal(["awdl0"], read.ArgumentList);
        Assert.Throws<ArgumentOutOfRangeException>(() => MacWirelessCommandRunner.CreateStartInfo((MacWirelessCommand)999));
    }

    private sealed class World
    {
        public bool Installed, Loaded = true, Disabled, Up = true;
        public readonly FakeFlags Flags = new();
        public int EnableCalls;
        public MacWirelessCommandResult? EnableResult, InterfaceResult, PolicyOverride;
        public readonly List<MacWirelessCommand> Commands = [];
        public int Concurrent, MaxConcurrent;
        public void ApplyDaemonState() { if (Installed) Up = !Flags.Enabled; }
    }

    private sealed class FakeFlags : IMacWirelessFlagStore
    {
        public bool Enabled;
        public int Nudges;
        public event Action? Changed;
        public bool TrySet(bool enabled) { Enabled = enabled; Changed?.Invoke(); return true; }
        public void Nudge() => Nudges++;
        public void RaiseChange() => Changed?.Invoke();
    }

    private sealed class WorldRunner(World world) : IMacWirelessCommandRunner
    {
        public Task<MacWirelessCommandResult> RunAsync(MacWirelessCommand command, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            world.MaxConcurrent = Math.Max(world.MaxConcurrent, Interlocked.Increment(ref world.Concurrent));
            try
            {
                world.Commands.Add(command);
                return Task.FromResult(command switch
                {
                    MacWirelessCommand.ReadState => world.InterfaceResult ?? State(world.Up),
                    MacWirelessCommand.ReadKeepState => MacWirelessKeepDefinition.ParseReadResult(
                        world.PolicyOverride ?? Policy(world.Flags.Enabled, world.Installed, world.Loaded, world.Disabled)),
                    MacWirelessCommand.EnableKeep => Enable(),
                    _ => throw new ArgumentOutOfRangeException(nameof(command)),
                });
            }
            finally { Interlocked.Decrement(ref world.Concurrent); }
        }

        private MacWirelessCommandResult Enable()
        {
            world.EnableCalls++;
            if (world.EnableResult is { } failure) return failure;
            world.Installed = true;
            world.Loaded = true;
            world.Disabled = false;
            world.ApplyDaemonState();
            return new(0);
        }
    }

}
