#if DISPLAY_LINK_CANDIDATE && NIAN_EDGE_RESEARCH && NIAN_EDGE_QT_INTEGRATION
using System.IO;
using System.IO.Pipelines;
using System.Security.Cryptography;
using DesktopToolbox.DeskLink;
using DesktopToolbox.DeskLink.Collaboration;
using DesktopToolbox.DeskLink.Coordination;

namespace MultiPeerTrust.Tests;

public sealed partial class VaultTests
{
#if NIAN_EDGE_SYNTHETIC_FIXTURE
    [Fact]
    public Task OwnedSyntheticQtEdgeDispatchesThroughActualManagerOnce() => OwnedSyntheticQtEdgeDispatchCore(false, false, false);
    [Fact]
    public Task OwnedSyntheticQtEdgeDisconnectDoesNotDispatch() => OwnedSyntheticQtEdgeDispatchCore(true, false, false);
    [Fact]
    public Task OwnedSyntheticQtEdgeRoundTripUsesActualManager() => OwnedSyntheticQtEdgeDispatchCore(false, true, false);
    [Fact]
    public Task OwnedSyntheticQtEdgeDisplayTimeoutBlocksReturn() => OwnedSyntheticQtEdgeDispatchCore(false, false, true);
    private async Task OwnedSyntheticQtEdgeDispatchCore(bool disconnect, bool roundTrip, bool displayTimeout)
    {
        Assert.True(int.TryParse(Environment.GetEnvironmentVariable("NIAN_EDGE_SYNTHETIC_FIXTURE_PID"), out var pid) && pid > 0);
        var root = Path.Combine(@"D:\Projects\nian-link\tests\.work", "edge-native-manager-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var protector = new EdgeReadProtector();
        await using var vault = await MultiDeviceCredentialVault.OpenAsync(Path.Combine(root, "vault"), protector);
        await vault.AddConfirmedWithSlotAsync("Peer", new string('1', 64), "windows");
        await using var settings = await MultiPeerSettingsStore.OpenDisplayCandidateAsync(Path.Combine(root, "settings"), protector);
        var engine = Path.Combine(root, "synthetic-engine.exe");
        await File.WriteAllBytesAsync(engine, [0x4e, 0x49, 0x41, 0x4e]);
        var hash = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(engine)));
        var (originalClient, originalPeer) = EdgeQtDuplex.Create();
        await using var peerStream = originalPeer;
        var owner = new EdgeQtSyntheticOwner(pid);
        NativeControlClient? fixtureNative = null;
        var deps = new DeskflowSessionDependencies
        {
            HasConflictingCore = _ => false,
            StartProcessAsync = (_, _) => Task.FromResult<IDeskflowOwnedProcess>(owner),
            ConnectCoreIpcAsync = (_, _) => Task.FromResult(originalClient),
            ConnectNativeAsync = async (_, ct) => fixtureNative = new NativeControlClient(
                await LocalControlTransport.ConnectAsync("nian-edge-owner-test-" + pid, ct, pid), syntheticFixture: true)
        };
        var trusted = vault.GetTrustedDevices();
        var keyboard = new MultiPeerKeyboardSession(engine, hash, Path.Combine(root, "keyboard"), "Host", trusted, deps);
        await using var runtime = new MultiPeerRuntime(vault, Path.Combine(root, "runtime"), "Host", System.Net.IPAddress.Loopback, 0, 0, _ => keyboard, settings);
        await runtime.StartAsync(trusted, default);
        await runtime.CreateScreenTopologyIfAbsentAsync([new("shared", false, [new("Host", "synthetic-monitor", 17), new("Peer", null, 15)])], default);
        var topology = (await runtime.GetScreenTopologyAsync(default))!;
        LiveAnchor? anchor = null;
        await runtime.InstallHostConfirmedAnchorAsync(topology, "shared", "Peer", () => 0, true,
            (_, admission, mapping) => anchor = new LiveAnchor(admission, mapping), default);
        var lease = await runtime.BeginSyntheticEdgeForResearchAsync("Peer", Guid.NewGuid().ToString("N"));
        Assert.True(await runtime.ArmSyntheticEdgeForResearchAsync(lease, 1, "Host", "Peer"));
        Assert.NotNull(fixtureNative);
        var trigger = await fixtureNative.SendSyntheticFixtureAsync("fixture-trigger", session: lease.Session, ticket: 1, from: "Host", to: "Peer");
        Assert.True(trigger.Ok); Assert.Equal("Host", trigger.Focus); Assert.Empty(anchor!.Targets);
        if (disconnect)
        {
            await fixtureNative.DisposeAsync();
            await Assert.ThrowsAnyAsync<Exception>(() => runtime.DispatchSyntheticEdgeForResearchAsync(lease).WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.False(lease.IsLocallyOpen);
            Assert.False(await lease.RevocationConfirmed.WaitAsync(TimeSpan.FromSeconds(3)));
            Assert.Empty(anchor.Targets);
            return;
        }
        if (displayTimeout)
        {
            anchor.PauseAfterAdmission = true;
            try
            {
                var pending = runtime.DispatchSyntheticEdgeForResearchAsync(lease);
                await anchor.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
                var timedOut = await pending.WaitAsync(TimeSpan.FromSeconds(3));
                Assert.NotNull(timedOut); Assert.Equal("failed", timedOut.VideoStatus);
                Assert.False(lease.IsLocallyOpen);
                Assert.False(await runtime.ArmSyntheticEdgeForResearchAsync(lease, 2, "Peer", "Host"));
                Assert.False((await fixtureNative.SendSyntheticFixtureAsync("fixture-confirm-display", session: lease.Session, ticket: 1)).Ok);
            }
            finally { anchor.Resume.TrySetResult(); }
            await anchor.WaitForTerminalAsync(default).WaitAsync(TimeSpan.FromSeconds(3));
            return;
        }
        var result = await runtime.DispatchSyntheticEdgeForResearchAsync(lease).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.NotNull(result); Assert.True(result.InputTransferred); Assert.Equal("acceptedUnverified", result.VideoStatus);
        Assert.Equal(new[] { "Peer" }, anchor.Targets);
        Assert.False((await fixtureNative.SendSyntheticFixtureAsync("fixture-poll", session: lease.Session)).HasEvent);
        if (roundTrip)
        {
            Assert.True(await runtime.ArmSyntheticEdgeForResearchAsync(lease, 2, "Peer", "Host"));
            var backTrigger = await fixtureNative.SendSyntheticFixtureAsync("fixture-trigger", session: lease.Session, ticket: 2, from: "Peer", to: "Host");
            Assert.True(backTrigger.Ok); Assert.Equal("Peer", backTrigger.Focus);
            var back = await runtime.DispatchSyntheticEdgeForResearchAsync(lease).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.NotNull(back); Assert.True(back.InputTransferred); Assert.Equal("acceptedUnverified", back.VideoStatus);
            Assert.Equal(new[] { "Peer", "Host" }, anchor.Targets);
        }
        await runtime.RemoveHostConfirmedAnchorAsync();
        Assert.True(await lease.RevocationConfirmed.WaitAsync(TimeSpan.FromSeconds(3)));
    }
#endif
#if NIAN_EDGE_SYNTHETIC_FIXTURE
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OwnedSyntheticQtEndpointFeedsRealSessionAndConfirmedAnchorRead(bool delayed)
#else
    [Fact]
    public async Task OwnedSyntheticQtEndpointFeedsRealSessionAndConfirmedAnchorRead()
#endif
    {
        var pidValue = Environment.GetEnvironmentVariable("NIAN_EDGE_SYNTHETIC_FIXTURE_PID");
        Assert.True(int.TryParse(pidValue, out var pid) && pid > 0, "The orchestrator must supply its own synthetic Qt fixture PID.");
        var root = Path.Combine(@"D:\Projects\nian-link\tests\.work", "edge-native-managed-e2e-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var protector = new EdgeReadProtector();
        await using var vault = await MultiDeviceCredentialVault.OpenAsync(Path.Combine(root, "vault"), protector);
        await vault.AddConfirmedWithSlotAsync("Peer", new string('1', 64), "windows");
        await using var settings = await MultiPeerSettingsStore.OpenDisplayCandidateAsync(Path.Combine(root, "settings"), protector);
        var engine = Path.Combine(root, "synthetic-engine.exe");
        await File.WriteAllBytesAsync(engine, [0x4e, 0x49, 0x41, 0x4e]);
        var hash = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(engine)));
        var (originalClient, originalPeer) = EdgeQtDuplex.Create();
        await using var peerStream = originalPeer;
        var syntheticOwner = new EdgeQtSyntheticOwner(pid);
#if NIAN_EDGE_SYNTHETIC_FIXTURE
        NativeControlClient? fixtureNative = null;
#endif
        var deps = new DeskflowSessionDependencies
        {
            HasConflictingCore = _ => false,
            StartProcessAsync = (_, _) => Task.FromResult<IDeskflowOwnedProcess>(syntheticOwner),
            ConnectCoreIpcAsync = (_, _) => Task.FromResult(originalClient),
            ConnectNativeAsync = async (_, ct) =>
#if NIAN_EDGE_SYNTHETIC_FIXTURE
                fixtureNative = new NativeControlClient(await LocalControlTransport.ConnectAsync("nian-edge-owner-test-" + pid, ct, pid), syntheticFixture: true)
#else
                new NativeControlClient(await LocalControlTransport.ConnectAsync("nian-edge-owner-test-" + pid, ct, pid))
#endif
        };
        var trusted = vault.GetTrustedDevices();
        var keyboard = new MultiPeerKeyboardSession(engine, hash, Path.Combine(root, "keyboard"), "Host", trusted, deps);
        await using var runtime = new MultiPeerRuntime(vault, Path.Combine(root, "runtime"), "Host", System.Net.IPAddress.Loopback, 0, 0, _ => keyboard, settings);
        await runtime.StartAsync(trusted, default);
        await runtime.CreateScreenTopologyIfAbsentAsync([new("shared", false, [new("Host", "synthetic-monitor", 17), new("Peer", null, 15)])], default);
        var topology = (await runtime.GetScreenTopologyAsync(default))!;
        LiveAnchor? anchor = null;
        await runtime.InstallHostConfirmedAnchorAsync(topology, "shared", "Peer", () => 0, true,
            (_, admission, mapping) => anchor = new LiveAnchor(admission, mapping), default);
        var capability = await runtime.GetConfirmedEdgeCapabilitiesForResearchAsync("Peer").WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(capability.Supported);
        Assert.True(capability.Research);
        Assert.False(capability.Available);
        Assert.False(capability.Active);
        Assert.Empty(anchor!.Targets); // the read must never send a display command
#if NIAN_EDGE_SYNTHETIC_FIXTURE
        Assert.NotNull(fixtureNative);
        var firstOperation = Guid.NewGuid().ToString("N");
        var first = await fixtureNative.SendSyntheticFixtureAsync("fixture-begin", operationId: firstOperation, target: "Peer");
        Assert.True(first.Ok); Assert.True(first.Active); Assert.True(first.Session > 0);
        var failedReturn = await fixtureNative.SendSyntheticFixtureAsync("fixture-return-fail", session: first.Session);
        Assert.False(failedReturn.Ok);
        var secondOperation = Guid.NewGuid().ToString("N");
        Assert.False((await fixtureNative.SendSyntheticFixtureAsync("fixture-begin", operationId: secondOperation, target: "Peer")).Ok);
        Assert.True((await fixtureNative.SendSyntheticFixtureAsync("fixture-confirm-host")).Ok);
        if (!delayed)
        {
            var liveOperation = Guid.NewGuid().ToString("N");
            var lease = await runtime.BeginSyntheticEdgeForResearchAsync("Peer", liveOperation);
            Assert.True(await runtime.ArmSyntheticEdgeForResearchAsync(lease, 1, "Host", "Peer"));
            await vault.RevokeAsync("Peer");
            await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.GetConfirmedEdgeCapabilitiesForResearchAsync("Peer"));
            Assert.True(await lease.RevocationConfirmed.WaitAsync(TimeSpan.FromSeconds(3)));
            Assert.False(lease.IsLocallyOpen);
            Assert.False(await runtime.ArmSyntheticEdgeForResearchAsync(lease, 2, "Host", "Peer"));
            Assert.False((await fixtureNative.SendSyntheticFixtureAsync("fixture-arm", session: lease.Session, ticket: 2, from: "Host", to: "Peer")).Ok);
        }
        else
        {
        // Fixture only: the Qt worker accepts this operation but withholds its
        // reply until it processes the matching revoke on the same connection.
        var delayedOperation = new string('e', 32);
        var delayedBegin = runtime.BeginSyntheticEdgeForResearchAsync("Peer", delayedOperation);
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(3);
        while (!(await fixtureNative.SendSyntheticFixtureAsync("fixture-confirm-host")).Active)
        {
            if (delayedBegin.IsCompleted) await delayedBegin;
            Assert.True(DateTime.UtcNow < deadline, "Qt fixture did not accept the delayed begin.");
            await Task.Delay(10);
        }
        Assert.False(delayedBegin.IsCompleted);
        await vault.RevokeAsync("Peer");
        await Assert.ThrowsAsync<InvalidOperationException>(() => delayedBegin.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.False((await fixtureNative.SendSyntheticFixtureAsync("fixture-confirm-host")).Active);
        Assert.False((await fixtureNative.SendSyntheticFixtureAsync("fixture-begin", operationId: delayedOperation, target: "Peer")).Ok);
        }
        Assert.Empty(anchor.Targets);
#endif
    }

    private sealed class EdgeQtSyntheticOwner(int id) : IDeskflowOwnedProcess
    {
        private readonly TaskCompletionSource<int> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Id { get; } = id;
        public bool HasExited => completion.Task.IsCompleted;
        public Task<int> Completion => completion.Task;
        public Task StopAsync(CancellationToken ct = default) { completion.TrySetResult(0); return Task.CompletedTask; }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class EdgeQtDuplex(Stream input, Stream output) : Stream
    {
        public static (Stream, Stream) Create()
        {
            var a = new Pipe(); var b = new Pipe();
            return (new EdgeQtDuplex(a.Reader.AsStream(), b.Writer.AsStream()), new EdgeQtDuplex(b.Reader.AsStream(), a.Writer.AsStream()));
        }
        public override bool CanRead => true; public override bool CanWrite => true; public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => output.Flush();
        public override Task FlushAsync(CancellationToken ct) => output.FlushAsync(ct);
        public override int Read(byte[] buffer, int offset, int count) => input.Read(buffer, offset, count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) => input.ReadAsync(buffer, ct);
        public override void Write(byte[] buffer, int offset, int count) => output.Write(buffer, offset, count);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default) => output.WriteAsync(buffer, ct);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        protected override void Dispose(bool disposing) { if (disposing) { input.Dispose(); output.Dispose(); } base.Dispose(disposing); }
    }
}
#endif
