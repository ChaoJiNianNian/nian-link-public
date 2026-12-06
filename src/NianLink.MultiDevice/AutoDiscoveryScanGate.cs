using System;

namespace NianLink.MultiDevice;

// A running or starting scan prevents duplicate work. Explicit stop and pairing
// pause automatic scanning until the user scans again or leaves the page.
internal sealed class AutoDiscoveryScanGate
{
    private bool paused;
    private bool pairing;
    private int starting;
    private bool roundHadCandidates, roundRotating;
    internal bool IsPaused => paused || pairing;

    internal bool ShouldStart(bool onPage, bool ready, bool alreadyRunning)
    {
        if (!onPage) return false;
        if (!ready || paused || pairing || starting != 0 || alreadyRunning) return false;
        starting++;
        return true;
    }

    internal bool TryStartManualScan(bool pairingBusy)
    {
        if (pairingBusy) return false;
        paused = false; pairing = false; starting++;
        return true;
    }
    internal void ScanStartFinished() { if (starting > 0) starting--; }
    internal void Pause() => paused = true;
    internal void BeginPairing() => pairing = true;
    internal void FinishPairing(bool settled) { if (settled) pairing = false; }
    internal void BeginRound() { roundHadCandidates = false; roundRotating = false; }
    internal bool ShouldRotate(bool hasValidCandidates, bool selectingOrPairing)
    {
        if (hasValidCandidates) roundHadCandidates = true;
        if (paused || pairing || selectingOrPairing || hasValidCandidates || !roundHadCandidates || roundRotating) return false;
        roundRotating = true;
        return true;
    }
    internal void LeavePage() { paused = false; pairing = false; BeginRound(); }
}

// Automatically connect a saved pairing once; explicit stop wins until a new pairing.
internal sealed class AutoPeerConnectionGate
{
    private bool attempted;
    private bool stopped;
    private int attempts;
    private DateTimeOffset retryAfter;
    private long generation;
    internal long AttemptGeneration => generation;
    internal bool CanBegin(bool hasPairing, bool ready, DateTimeOffset? now = null) =>
        hasPairing && ready && !attempted && !stopped && attempts < 5 && (now ?? DateTimeOffset.UtcNow) >= retryAfter;
    internal bool TryBegin(bool hasPairing, bool ready, DateTimeOffset? now = null)
    {
        if (!CanBegin(hasPairing, ready, now)) return false;
        attempted = true;
        attempts++;
        generation++;
        return true;
    }
    internal bool TransientFailure(DateTimeOffset now)
    {
        if (stopped || attempts >= 5) return false;
        retryAfter = now.AddSeconds(Math.Min(30, 1 << attempts));
        attempted = false;
        return true;
    }
    internal bool IsCurrentAttempt(long attemptGeneration) => attemptGeneration == generation && attempted && !stopped;
    internal bool TransientFailure(long attemptGeneration, DateTimeOffset now) =>
        IsCurrentAttempt(attemptGeneration) && TransientFailure(now);
    internal void CancelAttempt(long attemptGeneration)
    {
        if (attemptGeneration != generation || stopped || !attempted) return;
        attempted = false;
        if (attempts > 0) attempts--;
    }
    internal void StoppedByUser() { generation++; attempted = true; stopped = true; }
    internal void NewPairingConfirmed() { generation++; attempted = stopped = false; attempts = 0; retryAfter = default; }
}
