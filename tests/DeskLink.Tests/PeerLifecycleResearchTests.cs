#if PEER_LOCAL_REVOCATION_RESEARCH
using NianLink.MultiDevice;

namespace DeskLink.Tests;

public sealed class PeerLifecycleResearchTests
{
    [Fact]
    public async Task CommitCannotBeUsedDuringGateRelease()
    {
        var lifecycle = new PeerConnectionLifecycle();
        Func<Action, bool>? delayed = null;
        var count = 0;
        lifecycle.BeforeResearchGateReleaseForTesting = () => Assert.False(delayed!(() => count++));
        Assert.True(await lifecycle.RunPairingCommitResearchAsync(tryCommit => { delayed = tryCommit; return Task.FromResult(true); }));
        Assert.Equal(0, count);
    }

    [Fact]
    public async Task CloseCannotInvalidateGenerationInMiddleOfSynchronousCommit()
    {
        var lifecycle = new PeerConnectionLifecycle();
        Func<bool>? oldGeneration = null;
        Assert.True(await lifecycle.StartWithResultAsync(current => { oldGeneration = current; return Task.FromResult(true); }));
        using var committing = new ManualResetEventSlim();
        using var finishCommit = new ManualResetEventSlim();
        var task = Task.Run(() => lifecycle.RunPairingCommitResearchAsync(tryCommit => Task.FromResult(tryCommit(() =>
        {
            committing.Set(); finishCommit.Wait(TimeSpan.FromSeconds(5));
        }))));
        Assert.True(committing.Wait(TimeSpan.FromSeconds(5)));
        var closeReachedLock = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lifecycle.BeforeResearchCloseLockForTesting = () => closeReachedLock.SetResult();
        var close = Task.Run(async () => await lifecycle.CloseAsync(() => Task.CompletedTask));
        await closeReachedLock.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            await Task.Delay(100);
            Assert.True(oldGeneration!());
        }
        finally { finishCommit.Set(); }
        Assert.True(await task.WaitAsync(TimeSpan.FromSeconds(5)));
        await close.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(oldGeneration!());
    }

    [Fact]
    public async Task CommitIsSingleUseAndCannotBeUsedByLateTask()
    {
        var lifecycle = new PeerConnectionLifecycle();
        Func<Action, bool>? delayed = null;
        var count = 0;
        Assert.True(await lifecycle.RunPairingCommitResearchAsync(tryCommit =>
        {
            delayed = tryCommit;
            Assert.True(tryCommit(() => count++));
            Assert.False(tryCommit(() => count++));
            return Task.FromResult(true);
        }));
        Assert.False(delayed!(() => count++));
        Assert.Equal(1, count);
    }

    [Fact]
    public async Task StopDuringPreparationInvalidatesCommitBeforeItCanPublish()
    {
        var lifecycle = new PeerConnectionLifecycle();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var committed = false;
        var task = lifecycle.RunPairingCommitResearchAsync(async tryCommit =>
        {
            entered.SetResult(); await resume.Task;
            return tryCommit(() => committed = true);
        });
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var stop = lifecycle.StopAsync(() => Task.CompletedTask);
        resume.SetResult();
        Assert.False(await task.WaitAsync(TimeSpan.FromSeconds(5)));
        await stop.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(committed);
    }

    [Fact]
    public async Task PairingCommitRejectsInFlightStart()
    {
        var lifecycle = new PeerConnectionLifecycle();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var start = lifecycle.StartWithResultAsync(async current => { entered.SetResult(); await resume.Task; return current(); });
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(await lifecycle.RunPairingCommitResearchAsync(tryCommit => Task.FromResult(tryCommit(() => throw new Exception("must not commit")))));
        resume.SetResult(); await start;
    }
}
#endif
