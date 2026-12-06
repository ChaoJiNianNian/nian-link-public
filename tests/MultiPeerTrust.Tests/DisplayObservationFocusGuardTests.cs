#if DISPLAY_LINK_CANDIDATE
using DesktopToolbox.DeskLink;
using DesktopToolbox.DeskLink.Coordination;

namespace MultiPeerTrust.Tests;

public sealed class DisplayObservationFocusGuardTests
{
    [Fact]
    public void ReconciliationRechecksCurrentFocusAndRejectsPreviewOrDisconnectedState()
    {
        var guard = new MultiPeerDisplayIntentGuard("host", ["one"]);
        var first = State("one", 10);
        Assert.True(guard.Accept(new("one", 10), first, false));
        Assert.True(guard.AcceptAfterObservation(new("one", 10), first, false));
        Assert.False(guard.AcceptAfterObservation(new("one", 9), State("one", 9), false));
        Assert.False(guard.AcceptAfterObservation(new("one", 10), first with { ConnectedComputers = [] }, false));
        Assert.False(guard.AcceptAfterObservation(new("one", 10), first with { NativeControlAvailable = false }, false));
        Assert.False(guard.AcceptAfterObservation(new("one", 10), first with { DisplaySuppressed = true }, false));
        Assert.False(guard.AcceptAfterObservation(new("one", 10), first, false));
        Assert.True(guard.AcceptAfterObservation(new("host", 11), State("host", 11), false));
    }

    private static DeskLinkState State(string active, long revision) => new()
    { ProcessState = DeskLinkProcessState.Running, NativeControlAvailable = true, ActiveComputer = active,
        Revision = revision, ConnectedComputers = ["one"] };
}
#endif
