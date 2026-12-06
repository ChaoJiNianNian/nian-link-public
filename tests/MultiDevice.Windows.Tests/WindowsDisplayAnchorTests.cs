#if DISPLAY_LINK_CANDIDATE
using System.IO;
using System.Text.Json;
using DesktopToolbox.DeskLink;
using DesktopToolbox.DeskLink.Coordination;
using DesktopToolbox.Windows.DeskSwitch;
using NianLink.MultiDevice;

namespace MultiDevice.Windows.Tests;

public sealed class WindowsDisplayAnchorTests
{
    [Fact]
    public async Task OneMonitorRoutesTwoPeersThroughOneSerializedOwner()
    {
        using var f = new Fixture();
        var second = new CandidateAnchorMapping("screen", "host", "pc", "monitor-id", 17, 18);
        var mappings = new[] { f.Mapping, second };
        var keyboard = new Keyboard { Connected = ["mac", "pc"] };
        var bridge = new FakeBridge();
        var anchor = new WindowsDisplayAnchor(f.Profile, f.Root, mappings, keyboard, new Admission(), bridge, TimeSpan.FromSeconds(1));
        mappings[1] = mappings[1] with { PeerInput = 19 }; // Caller mutation must not change the owner's binding.
        Assert.Equal("acceptedUnverified", (await anchor.ApplyAsync("mac", default)).Status);
        keyboard.Active = "pc"; keyboard.Revision++;
        Assert.Equal("acceptedUnverified", (await anchor.ApplyAsync("pc", default)).Status);
        keyboard.Active = "host"; keyboard.Revision++;
        Assert.Equal("acceptedUnverified", (await anchor.ApplyAsync("host", default)).Status);
        Assert.Equal(new[] { "remote", "remote", "local" }, bridge.Targets);
        Assert.Equal(new uint[] { 15, 18, 15 }, bridge.Settings.Select(item => item.RemoteInput));
        Assert.All(bridge.Settings, item => { Assert.Equal("monitor-id", item.MonitorId); Assert.Equal(17u, item.LocalInput); });
        Assert.Equal(2, anchor.Mappings.Count);
        Assert.Equal(18u, anchor.Mappings[1].PeerInput);
    }

    [Theory]
    [InlineData("pc", 15u, "monitor-id")]
    [InlineData("pc", 17u, "monitor-id")]
    [InlineData("MAC", 18u, "monitor-id")]
    [InlineData("pc", 18u, "different-monitor")]
    public void ConflictingPeerOrInputMappingsAreRejected(string peer, uint peerInput, string monitor)
    {
        using var f = new Fixture();
        var other = new CandidateAnchorMapping("screen", "host", peer, monitor, 17, peerInput);
        Assert.Throws<ArgumentException>(() => new WindowsDisplayAnchor(f.Profile, f.Root, new[] { f.Mapping, other }, new Keyboard(), new Admission(), new FakeBridge(), TimeSpan.FromSeconds(1)));
    }

    [Fact]
    public async Task FourPeersCanShareOneMonitorWithoutChangingEachOthersInputs()
    {
        using var f = new Fixture();
        var mappings = new[] { f.Mapping,
            new CandidateAnchorMapping("screen", "host", "pc", "monitor-id", 17, 18),
            new CandidateAnchorMapping("screen", "host", "third", "monitor-id", 17, 19),
            new CandidateAnchorMapping("screen", "host", "fourth", "monitor-id", 17, 20) };
        var keyboard = new Keyboard { Connected = ["mac", "pc", "third", "fourth"] };
        var bridge = new FakeBridge();
        var anchor = new WindowsDisplayAnchor(f.Profile, f.Root, mappings, keyboard, new Admission(), bridge, TimeSpan.FromSeconds(1));
        foreach (var mapping in mappings)
        {
            keyboard.Active = mapping.Peer; keyboard.Revision++;
            Assert.Equal("acceptedUnverified", (await anchor.ApplyAsync(mapping.Peer, default)).Status);
        }
        Assert.Equal(new uint[] { 15, 18, 19, 20 }, bridge.Settings.Select(item => item.RemoteInput));
        Assert.Equal(4, bridge.Targets.Count);
    }

