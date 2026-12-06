using System;
using System.Threading.Tasks;

namespace NianLink.MultiDevice;

// Shares one in-flight initialization; errors do not poison a later attempt.
internal sealed class AsyncSingleFlight
{
    private readonly object gate = new();
    private Task? current;

    internal Task RunAsync(Func<Task> operation)
    {
        TaskCompletionSource completion;
        lock (gate)
        {
            if (current is not null) return current;
            completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            current = completion.Task;
        }
        _ = CompleteAsync(operation, completion);
        return completion.Task;
    }

    private async Task CompleteAsync(Func<Task> operation, TaskCompletionSource completion)
    {
        Exception? error = null;
        try { await operation(); }
        catch (Exception failure) { error = failure; }
        lock (gate) { if (ReferenceEquals(current, completion.Task)) current = null; }
        if (error is null) completion.TrySetResult();
        else completion.TrySetException(error);
    }

    internal async Task WaitForCompletionAsync()
    {
        Task? pending;
        lock (gate) pending = current;
        if (pending is null) return;
        try { await pending; } catch (Exception) { /* The initiating operation reports its own failure. */ }
    }
}
