#if DISPLAY_LINK_CANDIDATE
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DesktopToolbox.DeskLink;
using DesktopToolbox.DeskLink.Coordination;
using DesktopToolbox.Windows.DeskSwitch;

namespace NianLink.MultiDevice;

// One owned helper for one shared display; a bridge reply does not prove visible video.
internal sealed class WindowsDisplayAnchor : IConfiguredCandidateAnchor, ICandidateAnchorManualRecovery
{
    private readonly object sync = new();
    private readonly string profile, profileRoot;
    private readonly IDisplayBridge bridge;
    private readonly IMultiPeerKeyboard keyboard;
    private readonly TimeSpan wait;
    private readonly Dictionary<string, Task<FixedAnchorConfiguration>> configurations = new(StringComparer.Ordinal);
    private Task<DisplaySwitchOutcome>? work;
    private FixedAnchorConfiguration.HeldFile? retained;
    private bool closing, unknown;
    public ICandidateAnchorAdmission Admission { get; }
    public CandidateAnchorMapping Mapping { get; }
    public IReadOnlyList<CandidateAnchorMapping> Mappings { get; }

    internal WindowsDisplayAnchor(string profile, string profileRoot, CandidateAnchorMapping mapping,
        IMultiPeerKeyboard keyboard, ICandidateAnchorAdmission admission, IDisplayBridge bridge, TimeSpan wait)
        : this(profile, profileRoot, [mapping], keyboard, admission, bridge, wait) { }

    internal WindowsDisplayAnchor(string profile, string profileRoot, IReadOnlyList<CandidateAnchorMapping> mappings,
        IMultiPeerKeyboard keyboard, ICandidateAnchorAdmission admission, IDisplayBridge bridge, TimeSpan wait)
    {
        this.profile = profile ?? throw new ArgumentNullException(nameof(profile));
        this.profileRoot = profileRoot ?? throw new ArgumentNullException(nameof(profileRoot));
        ArgumentNullException.ThrowIfNull(mappings);
        var copy = mappings.ToArray();
        if (copy.Length is < 1 or > 4 || copy.Any(item => item is null))
            throw new ArgumentException("共屏设备数量无效。", nameof(mappings));
        var first = copy[0];
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { first.Host };
        var inputs = new HashSet<uint> { first.HostInput };
        foreach (var item in copy)
        {
            if (item.ScreenId != first.ScreenId || item.Host != first.Host || item.MonitorId != first.MonitorId ||
                item.HostInput != first.HostInput || !names.Add(item.Peer) || !inputs.Add(item.PeerInput) ||
                string.IsNullOrWhiteSpace(item.ScreenId) || string.IsNullOrWhiteSpace(item.MonitorId))
                throw new ArgumentException("共屏设备或接口绑定冲突。", nameof(mappings));
            _ = new DeskSwitchSettings { LocalName = item.Host, RemoteName = item.Peer, MonitorId = item.MonitorId,
                LocalInput = item.HostInput, RemoteInput = item.PeerInput, LinkDisplay = true }.Validate();
        }
        Mapping = first;
        Mappings = Array.AsReadOnly(copy);
        this.keyboard = keyboard ?? throw new ArgumentNullException(nameof(keyboard));
        Admission = admission ?? throw new ArgumentNullException(nameof(admission));
        this.bridge = bridge ?? throw new ArgumentNullException(nameof(bridge));
        if (wait <= TimeSpan.Zero || wait > TimeSpan.FromSeconds(30)) throw new ArgumentOutOfRangeException(nameof(wait));
        this.wait = wait;
    }

    public bool HasUnresolvedOperation
    {
        get
        {
            lock (sync)
            {
                var bridgeBusy = BridgeIsUnresolved();
                if (!bridgeBusy && retained is not null) { retained.Dispose(); retained = null; }
                return unknown || work is { IsCompleted: false } || bridgeBusy;
            }
        }
    }
    public void BeginClose() { lock (sync) closing = true; }

    public bool TryReleaseUnknownAfterUserCheck()
    {
        lock (sync)
        {
            // A closed admission prevents new operations. Exiting a helper
            // does not prove the screen changed; the user checked it before
            // allowing this old session to be retired.
            if (!closing || work is { IsCompleted: false } || BridgeIsUnresolved()) return false;
            if (retained is not null) { retained.Dispose(); retained = null; }
            unknown = false;
            return true;
        }
    }

    public async Task<DisplaySwitchOutcome?> WaitForTerminalAsync(CancellationToken ct)
    {
        Task<DisplaySwitchOutcome>? current;
        lock (sync) current = work;
        return current is null ? null : await current.WaitAsync(ct).ConfigureAwait(false);
    }

