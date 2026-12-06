#if DISPLAY_LINK_CANDIDATE
using DesktopToolbox.DeskLink.Collaboration;
using DesktopToolbox.DeskLink.Coordination;

namespace DesktopToolbox.DeskLink;

public sealed partial class MultiPeerRuntime
{
    private bool hostAnchorReturnUnconfirmed;
    private string? hostAnchorReturnSource, hostAnchorUnconfirmedPeer;
    private Func<string, bool>? hostAnchorPeerCanReturn;
    internal bool HostAnchorRecoveryRequired => Volatile.Read(ref activeHostAnchorDisplay) is not null &&
        (Volatile.Read(ref hostAnchorReturnUnconfirmed) ||
         Volatile.Read(ref activeHostAnchorDisplay) is CandidateExecutionReview.GrantCheckedAnchor { RequiresManualRecovery: true });
    internal string? HostAnchorError => Volatile.Read(ref activeHostAnchorDisplay) is null ? null : Volatile.Read(ref activeAnchorError);
    internal bool HostAnchorHasPendingOperation
    {
        get
        {
            try { return Volatile.Read(ref activeHostAnchorDisplay) is IDisplayOperationLifetime { HasUnresolvedOperation: true }; }
            catch (Exception) { return true; }
        }
    }
    // Host-side confirmation supplies the actual physical wiring. The peer is
    // already paired; it does not need a Windows-specific display setup service.
    internal Task InstallHostConfirmedAnchorAsync(MultiScreenLayout expected, string screenId, string peerName,
        Func<long> modeRevision, bool userConfirmed,
        Func<IMultiPeerKeyboard, ICandidateAnchorAdmission, CandidateAnchorMapping, IConfiguredCandidateAnchor> createAnchor,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(modeRevision);
        ArgumentNullException.ThrowIfNull(createAnchor);
        return InstallHostConfirmedAnchorCoreAsync(expected, screenId, [peerName], _ => modeRevision(), userConfirmed,
            (keyboard, admission, mappings) => createAnchor(keyboard, admission, mappings[0]), false, ct);
    }

    internal Task InstallHostConfirmedAnchorAsync(MultiScreenLayout expected, string screenId, IReadOnlyList<string> peerNames,
        Func<string, long> modeRevision, bool userConfirmed,
        Func<IMultiPeerKeyboard, ICandidateAnchorAdmission, IReadOnlyList<CandidateAnchorMapping>, IConfiguredCandidateAnchor> createAnchor,
        CancellationToken ct = default)
        => InstallHostConfirmedAnchorCoreAsync(expected, screenId, peerNames, modeRevision, userConfirmed, createAnchor, true, ct);

