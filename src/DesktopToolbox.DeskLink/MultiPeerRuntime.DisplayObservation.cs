#if DISPLAY_LINK_CANDIDATE
using DesktopToolbox.DeskLink.Coordination;

namespace DesktopToolbox.DeskLink;

public sealed partial class MultiPeerRuntime
{
    // The active graph owns both the session and completed command. Exposing
    // the snapshot is not proof that the physical display changed.
    internal async Task<CandidateDisplaySession.Observation?> GetCandidateDisplayObservationAsync(string screenId, CancellationToken ct)
    {
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (disposed) return null;
            return activeDisplayGraph?.GetUnconfirmedSwitch(screenId);
        }
        finally { gate.Release(); }
    }

    // Independent of the published device list, which may already be empty
    // while a failed stop still owns a terminal remote display operation.
    internal async Task<CandidateDisplaySession.Observation[]> GetCandidateDisplayStopObservationsAsync(CancellationToken ct)
    {
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (disposed) return [];
            return activeDisplayGraph?.GetStopCleanupObservations() ?? [];
        }
        finally { gate.Release(); }
    }

    // The caller must present the exact snapshot to a user who actually sees
    // the screen; focus and DDC replies do not count as that observation.
    internal async Task<string> ConfirmCandidateDisplayObservationAsync(Guid sessionId, string screenId, Guid commandId,
        string visibleDevice, CancellationToken ct, Func<bool>? observationCurrent = null)
    {
        CandidateDisplaySession graph;
        string visible;
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (disposed || activeDisplayGraph is null)
                throw new InvalidOperationException("显示器连接已停止，请重新核对。");
            visible = await activeDisplayGraph.ConfirmObservedAsync(sessionId, screenId, commandId, visibleDevice, ct, observationCurrent).ConfigureAwait(false);
            graph = activeDisplayGraph;
        }
        finally { gate.Release(); }
        await ReconcileAfterObservationAsync(graph).ConfigureAwait(false);
        return visible;
    }

    // Confirmation has already committed. Use a bounded independent token so
    // caller cancellation cannot erase the subsequent focus reconciliation.
    private async Task ReconcileAfterObservationAsync(CandidateDisplaySession graph)
    {
        var manager = Volatile.Read(ref previewManager);
        if (manager is not null && ReferenceEquals(Volatile.Read(ref activeDisplayGraph), graph))
        {
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
                var result = await manager.ReconcileAfterDisplayObservationAsync(graph.Display, timeout.Token).ConfigureAwait(false);
                if (result?.Status == "failed") graph.SetReconciliationError("画面已确认，但最新键鼠目标未能重新切屏，请检查后重新切换。");
                else if (result is { DriverFinished: true, Status: "verified" or "acceptedUnverified" }) graph.SetReconciliationError(null);
            }
            catch (Exception error) when (error is IOException or InvalidOperationException or UnauthorizedAccessException or System.Net.Sockets.SocketException or TimeoutException or OperationCanceledException)
            {
                graph.SetReconciliationError("画面已确认，但键鼠目标无法重新核对，请检查后重新切换。");
            }
        }
    }
}
#endif