    [Fact]
    public async Task UnconnectedPeerCannotReceiveDisplayCommandButHostReturnRemainsPossible()
    {
        using var f = new Fixture();
        var second = new CandidateAnchorMapping("screen", "host", "pc", "monitor-id", 17, 18);
        var keyboard = new Keyboard { Active = "pc", Connected = ["mac"] };
        var bridge = new FakeBridge();
        var anchor = new WindowsDisplayAnchor(f.Profile, f.Root, new[] { f.Mapping, second }, keyboard, new Admission(), bridge, TimeSpan.FromSeconds(1));
        Assert.Equal("notAttempted", (await anchor.ApplyAsync("pc", default)).Status);
        Assert.Equal("notAttempted", (await anchor.ApplyAsync("other", default)).Status);
        Assert.Empty(bridge.Targets);
        keyboard.Active = "host"; keyboard.Revision++;
        keyboard.Disconnected = true;
        Assert.Equal("acceptedUnverified", (await anchor.ApplyAsync("host", default)).Status);
        Assert.Equal(new[] { "local" }, bridge.Targets);
    }

    [Fact]
    public async Task MultiplePeersNeverStartASecondWriteWhileFirstIsPending()
    {
        using var f = new Fixture();
        var second = new CandidateAnchorMapping("screen", "host", "pc", "monitor-id", 17, 18);
        var keyboard = new Keyboard { Connected = ["mac", "pc"] };
        var bridge = new FakeBridge { Pause = true };
        var anchor = new WindowsDisplayAnchor(f.Profile, f.Root, new[] { f.Mapping, second }, keyboard, new Admission(), bridge, TimeSpan.FromMilliseconds(40));
        Assert.Equal("failed", (await anchor.ApplyAsync("mac", default)).Status);
        keyboard.Active = "pc"; keyboard.Revision++;
        Assert.Equal("failed", (await anchor.ApplyAsync("pc", default)).Status);
        Assert.Single(bridge.Targets);
        bridge.Resume.TrySetResult();
        Assert.Equal("acceptedUnverified", (await anchor.WaitForTerminalAsync(default))!.Status);
        bridge.Pause = false;
        Assert.Equal("acceptedUnverified", (await anchor.ApplyAsync("pc", default)).Status);
        Assert.Equal(2, bridge.Targets.Count);
    }

    [Fact]
    public async Task FixedMappingRoutesPeerAndHostAndKeepsSameProtectedConfiguration()
    {
        using var f = new Fixture();
        var bridge = new FakeBridge();
        var keyboard = new Keyboard();
        var anchor = new WindowsDisplayAnchor(f.Profile, f.Root, f.Mapping, keyboard, new Admission(), bridge, TimeSpan.FromSeconds(1));
        Assert.Equal("acceptedUnverified", (await anchor.ApplyAsync("mac", default)).Status);
        keyboard.Active = "host"; keyboard.Revision++;
        Assert.Equal("acceptedUnverified", (await anchor.ApplyAsync("host", default)).Status);
        Assert.Equal(new[] { "remote", "local" }, bridge.Targets);
        Assert.Single(bridge.Paths.Distinct());
        Assert.All(bridge.Settings, s => { Assert.Equal("monitor-id", s.MonitorId); Assert.Equal(17u, s.LocalInput); Assert.Equal(15u, s.RemoteInput); });
        Assert.False(anchor.HasUnresolvedOperation);
    }

    [Fact]
    public async Task UnapprovedTargetAndClosedAdmissionNeverStartBridge()
    {
        using var f = new Fixture();
        var bridge = new FakeBridge();
        var admission = new Admission { Open = false };
        var anchor = new WindowsDisplayAnchor(f.Profile, f.Root, f.Mapping, new Keyboard(), admission, bridge, TimeSpan.FromSeconds(1));
        Assert.Equal("notAttempted", (await anchor.ApplyAsync("other", default)).Status);
        Assert.Equal("notAttempted", (await anchor.ApplyAsync("mac", default)).Status);
        Assert.Empty(bridge.Targets);
    }

    [Fact]
    public async Task TimedOutOperationRemainsOwnedAndDoesNotStartASecondBridge()
    {
        using var f = new Fixture();
        var bridge = new FakeBridge { Pause = true };
        var anchor = new WindowsDisplayAnchor(f.Profile, f.Root, f.Mapping, new Keyboard(), new Admission(), bridge, TimeSpan.FromMilliseconds(40));
        var first = await anchor.ApplyAsync("mac", default);
        Assert.Equal("failed", first.Status);
        Assert.True(anchor.HasUnresolvedOperation);
        Assert.Equal("failed", (await anchor.ApplyAsync("host", default)).Status);
        Assert.Single(bridge.Targets);
        bridge.Resume.TrySetResult();
        Assert.Equal("acceptedUnverified", (await anchor.WaitForTerminalAsync(default))!.Status);
        Assert.False(anchor.HasUnresolvedOperation);
    }