    private async Task InstallHostConfirmedAnchorCoreAsync(MultiScreenLayout expected, string screenId, IReadOnlyList<string> peerNames,
        Func<string, long> modeRevision, bool userConfirmed,
        Func<IMultiPeerKeyboard, ICandidateAnchorAdmission, IReadOnlyList<CandidateAnchorMapping>, IConfiguredCandidateAnchor> createAnchor,
        bool perPeerMode, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(peerNames);
        ArgumentNullException.ThrowIfNull(modeRevision);
        ArgumentNullException.ThrowIfNull(createAnchor);
        var peers = peerNames.ToArray();
        if (peers.Length is < 1 or > 4 || peers.Any(string.IsNullOrWhiteSpace) ||
            peers.Distinct(StringComparer.OrdinalIgnoreCase).Count() != peers.Length)
            throw new ArgumentException("共屏设备无效或重复。", nameof(peerNames));
        if (!userConfirmed) throw new InvalidOperationException("请确认两台电脑连接同一块显示器及接口。 ");
        await gate.WaitAsync(ct).ConfigureAwait(false);
        CandidateAnchorAdmission? admission = null;
        IConfiguredCandidateAnchor? anchor = null;
        var installed = false;
        try
        {
            var store = settingsStore ?? throw new InvalidOperationException("屏幕设置不可用。");
            var original = store.GetScreenConfiguration() ?? throw new InvalidOperationException("请先保存屏幕配置。");
            var manager = previewManager ?? throw new InvalidOperationException("请先启动键鼠共享。");
            var currentKeyboard = keyboard ?? throw new InvalidOperationException("键鼠共享尚未启动。");
            var lifetime = activeLifetime ?? throw new InvalidOperationException("共享会话已停止。");
            bool PeerModeCurrent(string peer) { try { return peers.Contains(peer, StringComparer.Ordinal) && modeRevision(peer) == 0; } catch (Exception) { return false; } }
            bool ModeCurrent() => peers.Any(PeerModeCurrent);
            bool AllModesCurrent() => peers.All(PeerModeCurrent);
            bool NetworkCurrent() => lanBinding is null ? System.Net.IPAddress.IsLoopback(address) : lanBinding.IsStillAvailableForDisplay();
            bool SnapshotCurrent()
            {
                var saved = store.GetScreenConfiguration();
                return !disposed && ReferenceEquals(settingsStore, store) && ReferenceEquals(keyboard, currentKeyboard) &&
                    ReferenceEquals(activeLifetime, lifetime) && !lifetime.IsCancellationRequested &&
                    NetworkLossStatus == HostNetworkLossStatus.None && NetworkCurrent() && ModeCurrent() && saved is not null &&
                    SameConfiguration(original, saved);
            }
            if (activeAnchor is not null || activeDisplayGraph is not null || !AllModesCurrent() ||
                expected.HostName != original.HostName || !expected.Peers.SequenceEqual(original.Peers.Select(p => p.DeviceName)) ||
                expected.Screens.Count != original.Screens.Count ||
                !expected.Screens.Zip(original.Screens).All(pair => MultiPeerSettingsStore.SameScreen(pair.First, pair.Second)))
                throw new InvalidOperationException("屏幕配置或设备模式已变化，请重新核对。");
            var screen = original.Screens.SingleOrDefault(item => item.ScreenId == screenId);
            var hostAttachment = screen?.Attachments.SingleOrDefault(item => item.DeviceName == hostName);
            if (screen is null || screen.IsBuiltIn || screen.ManualSwitchOnly || screen.AutoSwitchEnabled || screen.Attachments.Count < peers.Length + 1 ||
                hostAttachment?.LocalMonitorId is not { Length: > 0 } monitor || hostAttachment.Input is not { } hostInput ||
                !SnapshotCurrent() ||
                !await vault.AreGrantKeysCurrentAsync(original.Peers.Select(p => (p.DeviceName, p.GrantKey)).ToArray(), ct).ConfigureAwait(false))
                throw new InvalidOperationException("设备、显示器或接口已变化，请重新核对。");
            var mappings = new List<CandidateAnchorMapping>(peers.Length);
            var inputs = new HashSet<uint> { hostInput };
            foreach (var peerName in peers)
            {
                var grant = original.Peers.SingleOrDefault(item => item.DeviceName == peerName);
                var attachment = screen.Attachments.SingleOrDefault(item => item.DeviceName == peerName);
                var endpoint = data.SingleOrDefault(item => item.Endpoint.Name == peerName).Server;
                if (grant is null || endpoint is null || endpoint.AuthenticatedGrantKey != grant.GrantKey ||
                    attachment?.Input is not { } peerInput || !inputs.Add(peerInput))
                    throw new InvalidOperationException("设备、显示器或接口已变化，请重新核对。");
                mappings.Add(new CandidateAnchorMapping(screenId, hostName, peerName, monitor, hostInput, peerInput));
            }
            var approvedMappings = Array.AsReadOnly(mappings.ToArray());
            var state = await currentKeyboard.GetStateAsync(ct).ConfigureAwait(false);
            if (!SnapshotCurrent() || state.ProcessState != DeskLinkProcessState.Running || !state.NativeControlAvailable || state.Revision < 0 ||
                state.ActiveComputer != hostName || MultiPeerDisplayIntentGuard.IsInputOnlyState(state) ||
                peers.Any(peer => !state.ConnectedComputers.Contains(peer, StringComparer.Ordinal)))
                throw new InvalidOperationException("请先连接设备并确认主控画面。 ");
            admission = new CandidateAnchorAdmission();
            activeAnchorAdmission = admission;
            anchor = createAnchor(currentKeyboard, admission, approvedMappings) ?? throw new InvalidOperationException("显示器候选不可用。");
            activeAnchor = anchor;
            activeAnchorError = null;
            hostAnchorReturnUnconfirmed = false;
            if (!ReferenceEquals(anchor.Admission, admission) || !anchor.Mappings.SequenceEqual(approvedMappings))
                throw new InvalidOperationException("显示器候选准入或绑定不匹配。");
            // The owner can spend time preparing its configuration. Recheck
            // the specific target immediately before the short in-memory
            // admission so an intervening mode or pairing change is honored.
            bool GrantCurrent(string peer)
            {
                try
                {
                    var grant = original.Peers.SingleOrDefault(item => item.DeviceName == peer);
                    var endpoint = data.SingleOrDefault(item => item.Endpoint.Name == peer).Server;
                    return grant is not null && endpoint is not null && endpoint.AuthenticatedGrantKey == grant.GrantKey &&
                        PeerSettingsKey(peer) == grant.GrantKey;
                }
                catch (Exception error) when (error is UnauthorizedAccessException or ObjectDisposedException) { return false; }
            }
            bool CanAdmit(string target)
            {
                var saved = store.GetScreenConfiguration();
                if (disposed || !ReferenceEquals(activeAnchor, anchor) || !ReferenceEquals(keyboard, currentKeyboard) ||
                    !ReferenceEquals(activeLifetime, lifetime) || lifetime.IsCancellationRequested ||
                    NetworkLossStatus != HostNetworkLossStatus.None || !NetworkCurrent() || saved is null || !SameConfiguration(original, saved)) return false;
                if (target == hostName)
                {
                    var source = Volatile.Read(ref hostAnchorReturnSource);
                    return source is null ? peers.Any(peer => PeerModeCurrent(peer) && GrantCurrent(peer)) :
                        PeerModeCurrent(source) && GrantCurrent(source);
                }
                return PeerModeCurrent(target) && GrantCurrent(target);
            }
            admission.SetTargetValidator(CanAdmit);
            hostAnchorPeerCanReturn = CanAdmit;
            var checkedAnchor = new CandidateExecutionReview.GrantCheckedAnchor(anchor, this, lifetime, vault, original, store, currentKeyboard, SnapshotCurrent,
                allowDisconnectedHost: true, targetModeCurrent: perPeerMode ? PeerModeCurrent : null);
            await manager.InstallCandidateDisplayAsync(checkedAnchor, async token =>
            {
                if (!SnapshotCurrent() || !AllModesCurrent() || !await vault.AreGrantKeysCurrentAsync(original.Peers.Select(p => (p.DeviceName, p.GrantKey)).ToArray(), token).ConfigureAwait(false))
                    throw new InvalidOperationException("屏幕配置或设备授权已变化，请重新核对。");
                var latest = await currentKeyboard.GetStateAsync(token).ConfigureAwait(false);
                if (!SnapshotCurrent() || latest.ProcessState != DeskLinkProcessState.Running || !latest.NativeControlAvailable ||
                    latest.ActiveComputer != hostName || latest.Revision != state.Revision || MultiPeerDisplayIntentGuard.IsInputOnlyState(latest) ||
                    peers.Any(peer => !latest.ConnectedComputers.Contains(peer, StringComparer.Ordinal)))
                    throw new InvalidOperationException("键鼠状态已变化，请重新核对。 ");
            }, (publish, rollback) =>
            {
                try { admission.Enable(); publish(); activeHostAnchorDisplay = checkedAnchor; }
                catch { admission.Close(); activeHostAnchorDisplay = null; rollback(); throw; }
            }, ct, allowDisconnectedHost: true).ConfigureAwait(false);
            installed = true;
        }
        finally
        {
            try
            {
                if (!installed && admission is not null)
                {
                    admission.Close();
                    if (anchor is not null)
                    {
                        anchor.BeginClose();
                        if (anchor.HasUnresolvedOperation) throw new InvalidOperationException("显示器操作尚未结束。");
                    }
                    if (ReferenceEquals(activeAnchor, anchor)) { activeAnchor = null; activeAnchorError = null; hostAnchorPeerCanReturn = null; }
                    if (ReferenceEquals(activeAnchorAdmission, admission)) activeAnchorAdmission = null;
                }
            }
            finally { gate.Release(); }
        }
    }

