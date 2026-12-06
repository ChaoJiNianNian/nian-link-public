namespace DesktopToolbox.DeskLink.Coordination;

// Internal candidate route: remote requests enter the grant-bound queue, never
// the legacy raw queue. It does not provide a physical-screen confirmation or
// serialize native focus transitions.
internal sealed class GrantBoundScreenRouter : IMultiScreenDisplayRouter
{
    private readonly string host;
    private readonly MultiDeviceCredentialVault vault;
    private readonly MultiScreenConfiguration configuration;
    private readonly MultiScreenTopology topology;
    private readonly Func<string, LocalScreenExecutor?> local;
    private readonly IReadOnlyDictionary<string, GrantBoundDisplayCandidate> peers;
    private readonly Func<bool>? operationCurrent;
    private readonly SemaphoreSlim localGate = new(1, 1);
    private readonly object localAdmission = new();
    private int localRecoveryClosing;
    private LocalObservation? localObservation;
    private bool localRecoveryClosed;
    private sealed record LocalObservation(Guid CommandId, MultiScreenDefinition Screen, bool DriverFinished);
    internal Guid SessionId { get; } = Guid.NewGuid();
    internal IReadOnlyDictionary<string, GrantBoundDisplayCandidate> PeerEndpoints => peers;
    internal bool UsesVault(MultiDeviceCredentialVault expected) => ReferenceEquals(vault, expected);
    internal bool UsesHost(string expected) => string.Equals(host, expected, StringComparison.Ordinal);
    internal bool CanObserve => Volatile.Read(ref localRecoveryClosing) == 0 && IsOperationCurrent();
    internal bool IsClosing => Volatile.Read(ref localRecoveryClosing) != 0;
    internal bool IsHost(string device) => string.Equals(host, device, StringComparison.Ordinal);
    internal Task<bool> AreGrantsCurrentAsync(CancellationToken ct) =>
        vault.AreGrantKeysCurrentAsync(configuration.Peers.Select(item => (item.DeviceName, item.GrantKey)).ToArray(), ct);
    internal Task<bool> CommitObservationWithCurrentGrantsAsync(Action commit, CancellationToken ct) =>
        vault.TryCommitCurrentGrantKeysAsync(configuration.Peers.Select(item => (item.DeviceName, item.GrantKey)).ToArray(), commit, ct);

    internal GrantBoundScreenRouter(MultiDeviceCredentialVault vault, MultiScreenConfiguration config,
        Func<string, LocalScreenExecutor?> local, IReadOnlyDictionary<string, GrantBoundDisplayCandidate> peers,
        Func<bool>? operationCurrent = null)
    {
        this.vault = vault ?? throw new ArgumentNullException(nameof(vault));
        configuration = (config ?? throw new ArgumentNullException(nameof(config))).ValidateAndCopy();
        host = configuration.HostName;
        topology = MultiScreenTopology.Create(host, configuration.Peers.Select(peer => peer.DeviceName), configuration.Screens);
        this.local = local ?? throw new ArgumentNullException(nameof(local));
        this.operationCurrent = operationCurrent;
        ArgumentNullException.ThrowIfNull(peers);
        var checkedPeers = new Dictionary<string, GrantBoundDisplayCandidate>(StringComparer.Ordinal);
        foreach (var (name, endpoint) in peers)
        {
            if (endpoint is null || !configuration.Peers.Any(grant => grant.DeviceName == name) ||
                !endpoint.MatchesScreenTopology(vault, configuration, name))
                throw new UnauthorizedAccessException("显示器路由与设备授权不匹配。");
            checkedPeers.Add(name, endpoint);
        }
        this.peers = new System.Collections.ObjectModel.ReadOnlyDictionary<string, GrantBoundDisplayCandidate>(checkedPeers);
    }