    [Fact]
    public async Task FailureAfterDispatchRemainsUnknownAndPreventsFurtherWrites()
    {
        using var f = new Fixture();
        var bridge = new FakeBridge { Fail = true };
        var anchor = new WindowsDisplayAnchor(f.Profile, f.Root, f.Mapping, new Keyboard(), new Admission(), bridge, TimeSpan.FromSeconds(1));
        Assert.Equal("failed", (await anchor.ApplyAsync("mac", default)).Status);
        Assert.True(anchor.HasUnresolvedOperation);
        Assert.Equal("failed", (await anchor.ApplyAsync("host", default)).Status);
        Assert.Single(bridge.Targets);
    }

    [Fact]
    public async Task ConfigurationCannotBeModifiedWhileBridgeIsUsingIt()
    {
        using var f = new Fixture();
        var bridge = new FakeBridge { Pause = true };
        var anchor = new WindowsDisplayAnchor(f.Profile, f.Root, f.Mapping, new Keyboard(), new Admission(), bridge, TimeSpan.FromMilliseconds(40));
        await anchor.ApplyAsync("mac", default);
        await Assert.ThrowsAnyAsync<IOException>(() => File.WriteAllTextAsync(Assert.Single(bridge.Paths), "changed"));
        bridge.Resume.TrySetResult();
        await anchor.WaitForTerminalAsync(default);
    }

    [Fact]
    public async Task ChangedConfigurationIsRejectedBeforeAnotherBridgeWrite()
    {
        using var f = new Fixture();
        var bridge = new FakeBridge();
        var keyboard = new Keyboard();
        var anchor = new WindowsDisplayAnchor(f.Profile, f.Root, f.Mapping, keyboard, new Admission(), bridge, TimeSpan.FromSeconds(1));
        Assert.Equal("acceptedUnverified", (await anchor.ApplyAsync("mac", default)).Status);
        keyboard.Active = "host"; keyboard.Revision++;
        await File.WriteAllTextAsync(Assert.Single(bridge.Paths), "{}");
        Assert.Equal("notAttempted", (await anchor.ApplyAsync("host", default)).Status);
        Assert.Single(bridge.Targets);
    }

    [Fact]
    public async Task WrongProfileOwnerIsRejectedWithoutStartingBridge()
    {
        using var f = new Fixture();
        File.WriteAllText(Path.Combine(f.Profile, ".discovery-owner"), "different");
        var bridge = new FakeBridge();
        var anchor = new WindowsDisplayAnchor(f.Profile, f.Root, f.Mapping, new Keyboard(), new Admission(), bridge, TimeSpan.FromSeconds(1));
        Assert.Equal("notAttempted", (await anchor.ApplyAsync("mac", default)).Status);
        Assert.Empty(bridge.Targets);
        File.WriteAllText(Path.Combine(f.Profile, ".discovery-owner"), "0123456789abcdef0123456789abcdef");
        Assert.Equal("acceptedUnverified", (await anchor.ApplyAsync("mac", default)).Status);
    }

    [Fact]
    public async Task FailedBridgeWithUnconfirmedChildKeepsConfigurationLockedUntilExit()
    {
        using var f = new Fixture();
        var bridge = new FakeBridge { Fail = true, ChildUnresolved = true };
        var anchor = new WindowsDisplayAnchor(f.Profile, f.Root, f.Mapping, new Keyboard(), new Admission(), bridge, TimeSpan.FromSeconds(1));
        Assert.Equal("failed", (await anchor.ApplyAsync("mac", default)).Status);
        await Assert.ThrowsAnyAsync<IOException>(() => File.WriteAllTextAsync(Assert.Single(bridge.Paths), "changed"));
        bridge.ChildUnresolved = false;
        Assert.True(anchor.HasUnresolvedOperation); // The command's physical result is still unknown.
        await File.WriteAllTextAsync(Assert.Single(bridge.Paths), "changed");
    }