    // Closing admission does not claim an already dispatched operation ended.
    // An unresolved operation keeps its owner, and the user can retry later.
    internal async Task RemoveHostConfirmedAnchorAsync(CancellationToken ct = default)
    {
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
#if NIAN_EDGE_RESEARCH && NIAN_EDGE_SYNTHETIC_FIXTURE
            FenceSyntheticEdgeUnderGate();
#endif
            var display = activeHostAnchorDisplay;
            if (display is null) return;
            var owner = activeAnchor ?? throw new InvalidOperationException("显示器会话不可用。 ");
            var admission = activeAnchorAdmission ?? throw new InvalidOperationException("显示器会话不可用。 ");
            var manager = previewManager ?? throw new InvalidOperationException("键鼠共享已停止。 ");
            await ReturnHostAnchorInsideAsync(null, ct, retire: true).ConfigureAwait(false);
            if (owner.HasUnresolvedOperation) throw new InvalidOperationException("显示器操作尚未确认，请等待或检查画面。 ");
            await manager.RemoveCandidateDisplayAsync(display, ct).ConfigureAwait(false);
            activeHostAnchorDisplay = null;
            activeAnchor = null;
            activeAnchorAdmission = null;
            activeAnchorError = null;
            hostAnchorReturnUnconfirmed = false;
            hostAnchorUnconfirmedPeer = null;
            hostAnchorPeerCanReturn = null;
            RestoreAfterAnchorOnlyStopRefusal();
        }
        finally { gate.Release(); }
    }

    // Called before changing a peer's shared-screen mode. The old mode and
    // grant remain in force through the existing manager and owner admission.
    internal async Task ReturnHostAnchorBeforeModeChangeAsync(string peer, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(peer);
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try {
            ObjectDisposedException.ThrowIf(disposed, this);
#if NIAN_EDGE_RESEARCH && NIAN_EDGE_SYNTHETIC_FIXTURE
            FenceSyntheticEdgeUnderGate();
#endif
            await ReturnHostAnchorInsideAsync(peer, ct).ConfigureAwait(false);
        }
        finally { gate.Release(); }
    }

    private async Task ReturnHostAnchorInsideAsync(string? onlyPeer, CancellationToken ct, bool returnUnrelated = false, bool retire = false)
    {
        var display = activeHostAnchorDisplay;
        if (display is null) return;
        var manager = previewManager ?? throw new InvalidOperationException("键鼠共享已停止，请手动检查画面。 ");
        await manager.WithCandidateDisplayGateAsync(display, async switchHost =>
        {
            await ReturnHostAnchorUnderDisplayGateAsync(onlyPeer, ct, returnUnrelated, switchHost).ConfigureAwait(false);
            if (retire)
            {
                var admission = activeAnchorAdmission ?? throw new InvalidOperationException("显示器会话不可用。 ");
                var owner = activeAnchor ?? throw new InvalidOperationException("显示器会话不可用。 ");
                admission.Close();
                owner.BeginClose();
                if (owner.HasUnresolvedOperation || display is IDisplayOperationLifetime { HasUnresolvedOperation: true })
                    throw new InvalidOperationException("显示器操作尚未确认，请等待或检查画面。 ");
            }
        }, ct).ConfigureAwait(false);
    }

    private async Task ReturnHostAnchorUnderDisplayGateAsync(string? onlyPeer, CancellationToken ct, bool returnUnrelated,
        Func<string, long, CancellationToken, Task<DeskLinkSwitchResult>> switchHost)
    {
        var currentKeyboard = keyboard ?? throw new InvalidOperationException("键鼠共享已停止，请手动检查画面。 ");
        var state = await currentKeyboard.GetStateAsync(ct).ConfigureAwait(false);
        if (state.ProcessState != DeskLinkProcessState.Running || !state.NativeControlAvailable || state.Revision < 0 || state.ActiveComputer is null)
            throw new InvalidOperationException("无法确认键鼠位置，请检查画面后重试。 ");
        if (activeHostAnchorDisplay is IDisplayOperationLifetime { HasUnresolvedOperation: true })
            throw new InvalidOperationException("显示器操作尚未结束，请检查画面后重试。 ");
        var lastTarget = (activeHostAnchorDisplay as CandidateExecutionReview.GrantCheckedAnchor)?.LastCompletedTarget;
        if (!hostAnchorReturnUnconfirmed && onlyPeer is not null && state.ActiveComputer != onlyPeer &&
            !(state.ActiveComputer == hostName && lastTarget == onlyPeer)) return;
        if (!hostAnchorReturnUnconfirmed && state.ActiveComputer == hostName && lastTarget == hostName) return;
        if (!hostAnchorReturnUnconfirmed && !returnUnrelated && onlyPeer is null &&
            state.ActiveComputer != hostName && activeAnchor is IConfiguredCandidateAnchor selected &&
            !selected.Mappings.Any(mapping => mapping.Peer == state.ActiveComputer)) return;
        var source = state.ActiveComputer != hostName && activeAnchor is IConfiguredCandidateAnchor configured &&
            configured.Mappings.Any(mapping => mapping.Peer == state.ActiveComputer) ? state.ActiveComputer :
            hostAnchorUnconfirmedPeer ?? (lastTarget != hostName ? lastTarget : null);
        if (source is not null && (hostAnchorPeerCanReturn is null || !hostAnchorPeerCanReturn(source)))
        {
            hostAnchorReturnUnconfirmed = true;
            hostAnchorUnconfirmedPeer = source;
            throw new InvalidOperationException("当前设备的共屏授权或网络已变化，请检查画面后重试。 ");
        }
        // A failed or cancelled request can already have moved keyboard focus.
        // Keep retrying the display return even if focus is now on the host.
        var priorUnconfirmed = hostAnchorReturnUnconfirmed;
        var priorPeer = hostAnchorUnconfirmedPeer;
        hostAnchorReturnUnconfirmed = true;
        hostAnchorUnconfirmedPeer = source;
        Volatile.Write(ref hostAnchorReturnSource, source);
        try
        {
            DeskLinkSwitchResult result;
            try { result = await switchHost(state.ActiveComputer, state.Revision, ct).ConfigureAwait(false); }
            catch (MultiPeerPreviewManager.FocusChangedBeforeReturnException)
            {
                hostAnchorReturnUnconfirmed = priorUnconfirmed;
                hostAnchorUnconfirmedPeer = priorPeer;
                throw;
            }
            if (!result.InputTransferred || result.ActiveComputer != hostName ||
                result.VideoStatus is not ("acceptedUnverified" or "verified") ||
                activeHostAnchorDisplay is IDisplayOperationLifetime { HasUnresolvedOperation: true })
                throw new InvalidOperationException(result.Error ?? "回到主控画面未确认，请检查画面后重试。 ");
            hostAnchorReturnUnconfirmed = false;
            hostAnchorUnconfirmedPeer = null;
        }
        finally { Volatile.Write(ref hostAnchorReturnSource, null); }
    }

    // The caller must first obtain the person's explicit confirmation that
    // they inspected the actual display and keyboard. This only permits
    // retiring the old anchor; it never declares a physical switch successful.
    internal async Task RecoverHostAnchorAfterManualCheckAsync(bool userConfirmed, CancellationToken ct = default)
    {
        if (!userConfirmed) throw new InvalidOperationException("请先检查显示器画面和键鼠。 ");
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            var display = activeHostAnchorDisplay as CandidateExecutionReview.GrantCheckedAnchor
                ?? throw new InvalidOperationException("当前没有可恢复的共屏操作。 ");
            var owner = activeAnchor ?? throw new InvalidOperationException("显示器会话不可用。 ");
            var admission = activeAnchorAdmission ?? throw new InvalidOperationException("显示器会话不可用。 ");
            var manager = previewManager ?? throw new InvalidOperationException("键鼠共享已停止。 ");
            if (!display.RequiresManualRecovery && !hostAnchorReturnUnconfirmed)
                throw new InvalidOperationException("显示器操作尚未进入可恢复状态。 ");
            var generation = display.CompletedGeneration;
            var checkedState = display.RequiresManualRecovery ? null :
                await (keyboard ?? throw new InvalidOperationException("键鼠共享已停止。 ")).GetStateAsync(ct).ConfigureAwait(false);
            await manager.WithCandidateDisplayGateAsync(display, async _ =>
            {
                if (display.CompletedGeneration != generation)
                    throw new InvalidOperationException("显示器状态已变化，请重新检查画面。 ");
                if (hostAnchorReturnUnconfirmed && !display.RequiresManualRecovery)
                {
                    var state = await (keyboard ?? throw new InvalidOperationException("键鼠共享已停止。 ")).GetStateAsync(ct).ConfigureAwait(false);
                    if (state.ProcessState != DeskLinkProcessState.Running || !state.NativeControlAvailable || state.ActiveComputer != hostName ||
                        checkedState is null || state.Revision != checkedState.Revision ||
                        display.HasUnresolvedOperation || owner.HasUnresolvedOperation)
                        throw new InvalidOperationException("画面或键鼠状态已变化，请检查后重试。 ");
                }
                admission.Close();
                owner.BeginClose();
            }, ct).ConfigureAwait(false);
            if (display.RequiresManualRecovery)
                await manager.RemoveCandidateDisplayAfterManualCheckAsync(display, display.ReleaseUnknownAfterUserCheck, ct).ConfigureAwait(false);
            else
                await manager.RemoveCandidateDisplayAsync(display, ct).ConfigureAwait(false);
            activeHostAnchorDisplay = null;
            activeAnchor = null;
            activeAnchorAdmission = null;
            activeAnchorError = null;
            hostAnchorReturnUnconfirmed = false;
            hostAnchorUnconfirmedPeer = null;
            hostAnchorPeerCanReturn = null;
            RestoreAfterAnchorOnlyStopRefusal();
        }
        finally { gate.Release(); }
    }

    private void RestoreAfterAnchorOnlyStopRefusal()
    {
        // Only an anchor refusal before teardown can be reset here. Other
        // cleanup errors and lost approved networks retain their old status.
        if (ReferenceEquals(anchorOnlyStopBlockedLifetime, activeLifetime) && activeLifetime is not null &&
            NetworkLossStatus == HostNetworkLossStatus.CleanupUnconfirmed &&
            (lanBinding is null ? System.Net.IPAddress.IsLoopback(address) : lanBinding.IsStillAvailableForDisplay()))
        {
            anchorOnlyStopBlockedLifetime = null;
            manualStopLifetime = null;
            Volatile.Write(ref networkLossStatus, (int)HostNetworkLossStatus.None);
        }
    }
}
#endif
