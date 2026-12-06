using NianLink.MultiDevice;

namespace MultiDevice.Windows.Tests;

public sealed class PeerDataRetirementTests
{
    [Fact]
    public async Task FailedCloseRetainsSameResourceAndBlocksReplacementUntilRetrySucceeds()
    {
        var retirement = new PeerDataRetirement<object>();
        var old = new object(); object? active = old;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = retirement.RetireAsync(() => { var item = active; active = null; return item; }, async item =>
        {
            Assert.Same(old, item); entered.SetResult(); await finish.Task; throw new TimeoutException("synthetic drain timeout");
        });
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Null(active);
        Assert.True(retirement.HasPending);
        Assert.Same(old, retirement.Pending);
        finish.SetResult();
        await Assert.ThrowsAsync<TimeoutException>(() => first);
        Assert.True(retirement.HasPending);
        Assert.Same(old, retirement.Pending);
        var calls = 0;
        await retirement.RetireAsync(() => { throw new Exception("must not replace pending resource"); }, item =>
        { Assert.Same(old, item); calls++; return Task.CompletedTask; });
        Assert.Equal(1, calls);
        Assert.False(retirement.HasPending);
        Assert.Null(retirement.Pending);
    }

    [Fact]
    public async Task ConcurrentCloseSharesOneDrain()
    {
        var retirement = new PeerDataRetirement<object>();
        object? active = new object();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        Task Close(object _) { calls++; entered.SetResult(); return finish.Task; }
        object? Detach() { var item = active; active = null; return item; }
        var first = retirement.RetireAsync(Detach, Close);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var second = retirement.RetireAsync(Detach, Close);
        Assert.True(retirement.HasPending);
        finish.SetResult(); await Task.WhenAll(first, second);
        Assert.Equal(1, calls);
        Assert.False(retirement.HasPending);
    }
}