    [Fact]
    public async Task RealBridgeProcessCanReadProtectedConfigurationAndReturnForBothTargets()
    {
        using var f = new Fixture();
        var script = Path.Combine(f.Root, "fake-helper.ps1");
        await File.WriteAllTextAsync(script,
            "$ErrorActionPreference = 'Stop'\n" +
            "if ($args[0] -ne '--config' -or $args[2] -ne '--target') { exit 7 }\n" +
            "$null = Get-Content -LiteralPath $args[1] -Raw\n" +
            "Write-Output '{\"commandAccepted\":true}'\n");
        var powershell = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe");
        var bridge = new SafeDisplayBridgeProcess(powershell, ["-NoLogo", "-NoProfile", "-NonInteractive", "-File", script], TimeSpan.FromSeconds(8));
        var keyboard = new Keyboard();
        var anchor = new WindowsDisplayAnchor(f.Profile, f.Root, f.Mapping, keyboard, new Admission(), bridge, TimeSpan.FromSeconds(8));
        Assert.Equal("acceptedUnverified", (await anchor.ApplyAsync("mac", default)).Status);
        keyboard.Active = "host"; keyboard.Revision++;
        Assert.Equal("acceptedUnverified", (await anchor.ApplyAsync("host", default)).Status);
        Assert.False(anchor.HasUnresolvedOperation);
    }

    [Fact]
    public async Task TimedOutRealHelperProcessDoesNotMakeDisplayOutcomeKnown()
    {
        using var f = new Fixture();
        var script = Path.Combine(f.Root, "slow-helper.ps1");
        await File.WriteAllTextAsync(script, "Start-Sleep -Seconds 30\n");
        var powershell = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe");
        var bridge = new SafeDisplayBridgeProcess(powershell, ["-NoLogo", "-NoProfile", "-NonInteractive", "-File", script], TimeSpan.FromMilliseconds(300));
        var anchor = new WindowsDisplayAnchor(f.Profile, f.Root, f.Mapping, new Keyboard(), new Admission(), bridge, TimeSpan.FromSeconds(8));
        Assert.Equal("failed", (await anchor.ApplyAsync("mac", default)).Status);
        Assert.False(bridge.HasUnfinishedChild);
        Assert.True(anchor.HasUnresolvedOperation); // Exit does not prove whether a display command took effect.
        Assert.Equal("failed", (await anchor.ApplyAsync("host", default)).Status);
    }

    [Fact]
    public async Task FocusChangedDuringConfigurationPreparationDoesNotStartBridge()
    {
        using var f = new Fixture();
        var keyboard = new Keyboard { ChangeAfterFirstRead = true };
        var bridge = new FakeBridge();
        var anchor = new WindowsDisplayAnchor(f.Profile, f.Root, f.Mapping, keyboard, new Admission(), bridge, TimeSpan.FromSeconds(1));
        Assert.Equal("notAttempted", (await anchor.ApplyAsync("mac", default)).Status);
        Assert.Empty(bridge.Targets);
    }

    [Fact]
    public async Task DisconnectedPeerAllowsOnlyConfirmedHostReturn()
    {
        using var f = new Fixture();
        var keyboard = new Keyboard { Active = "host", Disconnected = true };
        var bridge = new FakeBridge();
        var anchor = new WindowsDisplayAnchor(f.Profile, f.Root, f.Mapping, keyboard, new Admission(), bridge, TimeSpan.FromSeconds(1));
        Assert.Equal("acceptedUnverified", (await anchor.ApplyAsync("host", default)).Status);
        keyboard.Active = "mac"; keyboard.Revision++;
        Assert.Equal("notAttempted", (await anchor.ApplyAsync("mac", default)).Status);
        Assert.Equal(new[] { "local" }, bridge.Targets);
    }

