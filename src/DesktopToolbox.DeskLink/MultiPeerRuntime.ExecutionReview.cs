#if DISPLAY_LINK_CANDIDATE
using DesktopToolbox.DeskLink.Collaboration;
using DesktopToolbox.DeskLink.Coordination;
using System.Runtime.CompilerServices;

namespace DesktopToolbox.DeskLink;

public sealed partial class MultiPeerRuntime
{
#if !NIAN_PRODUCT_BUILD
    internal Func<Task>? ExecutionReviewBeforeFinalGrantForTest { get; set; }
#endif
#if !NIAN_PRODUCT_BUILD
    internal Func<Task>? SameServiceAfterPromotionForTest { get; set; }
#endif
    private readonly ConditionalWeakTable<CandidateExecutionSelection, CandidateExecutionReview> linkedExecutionSelections = new();
    // In-memory candidate only. The caller must actually present this exact
    // review to the user before recording their selected visible computer.
    // Neither this object nor a peer ready reply attests a physical screen.
    internal sealed class CandidateExecutionReview
    {
        private static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(15);
        private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(4);
        private readonly MultiPeerRuntime runtime;
        private readonly WindowsDisplaySetupHostService.ConfirmedDraft receipt;
        private readonly DisplaySetupHandoff handoff;
        private readonly MultiScreenConfiguration original;
        private readonly MultiPeerSettingsStore store;
        private readonly TimeProvider clock;
        private readonly DateTimeOffset created;
        private readonly long timestamp;
        private readonly object reviewGate = new();
        private string? visible;
        private int consumed;
        private DisplayGuardRegistration? linkedRegistration;
        private Func<bool>? linkedModeCurrent;
        private int linkedModeInvalid;

        private CandidateExecutionReview(MultiPeerRuntime runtime, WindowsDisplaySetupHostService.ConfirmedDraft receipt,
            DisplaySetupHandoff handoff, MultiScreenConfiguration original, MultiPeerSettingsStore store, TimeProvider clock)
        {
            this.runtime = runtime; this.receipt = receipt; this.handoff = handoff;
            this.original = original.ValidateAndCopy(); this.store = store; this.clock = clock;
            created = clock.GetUtcNow(); timestamp = clock.GetTimestamp();
        }

        internal MultiScreenLayout Layout => new(original.HostName,
            Array.AsReadOnly(original.Peers.Select(item => item.DeviceName).ToArray()), original.Screens);

        internal void ConfirmVisible(string device)
        {
            lock (reviewGate)
            {
                if (Volatile.Read(ref consumed) != 0 || visible is not null || !IsCurrentTime() ||
                    !original.Screens[0].Attachments.Any(item => string.Equals(item.DeviceName, device, StringComparison.Ordinal)))
                    throw new InvalidOperationException("画面确认已失效或设备不在配置中。");
                visible = device;
            }
        }

