#if DISPLAY_LINK_CANDIDATE
using System;
using System.Threading.Tasks;

namespace NianLink.MultiDevice;

// Holds the stop action until the same session has reported a definite stop.
// The caller must invalidate its thread-safe display snapshot before calling Invalidate.
internal sealed class PeerSetupRetirement
{
    private readonly object sync = new();
    private Func<Task<bool>>? active, retiring;
    private Task<bool>? retirement;

    internal bool TryStart(Func<Task<bool>> stop)
    {
        ArgumentNullException.ThrowIfNull(stop);
        lock (sync)
        {
            if (active is not null) return false;
            if (retiring is not null)
            {
                if (retirement is not { IsCompletedSuccessfully: true } || !retirement.Result) return false;
                retiring = null; retirement = null;
            }
            active = stop;
            return true;
        }
    }

    internal void Invalidate()
    {
        Func<Task<bool>>? stop;
        TaskCompletionSource<bool>? result;
        lock (sync)
        {
            stop = active;
            if (stop is null) return;
            active = null; retiring = stop;
            result = new(TaskCreationOptions.RunContinuationsAsynchronously);
            retirement = result.Task;
        }
        _ = StopAsync(stop, result);
    }

    internal Task<bool> RetryStopAsync()
    {
        Func<Task<bool>>? stop;
        TaskCompletionSource<bool> result;
        lock (sync)
        {
            if (active is not null) return Task.FromResult(false);
            stop = retiring;
            if (stop is null) return Task.FromResult(true);
            if (retirement is { IsCompleted: false }) return retirement;
            if (retirement is { IsCompletedSuccessfully: true } && retirement.Result) return retirement;
            result = new(TaskCreationOptions.RunContinuationsAsynchronously);
            retirement = result.Task;
        }
        _ = StopAsync(stop, result);
        return result.Task;
    }

    private static async Task StopAsync(Func<Task<bool>> stop, TaskCompletionSource<bool> result)
    {
        try { result.TrySetResult(await stop().ConfigureAwait(false)); }
        catch (Exception) { result.TrySetResult(false); }
    }
}
#endif