    public async Task<DisplaySwitchOutcome> ExecuteAsync(MultiScreenPendingSwitch command)
    {
        ArgumentNullException.ThrowIfNull(command);
        var plan = command.Plan;
        if (!IsOperationCurrent() || command.Id == Guid.Empty || command.KeyboardRevision < 0 || plan.RequiresManualSwitch ||
            string.IsNullOrWhiteSpace(plan.SourceLocalMonitorId) || plan.ExpectedInput is not { } expected ||
            plan.TargetInput is not { } target || expected == target)
            return NotAttempted();
        var screen = topology.Screens.SingleOrDefault(item => item.ScreenId == plan.ScreenId);
        if (screen is null || !screen.AutoSwitchEnabled) return NotAttempted();
        MultiScreenSwitchPlan? approvedPlan;
        try { approvedPlan = topology.Plan(plan.ScreenId, plan.SourceDevice, command.TargetDevice); }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException) { return NotAttempted(); }
        if (approvedPlan != plan) return NotAttempted();
        var screenGrants = screen.Attachments.Where(item => item.DeviceName != host)
            .Select(item => configuration.Peers.Single(peer => peer.DeviceName == item.DeviceName))
            .Select(peer => (peer.DeviceName, peer.GrantKey)).ToArray();
        if (string.Equals(plan.SourceDevice, host, StringComparison.Ordinal))
        {
            // Reject before invoking even the local factory. The later checks in
            // the executor narrow, but cannot remove, the gap before hardware I/O.
            if (!await vault.AreGrantKeysCurrentAsync(screenGrants, CancellationToken.None).ConfigureAwait(false)) return NotAttempted();
            var device = local(plan.ScreenId);
            if (device is null || device.Epoch == Guid.Empty || device.LocalMonitorId != plan.SourceLocalMonitorId) return NotAttempted();
            await localGate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (localRecoveryClosed || Volatile.Read(ref localRecoveryClosing) != 0 || localObservation is not null) return NotAttempted();
                localObservation = new(command.Id, screen, false);
            }
            finally { localGate.Release(); }
            // An exception does not establish that a native operation stopped.
            // Leave the observation unfinished and fail closed in that case.
            var outcome = await device.Executor.ExecuteAuthorizedAsync(Request(command, device.Epoch, expected, target),
                async ct => IsOperationCurrent() && Volatile.Read(ref localRecoveryClosing) == 0 &&
                    await vault.AreGrantKeysCurrentAsync(screenGrants, ct).ConfigureAwait(false) &&
                    IsOperationCurrent() && Volatile.Read(ref localRecoveryClosing) == 0).ConfigureAwait(false);
            await localGate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (localObservation?.CommandId == command.Id)
                    localObservation = localObservation with { DriverFinished = true };
            }
            finally { localGate.Release(); }
            // The candidate has no independently verified physical-visibility
            // signal. A local driver claiming verification cannot stand in for
            // the user's observation either.
            return outcome.Status == "verified" ? new("acceptedUnverified", "请确认实际画面。") : outcome;
        }
        if (!peers.TryGetValue(plan.SourceDevice, out var peer)) return NotAttempted();
        GrantBoundDisplayCandidate.Pending pending;
        try
        {
            pending = await peer.EnqueueAsync(peer.SessionId, command.TargetDevice, plan.SourceLocalMonitorId,
                Request(command, peer.PeerEpoch, expected, target)).ConfigureAwait(false);
        }
        catch (Exception error) when (error is UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        { return NotAttempted(); }
        return await pending.Completion.ConfigureAwait(false);
    }

    // The UI must bind a fresh, explicit human observation to this session and
    // command. Neither the DDC reply nor focus changes are physical evidence.
    internal async Task<string> ConfirmLocalVisibleAsync(Guid sessionId, Guid commandId, string visibleDevice,
        MultiScreenDisplayState screens, CancellationToken ct = default, Func<bool>? observationAdmission = null, Func<Action, bool>? commitObserved = null)
    {
        ArgumentNullException.ThrowIfNull(screens);
        await localGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (localRecoveryClosed || Volatile.Read(ref localRecoveryClosing) != 0 || sessionId != SessionId)
                throw new UnauthorizedAccessException("显示器会话已失效。");
            var observation = localObservation;
            if (observation is null || observation.CommandId != commandId || !observation.DriverFinished)
                throw new InvalidOperationException("画面确认已过期或显示器操作尚未结束。");
            var grants = observation.Screen.Attachments.Where(item => item.DeviceName != host)
                .Select(item => configuration.Peers.Single(peer => peer.DeviceName == item.DeviceName))
                .Select(peer => (peer.DeviceName, peer.GrantKey)).ToArray();
            if (!await vault.TryCommitCurrentGrantKeysAsync(grants, () =>
                {
                    lock (localAdmission)
                    {
                        if (Volatile.Read(ref localRecoveryClosing) != 0)
                            throw new UnauthorizedAccessException("显示器会话已失效。");
                        if (observationAdmission is not null && !observationAdmission())
                            throw new InvalidOperationException("显示器设置已变化，请重新核对。");
                        void Commit() { screens.ConfirmObservedAfterCompletion(commandId, observation.Screen, visibleDevice); localObservation = null; }
                        if (commitObserved is null) Commit();
                        else if (!commitObserved(Commit)) throw new UnauthorizedAccessException("显示器连接或配对已变化。");
                    }
                }, ct).ConfigureAwait(false))
                throw new UnauthorizedAccessException("设备授权已变化。");
            return visibleDevice;
        }
        finally { localGate.Release(); }
    }

    // Invalidates confirmation prompts only; this does not claim an in-flight
    // hardware operation has stopped. The session owner must also drain it.
    internal void BeginCloseLocalRecovery()
    {
        lock (localAdmission) Volatile.Write(ref localRecoveryClosing, 1);
        // Do not close transport here: delivered commands still need their
        // terminal ACK, but no new command may be enqueued or delivered.
        foreach (var candidate in peers.Values) candidate.BeginCloseDispatch();
    }

    internal async Task CloseLocalRecoveryAsync(Guid sessionId, CancellationToken ct = default)
    {
        if (sessionId != SessionId) throw new UnauthorizedAccessException("显示器会话不匹配。");
        BeginCloseLocalRecovery();
        await localGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            localRecoveryClosed = true;
        }
        finally { localGate.Release(); }
    }

    internal bool CommitActiveObservation(Func<Action, bool> authenticatedCommit, Action commit)
    {
        lock (localAdmission)
            return CanObserve && authenticatedCommit(() => { if (!CanObserve) throw new UnauthorizedAccessException("显示器连接已停止。"); commit(); });
    }

    private static MultiPeerDisplayRequest Request(MultiScreenPendingSwitch command, Guid epoch, uint expected, uint target) =>
        new(command.Id, epoch, command.Plan.ScreenId, expected, target, command.KeyboardRevision, DateTimeOffset.UtcNow.AddSeconds(8));
    private bool IsOperationCurrent() { try { return operationCurrent?.Invoke() != false; } catch (Exception) { return false; } }
    private static DisplaySwitchOutcome NotAttempted() => new("notAttempted", "显示器连接尚未获得当前授权。");
}