        internal async Task<CandidateExecutionSelection> StopAndTakeAsync(CancellationToken ct = default)
        {
            string selected;
            lock (reviewGate)
            {
                if (Interlocked.Exchange(ref consumed, 1) != 0 || visible is null || !IsCurrentTime())
                    throw new InvalidOperationException("画面未确认或本次核对已失效。");
                selected = visible;
            }
            await runtime.gate.WaitAsync(ct).ConfigureAwait(false);
            var releaseGate = true;
            try
            {
                async Task StopOwnedRuntimeAsync(CancellationToken stopToken)
                {
                    runtime.manualStopLifetime = runtime.activeLifetime;
                    var stop = runtime.StopInsideAsync();
                    try { await stop.WaitAsync(StopTimeout, stopToken).ConfigureAwait(false); }
                    catch
                    {
                        Volatile.Write(ref runtime.networkLossStatus, (int)HostNetworkLossStatus.CleanupUnconfirmed);
                        if (!stop.IsCompleted)
                        {
                            // The cleanup still owns shared runtime state; keep
                            // its gate until it really completes after timeout.
                            releaseGate = false;
                            _ = stop.ContinueWith(task => { _ = task.Exception; runtime.gate.Release(); }, CancellationToken.None,
                                TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                        }
                        throw;
                    }
                }
                if (!await runtime.IsExecutionReviewCurrentAsync(receipt, handoff, original, store, ct).ConfigureAwait(false) || !IsCurrentTime())
                    throw new InvalidOperationException("显示器配置、配对或交接已变化。");
                if (linkedRegistration is { } registration &&
                    (!ModeIsCurrent() || await receipt.Candidate.InspectGuardRegistrationAsync(registration.Offer, ct).ConfigureAwait(false) != registration))
                    throw new InvalidOperationException("设备的显示器模式或执行代次已变化。");
                // Serializes with withdrawal: a withdrawal admitted first wins;
                // after the claim no new setup admission is allowed.
                try { await receipt.Candidate.ClaimHandoffForTransitionAsync(handoff, receipt.Offer, ct).ConfigureAwait(false); }
                catch
                {
                    // A claim can seal the transport before its final owner
                    // check fails. Retire the runtime even on cancellation.
                    if (receipt.Candidate.IsClosing) await StopOwnedRuntimeAsync(CancellationToken.None).ConfigureAwait(false);
                    throw;
                }
                await StopOwnedRuntimeAsync(ct).ConfigureAwait(false);
                var current = store.GetScreenConfiguration();
                if (!IsCurrentTime() || !receipt.Candidate.IsHandoffTimeCurrentAfterClose(handoff) ||
                    !runtime.CandidateSetupNetworkIsCurrent() || current is null ||
                    !SameConfiguration(original, current))
                    throw new InvalidOperationException("显示器配置或设备授权已变化，请重新核对。");
#if !NIAN_PRODUCT_BUILD
                if (runtime.ExecutionReviewBeforeFinalGrantForTest is { } beforeGrant) await beforeGrant().ConfigureAwait(false);
#endif
                if (!await runtime.vault.AreGrantKeysCurrentAsync(original.Peers.Select(item => (item.DeviceName, item.GrantKey)).ToArray(), ct).ConfigureAwait(false))
                    throw new InvalidOperationException("显示器配置或设备授权已变化，请重新核对。");
                // Grant acquisition may have waited behind another operation.
                // Recheck both deadlines, network and the complete stored draft
                // after that await, rather than returning an older snapshot.
                var afterGrant = store.GetScreenConfiguration();
                if (!IsCurrentTime() || !receipt.Candidate.IsHandoffTimeCurrentAfterClose(handoff) ||
                    !runtime.CandidateSetupNetworkIsCurrent() || afterGrant is null || !SameConfiguration(original, afterGrant))
                    throw new InvalidOperationException("显示器配置或设备授权已变化，请重新核对。");
                var enabled = original with { Screens = [original.Screens[0] with { AutoSwitchEnabled = true }] };
                var result = new CandidateExecutionSelection(enabled.ValidateAndCopy(), selected);
                if (linkedRegistration is not null)
                {
                    if (!ModeIsCurrent()) throw new InvalidOperationException("设备的显示器模式已变化。");
                    runtime.linkedExecutionSelections.Add(result, this);
                }
                return result;
            }
            finally { if (releaseGate) runtime.gate.Release(); }
        }

        // Research candidate only: an anchor is installed on the already-running
        // keyboard and data service, with the same setup and grant transaction.
        internal async Task InstallAnchorOnCurrentRuntimeAsync(
            Func<IMultiPeerKeyboard, ICandidateAnchorAdmission, CandidateAnchorMapping, IConfiguredCandidateAnchor> createAnchor, CancellationToken ct = default)
        {
            ArgumentNullException.ThrowIfNull(createAnchor);
            lock (reviewGate)
            {
                if (Interlocked.Exchange(ref consumed, 1) != 0 || visible is null || !IsCurrentTime())
                    throw new InvalidOperationException("画面未确认或本次核对已失效。");
            }
            await runtime.gate.WaitAsync(ct).ConfigureAwait(false);
            CandidateAnchorAdmission? admission = null;
            IConfiguredCandidateAnchor? anchor = null;
            GrantBoundDisplayCandidate? endpoint = null;
            var installed = false;
            try
            {
                var registration = linkedRegistration ?? throw new InvalidOperationException("设备尚未登记显示器连接。");
                var manager = runtime.previewManager ?? throw new InvalidOperationException("键鼠共享尚未启动。");
                var keyboard = runtime.keyboard ?? throw new InvalidOperationException("键鼠共享尚未启动。");
                if (runtime.activeDisplayGraph is not null || runtime.activeAnchor is not null || !ModeIsCurrent() ||
                    !await runtime.IsExecutionReviewCurrentAsync(receipt, handoff, original, store, ct).ConfigureAwait(false) ||
                    await receipt.Candidate.InspectGuardRegistrationAsync(registration.Offer, ct).ConfigureAwait(false) != registration)
                    throw new InvalidOperationException("显示器配置、配对或设备模式已变化。");
                var server = runtime.data.SingleOrDefault(item => item.Endpoint.Name == registration.Offer.Peer).Server
                    ?? throw new InvalidOperationException("设备连接已变化。");
                if (!server.OwnsDisplayOffer(receipt.Candidate)) throw new InvalidOperationException("设备设置会话已变化。");
                var enabled = (original with { Screens = [original.Screens[0] with { AutoSwitchEnabled = true }] }).ValidateAndCopy();
                endpoint = GrantBoundDisplayCandidate.Create(runtime.vault, enabled, registration.ScreenId,
                    registration.Offer.Peer, registration.Epoch, ModeIsCurrent);
                var screen = original.Screens.Single();
                var hostAttachment = screen.Attachments.Single(item => item.DeviceName == runtime.hostName);
                var peerAttachment = screen.Attachments.Single(item => item.DeviceName == registration.Offer.Peer);
                if (screen.ScreenId != registration.ScreenId || screen.IsBuiltIn || screen.ManualSwitchOnly || screen.Attachments.Count != 2 ||
                    hostAttachment.LocalMonitorId is null || hostAttachment.Input is not { } hostInput || peerAttachment.Input is not { } peerInput || hostInput == peerInput)
                    throw new InvalidOperationException("共屏显示器或接口绑定无效。");
                var mapping = new CandidateAnchorMapping(screen.ScreenId, runtime.hostName, registration.Offer.Peer,
                    hostAttachment.LocalMonitorId, hostInput, peerInput);
                admission = new CandidateAnchorAdmission();
                runtime.activeAnchorAdmission = admission;
                anchor = createAnchor(keyboard, admission, mapping) ?? throw new InvalidOperationException("显示器候选不可用。");
                runtime.activeAnchor = anchor;
                runtime.activeAnchorError = null;
                if (!ReferenceEquals(anchor.Admission, admission) || anchor.Mapping != mapping) throw new InvalidOperationException("显示器候选准入或绑定不匹配。");
                var checkedAnchor = new GrantCheckedAnchor(anchor, runtime, runtime.activeLifetime, runtime.vault, original, store, keyboard, ModeIsCurrent);
                await manager.InstallCandidateDisplayAsync(checkedAnchor, async token =>
                {
                    if (!ModeIsCurrent() || !await runtime.IsExecutionReviewCurrentAsync(receipt, handoff, original, store, token).ConfigureAwait(false) ||
                        await receipt.Candidate.InspectGuardRegistrationAsync(registration.Offer, token).ConfigureAwait(false) != registration)
                        throw new InvalidOperationException("显示器配置、配对或设备模式已变化。");
                    await receipt.Candidate.ClaimHandoffForTransitionAsync(handoff, receipt.Offer, token).ConfigureAwait(false);
                    if (!await receipt.Candidate.CloseTransportAsync(token).ConfigureAwait(false))
                        throw new InvalidOperationException("显示器设置通道尚未关闭。");
                    var current = store.GetScreenConfiguration();
                    if (!IsCurrentTime() || !receipt.Candidate.IsHandoffTimeCurrentAfterClose(handoff) || !ModeIsCurrent() ||
                        !runtime.CandidateSetupNetworkIsCurrent() || current is null || !SameConfiguration(original, current) ||
                        !await runtime.vault.AreGrantKeysCurrentAsync(original.Peers.Select(p => (p.DeviceName, p.GrantKey)).ToArray(), token).ConfigureAwait(false))
                        throw new InvalidOperationException("显示器配置或设备授权已变化，请重新核对。");
                    current = store.GetScreenConfiguration();
                    if (!IsCurrentTime() || !receipt.Candidate.IsHandoffTimeCurrentAfterClose(handoff) || !ModeIsCurrent() ||
                        !runtime.CandidateSetupNetworkIsCurrent() || current is null || !SameConfiguration(original, current) ||
                        !endpoint.IsBoundTo(runtime.vault, registration.Offer.Peer))
                        throw new InvalidOperationException("显示器配置或设备授权已变化，请重新核对。");
                    server.PromoteDisplayCandidate(receipt.Candidate, endpoint, admission.Close);
                }, (publish, rollback) => server.CommitPromotedDisplay(endpoint,
                    () => { admission.Enable(); publish(); },
                    () => { admission.Close(); rollback(); }), ct).ConfigureAwait(false);
                installed = true;
            }
            finally
            {
                try
                {
                    if (!installed)
                    {
                        admission?.Close();
                        if (anchor is not null)
                        {
                            anchor.BeginClose();
                            if (anchor.HasUnresolvedOperation) throw new InvalidOperationException("显示器候选操作尚未结束。");
                        }
                        if (endpoint is not null) await endpoint.CloseTransportAsync(endpoint.SessionId, CancellationToken.None).ConfigureAwait(false);
                        runtime.activeAnchor = null;
                        runtime.activeAnchorAdmission = null;
                    }
                }
                finally { runtime.gate.Release(); }
            }
        }

        internal sealed class GrantCheckedAnchor(IConfiguredCandidateAnchor inner, MultiPeerRuntime runtime, CancellationTokenSource? lifetime, MultiDeviceCredentialVault vault,
            MultiScreenConfiguration configuration, MultiPeerSettingsStore store, IMultiPeerKeyboard keyboard, Func<bool> modeCurrent,
            bool allowDisconnectedHost = false, Func<string, bool>? targetModeCurrent = null) : IUnifiedDisplayControl, IDisplayOperationLifetime
        {
            private volatile bool blocked;
            private string lastCompletedTarget = inner.Mapping.Host;
            private long completedGeneration;
            private Task<DisplaySwitchOutcome?>? pendingReceipt;
            internal string LastCompletedTarget => Volatile.Read(ref lastCompletedTarget);
            internal long CompletedGeneration => Interlocked.Read(ref completedGeneration);
            internal bool RequiresManualRecovery => blocked;
            internal bool ReleaseUnknownAfterUserCheck()
            {
                var receipt = Volatile.Read(ref pendingReceipt);
                if (!blocked || receipt is { IsCompleted: false } || inner is not ICandidateAnchorManualRecovery recovery ||
                    !recovery.TryReleaseUnknownAfterUserCheck() || inner.HasUnresolvedOperation) return false;
                blocked = false;
                return true;
            }
            public bool HasUnresolvedOperation
            {
                get
                {
                    var receipt = Volatile.Read(ref pendingReceipt);
                    if (receipt is { IsCompleted: false }) return true;
                    // Tracker writes blocked before completing its task; read it
                    // after task completion so Stop cannot miss a late failure.
                    return blocked || inner.HasUnresolvedOperation;
                }
            }
            private async Task<DisplaySwitchOutcome?> TrackTerminalAsync(string target)
            {
                try
                {
                    var result = await inner.WaitForTerminalAsync(CancellationToken.None).ConfigureAwait(false);
                    Interlocked.Increment(ref completedGeneration);
                    if (result is null || result.Status is not ("acceptedUnverified" or "verified" or "notAttempted"))
                    { blocked = true; Failure("显示器结果未确认，请手动处理。"); }
                    else if (result.Status is "acceptedUnverified" or "verified") { Volatile.Write(ref lastCompletedTarget, target); ClearFailure(); }
                    return result;
                }
                catch (Exception)
                {
                    Interlocked.Increment(ref completedGeneration);
                    blocked = true;
                    return Failure("显示器结果未确认，请手动处理。");
                }
            }
            private DisplaySwitchOutcome Failure(string message)
            {
                if (ReferenceEquals(runtime.activeAnchor, inner) && ReferenceEquals(runtime.activeLifetime, lifetime))
                    Volatile.Write(ref runtime.activeAnchorError, message);
                return new("failed", message);
            }
            private void ClearFailure()
            {
                if (ReferenceEquals(runtime.activeAnchor, inner) && ReferenceEquals(runtime.activeLifetime, lifetime))
                    Volatile.Write(ref runtime.activeAnchorError, null);
            }

            private async Task<bool> GrantsCurrentAsync(string target, CancellationToken ct)
            {
                if (targetModeCurrent is null)
                    return await vault.AreGrantKeysCurrentAsync(configuration.Peers.Select(peer => (peer.DeviceName, peer.GrantKey)).ToArray(), ct).ConfigureAwait(false);
                var candidates = configuration.Peers.Where(peer => target == inner.Mapping.Host
                    ? inner.Mappings.Any(mapping => mapping.Peer == peer.DeviceName) && targetModeCurrent(peer.DeviceName)
                    : peer.DeviceName == target).ToArray();
                foreach (var peer in candidates)
                    if (await vault.AreGrantKeysCurrentAsync([(peer.DeviceName, peer.GrantKey)], ct).ConfigureAwait(false)) return true;
                return false;
            }

            public async Task<DisplaySwitchOutcome> ApplyAsync(string target, CancellationToken ct)
            {
                // Other paired devices use their own screen; changing keyboard
                // focus to them must not operate or report an error for this one.
                if (target != inner.Mapping.Host && !inner.Mappings.Any(mapping => mapping.Peer == target))
                    return new("disabled");
                if (target != inner.Mapping.Host && targetModeCurrent is not null && !targetModeCurrent(target))
                    return new("disabled");
                if (blocked) return Failure("显示器结果未确认，请手动处理。");
                var initial = await keyboard.GetStateAsync(ct).ConfigureAwait(false);
                DisplaySwitchOutcome? terminal;
                try
                {
                    var pending = Volatile.Read(ref pendingReceipt);
                    terminal = pending is null ? await inner.WaitForTerminalAsync(ct).ConfigureAwait(false) : await pending.WaitAsync(ct).ConfigureAwait(false);
                }
                catch { Interlocked.Increment(ref completedGeneration); blocked = true; throw; }
                if (terminal is not null && terminal.Status != "acceptedUnverified" && terminal.Status != "verified" && terminal.Status != "notAttempted")
                { blocked = true; return Failure("上次显示器操作结果未知，请手动处理。"); }
                if (inner.HasUnresolvedOperation) return Failure("显示器操作尚未结束。");
                var state = await keyboard.GetStateAsync(ct).ConfigureAwait(false);
                var current = store.GetScreenConfiguration();
                if (state.ProcessState != DeskLinkProcessState.Running || !state.NativeControlAvailable || state.ActiveComputer != target ||
                    state.Revision != initial.Revision || MultiPeerDisplayIntentGuard.IsInputOnlyState(state) ||
                    (target == inner.Mapping.Host
                        ? !allowDisconnectedHost && !state.ConnectedComputers.Contains(inner.Mapping.Peer, StringComparer.Ordinal)
                        : !state.ConnectedComputers.Contains(target, StringComparer.Ordinal)) ||
                    !modeCurrent() || current is null || !SameConfiguration(configuration, current) ||
                    !await GrantsCurrentAsync(target, ct).ConfigureAwait(false) || !modeCurrent() ||
                    target != inner.Mapping.Host && targetModeCurrent is not null && !targetModeCurrent(target))
                    return Failure("显示器授权、配置或键鼠目标已变化。");
                current = store.GetScreenConfiguration();
                var finalState = await keyboard.GetStateAsync(ct).ConfigureAwait(false);
                if (current is null || !SameConfiguration(configuration, current) || finalState.Revision != state.Revision ||
                    finalState.ProcessState != DeskLinkProcessState.Running || !finalState.NativeControlAvailable || finalState.ActiveComputer != target ||
                    MultiPeerDisplayIntentGuard.IsInputOnlyState(finalState) ||
                    (target == inner.Mapping.Host
                        ? !allowDisconnectedHost && !finalState.ConnectedComputers.Contains(inner.Mapping.Peer, StringComparer.Ordinal)
                        : !finalState.ConnectedComputers.Contains(target, StringComparer.Ordinal)) ||
                    target != inner.Mapping.Host && targetModeCurrent is not null && !targetModeCurrent(target))
                    return Failure("显示器配置或键鼠目标已变化。");
                DisplaySwitchOutcome result;
                try { result = await inner.ApplyAsync(target, ct).ConfigureAwait(false); }
                catch { Interlocked.Increment(ref completedGeneration); blocked = true; throw; }
                if (inner.HasUnresolvedOperation)
                {
                    var waiting = Failure("显示器操作尚未结束，请等待结果。");
                    Volatile.Write(ref pendingReceipt, TrackTerminalAsync(target));
                    return waiting;
                }
                Interlocked.Increment(ref completedGeneration);
                // A known refusal before dispatch cannot have changed the
                // screen and must not trap the session in an unknown state.
                if (result.Status == "notAttempted")
                    return Failure(result.Error ?? "显示器命令未发出，请检查连接后重试。");
                if (result.Status is not ("acceptedUnverified" or "verified"))
                { blocked = true; return Failure("显示器结果未确认，请手动处理。"); }
                Volatile.Write(ref lastCompletedTarget, target);
                ClearFailure();
                return new("acceptedUnverified", "显示器已接受命令，实际画面尚未确认。");
            }
        }

        // Candidate-only in-place transition. The same authenticated data
        // listener, keyboard instance and other collaboration services remain
        // active. No physical screen claim is derived from a driver response.
        internal async Task<CandidateDisplaySession> InstallOnCurrentRuntimeAsync(
            Func<string, LocalScreenExecutor?> local, CancellationToken ct = default)
        {
            ArgumentNullException.ThrowIfNull(local);
            string selected;
            lock (reviewGate)
            {
                if (Interlocked.Exchange(ref consumed, 1) != 0 || visible is null || !IsCurrentTime())
                    throw new InvalidOperationException("画面未确认或本次核对已失效。");
                selected = visible;
            }
            await runtime.gate.WaitAsync(ct).ConfigureAwait(false);
            CandidateDisplaySession? graph = null;
            GrantBoundDisplayCandidate? endpoint = null;
            var installed = false;
            try
            {
                var registration = linkedRegistration ?? throw new InvalidOperationException("设备尚未登记显示器连接。");
                var manager = runtime.previewManager ?? throw new InvalidOperationException("键鼠共享尚未启动。");
                var keyboard = runtime.keyboard ?? throw new InvalidOperationException("键鼠共享尚未启动。");
                if (runtime.activeDisplayGraph is not null || !ModeIsCurrent() ||
                    !await runtime.IsExecutionReviewCurrentAsync(receipt, handoff, original, store, ct).ConfigureAwait(false) ||
                    await receipt.Candidate.InspectGuardRegistrationAsync(registration.Offer, ct).ConfigureAwait(false) != registration)
                    throw new InvalidOperationException("显示器配置、配对或设备模式已变化。");
                var server = runtime.data.SingleOrDefault(item => item.Endpoint.Name == registration.Offer.Peer).Server
                    ?? throw new InvalidOperationException("设备连接已变化。");
                if (!server.OwnsDisplayOffer(receipt.Candidate)) throw new InvalidOperationException("设备设置会话已变化。");
                var enabled = (original with { Screens = [original.Screens[0] with { AutoSwitchEnabled = true }] }).ValidateAndCopy();
                var names = runtime.vault.GetTrustedDevices().Select(peer => peer.Name).ToArray();
                var topology = MultiScreenTopology.Create(runtime.hostName, names, enabled.Screens);
                var screens = new MultiScreenDisplayState(topology);
                screens.ConfirmVisible(registration.ScreenId, selected);
                endpoint = GrantBoundDisplayCandidate.Create(runtime.vault, enabled, registration.ScreenId,
                    registration.Offer.Peer, registration.Epoch, ModeIsCurrent);
                var router = new GrantBoundScreenRouter(runtime.vault, enabled, local,
                    new Dictionary<string, GrantBoundDisplayCandidate> { [registration.Offer.Peer] = endpoint }, ModeIsCurrent);
                var coordinator = new MultiScreenDisplayCoordinator(topology, screens, keyboard.GetStateAsync, router, TimeSpan.FromSeconds(4));
                graph = new CandidateDisplaySession(coordinator, router);
                if (runtime.usedCandidateDisplays.TryGetValue(graph.Display, out _))
                    throw new InvalidOperationException("显示器候选已使用。");
                runtime.usedCandidateDisplays.Add(graph.Display, new object());
                await manager.InstallCandidateDisplayAsync(graph.Display, async token =>
                {
                    if (!ModeIsCurrent() || !await runtime.IsExecutionReviewCurrentAsync(receipt, handoff, original, store, token).ConfigureAwait(false) ||
                        await receipt.Candidate.InspectGuardRegistrationAsync(registration.Offer, token).ConfigureAwait(false) != registration)
                        throw new InvalidOperationException("显示器配置、配对或设备模式已变化。");
                    await receipt.Candidate.ClaimHandoffForTransitionAsync(handoff, receipt.Offer, token).ConfigureAwait(false);
                    if (!await receipt.Candidate.CloseTransportAsync(token).ConfigureAwait(false))
                        throw new InvalidOperationException("显示器设置通道尚未关闭。");
                    var current = store.GetScreenConfiguration();
                    if (!IsCurrentTime() || !receipt.Candidate.IsHandoffTimeCurrentAfterClose(handoff) || !ModeIsCurrent() ||
                        !runtime.CandidateSetupNetworkIsCurrent() || current is null || !SameConfiguration(original, current) ||
                        !await graph.AreGrantsCurrentAsync(runtime.vault, runtime.hostName, token).ConfigureAwait(false))
                        throw new InvalidOperationException("显示器配置或设备授权已变化，请重新核对。");
                    current = store.GetScreenConfiguration();
                    if (!IsCurrentTime() || !receipt.Candidate.IsHandoffTimeCurrentAfterClose(handoff) || !ModeIsCurrent() ||
                        !runtime.CandidateSetupNetworkIsCurrent() || current is null || !SameConfiguration(original, current))
                        throw new InvalidOperationException("显示器配置或设备授权已变化，请重新核对。");
                    if (!endpoint.IsBoundTo(runtime.vault, registration.Offer.Peer))
                        throw new UnauthorizedAccessException("显示器授权与连接设备不匹配。");
                    server.PromoteDisplayCandidate(receipt.Candidate, endpoint, graph.BeginClose);
#if !NIAN_PRODUCT_BUILD
                    if (runtime.SameServiceAfterPromotionForTest is { } afterPromotion) await afterPromotion().ConfigureAwait(false);
#endif
                }, (publish, rollback) => server.CommitPromotedDisplay(endpoint,
                    () => { server.BindDisplayObservations(graph, endpoint, registration.Offer.Peer, () => runtime.ReconcileAfterObservationAsync(graph)); publish(); runtime.activeDisplayGraph = graph; },
                    () => { server.ClearDisplayObservations(graph); runtime.activeDisplayGraph = null; rollback(); }), ct).ConfigureAwait(false);
                installed = true;
                return graph;
            }
            finally
            {
                if (!installed && endpoint is not null)
                {
                    graph?.BeginClose();
                    await endpoint.CloseTransportAsync(endpoint.SessionId, CancellationToken.None).ConfigureAwait(false);
                }
                runtime.gate.Release();
            }
        }

        private bool IsCurrentTime()
        {
            var now = clock.GetUtcNow(); var elapsed = clock.GetElapsedTime(timestamp, clock.GetTimestamp());
            return now >= created && now - created < Lifetime && elapsed >= TimeSpan.Zero && elapsed < Lifetime;
        }
        internal bool LinkedStillCurrent() => linkedRegistration is not null && ModeIsCurrent() && IsCurrentTime() &&
            receipt.Candidate.IsHandoffTimeCurrentAfterClose(handoff);
        internal MultiScreenConfiguration Original => original;
        internal DisplayGuardRegistration? LinkedRegistration => linkedRegistration;
        internal bool ModeIsCurrent()
        {
            if (Volatile.Read(ref linkedModeInvalid) != 0) return false;
            bool current; try { current = linkedModeCurrent?.Invoke() == true; } catch (Exception) { current = false; }
            if (!current) Interlocked.Exchange(ref linkedModeInvalid, 1);
            return current && Volatile.Read(ref linkedModeInvalid) == 0;
        }
        internal void BindRegisteredMode(DisplayGuardRegistration registration, Func<bool> modeCurrent)
        { linkedRegistration = registration; linkedModeCurrent = modeCurrent; }
        internal static CandidateExecutionReview Create(MultiPeerRuntime runtime, WindowsDisplaySetupHostService.ConfirmedDraft receipt,
            DisplaySetupHandoff handoff, MultiScreenConfiguration original, MultiPeerSettingsStore store, TimeProvider clock) =>
            new(runtime, receipt, handoff, original, store, clock);
    }

