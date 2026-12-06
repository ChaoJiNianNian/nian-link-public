#if NIAN_EDGE_RESEARCH && DISPLAY_LINK_CANDIDATE
using DesktopToolbox.DeskLink.Collaboration;
using DesktopToolbox.DeskLink.Coordination;

namespace DesktopToolbox.DeskLink;

// Internal read-only seam; the real keyboard implementation binds its query
// to the currently owned native connection, process, lifetime and epoch.
internal interface IEdgeCapabilityResearch
{
    Task<EdgeCapabilityReadEvidence> GetEdgeCapabilitiesForResearchAsync(CancellationToken ct);
}

public sealed partial class MultiPeerRuntime
{
    private sealed record ConfirmedEdgeRead(EdgeCapabilities Capabilities, EdgeCapabilityReadEvidence Evidence,
        Func<string, long, long, bool> CurrentUnderGate, Func<bool> ContextDuringTransitionUnderGate,
        CancellationTokenSource Lifetime, long Revision, long StateVersion);

    // A point-in-time read, never a reusable authorization or a write command.
    // Runtime gate is released while querying the keyboard or vault.
    internal async Task<EdgeCapabilities> GetConfirmedEdgeCapabilitiesForResearchAsync(string peer, CancellationToken ct = default) =>
        (await CaptureConfirmedEdgeReadAsync(peer, ct).ConfigureAwait(false)).Capabilities;

