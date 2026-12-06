using DesktopToolbox.DeskLink.Collaboration.LivePreview;

namespace DeskLink.Tests;

public sealed class LivePreviewUploadControllerTests
{
    [Fact]
    public async Task SameDemandCannotBypassAnUnfinishedStopOrRestartAfterIt()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var callbackEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishUpload = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseCallback = new ManualResetEventSlim();
        var uploads = 0;
        var controller = new LivePreviewUploadController(async (_, token) =>
        {
            Interlocked.Increment(ref uploads);
            using var registration = token.Register(() => { callbackEntered.TrySetResult(); releaseCallback.Wait(TimeSpan.FromSeconds(5)); });
            started.SetResult(); await finishUpload.Task;
        }) { StopTimeoutForTesting = TimeSpan.FromMilliseconds(100) };
        var demand = new LivePreviewDemand(Guid.NewGuid(), new());
        await controller.ObserveAsync(demand, true);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        try
        {
            await Assert.ThrowsAsync<TimeoutException>(() => controller.ObserveAsync(null, false));
            await callbackEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await Assert.ThrowsAsync<TimeoutException>(() => controller.ObserveAsync(demand, true));
            Assert.Equal(1, uploads);
        }
        finally { releaseCallback.Set(); finishUpload.TrySetResult(); }
        await controller.ObserveAsync(demand, true);
        Assert.Equal(1, uploads);
        await controller.DisposeAsync();
    }

    [Fact]
    public async Task BlockedCancellationCallbackTimesOutAndRemainsRetryable()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var callbackEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishUpload = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseCallback = new ManualResetEventSlim();
        var uploads = 0; var callbacks = 0;
        var controller = new LivePreviewUploadController(async (_, token) =>
        {
            Interlocked.Increment(ref uploads);
            using var registration = token.Register(() => { Interlocked.Increment(ref callbacks); callbackEntered.TrySetResult(); releaseCallback.Wait(TimeSpan.FromSeconds(5)); });
            started.SetResult(); await finishUpload.Task;
        }) { StopTimeoutForTesting = TimeSpan.FromMilliseconds(100) };
        await controller.ObserveAsync(new(Guid.NewGuid(), new()), true);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var first = Task.Run(async () => await controller.DisposeAsync());
        try
        {
            await callbackEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Same(first, await Task.WhenAny(first, Task.Delay(TimeSpan.FromSeconds(1))));
            await Assert.ThrowsAsync<TimeoutException>(() => first);
            await Assert.ThrowsAsync<TimeoutException>(() => controller.ObserveAsync(new(Guid.NewGuid(), new()), true));
            Assert.Equal(1, uploads);
            Assert.Equal(1, callbacks);
        }
        finally { releaseCallback.Set(); finishUpload.TrySetResult(); }
        try { await first.WaitAsync(TimeSpan.FromSeconds(3)); } catch (TimeoutException) { }
        await controller.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3));
    }

    [Fact]
    public async Task TimedOutStopRetainsUploadUntilAConfirmedRetry()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var controller = new LivePreviewUploadController(async (_, _) => { started.SetResult(); await finish.Task; })
        { StopTimeoutForTesting = TimeSpan.FromMilliseconds(100) };
        await controller.ObserveAsync(new(Guid.NewGuid(), new()), true);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        try { await Assert.ThrowsAsync<TimeoutException>(() => controller.DisposeAsync().AsTask()); }
        finally { finish.TrySetResult(); }
        await controller.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3));
    }

    [Fact]
    public async Task FailedCancellationCannotLoseAStillRunningUpload()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var controller = new LivePreviewUploadController(async (_, token) =>
        {
            using var registration = token.Register(() => throw new InvalidOperationException("synthetic cancellation callback failure"));
            started.SetResult();
            await finish.Task;
        });
        await controller.ObserveAsync(new(Guid.NewGuid(), new()), true);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await Assert.ThrowsAsync<AggregateException>(() => controller.DisposeAsync().AsTask());
        var retry = controller.DisposeAsync().AsTask();
        try { Assert.False(retry.IsCompleted); }
        finally { finish.TrySetResult(); }
        await retry.WaitAsync(TimeSpan.FromSeconds(3));
    }

    [Fact]
    public async Task OnlyApprovedDemandStartsAndRevokingApprovalStopsTheStream()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        await using var controller = new LivePreviewUploadController(async (_, token) =>
        {
            Interlocked.Increment(ref calls); started.TrySetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
            finally { ended.TrySetResult(); }
        });
        var demand = new LivePreviewDemand(Guid.NewGuid(), new());
        await controller.ObserveAsync(demand, false);
        Assert.Equal(0, calls);
        await controller.ObserveAsync(demand, true);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await controller.ObserveAsync(demand, true);
        Assert.Equal(1, calls);
        await controller.ObserveAsync(demand, false);
        await ended.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await controller.ObserveAsync(demand, true);
        Assert.Equal(1, calls); // an old demand cannot restart after consent is withdrawn
    }

    [Fact]
    public async Task ANewDemandMayStartAfterAFormerStreamEnded()
    {
        var calls = 0;
        await using var controller = new LivePreviewUploadController(async (_, token) =>
        { Interlocked.Increment(ref calls); await Task.Delay(Timeout.InfiniteTimeSpan, token); });
        await controller.ObserveAsync(new(Guid.NewGuid(), new()), true);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        while (Volatile.Read(ref calls) < 1) await Task.Delay(5, timeout.Token);
        await controller.ObserveAsync(null, false);
        await controller.ObserveAsync(new(Guid.NewGuid(), new()), true);
        while (Volatile.Read(ref calls) < 2) await Task.Delay(5, timeout.Token);
        Assert.Equal(2, calls);
    }
}