    internal sealed record CandidateExecutionSelection(MultiScreenConfiguration Configuration, string VisibleDevice);

    // The mode snapshot is only a filter; the matching authenticated setup,
    // screen mapping, and registered peer guard are checked independently.
    internal async Task<CandidateExecutionReview> BeginCandidateLinkedExecutionReviewAsync(
        WindowsDisplaySetupHostService.ConfirmedDraft receipt, DisplaySetupHandoff handoff,
        DisplayGuardRegistration registration, IReadOnlyCollection<string> sharedPeers, Func<long> modeRevision,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(registration); ArgumentNullException.ThrowIfNull(sharedPeers); ArgumentNullException.ThrowIfNull(modeRevision);
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var store = settingsStore ?? throw new InvalidOperationException("设置不可用。");
            var current = store.GetScreenConfiguration() ?? throw new InvalidOperationException("请先保存屏幕配置。");
            long revision;
            try { revision = modeRevision(); } catch (Exception) { throw new InvalidOperationException("设备的显示器模式不可用。"); }
            bool ModeCurrent() { try { return modeRevision() == revision; } catch (Exception) { return false; } }
            if (revision != 0 || !ModeCurrent() || sharedPeers.Count != 1 || current.Peers.Count != 1 || !sharedPeers.Contains(current.Peers[0].DeviceName, StringComparer.Ordinal) ||
                registration.Offer.Handoff != handoff || registration.Offer.Peer != current.Peers[0].DeviceName ||
                !await IsExecutionReviewCurrentAsync(receipt, handoff, current, store, ct).ConfigureAwait(false) ||
                await receipt.Candidate.InspectGuardRegistrationAsync(registration.Offer, ct).ConfigureAwait(false) != registration)
                throw new InvalidOperationException("显示器模式或设备登记已变化，请重新核对。");
            var review = CandidateExecutionReview.Create(this, receipt, handoff, current, store, TimeProvider.System);
            review.BindRegisteredMode(registration, ModeCurrent);
            if (!review.ModeIsCurrent()) throw new InvalidOperationException("设备的显示器模式已变化。");
            return review;
        }
        finally { gate.Release(); }
    }

