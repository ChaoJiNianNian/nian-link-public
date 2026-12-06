namespace DesktopToolbox.DeskLink.Coordination;

/// <summary>Rejects stale or preview-only native focus notifications before any monitor command.</summary>
public sealed class MultiPeerDisplayIntentGuard
{
    private readonly string host;
    private readonly HashSet<string> peers;
    private long suppressedThrough = -1;
    private long appliedThrough = -1;

    public MultiPeerDisplayIntentGuard(string host, IEnumerable<string> peers)
    {
        DeskflowProfile.ValidateName(host);
        this.host = host;
        this.peers = new HashSet<string>(peers ?? throw new ArgumentNullException(nameof(peers)), StringComparer.Ordinal);
        if (this.peers.Count is < 1 or > 4 || this.peers.Contains(host)) throw new ArgumentException("One to four peer names are required.");
        foreach (var peer in this.peers) DeskflowProfile.ValidateName(peer);
    }

    // Callers serialize this guard with the keyboard handoff and display command.
    public void RecordPreview(long revision) { if (revision >= 0) suppressedThrough = Math.Max(suppressedThrough, revision); }
    public void RecordHandled(long revision) { if (revision >= 0) appliedThrough = Math.Max(appliedThrough, revision); }

    public bool Accept(FocusChangedEvent change, DeskLinkState state, bool previewActive)
        => AcceptCore(change, state, previewActive, allowHandledRevision: false, allowDisconnectedHost: false);

#if DISPLAY_LINK_CANDIDATE
    // An observed terminal operation may unblock a focus revision already
    // consumed while that operation was pending. Never revive older or
    // preview-suppressed revisions.
    internal bool AcceptAfterObservation(FocusChangedEvent change, DeskLinkState state, bool previewActive)
        => AcceptCore(change, state, previewActive, allowHandledRevision: true, allowDisconnectedHost: false);

    internal bool AcceptHostAnchor(FocusChangedEvent change, DeskLinkState state, bool previewActive)
        => AcceptCore(change, state, previewActive, allowHandledRevision: false, allowDisconnectedHost: true);
#endif

    private bool AcceptCore(FocusChangedEvent change, DeskLinkState state, bool previewActive, bool allowHandledRevision, bool allowDisconnectedHost)
    {
        ArgumentNullException.ThrowIfNull(change); ArgumentNullException.ThrowIfNull(state);
        if (change.Revision < 0 || change.ActiveComputer != host && !peers.Contains(change.ActiveComputer)) return false;
        // A decorated state can report input-only work even when this caller has no
        // active local preview. Raw native state does not guarantee these fields are
        // populated; this is a supplemental check, not proof of preview isolation.
        RecordPreview(state.DisplaySuppressedThroughRevision);
        if (state.DisplaySuppressed || state.InputPreview?.HasSession == true)
            RecordPreview(state.Revision);
        if (previewActive) { RecordPreview(change.Revision); return false; }
        if (IsInputOnlyState(state)) return false;
        if (change.Revision <= suppressedThrough || (allowHandledRevision ? change.Revision < appliedThrough : change.Revision <= appliedThrough) ||
            state.ProcessState != DeskLinkProcessState.Running || !state.NativeControlAvailable ||
            state.Revision != change.Revision || state.ActiveComputer != change.ActiveComputer ||
            (!allowDisconnectedHost || change.ActiveComputer != host) && !state.ConnectedComputers.Any(peers.Contains) ||
            change.ActiveComputer != host && !state.ConnectedComputers.Contains(change.ActiveComputer, StringComparer.Ordinal)) return false;
        appliedThrough = change.Revision;
        return true;
    }
    internal static bool IsInputOnlyState(DeskLinkState state) =>
        state.DisplaySuppressed || state.InputPreview?.HasSession == true ||
        state.Revision >= 0 && state.Revision <= state.DisplaySuppressedThroughRevision;
}
