namespace DesktopToolbox.DeskLink.Coordination;

public sealed partial class MultiPeerPreviewManager
{
    private bool hostReclaimUnconfirmed;
    private void RequireReclaimSettled()
    {
        if (hostReclaimUnconfirmed)
            throw new InvalidOperationException("请先在主控重试「只收回键鼠」，确认键鼠位置。");
    }

    // Called only by the local host. Never reuse SwitchNormalAsync here: it
    // runs the old viewer's return and can also submit a physical display write.
    public async Task<DeskLinkSwitchResult> ReclaimHostInputAsync(CancellationToken ct = default)
    {
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
#if NIAN_FENCE_RESEARCH
            RequireNoEmergency();
#endif
            ct.ThrowIfCancellationRequested();
            if (current is not null)
            {
                await current.RetirePreviewWithoutReturnAsync(CancellationToken.None).ConfigureAwait(false);
                current = null;
            }
            hostReclaimUnconfirmed = true;
#if DISPLAY_LINK_CANDIDATE
            focusBlockedByDisplayRevision = null;
#endif
            var before = await keyboard.GetStateAsync(ct).ConfigureAwait(false);
            if (!Ready(before) || before.ActiveComputer is not { } active ||
                active != host && !peers.Contains(active)) return Unknown();
            displayGuard.RecordPreview(before.Revision);
            if (active != host)
            {
                var result = await keyboard.SwitchIfCurrentAsync(host, active, before.Revision, ct).ConfigureAwait(false);
                if (!result.Ok || !result.InputTransferred || result.ActiveComputer != host) return Unknown();
            }
            var after = await keyboard.GetStateAsync(ct).ConfigureAwait(false);
            displayGuard.RecordPreview(after.Revision);
            if (!Ready(after) || after.ActiveComputer != host || after.Revision < before.Revision ||
                active != host && after.Revision == before.Revision) return Unknown();
            hostReclaimUnconfirmed = false;
            return new() { Target = host, ActiveComputer = host, Ok = true, InputTransferred = true, VideoStatus = "notAttempted" };
        }
        finally { gate.Release(); }

        static bool Ready(DeskLinkState state) => state.ProcessState == DeskLinkProcessState.Running &&
            state.NativeControlAvailable && state.Revision >= 0;
        DeskLinkSwitchResult Unknown() => new() { Target = host, VideoStatus = "notAttempted",
            Error = "未确认键鼠已回主控。请检查键鼠位置，重试「只收回键鼠」。" };
    }
}
