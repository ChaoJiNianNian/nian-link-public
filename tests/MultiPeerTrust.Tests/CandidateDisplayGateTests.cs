#if DISPLAY_LINK_CANDIDATE
using DesktopToolbox.DeskLink.Coordination;

namespace MultiPeerTrust.Tests;

public sealed partial class VaultTests
{
#if NIAN_EDGE_SYNTHETIC_FIXTURE
    [Fact]
    public async Task EdgeFixtureUsesConditionalFocusBeforeDisplay()
    {
        var keyboard = new MultiScreenTestKeyboard();
        var display = new GateTestDisplay();
        await using var manager = new MultiPeerPreviewManager("host", ["one"], keyboard, display: display);
        var result = await manager.SwitchEdgeFixtureAsync("host", "one", "host", 1, () => true, default);
        Assert.True(result.InputTransferred);
        Assert.Equal("acceptedUnverified", result.VideoStatus);
        Assert.Equal(new[] { "one" }, display.Targets);
        await Assert.ThrowsAsync<MultiPeerPreviewManager.FocusChangedBeforeReturnException>(() =>
            manager.SwitchEdgeFixtureAsync("host", "one", "host", 1, () => true, default));
        Assert.Equal(new[] { "one" }, display.Targets);
    }

    [Fact]
    public async Task EdgeFixtureRechecksLeaseAfterWaitingForManagerGate()
    {
        var keyboard = new MultiScreenTestKeyboard();
        var display = new GateTestDisplay();
        await using var manager = new MultiPeerPreviewManager("host", ["one"], keyboard, display: display);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var held = manager.WithCandidateDisplayGateAsync(display, async _ => { entered.TrySetResult(); await release.Task; }, default);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var open = 1;
        var pending = manager.SwitchEdgeFixtureAsync("host", "one", "host", 1, () => Volatile.Read(ref open) == 1, default);
        Interlocked.Exchange(ref open, 0);
        release.TrySetResult();
        await held;
        await Assert.ThrowsAsync<InvalidOperationException>(() => pending.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.Empty(display.Targets);
        Assert.Equal("host", (await keyboard.GetStateAsync(default)).ActiveComputer);
    }
#endif
    [Fact]
    public async Task CandidateReturnInspectionSerializesWithOtherSwitchesAndRejectsWrongDisplay()
    {
        var keyboard = new MultiScreenTestKeyboard();
        var display = new GateTestDisplay();
        await using var manager = new MultiPeerPreviewManager("host", ["one", "two"], keyboard, display: display);
        await Assert.ThrowsAsync<InvalidOperationException>(() => manager.WithCandidateDisplayGateAsync(new GateTestDisplay(), _ => Task.CompletedTask, default));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var guarded = manager.WithCandidateDisplayGateAsync(display, async returnHost =>
        {
            entered.SetResult();
            await release.Task;
            var state = await keyboard.GetStateAsync(default);
            var result = await returnHost(state.ActiveComputer!, state.Revision, default);
            Assert.True(result.InputTransferred);
        }, default);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var other = manager.SwitchNormalAsync("host", "one", default);
        try { Assert.False(other.IsCompleted); }
        finally { release.TrySetResult(); }
        await guarded.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.True((await other.WaitAsync(TimeSpan.FromSeconds(3))).InputTransferred);
        Assert.Equal(new[] { "host", "one" }, display.Targets);
    }

    private sealed class GateTestDisplay : IUnifiedDisplayControl
    {
        internal readonly List<string> Targets = [];
        public Task<DisplaySwitchOutcome> ApplyAsync(string target, CancellationToken ct)
        {
            Targets.Add(target);
            return Task.FromResult(new DisplaySwitchOutcome("acceptedUnverified"));
        }
    }
}
#endif
