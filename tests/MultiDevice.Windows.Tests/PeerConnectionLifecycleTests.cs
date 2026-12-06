using NianLink.MultiDevice;

namespace MultiDevice.Windows.Tests;

public sealed class PeerConnectionLifecycleTests
{
    [Fact]
    public async Task StopInvalidatesEarlierStartEvenWhilePairingLeaseIsHeld()
    {
        var lifecycle = new PeerConnectionLifecycle();
        Func<bool>? oldGeneration = null;
        Assert.True(await lifecycle.StartWithResultAsync(current => { oldGeneration = current; return Task.FromResult(true); }));
        Assert.True(oldGeneration!());
        using var pairing = lifecycle.TryBeginPairing();
        Assert.NotNull(pairing);
        await lifecycle.StopAsync(() => Task.CompletedTask);
        Assert.False(oldGeneration!());
    }

    [Fact]
    public async Task StopCannotSlipBetweenStartRegistrationAndItsGenerationCapture()
    {
        var lifecycle = new PeerConnectionLifecycle();
        using var registered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var stopCalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopInvalidated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var continueStart = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lifecycle.StartRegisteredForTesting = () => { registered.Set(); release.Wait(); };
        lifecycle.StopInvalidatedForTesting = () => stopInvalidated.TrySetResult();
        var start = Task.Run(() => lifecycle.StartWithResultAsync(async current => { await continueStart.Task; return current(); }));
        Assert.True(registered.Wait(TimeSpan.FromSeconds(5)));
        var stop = Task.Run(async () => { stopCalled.SetResult(); await lifecycle.StopAsync(() => Task.CompletedTask); });
        await stopCalled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            // A paused registration holds the state lock: stop cannot complete until its generation is captured.
            Assert.NotSame(stop, await Task.WhenAny(stop, Task.Delay(200)));
        }
        finally { release.Set(); }
        await stopInvalidated.Task.WaitAsync(TimeSpan.FromSeconds(5));
        continueStart.TrySetResult();
        await stop.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(await start.WaitAsync(TimeSpan.FromSeconds(5)));
    }
    [Fact]
    public async Task DelayedStartAndPairingCommitCannotOverlapInEitherDirection()
    {
        var lifecycle = new PeerConnectionLifecycle();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var start = lifecycle.StartWithResultAsync(async current => { entered.SetResult(); await release.Task; return current(); });
        await entered.Task;
        Assert.Null(lifecycle.TryBeginPairing());
        release.SetResult();
        Assert.True(await start);
        using (var pairing = lifecycle.TryBeginPairing())
        {
            Assert.NotNull(pairing);
            var ran = false;
            Assert.False(await lifecycle.StartWithResultAsync(_ => { ran = true; return Task.FromResult(true); }));
            Assert.False(ran);
        }
        Assert.True(await lifecycle.StartWithResultAsync(_ => Task.FromResult(true)));
    }

    [Fact]
    public async Task StopBeforeStartCompletesReturnsFalseAndNeverReportsStarted()
    {
        var lifecycle = new PeerConnectionLifecycle();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var start = lifecycle.StartWithResultAsync(async current => { entered.SetResult(); await release.Task; return current(); });
        await entered.Task;
        var stop = lifecycle.StopAsync(() => Task.CompletedTask);
        release.SetResult();
        Assert.False(await start);
        await stop;
    }
    [Fact]
    public async Task StopDuringDelayedStartInvalidatesItBeforePublicationAndWaitsForCleanup()
    {
        var lifecycle = new PeerConnectionLifecycle();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var published = false;
        var disposed = false;
        var stopped = false;
        var start = lifecycle.StartAsync(async current =>
        {
            entered.SetResult();
            await release.Task;
            if (!current()) { disposed = true; return; }
            published = true;
        });
        await entered.Task;
        var stop = lifecycle.StopAsync(() => { stopped = true; return Task.CompletedTask; });
        Assert.False(stop.IsCompleted);
        release.SetResult();
        await Task.WhenAll(start, stop);
        Assert.True(disposed);
        Assert.True(stopped);
        Assert.False(published);
    }

    [Fact]
    public async Task FailedStartDoesNotBlockStopOrLaterStart()
    {
        var lifecycle = new PeerConnectionLifecycle();
        await Assert.ThrowsAsync<InvalidOperationException>(() => lifecycle.StartAsync(_ => throw new InvalidOperationException()));
        var stopped = false;
        await lifecycle.StopAsync(() => { stopped = true; return Task.CompletedTask; });
        var started = false;
        await lifecycle.StartAsync(current => { started = current(); return Task.CompletedTask; });
        Assert.True(stopped);
        Assert.True(started);
    }

    [Fact]
    public async Task ClosingInvalidatesPendingStartAndRejectsNewStartsUntilCloseFailureIsReset()
    {
        var lifecycle = new PeerConnectionLifecycle();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var oldPublished = false;
        var start = lifecycle.StartAsync(async current => { entered.SetResult(); await release.Task; oldPublished = current(); });
        await entered.Task;
        var close = lifecycle.CloseAsync(() => Task.CompletedTask);
        var newPublished = false;
        var lateStart = lifecycle.StartAsync(_ => { newPublished = true; return Task.CompletedTask; });
        release.SetResult();
        await Task.WhenAll(start, close, lateStart);
        Assert.False(oldPublished);
        Assert.False(newPublished);
        lifecycle.CancelClose();
        await lifecycle.StartAsync(current => { newPublished = current(); return Task.CompletedTask; });
        Assert.True(newPublished);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task FailedDisposalStillAttemptsEveryResource(int failure)
    {
        var visited = new List<int>();
        Task Dispose(int index) { visited.Add(index); if (failure == index) throw new InvalidOperationException(); return Task.CompletedTask; }
        await Assert.ThrowsAsync<InvalidOperationException>(() => PeerStartFailureCleanup.RunAsync(() => Dispose(0), () => Dispose(1), () => Dispose(2)));
        Assert.Equal(new[] { 0, 1, 2 }, visited);
    }
}
