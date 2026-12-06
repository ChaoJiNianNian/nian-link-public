namespace DesktopToolbox.DeskLink.Coordination;

public sealed record DisplayInputObservation(uint? CurrentInput, bool Reliable);

/// <summary>The underlying helper may still issue its physical operation.</summary>
public sealed class UnconfirmedDisplayOperationException : IOException
{
    public UnconfirmedDisplayOperationException() : base("显示器操作结束尚未确认。") { }
}

/// <summary>
/// Device implementations must retain their operation until the physical driver has stopped;
/// cancellation cannot be reported as completion while a native write may still occur.
/// A verified outcome requires reliable physical confirmation, not just an accepted write.
/// </summary>
public interface IMultiPeerDisplayDevice
{
    bool IsBoundToLocalScreen(string screenId, string localMonitorId) => false;
    Task<DisplayInputObservation> ReadAsync(string monitor, CancellationToken ct);
    Task<DisplaySwitchOutcome> WriteAsync(string monitor, uint input, CancellationToken ct);
}

/// <summary>Locally validates an authenticated request before allowing a display write.</summary>
public sealed class MultiPeerDisplayExecutor(MultiPeerDisplayCommandGuard guard, IMultiPeerDisplayDevice device)
{
    private readonly MultiPeerDisplayCommandGuard guard = guard ?? throw new ArgumentNullException(nameof(guard));
    private readonly IMultiPeerDisplayDevice device = device ?? throw new ArgumentNullException(nameof(device));
    private int unresolved;
    public Guid Epoch => guard.Epoch;
    public bool HasUnresolvedOperation => Volatile.Read(ref unresolved) != 0 || DeviceHasUnresolvedOperation();

    public Task<DisplaySwitchOutcome> ExecuteAsync(MultiPeerDisplayRequest request, CancellationToken ct = default, Func<bool>? permitted = null) =>
        ExecuteCoreAsync(request, ct, permitted, null);

    // Internal candidate only: a fresh short vault check occurs before the
    // read and again after it. The vault gate is released before hardware I/O.
    internal Task<DisplaySwitchOutcome> ExecuteAuthorizedAsync(MultiPeerDisplayRequest request,
        Func<CancellationToken, Task<bool>> permitted, CancellationToken ct = default) =>
        ExecuteCoreAsync(request, ct, null, permitted ?? throw new ArgumentNullException(nameof(permitted)));

    private async Task<DisplaySwitchOutcome> ExecuteCoreAsync(MultiPeerDisplayRequest request, CancellationToken ct,
        Func<bool>? permitted, Func<CancellationToken, Task<bool>>? authorized)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!await guard.Operation.WaitAsync(0, ct)) return new("failed", "上一次显示器操作尚未完成。");
        var admitted = false;
        try
        {
            // A live child belonging to the active operation is not evidence
            // of an unconfirmed exit. Only inspect and latch after acquiring
            // exclusive ownership of this executor's operation gate.
            if (HasUnresolvedOperation) throw new UnconfirmedDisplayOperationException();
            if (!IsPermitted(permitted) || !await IsAuthorizedAsync(authorized, ct)) return new("failed", "显示器切换权限已关闭。");
            guard.ValidateBeforeRead(request);
            var observed = await device.ReadAsync(request.MonitorId, ct);
            if (DeviceHasUnresolvedOperation()) throw new UnconfirmedDisplayOperationException();
            if (!observed.Reliable || observed.CurrentInput is null || !IsPermitted(permitted) || !await IsAuthorizedAsync(authorized, ct))
                return new("failed", "无法确认显示器当前输入，未执行切换。 ");
            guard.Begin(request, observed.CurrentInput);
            admitted = true;
            if (!IsPermitted(permitted) || !await IsAuthorizedAsync(authorized, ct)) return new("failed", "显示器切换权限已关闭。");
            if (authorized is not null && !guard.IsAdmittedAndUnexpired(request)) return new("failed", "显示器切换请求已过期。");
            var result = await device.WriteAsync(request.MonitorId, request.TargetInput, ct);
            if (DeviceHasUnresolvedOperation()) throw new UnconfirmedDisplayOperationException();
            return result.Status is "verified" or "acceptedUnverified" or "failed"
                ? result : new("failed", "显示器切换结果无法识别。");
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or ArgumentException or TimeoutException or OperationCanceledException)
        {
            if (error is UnconfirmedDisplayOperationException || DeviceHasUnresolvedOperation())
            {
                Interlocked.Exchange(ref unresolved, 1);
                throw new UnconfirmedDisplayOperationException();
            }
            return new("failed", admitted ? "显示器操作未确认，请检查实际画面。" : "显示器切换未通过本机检查。");
        }
        finally { try { if (admitted && Volatile.Read(ref unresolved) == 0) guard.Complete(request.Id); } finally { guard.Operation.Release(); } }
    }

    private bool DeviceHasUnresolvedOperation()
    {
        try { return device is IDisplayOperationLifetime { HasUnresolvedOperation: true }; }
        catch (Exception) { return true; }
    }

    private static bool IsPermitted(Func<bool>? permitted)
    { try { return permitted?.Invoke() != false; } catch (Exception) { return false; } }

    private static async Task<bool> IsAuthorizedAsync(Func<CancellationToken, Task<bool>>? permitted, CancellationToken ct)
    {
        if (permitted is null) return true;
        try { return await permitted(ct).ConfigureAwait(false); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception) { return false; }
    }
}