// The graph is created once for each isolated runtime session. It never infers
// screen identity, input mapping, or whether a physical screen is visible.
internal sealed class CandidateDisplaySession
{
    private readonly GrantBoundScreenRouter router;
    private readonly MultiScreenDisplayState screens;
    internal Guid SessionId { get; } = Guid.NewGuid();
#if DISPLAY_LINK_CANDIDATE
    internal string? ReconciliationError => (Display as MultiScreenDisplayCoordinator)?.ReconciliationError;
    internal void SetReconciliationError(string? error) => (Display as MultiScreenDisplayCoordinator)?.SetReconciliationError(error);
#endif
    internal CandidateDisplaySession(MultiScreenDisplayCoordinator display, GrantBoundScreenRouter router)
    {
        Display = display ?? throw new ArgumentNullException(nameof(display));
        ArgumentNullException.ThrowIfNull(router);
        if (!display.UsesRouter(router)) throw new ArgumentException("显示协调器与设备路由不属于同一会话。");
        this.router = router;
        screens = display.ScreenState;
        PeerEndpoints = router.PeerEndpoints;
    }
    internal IUnifiedDisplayControl Display { get; }
    internal IReadOnlyDictionary<string, GrantBoundDisplayCandidate> PeerEndpoints { get; }
    internal sealed record Observation(Guid SessionId, MultiScreenPendingSwitch Command);
#if DISPLAY_LINK_CANDIDATE
#if !NIAN_PRODUCT_BUILD
    internal Func<Task>? PeerObservationAfterGrantForTest { get; set; }
#endif
#endif

    internal bool IsExecutingConfirmedSource(string screenId, string device) =>
        router.CanObserve && screens.IsPendingConfirmedSource(screenId, device);

    // Exposes an instruction to observe the screen, not a claim that the
    // driver actually switched it. A stale session or operation is rejected.
    internal Observation? GetUnconfirmedSwitch(string screenId)
    {
        var command = screens.GetUnconfirmedSwitch(screenId);
        return command is null || !CanConfirm(command) ? null : new(SessionId, command);
    }

    // Stop can clear the device list before a remote terminal receipt has
    // been reconciled. These are observations for cleanup only: dispatch
    // remains closed and local operations are never confirmed after stop.
    internal Observation[] GetStopCleanupObservations()
    {
        if (!router.IsClosing) return [];
        return screens.Topology.Screens
            .Select(screen => screens.GetUnconfirmedSwitch(screen.ScreenId))
            .Where(command => command is not null && !router.IsHost(command.Plan.SourceDevice))
            .Select(command => new Observation(SessionId, command!))
            .ToArray();
    }

