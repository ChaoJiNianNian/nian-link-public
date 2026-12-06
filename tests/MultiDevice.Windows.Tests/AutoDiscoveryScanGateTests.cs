using NianLink.MultiDevice;

namespace MultiDevice.Windows.Tests;

public sealed class AutoDiscoveryScanGateTests
{
    [Fact]
    public void RepeatsAfterNaturalExpiryAndDoesNotOverlapStartOrActiveScan()
    {
        var gate = new AutoDiscoveryScanGate();
        Assert.False(gate.ShouldStart(onPage: true, ready: false, alreadyRunning: false));
        Assert.True(gate.ShouldStart(onPage: true, ready: true, alreadyRunning: false));
        Assert.False(gate.ShouldStart(onPage: true, ready: true, alreadyRunning: false));
        gate.ScanStartFinished();
        Assert.False(gate.ShouldStart(onPage: true, ready: true, alreadyRunning: true));
        Assert.True(gate.ShouldStart(onPage: true, ready: true, alreadyRunning: false));
    }

    [Fact]
    public void UserStopAndPairingSuspendUntilAnotherVisitOrExplicitScan()
    {
        var gate = new AutoDiscoveryScanGate();
        gate.Pause();
        Assert.False(gate.ShouldStart(onPage: true, ready: true, alreadyRunning: false));
        Assert.True(gate.TryStartManualScan(pairingBusy: false));
        gate.ScanStartFinished();
        Assert.True(gate.ShouldStart(onPage: true, ready: true, alreadyRunning: false));
        gate.ScanStartFinished();
        gate.Pause();
        gate.LeavePage();
        Assert.True(gate.ShouldStart(onPage: true, ready: true, alreadyRunning: false));
    }

    [Fact]
    public void LateStartKeepsGateClosedAcrossFastPageNavigation()
    {
        var gate = new AutoDiscoveryScanGate();
        Assert.True(gate.ShouldStart(onPage: true, ready: true, alreadyRunning: false));
        gate.LeavePage();
        Assert.False(gate.ShouldStart(onPage: true, ready: true, alreadyRunning: false));
        gate.ScanStartFinished();
        Assert.True(gate.ShouldStart(onPage: true, ready: true, alreadyRunning: false));
    }

    [Fact]
    public void ConcurrentManualStartDoesNotReleaseAutomaticGuardEarly()
    {
        var gate = new AutoDiscoveryScanGate();
        Assert.True(gate.ShouldStart(onPage: true, ready: true, alreadyRunning: false));
        Assert.True(gate.TryStartManualScan(pairingBusy: false));
        gate.ScanStartFinished();
        Assert.False(gate.ShouldStart(onPage: true, ready: true, alreadyRunning: false));
        gate.ScanStartFinished();
        Assert.True(gate.ShouldStart(onPage: true, ready: true, alreadyRunning: false));
    }

    [Fact]
    public void ScanFailureDoesNotRetryInBackground()
    {
        var gate = new AutoDiscoveryScanGate();
        Assert.True(gate.ShouldStart(onPage: true, ready: true, alreadyRunning: false));
        gate.Pause();
        gate.ScanStartFinished();
        Assert.False(gate.ShouldStart(onPage: true, ready: true, alreadyRunning: false));
    }

    [Fact]
    public void PairingCompletionResumesOnlyWhenSettledAndNotStoppedByUser()
    {
        var gate = new AutoDiscoveryScanGate();
        gate.BeginPairing();
        Assert.False(gate.TryStartManualScan(pairingBusy: true));
        Assert.False(gate.ShouldStart(onPage: true, ready: true, alreadyRunning: false));
        gate.FinishPairing(settled: false);
        Assert.False(gate.ShouldStart(onPage: true, ready: true, alreadyRunning: false));
        gate.FinishPairing(settled: true);
        Assert.True(gate.ShouldStart(onPage: true, ready: true, alreadyRunning: false));
        gate.ScanStartFinished();
        gate.BeginPairing();
        gate.Pause();
        gate.FinishPairing(settled: true);
        Assert.False(gate.ShouldStart(onPage: true, ready: true, alreadyRunning: false));
    }

    [Fact]
    public void PeerResponderRenewsOnPageButExplicitStopWins()
    {
        var gate = new AutoDiscoveryScanGate();
        Assert.True(gate.ShouldStart(onPage: true, ready: true, alreadyRunning: false));
        gate.ScanStartFinished();
        Assert.False(gate.ShouldStart(onPage: true, ready: true, alreadyRunning: true));
        Assert.True(gate.ShouldStart(onPage: true, ready: true, alreadyRunning: false));
        gate.ScanStartFinished();
        gate.Pause();
        Assert.False(gate.ShouldStart(onPage: true, ready: true, alreadyRunning: false));
        gate.LeavePage();
        Assert.False(gate.ShouldStart(onPage: false, ready: true, alreadyRunning: false));
        Assert.True(gate.ShouldStart(onPage: true, ready: true, alreadyRunning: false));
    }

    [Fact]
    public void PeerConnectRunsOnceAndManualStopPreventsAutomaticReconnect()
    {
        var gate = new AutoPeerConnectionGate();
        Assert.False(gate.TryBegin(hasPairing: false, ready: true));
        Assert.False(gate.TryBegin(hasPairing: true, ready: false));
        Assert.True(gate.TryBegin(hasPairing: true, ready: true));
        Assert.False(gate.TryBegin(hasPairing: true, ready: true));
        gate.NewPairingConfirmed();
        Assert.True(gate.TryBegin(hasPairing: true, ready: true));
        gate.StoppedByUser();
        Assert.False(gate.TryBegin(hasPairing: true, ready: true));
    }

    [Fact]
    public void EmptyAfterPreviouslyFoundCandidatesRequestsOneNewRound()
    {
        var gate = new AutoDiscoveryScanGate();
        gate.BeginRound();
        Assert.False(gate.ShouldRotate(hasValidCandidates: false, selectingOrPairing: false));
        Assert.False(gate.ShouldRotate(hasValidCandidates: true, selectingOrPairing: false));
        Assert.False(gate.ShouldRotate(hasValidCandidates: false, selectingOrPairing: true));
        Assert.True(gate.ShouldRotate(hasValidCandidates: false, selectingOrPairing: false));
        Assert.False(gate.ShouldRotate(hasValidCandidates: false, selectingOrPairing: false));
    }

    [Fact]
    public void UserStopAndPairingAlwaysBlockRotation()
    {
        var gate = new AutoDiscoveryScanGate();
        gate.BeginRound();
        gate.ShouldRotate(hasValidCandidates: true, selectingOrPairing: false);
        gate.Pause();
        Assert.False(gate.ShouldRotate(hasValidCandidates: false, selectingOrPairing: false));
        gate.LeavePage();
        gate.BeginRound();
        gate.ShouldRotate(hasValidCandidates: true, selectingOrPairing: false);
        gate.BeginPairing();
        Assert.False(gate.ShouldRotate(hasValidCandidates: false, selectingOrPairing: false));
    }
}
