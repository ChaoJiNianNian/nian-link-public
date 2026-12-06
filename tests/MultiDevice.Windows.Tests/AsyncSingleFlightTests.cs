using NianLink.MultiDevice;
using System.IO;

namespace MultiDevice.Windows.Tests;

public sealed class AsyncSingleFlightTests
{
    [Fact]
    public async Task ConcurrentInitializersShareOneOwnerAndCloseWaitsForIt()
    {
        var flight = new AsyncSingleFlight();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        Task Open() { Interlocked.Increment(ref calls); return release.Task; }
        var first = flight.RunAsync(Open);
        var second = flight.RunAsync(Open);
        var drain = flight.WaitForCompletionAsync();
        Assert.Equal(1, calls);
        Assert.False(drain.IsCompleted);
        release.SetResult();
        await Task.WhenAll(first, second, drain);
    }

    [Fact]
    public async Task FailedInitializationIsReleasedAndCanBeRetried()
    {
        var flight = new AsyncSingleFlight();
        await Assert.ThrowsAsync<IOException>(() => flight.RunAsync(() => Task.FromException(new IOException("failed"))));
        var calls = 0;
        await flight.RunAsync(() => { calls++; return Task.CompletedTask; });
        Assert.Equal(1, calls);
    }
}