    // One in-memory handoff can create at most one execution graph. The
    // original disabled configuration remains unchanged on disk.
    internal async Task<(CandidateDisplaySession Graph, MultiScreenDisplayState Screens, GrantBoundScreenRouter Router)>
        ConsumeCandidateExecutionGraphAsync(CandidateExecutionSelection selection, IMultiPeerKeyboard keyboard,
            Func<string, LocalScreenExecutor?> local, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(selection); ArgumentNullException.ThrowIfNull(keyboard); ArgumentNullException.ThrowIfNull(local);
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!linkedExecutionSelections.TryGetValue(selection, out var review) || !linkedExecutionSelections.Remove(selection))
                throw new InvalidOperationException("显示器执行设置已使用或不属于此会话。");
            var original = review.Original;
            var registered = review.LinkedRegistration;
            var saved = settingsStore?.GetScreenConfiguration();
            if (disposed || activeLifetime is not null || registered is null || saved is null || !review.LinkedStillCurrent() ||
                !CandidateSetupNetworkIsCurrent() || !SameConfiguration(original, saved) ||
                !await vault.AreGrantKeysCurrentAsync(original.Peers.Select(p => (p.DeviceName, p.GrantKey)).ToArray(), ct).ConfigureAwait(false))
                throw new InvalidOperationException("显示器设置或设备配对已变化，请重新核对。");
            saved = settingsStore?.GetScreenConfiguration();
            if (saved is null || !review.LinkedStillCurrent() || !CandidateSetupNetworkIsCurrent() || !SameConfiguration(original, saved))
                throw new InvalidOperationException("显示器设置或设备配对已变化，请重新核对。");
            var names = vault.GetTrustedDevices().Select(peer => peer.Name).ToArray();
            var topology = MultiScreenTopology.Create(hostName, names, selection.Configuration.Screens);
            var screens = new MultiScreenDisplayState(topology);
            screens.ConfirmVisible(registered.ScreenId, selection.VisibleDevice);
            var endpoint = GrantBoundDisplayCandidate.Create(vault, selection.Configuration, registered.ScreenId, registered.Offer.Peer, registered.Epoch, review.ModeIsCurrent);
            var router = new GrantBoundScreenRouter(vault, selection.Configuration, local,
                new Dictionary<string, GrantBoundDisplayCandidate> { [registered.Offer.Peer] = endpoint }, review.ModeIsCurrent);
            var coordinator = new MultiScreenDisplayCoordinator(topology, screens, keyboard.GetStateAsync, router, TimeSpan.FromSeconds(4));
            return (new CandidateDisplaySession(coordinator, router), screens, router);
        }
        finally { gate.Release(); }
    }

    internal async Task<DisplayGuardOffer> BeginCandidateGuardRegistrationAsync(WindowsDisplaySetupHostService.ConfirmedDraft receipt,
        DisplaySetupHandoff handoff, CancellationToken ct)
    {
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var store = settingsStore ?? throw new InvalidOperationException("设置不可用。");
            var current = store.GetScreenConfiguration() ?? throw new InvalidOperationException("请先保存屏幕配置。");
            if (!await IsExecutionReviewCurrentAsync(receipt, handoff, current, store, ct).ConfigureAwait(false))
                throw new InvalidOperationException("显示器设置或交接已失效。");
            var screen = current.Screens[0];
            var hostInput = screen.Attachments.Single(item => item.DeviceName == hostName).Input!.Value;
            var peerName = current.Peers[0].DeviceName;
            return await receipt.Candidate.BeginGuardOfferAsync(handoff, hostName, peerName, hostInput, ct).ConfigureAwait(false);
        }
        finally { gate.Release(); }
    }

    internal async Task<DisplayGuardRegistration> GetCandidateGuardRegistrationAsync(WindowsDisplaySetupHostService.ConfirmedDraft receipt,
        DisplaySetupHandoff handoff, DisplayGuardOffer offer, CancellationToken ct)
    {
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var store = settingsStore ?? throw new InvalidOperationException("设置不可用。");
            var current = store.GetScreenConfiguration() ?? throw new InvalidOperationException("屏幕配置已失效。");
            if (!await IsExecutionReviewCurrentAsync(receipt, handoff, current, store, ct).ConfigureAwait(false) ||
                offer.Host != hostName || offer.Peer != current.Peers[0].DeviceName || offer.Handoff != handoff ||
                current.Screens[0].Attachments.Single(item => item.DeviceName == hostName).Input != offer.HostInput)
                throw new InvalidOperationException("执行代次登记已失效。");
            return await receipt.Candidate.InspectGuardRegistrationAsync(offer, ct).ConfigureAwait(false)
                ?? throw new InvalidOperationException("被控电脑尚未登记执行代次。");
        }
        finally { gate.Release(); }
    }

    internal async Task<CandidateExecutionReview> BeginCandidateExecutionReviewAsync(
        WindowsDisplaySetupHostService.ConfirmedDraft receipt, DisplaySetupHandoff handoff, CancellationToken ct, TimeProvider? clock = null)
    {
        ArgumentNullException.ThrowIfNull(receipt); ArgumentNullException.ThrowIfNull(handoff);
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var store = settingsStore ?? throw new InvalidOperationException("需要可复核的测试设置。");
            var current = store.GetScreenConfiguration() ?? throw new InvalidOperationException("请先保存测试屏幕配置。");
            if (!await IsExecutionReviewCurrentAsync(receipt, handoff, current, store, ct).ConfigureAwait(false))
                throw new InvalidOperationException("显示器设置、配对或交接尚未完成。");
            return CandidateExecutionReview.Create(this, receipt, handoff, current, store, clock ?? TimeProvider.System);
        }
        finally { gate.Release(); }
    }

    private async Task<bool> IsExecutionReviewCurrentAsync(WindowsDisplaySetupHostService.ConfirmedDraft receipt,
        DisplaySetupHandoff handoff, MultiScreenConfiguration expected, MultiPeerSettingsStore store, CancellationToken ct)
    {
        if (disposed || !ReferenceEquals(settingsStore, store) || !boundSetupReceipts.TryGetValue(receipt, out _) || activeLifetime is null ||
            !CandidateSetupNetworkIsCurrent() || NetworkLossStatus != HostNetworkLossStatus.None ||
            expected.HostName != hostName || expected.Peers.Count != 1 || expected.Screens.Count != 1 ||
            expected.Screens[0] is not { IsBuiltIn: false, ManualSwitchOnly: false, AutoSwitchEnabled: false } screen ||
            screen.Attachments.Count != 2 || screen.ScreenId != receipt.Offer.ScreenId || handoff.OfferId != receipt.Offer.OfferId ||
            handoff.Epoch != receipt.Offer.Epoch || handoff.Input != receipt.Offer.SelectedInput || handoff.LocalMonitorId != receipt.Offer.LocalMonitorId)
            return false;
        var peer = expected.Peers[0];
        var local = screen.Attachments.SingleOrDefault(item => item.DeviceName == hostName);
        var remote = screen.Attachments.SingleOrDefault(item => item.DeviceName == peer.DeviceName);
        var endpoint = data.FirstOrDefault(item => item.Endpoint.Name == peer.DeviceName).Server;
        if (local?.LocalMonitorId is null || local.Input is null || remote?.LocalMonitorId != receipt.Offer.LocalMonitorId ||
            remote.Input != receipt.Offer.SelectedInput || endpoint is null || !endpoint.OwnsDisplayOffer(receipt.Candidate) ||
            endpoint.AuthenticatedGrantKey != peer.GrantKey || !ScreenGrantsCurrent(expected)) return false;
        var current = store.GetScreenConfiguration();
        return current is not null && SameConfiguration(expected, current) &&
            await receipt.IsCurrentAsync(ct).ConfigureAwait(false) && await receipt.Candidate.IsHandoffReadyAsync(handoff, ct).ConfigureAwait(false);
    }

    private static bool SameConfiguration(MultiScreenConfiguration left, MultiScreenConfiguration right) =>
        left.HostName == right.HostName && left.Peers.SequenceEqual(right.Peers) && left.Screens.Count == right.Screens.Count &&
        left.Screens.Zip(right.Screens).All(pair => MultiPeerSettingsStore.SameScreen(pair.First, pair.Second));
}
#endif
