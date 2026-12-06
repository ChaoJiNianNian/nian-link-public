#if DISPLAY_LINK_CANDIDATE
using DesktopToolbox.DeskLink.Collaboration;
using DesktopToolbox.DeskLink.Coordination;

namespace DesktopToolbox.Mac.Services;

// Research-only contract: no production adapter or authorization integration.
internal sealed class ResearchDisplayWorker(CollaborationClient client, MultiPeerDisplayExecutor executor, Func<bool> permitted, Func<Task>? afterAck = null, Func<Task>? afterStatus = null, Func<CollaborationStatus, CancellationToken, Task<bool>>? replyOfferChallenge = null)
{
    internal async Task<bool> PollAsync(CancellationToken ct, Func<bool> stillAdmitted)
    {
        void RequireAdmission()
        {
            ct.ThrowIfCancellationRequested();
            if (!stillAdmitted()) throw new InvalidOperationException("显示操作已停止，结果未确认。");
        }
        RequireAdmission();
        if (!permitted()) return false;
        var status = await client.GetStatusAsync(ct, displayEpoch: executor.Epoch);
        if (afterStatus is not null) await afterStatus(); // Test-only interruption after the server response.
        RequireAdmission();
        if (replyOfferChallenge is not null && status.DisplayOfferChallengeId is not null)
        {
            if (!permitted()) throw new InvalidOperationException("显示器授权已关闭。");
            if (!await replyOfferChallenge(status, ct))
            {
                // A command in the same response may already be delivered;
                // retain the pending journal instead of declaring no request.
                if (status.DisplayRequest is not null) throw new InvalidOperationException("显示器操作与尚未确认的提议同时到达。");
                return false;
            }
            RequireAdmission();
        }
        if (status.DisplayRequest is not { } request) return false;
        var result = await executor.ExecuteAsync(request, ct, () => stillAdmitted() && permitted());
        // A cancellation or permission loss does not prove the driver stopped.
        RequireAdmission();
        if (!permitted()) throw new InvalidOperationException("显示操作结果未确认。");
        // The current executor reports both pre-write failures and uncertain
        // driver outcomes as "failed".  A completion ACK would erase the
        // distinction, so retain the local pending journal and the delivered
        // remote request until a separate reconciliation can establish it.
        if (result.Status is not ("verified" or "acceptedUnverified"))
            throw new InvalidOperationException("显示操作结果未确认，未确认完成回执。");
        await client.CompleteDisplayRequestAsync(request.Id, result.Status, ct);
        if (afterAck is not null) await afterAck(); // Deterministic test of an uncertain local completion, not a real network fault.
        return true;
    }
}

#endif