    private async Task<ConfirmedEdgeRead> CaptureConfirmedEdgeReadAsync(string peer, CancellationToken ct)
    {
        DeskflowProfile.ValidateName(peer);
        IMultiPeerKeyboard capturedKeyboard;
        IEdgeCapabilityResearch reader;
        CancellationTokenSource lifetime;
        MultiPeerSettingsStore store;
        MultiScreenConfiguration configuration;
        IConfiguredCandidateAnchor anchor;
        IUnifiedDisplayControl display;
        Func<string, bool> validator;
        CandidateAnchorMapping mapping;
        TrustedDeviceIdentity identity;
        MultiScreenPeerGrant grant;
        CollaborationServer endpoint;

        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            capturedKeyboard = keyboard ?? throw new InvalidOperationException("键鼠共享尚未启动。");
            reader = capturedKeyboard as IEdgeCapabilityResearch ?? throw new InvalidOperationException("当前键鼠核心不支持研究查询。");
            lifetime = activeLifetime ?? throw new InvalidOperationException("共享会话已停止。");
            store = settingsStore ?? throw new InvalidOperationException("屏幕设置不可用。");
            configuration = store.GetScreenConfiguration() ?? throw new InvalidOperationException("屏幕配置不可用。");
            anchor = activeAnchor as IConfiguredCandidateAnchor ?? throw new InvalidOperationException("请先确认共用屏幕和接口。");
            display = activeHostAnchorDisplay ?? throw new InvalidOperationException("共屏会话不可用。");
            validator = hostAnchorPeerCanReturn ?? throw new InvalidOperationException("共屏授权不可用。");
            if (anchor.Mappings.Count != 1) throw new InvalidOperationException("研究查询只支持一对设备。");
            mapping = anchor.Mappings[0];
            if (mapping.Host != hostName || mapping.Peer != peer) throw new InvalidOperationException("设备与共屏映射不匹配。");
            identity = vault.GetTrustedDevices().SingleOrDefault(item => item.Name == peer)
                ?? throw new InvalidOperationException("设备配对已变化。");
            grant = configuration.Peers.SingleOrDefault(item => item.DeviceName == peer)
                ?? throw new InvalidOperationException("设备授权不可用。");
            endpoint = data.SingleOrDefault(item => item.Endpoint.Name == peer).Server
                ?? throw new InvalidOperationException("设备连接不可用。");
            if (!Current()) throw new InvalidOperationException("设备、屏幕或网络已变化。");
        }
        finally { gate.Release(); }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.Token);
        if (!await vault.AreGrantKeysCurrentAsync([(peer, grant.GrantKey)], linked.Token).ConfigureAwait(false))
            throw new InvalidOperationException("设备授权已变化。");
        var before = await capturedKeyboard.GetStateAsync(linked.Token).ConfigureAwait(false);
        if (!KeyboardCurrent(before)) throw new InvalidOperationException("请先连接设备并确认主控键鼠位置。");
        var evidence = await reader.GetEdgeCapabilitiesForResearchAsync(linked.Token).ConfigureAwait(false);
        var result = evidence.Capabilities;
        if (result.Available || result.Active) throw new InvalidOperationException("研究查询不允许启用设备操作。");
        if (!await vault.AreGrantKeysCurrentAsync([(peer, grant.GrantKey)], linked.Token).ConfigureAwait(false))
            throw new InvalidOperationException("设备授权已变化。");
        var after = await capturedKeyboard.GetStateAsync(linked.Token).ConfigureAwait(false);
        if (!KeyboardCurrent(after) || after.Revision != before.Revision)
            throw new InvalidOperationException("键鼠状态已变化，请重新确认。");

        await gate.WaitAsync(linked.Token).ConfigureAwait(false);
        try
        {
            if (!Current() || !evidence.IsCurrent(hostName, peer, after.Revision, after.SessionStateVersion))
                throw new InvalidOperationException("设备、屏幕或键鼠状态已变化。");
            return new ConfirmedEdgeRead(result, evidence,
                (focus, revision, version) => Current() && evidence.IsCurrent(focus, peer, revision, version),
                () => Current(allowDisplayInFlight: true), lifetime, after.Revision, after.SessionStateVersion);
        }
        finally { gate.Release(); }

        bool KeyboardCurrent(DeskLinkState state) => state.ProcessState == DeskLinkProcessState.Running &&
            state.NativeControlAvailable && state.Revision >= 0 && state.ActiveComputer == hostName &&
            state.ConnectedComputers.Contains(peer, StringComparer.Ordinal) && !MultiPeerDisplayIntentGuard.IsInputOnlyState(state);

        // Called only while gate is held. The callback captured at anchor
        // installation validates its mode, grant, configuration and network.
        bool Current(bool allowDisplayInFlight = false)
        {
            try
            {
                var saved = store.GetScreenConfiguration();
                return !disposed && ReferenceEquals(keyboard, capturedKeyboard) && ReferenceEquals(activeLifetime, lifetime) &&
                    !lifetime.IsCancellationRequested && ReferenceEquals(settingsStore, store) && ReferenceEquals(activeAnchor, anchor) &&
                    ReferenceEquals(activeHostAnchorDisplay, display) && ReferenceEquals(hostAnchorPeerCanReturn, validator) &&
                    !HostAnchorRecoveryRequired && (allowDisplayInFlight || !anchor.HasUnresolvedOperation &&
                    display is IDisplayOperationLifetime { HasUnresolvedOperation: false }) &&
                    NetworkLossStatus == HostNetworkLossStatus.None &&
                    (lanBinding is null ? System.Net.IPAddress.IsLoopback(address) : lanBinding.IsStillAvailableForDisplay()) &&
                    saved is not null && SameConfiguration(configuration, saved) && anchor.Mappings.Count == 1 && anchor.Mappings[0] == mapping &&
                    vault.GetTrustedDevices().SingleOrDefault(item => item.Name == peer) == identity &&
                    data.Any(item => item.Endpoint.Name == peer && ReferenceEquals(item.Server, endpoint)) &&
                    endpoint.AuthenticatedGrantKey == grant.GrantKey && PeerSettingsKey(peer) == grant.GrantKey && validator(peer);
            }
            catch (Exception error) when (error is InvalidOperationException or UnauthorizedAccessException or ObjectDisposedException or IOException)
            { return false; }
        }
    }
}
#endif