    internal async Task<string> ConfirmObservedAsync(Guid sessionId, string screenId, Guid commandId, string visibleDevice, CancellationToken ct,
        Func<bool>? observationCurrent = null, Func<Action, bool>? commitObserved = null)
    {
        if (sessionId != SessionId) throw new UnauthorizedAccessException("显示器会话已失效。");
        var command = screens.GetUnconfirmedSwitch(screenId);
        if (command is null || command.Id != commandId) throw new InvalidOperationException("画面确认已过期。");
        bool Admission()
        {
            try { return CanConfirm(command) && observationCurrent?.Invoke() != false; }
            catch (Exception) { return false; }
        }
        if (!Admission()) throw new InvalidOperationException("显示器设置已变化，请重新核对。");
        if (router.IsHost(command.Plan.SourceDevice))
            return await router.ConfirmLocalVisibleAsync(router.SessionId, commandId, visibleDevice, screens, ct, Admission, commitObserved).ConfigureAwait(false);
        if (!PeerEndpoints.TryGetValue(command.Plan.SourceDevice, out var peer))
            throw new InvalidOperationException("设备的显示器会话已失效。");
        return await peer.ConfirmVisibleAsync(peer.SessionId, commandId, visibleDevice, screens, ct, Admission, commitObserved).ConfigureAwait(false);
    }

#if DISPLAY_LINK_CANDIDATE
    internal async Task<DesktopToolbox.DeskLink.Collaboration.DisplayObservation[]> GetPeerObservationsAsync(string peerName,
        GrantBoundDisplayCandidate endpoint, Func<Action, bool> authenticatedCommit, CancellationToken ct)
    {
        if (!router.CanObserve || !PeerEndpoints.TryGetValue(peerName, out var bound) || !ReferenceEquals(bound, endpoint) ||
            !await router.AreGrantsCurrentAsync(ct).ConfigureAwait(false)) return [];
#if !NIAN_PRODUCT_BUILD
        if (PeerObservationAfterGrantForTest is { } pause) await pause().WaitAsync(ct).ConfigureAwait(false);
#endif
        DesktopToolbox.DeskLink.Collaboration.DisplayObservation[] result = [];
        await router.CommitObservationWithCurrentGrantsAsync(() =>
            router.CommitActiveObservation(authenticatedCommit, () =>
            {
                var observation = GetUnconfirmedSwitch(endpoint.ScreenId);
                if (observation is null || (observation.Command.Plan.SourceDevice != peerName && observation.Command.TargetDevice != peerName)) return;
                result = [new(SessionId, endpoint.ScreenId, observation.Command.Id, endpoint.LocalMonitorId,
                    observation.Command.Plan.SourceDevice, observation.Command.TargetDevice)];
            }), ct).ConfigureAwait(false);
        return result;
    }

    internal Task<string> ConfirmPeerObservationAsync(string peerName, GrantBoundDisplayCandidate endpoint,
        DesktopToolbox.DeskLink.Collaboration.DisplayObservation observation, string visibleDevice, Func<Action, bool> authenticatedCommit, CancellationToken ct)
    {
        if (!router.CanObserve || !PeerEndpoints.TryGetValue(peerName, out var bound) || !ReferenceEquals(bound, endpoint) ||
            observation.ScreenId != endpoint.ScreenId || observation.LocalMonitorId != endpoint.LocalMonitorId ||
            (observation.SourceDevice != peerName && observation.TargetDevice != peerName) ||
            (visibleDevice != observation.SourceDevice && visibleDevice != observation.TargetDevice))
            throw new UnauthorizedAccessException("画面确认与配对设备不匹配。");
        var current = GetUnconfirmedSwitch(observation.ScreenId);
        if (current is null || current.SessionId != observation.SessionId || current.Command.Id != observation.CommandId ||
            current.Command.Plan.SourceDevice != observation.SourceDevice || current.Command.TargetDevice != observation.TargetDevice)
            throw new InvalidOperationException("画面确认已过期。");
        return ConfirmObservedAsync(observation.SessionId, observation.ScreenId, observation.CommandId, visibleDevice, ct,
            () => router.CanObserve, commit => router.CommitActiveObservation(authenticatedCommit, commit));
    }
#endif

    // During a failed stop, only a remote command with a terminal receipt may
    // be reconciled. Dispatch remains closed and local confirmations remain
    // unavailable; this cannot start or reopen a display session.
    private bool CanConfirm(MultiScreenPendingSwitch command) => router.CanObserve ||
        (router.IsClosing && !router.IsHost(command.Plan.SourceDevice));
    internal void BeginClose() => router.BeginCloseLocalRecovery();
    internal Task<bool> AreGrantsCurrentAsync(MultiDeviceCredentialVault expected, string hostName, CancellationToken ct) =>
        router.UsesVault(expected) && router.UsesHost(hostName) ? router.AreGrantsCurrentAsync(ct) : Task.FromResult(false);
}