    public async Task<DisplaySwitchOutcome> ApplyAsync(string target, CancellationToken ct)
    {
        var mapping = target == Mapping.Host ? Mapping : Mappings.SingleOrDefault(item => item.Peer == target);
        if (mapping is null) return new("notAttempted", "目标设备不属于已确认的共屏设置。");
        var direction = target == Mapping.Host ? "local" : "remote";
        Task<FixedAnchorConfiguration> config;
        lock (sync)
        {
            if (closing) return new("notAttempted", "显示器联动已停止。");
            if (unknown || work is { IsCompleted: false }) return new("failed", "上一次显示器操作尚未确认。");
            if (!configurations.TryGetValue(mapping.Peer, out config!))
                configurations.Add(mapping.Peer, config = FixedAnchorConfiguration.CreateAsync(profile, profileRoot, mapping, CancellationToken.None));
        }
        FixedAnchorConfiguration.HeldFile held;
        DeskLinkState initial;
        try
        {
            initial = await keyboard.GetStateAsync(ct).ConfigureAwait(false);
            if (!CurrentFocus(initial, target)) return new("notAttempted", "键鼠目标已变化，未切换显示器。");
            held = await (await config.WaitAsync(ct).ConfigureAwait(false)).HoldAsync(ct).ConfigureAwait(false);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or OperationCanceledException or System.Text.Json.JsonException or System.Net.Sockets.SocketException or TimeoutException or ObjectDisposedException)
        {
            // A failed creation did not start the bridge. Permit a later fresh
            // attempt without reusing or removing any partial candidate files.
            lock (sync)
                if (configurations.TryGetValue(mapping.Peer, out var existing) && ReferenceEquals(existing, config) && (config.IsFaulted || config.IsCanceled))
                    configurations.Remove(mapping.Peer);
            return new("notAttempted", "显示器配置或键鼠状态不可用，请重新核对。");
        }
        Task<DisplaySwitchOutcome>? current = null;
        try
        {
            DeskLinkState latest;
            try { latest = await keyboard.GetStateAsync(ct).ConfigureAwait(false); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or OperationCanceledException or System.Net.Sockets.SocketException or TimeoutException or ObjectDisposedException)
            { return new("notAttempted", "键鼠状态无法确认，未切换显示器。"); }
            if (!CurrentFocus(latest, target) || latest.Revision != initial.Revision)
                return new("notAttempted", "键鼠目标已变化，未切换显示器。");
            // The helper starts synchronously during admission; no work is queued to start after Stop closes the gate.
            if (!Admission.TryAdmit(target, () =>
            {
                lock (sync)
                {
                    if (closing || unknown || work is { IsCompleted: false }) return;
                    current = work = RunAsync(held, direction);
                }
            })) return new("notAttempted", "显示器联动已停止。");
            if (current is null) return new("failed", "上一次显示器操作尚未确认。");
            held = null!; // The operation now owns the handles.
            try { return await current.WaitAsync(wait, ct).ConfigureAwait(false); }
            catch (Exception error) when (error is TimeoutException or OperationCanceledException)
            { return new("failed", "显示器操作仍在等待，请勿重复切换。"); }
        }
        finally { held?.Dispose(); }
    }

    private bool CurrentFocus(DeskLinkState state, string target) =>
        state.ProcessState == DeskLinkProcessState.Running && state.NativeControlAvailable && state.Revision >= 0 &&
        state.ActiveComputer == target && !MultiPeerDisplayIntentGuard.IsInputOnlyState(state) &&
        (target == Mapping.Host || state.ConnectedComputers.Contains(target, StringComparer.Ordinal));

    private async Task<DisplaySwitchOutcome> RunAsync(FixedAnchorConfiguration.HeldFile held, string direction)
    {
        try
        {
            await bridge.ApplyAsync(held.Path, direction, false, CancellationToken.None).ConfigureAwait(false);
            return new("acceptedUnverified", "显示器已接受命令，实际画面尚未确认。");
        }
        catch (Exception)
        {
            lock (sync) unknown = true;
            return new("failed", "显示器切换结果未知，请手动检查画面。");
        }
        finally
        {
            // A helper can report failure while its owned child is still alive.
            // Do not release the protected configuration until its exit is known.
            lock (sync)
            {
                if (BridgeIsUnresolved()) retained = held;
                else held.Dispose();
            }
        }
    }

    private bool BridgeIsUnresolved()
    {
        try { return bridge is IDisplayOperationLifetime { HasUnresolvedOperation: true }; }
        catch (Exception) { return true; }
    }
}
#endif
