#if DISPLAY_LINK_CANDIDATE && NIAN_EDGE_RESEARCH
using System.IO;
using System.Reflection;
using DesktopToolbox.DeskLink;
using DesktopToolbox.DeskLink.Collaboration;
using DesktopToolbox.DeskLink.Coordination;
using NianLink.TestSupport;

namespace MultiPeerTrust.Tests;

public sealed partial class VaultTests
{
    [Fact]
    public async Task EdgeCapabilityRequiresAConfirmedAnchorBeforeQuery()
    {
        await using var fixture = await EdgeReadFixture.StartAsync(installAnchor: false);
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Runtime.GetConfirmedEdgeCapabilitiesForResearchAsync("one"));
        Assert.False(fixture.Keyboard.Entered.Task.IsCompleted);
    }

    [Fact]
    public async Task EdgeCapabilityReadsOnlyForCurrentConfirmedPair()
    {
        await using var fixture = await EdgeReadFixture.StartAsync();
        var pending = fixture.Runtime.GetConfirmedEdgeCapabilitiesForResearchAsync("one");
        await fixture.Keyboard.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        fixture.Keyboard.Release.TrySetResult(new EdgeCapabilities(true, false, true, false));
        var capability = await pending.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.True(capability.Supported);
        Assert.False(capability.Available);
    }

    [Fact]
    public async Task EdgeCapabilityDoesNotHoldRuntimeGateDuringPendingRead()
    {
        await using var fixture = await EdgeReadFixture.StartAsync();
        var pending = fixture.Runtime.GetConfirmedEdgeCapabilitiesForResearchAsync("one");
        await fixture.Keyboard.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await fixture.Runtime.RemoveHostConfirmedAnchorAsync().WaitAsync(TimeSpan.FromSeconds(3));
        fixture.Keyboard.Release.TrySetResult(new EdgeCapabilities(true, false, true, false));
        await Assert.ThrowsAsync<InvalidOperationException>(() => pending.WaitAsync(TimeSpan.FromSeconds(3)));
    }

    [Theory]
    [InlineData("focus")]
    [InlineData("disconnect")]
    public async Task EdgeCapabilityRejectsFocusChangeWhileWaitingForFinalGate(string change)
    {
        await using var fixture = await EdgeReadFixture.StartAsync();
        var pending = fixture.Runtime.GetConfirmedEdgeCapabilitiesForResearchAsync("one");
        await fixture.Keyboard.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var gate = (SemaphoreSlim)typeof(MultiPeerRuntime).GetField("gate", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(fixture.Runtime)!;
        await gate.WaitAsync().WaitAsync(TimeSpan.FromSeconds(3));
        try
        {
            fixture.Keyboard.ObserveNextStateRead = true;
            fixture.Keyboard.Release.TrySetResult(new EdgeCapabilities(true, false, true, false));
            await fixture.Keyboard.ObservedStateRead.Task.WaitAsync(TimeSpan.FromSeconds(3));
            if (change == "focus") fixture.Keyboard.Inner.ExternalFocus("one");
            else fixture.Keyboard.Inner.TestDisconnected = true;
        }
        finally { gate.Release(); }
        await Assert.ThrowsAsync<InvalidOperationException>(() => pending.WaitAsync(TimeSpan.FromSeconds(3)));
    }

    [Theory]
    [InlineData("mode")]
    [InlineData("grant")]
    [InlineData("configuration")]
    [InlineData("disconnected")]
    [InlineData("focus")]
    public async Task EdgeCapabilityRejectsChangedProofAfterQuery(string change)
    {
        await using var fixture = await EdgeReadFixture.StartAsync();
        var pending = fixture.Runtime.GetConfirmedEdgeCapabilitiesForResearchAsync("one");
        await fixture.Keyboard.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        switch (change)
        {
            case "mode": Interlocked.Increment(ref fixture.ModeRevision); break;
            case "grant": await fixture.Vault.RevokeAsync("one"); break;
            case "configuration":
                var saved = fixture.Settings.GetScreenConfiguration()!;
                await fixture.Settings.SetScreenConfigurationAsync(saved with { Screens = [saved.Screens[0] with
                    { Attachments = [new("host", "host-monitor", 18), new("one", null, 15)] }] });
                break;
            case "disconnected": fixture.Keyboard.Inner.TestDisconnected = true; break;
            case "focus": fixture.Keyboard.Inner.ExternalFocus("one"); break;
        }
        fixture.Keyboard.Release.TrySetResult(new EdgeCapabilities(true, false, true, false));
        await Assert.ThrowsAsync<InvalidOperationException>(() => pending.WaitAsync(TimeSpan.FromSeconds(3)));
    }

#if NIAN_EDGE_SYNTHETIC_FIXTURE
    [Theory]
    [InlineData("mode")]
    [InlineData("grant")]
    [InlineData("configuration")]
    [InlineData("disconnect")]
    [InlineData("network")]
    [InlineData("close")]
    [InlineData("stop")]
    public async Task SyntheticLeaseFencesAndRevokesAfterProofChanges(string change)
    {
        await using var fixture = await EdgeReadFixture.StartAsync();
        var pending = fixture.Runtime.BeginSyntheticEdgeForResearchAsync("one", Guid.NewGuid().ToString("N"));
        await fixture.Keyboard.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        fixture.Keyboard.Release.TrySetResult(new EdgeCapabilities(true, false, true, false));
        var lease = await pending.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.True(lease.IsLocallyOpen);
        Assert.True(await fixture.Runtime.ArmSyntheticEdgeForResearchAsync(lease, 1, "host", "one"));
        FieldInfo? network = null;
        try
        {
            switch (change)
            {
                case "mode": Interlocked.Increment(ref fixture.ModeRevision); break;
                case "grant": await fixture.Vault.RevokeAsync("one"); break;
                case "configuration":
                    var saved = fixture.Settings.GetScreenConfiguration()!;
                    await fixture.Settings.SetScreenConfigurationAsync(saved with { Screens = [saved.Screens[0] with
                        { Attachments = [new("host", "host-monitor", 18), new("one", null, 15)] }] });
                    break;
                case "disconnect": fixture.Keyboard.Inner.TestDisconnected = true; break;
                case "network":
                    network = typeof(MultiPeerRuntime).GetField("networkLossStatus", BindingFlags.Instance | BindingFlags.NonPublic)!;
                    network.SetValue(fixture.Runtime, (int)HostNetworkLossStatus.Stopping);
                    break;
                case "close": await fixture.Runtime.RemoveHostConfirmedAnchorAsync(); break;
                case "stop": await fixture.Runtime.StopAsync(default); break;
            }
            Assert.True(await lease.RevocationConfirmed.WaitAsync(TimeSpan.FromSeconds(3)));
            Assert.False(lease.IsLocallyOpen);
            Assert.Equal(1, fixture.Keyboard.SyntheticRevokeCount);
            Assert.False(await fixture.Runtime.ArmSyntheticEdgeForResearchAsync(lease, 2, "host", "one"));
            Assert.Equal(1, fixture.Keyboard.SyntheticArmCount);
        }
        finally { if (network is not null) network.SetValue(fixture.Runtime, (int)HostNetworkLossStatus.None); }
    }

    [Fact]
    public async Task SyntheticLeaseDoesNotTreatFailedRevocationAsConfirmed()
    {
        await using var fixture = await EdgeReadFixture.StartAsync();
        fixture.Keyboard.SyntheticRevokeSucceeds = false;
        var pending = fixture.Runtime.BeginSyntheticEdgeForResearchAsync("one", Guid.NewGuid().ToString("N"));
        await fixture.Keyboard.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        fixture.Keyboard.Release.TrySetResult(new EdgeCapabilities(true, false, true, false));
        var lease = await pending.WaitAsync(TimeSpan.FromSeconds(3));
        Interlocked.Increment(ref fixture.ModeRevision);
        Assert.False(await lease.RevocationConfirmed.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.False(lease.IsLocallyOpen);
        Assert.False(await fixture.Runtime.ArmSyntheticEdgeForResearchAsync(lease, 1, "host", "one"));
        Interlocked.Decrement(ref fixture.ModeRevision); // Synthetic ABA: the failed seal still blocks replacement.
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            fixture.Runtime.BeginSyntheticEdgeForResearchAsync("one", Guid.NewGuid().ToString("N")));
    }

    [Fact]
    public async Task SyntheticLateBeginCannotReopenAfterAnchorRemoval()
    {
        await using var fixture = await EdgeReadFixture.StartAsync();
        fixture.Keyboard.SyntheticBeginRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = fixture.Runtime.BeginSyntheticEdgeForResearchAsync("one", Guid.NewGuid().ToString("N"));
        await fixture.Keyboard.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        fixture.Keyboard.Release.TrySetResult(new EdgeCapabilities(true, false, true, false));
        await fixture.Keyboard.SyntheticBeginEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await fixture.Runtime.RemoveHostConfirmedAnchorAsync();
        fixture.Keyboard.SyntheticBeginRelease.TrySetResult();
        await Assert.ThrowsAsync<InvalidOperationException>(() => pending.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.Equal(0, fixture.Keyboard.SyntheticArmCount);
    }

    [Fact]
    public async Task SyntheticPendingBeginRevokesBeforeLateReplyAfterGrantRemoval()
    {
        await using var fixture = await EdgeReadFixture.StartAsync();
        fixture.Keyboard.SyntheticBeginRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = fixture.Runtime.BeginSyntheticEdgeForResearchAsync("one", Guid.NewGuid().ToString("N"));
        await fixture.Keyboard.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        fixture.Keyboard.Release.TrySetResult(new EdgeCapabilities(true, false, true, false));
        await fixture.Keyboard.SyntheticBeginEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await fixture.Vault.RevokeAsync("one");
        try { await fixture.Keyboard.SyntheticRevokeEntered.Task.WaitAsync(TimeSpan.FromSeconds(2)); }
        finally { fixture.Keyboard.SyntheticBeginRelease.TrySetResult(); }
        await Assert.ThrowsAsync<InvalidOperationException>(() => pending.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.Equal(0, fixture.Keyboard.SyntheticArmCount);
    }
#endif

    private sealed class EdgeReadFixture : IAsyncDisposable
    {
        public required MultiDeviceCredentialVault Vault { get; init; }
        public required MultiPeerSettingsStore Settings { get; init; }
        public required MultiPeerRuntime Runtime { get; init; }
        public required EdgeReadKeyboard Keyboard { get; init; }
        public long ModeRevision;
        public static async Task<EdgeReadFixture> StartAsync(bool installAnchor = true)
        {
            var root = Path.Combine(TestWorkRoot.Directory, "edge-anchor-synthetic-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            var protector = new EdgeReadProtector();
            var vault = await MultiDeviceCredentialVault.OpenAsync(Path.Combine(root, "vault"), protector);
            await vault.AddConfirmedWithSlotAsync("one", new string('1', 64), "windows");
            var settings = await MultiPeerSettingsStore.OpenDisplayCandidateAsync(Path.Combine(root, "settings"), protector);
            var keyboard = new EdgeReadKeyboard();
            var runtime = new MultiPeerRuntime(vault, Path.Combine(root, "runtime"), "host", System.Net.IPAddress.Loopback, 0, 0, _ => keyboard, settings);
            var fixture = new EdgeReadFixture { Vault = vault, Settings = settings, Runtime = runtime, Keyboard = keyboard };
            try
            {
                await runtime.StartAsync(vault.GetTrustedDevices(), default);
                await runtime.CreateScreenTopologyIfAbsentAsync([new("shared", false, [new("host", "host-monitor", 17), new("one", null, 15)])], default);
                if (installAnchor)
                {
                    var layout = (await runtime.GetScreenTopologyAsync(default))!;
                    await runtime.InstallHostConfirmedAnchorAsync(layout, "shared", "one", () => Interlocked.Read(ref fixture.ModeRevision), true,
                        (_, admission, mapping) => new LiveAnchor(admission, mapping), default);
                }
                return fixture;
            }
            catch { await fixture.DisposeAsync(); throw; }
        }
        public async ValueTask DisposeAsync()
        {
            Keyboard.Release.TrySetCanceled();
            await Runtime.DisposeAsync(); await Settings.DisposeAsync(); await Vault.DisposeAsync();
        }
    }

    private sealed class EdgeReadKeyboard : IMultiPeerKeyboard, IMultiPeerKeyboardFocusEvents, IEdgeCapabilityResearch
    {
        public readonly StatefulKeyboard Inner = new();
        public readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource<EdgeCapabilities> Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource ObservedStateRead = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool ObserveNextStateRead;
#if NIAN_EDGE_SYNTHETIC_FIXTURE
        public int SyntheticRevokeCount;
        public int SyntheticArmCount;
        public bool SyntheticRevokeSucceeds = true;
        public readonly TaskCompletionSource SyntheticBeginEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource SyntheticRevokeEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource? SyntheticBeginRelease;
        private async Task<SyntheticEdgeReply> AwaitSyntheticBeginAsync()
        {
            SyntheticBeginEntered.TrySetResult();
            await SyntheticBeginRelease!.Task;
            return new SyntheticEdgeReply(true, true, 1, "host", 1);
        }
#endif
        public event EventHandler<FocusChangedEvent>? FocusChanged { add => Inner.FocusChanged += value; remove => Inner.FocusChanged -= value; }
        public Task<DeskLinkState> StartAsync(CancellationToken ct) => Inner.StartAsync(ct);
        public Task<DeskLinkState> GetStateAsync(CancellationToken ct)
        {
            var result = Inner.GetStateAsync(ct);
            if (ObserveNextStateRead) { ObserveNextStateRead = false; ObservedStateRead.TrySetResult(); }
            return result;
        }
        public Task<DeskLinkSwitchResult> SwitchIfCurrentAsync(string target, string expected, long revision, CancellationToken ct) => Inner.SwitchIfCurrentAsync(target, expected, revision, ct);
        public Task<DeskLinkState> StopAsync(CancellationToken ct) => Inner.StopAsync(ct);
        public ValueTask DisposeAsync() => Inner.DisposeAsync();
        public async Task<EdgeCapabilityReadEvidence> GetEdgeCapabilitiesForResearchAsync(CancellationToken ct)
        {
            Entered.TrySetResult();
            var result = await Release.Task.WaitAsync(ct);
            return new EdgeCapabilityReadEvidence(result, (host, peer, revision, version) =>
            {
                var state = Inner.GetStateAsync(default).GetAwaiter().GetResult();
                return state.NativeControlAvailable && state.ActiveComputer == host && state.Revision == revision &&
                    state.SessionStateVersion == version && state.ConnectedComputers.Contains(peer, StringComparer.Ordinal);
            }
#if NIAN_EDGE_SYNTHETIC_FIXTURE
            , (request, _) =>
            {
                if (request.Action == "fixture-begin") return SyntheticBeginRelease is null
                    ? Task.FromResult(new SyntheticEdgeReply(true, true, 1, "host", 1)) : AwaitSyntheticBeginAsync();
                if (request.Action == "fixture-revoke") { Interlocked.Increment(ref SyntheticRevokeCount); SyntheticRevokeEntered.TrySetResult(); return Task.FromResult(new SyntheticEdgeReply(SyntheticRevokeSucceeds, false, 0, "host", 1)); }
                if (request.Action == "fixture-arm") { Interlocked.Increment(ref SyntheticArmCount); return Task.FromResult(new SyntheticEdgeReply(true, true, 1, "host", 1)); }
                throw new InvalidOperationException("Unexpected synthetic fixture command.");
            }, () => !Inner.TestDisconnected
#endif
            );
        }
    }

    private sealed class EdgeReadProtector : IMultiDeviceSecretProtector
    {
        public byte[] Protect(byte[] value) => value.ToArray();
        public byte[] Unprotect(byte[] value) => value.ToArray();
    }
}
#endif