    [Fact]
    public async Task ManualRecoveryRequiresClosedOwnerAndConfirmedHelperExit()
    {
        using var f = new Fixture();
        var bridge = new FakeBridge { Fail = true, ChildUnresolved = true };
        var anchor = new WindowsDisplayAnchor(f.Profile, f.Root, f.Mapping, new Keyboard(), new Admission(), bridge, TimeSpan.FromSeconds(1));
        Assert.Equal("failed", (await anchor.ApplyAsync("mac", default)).Status);
        Assert.False(anchor.TryReleaseUnknownAfterUserCheck());
        anchor.BeginClose();
        Assert.False(anchor.TryReleaseUnknownAfterUserCheck());
        Assert.True(anchor.HasUnresolvedOperation);
        bridge.ChildUnresolved = false;
        Assert.True(anchor.TryReleaseUnknownAfterUserCheck());
        Assert.False(anchor.HasUnresolvedOperation);
        Assert.Equal("notAttempted", (await anchor.ApplyAsync("mac", default)).Status);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task StateReadFailureBeforeAdmissionNeverStartsBridgeOrLocksOwner(int failedRead)
    {
        using var f = new Fixture();
        var keyboard = new Keyboard { FailAtRead = failedRead };
        var bridge = new FakeBridge();
        var anchor = new WindowsDisplayAnchor(f.Profile, f.Root, f.Mapping, keyboard, new Admission(), bridge, TimeSpan.FromSeconds(1));
        Assert.Equal("notAttempted", (await anchor.ApplyAsync("mac", default)).Status);
        Assert.Empty(bridge.Targets);
        Assert.False(anchor.HasUnresolvedOperation);
        keyboard.FailAtRead = 0;
        Assert.Equal("acceptedUnverified", (await anchor.ApplyAsync("mac", default)).Status);
    }

    private sealed class Keyboard : IMultiPeerKeyboard
    {
        internal string Active = "mac";
        internal long Revision = 1;
        internal bool ChangeAfterFirstRead, Disconnected;
        internal string[] Connected = ["mac"];
        internal int FailAtRead, Reads;
        public Task<DeskLinkState> GetStateAsync(CancellationToken ct)
        {
            if (++Reads == FailAtRead) throw new System.Net.Sockets.SocketException();
            var result = new DeskLinkState { ProcessState = DeskLinkProcessState.Running, NativeControlAvailable = true,
                ActiveComputer = Active, ConnectedComputers = Disconnected ? [] : Connected, Revision = Revision };
            if (ChangeAfterFirstRead) { ChangeAfterFirstRead = false; Active = "host"; Revision++; }
            return Task.FromResult(result);
        }
        public Task<DeskLinkState> StartAsync(CancellationToken ct) => GetStateAsync(ct);
        public Task<DeskLinkState> StopAsync(CancellationToken ct) => GetStateAsync(ct);
        public Task<DeskLinkSwitchResult> SwitchIfCurrentAsync(string target, string expected, long revision, CancellationToken ct) => throw new NotSupportedException();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class Admission : ICandidateAnchorAdmission
    {
        internal bool Open = true;
        public bool TryAdmit(Action action) { if (!Open) return false; action(); return true; }
    }

    private sealed class FakeBridge : IDisplayBridge, IDisplayOperationLifetime
    {
        internal bool Pause, Fail, ChildUnresolved;
        public bool HasUnresolvedOperation => ChildUnresolved;
        internal readonly List<string> Targets = [], Paths = [];
        internal readonly List<DeskSwitchSettings> Settings = [];
        internal readonly TaskCompletionSource Resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<DisplayMonitorInfo[]> ListAsync(CancellationToken ct) => Task.FromResult(Array.Empty<DisplayMonitorInfo>());
        public async Task ApplyAsync(string path, string target, bool test, CancellationToken ct)
        {
            Assert.False(test);
            Paths.Add(path); Targets.Add(target);
            Settings.Add((JsonSerializer.Deserialize<DeskSwitchSettings>(await File.ReadAllTextAsync(path, ct), new JsonSerializerOptions(JsonSerializerDefaults.Web))!).Validate());
            if (Pause) await Resume.Task;
            if (Fail) throw new IOException("synthetic bridge failure");
        }
    }

    private sealed class Fixture : IDisposable
    {
        private const string Id = "0123456789abcdef0123456789abcdef";
        internal string Root { get; } = Path.Combine(Path.GetTempPath(), "nian-anchor-" + Guid.NewGuid().ToString("N"));
        internal string Profile { get; }
        internal CandidateAnchorMapping Mapping { get; } = new("screen", "host", "mac", "monitor-id", 17, 15);
        internal Fixture() { Profile = Path.Combine(Root, "test-" + Id); Directory.CreateDirectory(Profile); File.WriteAllText(Path.Combine(Profile, ".discovery-owner"), Id); }
        public void Dispose() { if (Directory.Exists(Root)) Directory.Delete(Root, true); }
    }
}
#endif
