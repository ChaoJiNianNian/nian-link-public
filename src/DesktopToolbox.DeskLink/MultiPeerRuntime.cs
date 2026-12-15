using System.Net;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Runtime.CompilerServices;
using DesktopToolbox.DeskLink.Collaboration;
using DesktopToolbox.DeskLink.Collaboration.LivePreview;
using DesktopToolbox.DeskLink.Coordination;
using DesktopToolbox.DeskLink.Preview;

namespace DesktopToolbox.DeskLink;

/// <summary>Progress of stopping after the approved host LAN interface becomes unavailable.</summary>
public enum HostNetworkLossStatus { None, Stopping, AwaitingNetworkApproval, CleanupUnconfirmed }

public interface IMultiPeerKeyboard : IAsyncDisposable
{
    Task<DeskLinkState> StartAsync(CancellationToken ct);
    Task<DeskLinkState> GetStateAsync(CancellationToken ct);
    Task<DeskLinkSwitchResult> SwitchIfCurrentAsync(string target, string expected, long revision, CancellationToken ct);
    Task<DeskLinkState> StopAsync(CancellationToken ct);
}
public interface IMultiPeerKeyboardFocusEvents
{
    event EventHandler<FocusChangedEvent>? FocusChanged;
}
#if DISPLAY_LINK_CANDIDATE
// Internal loopback research owner only. BeginClose fences new admission; it
// does not cancel or claim completion of a previously admitted operation.
internal interface ICandidateAnchorLifetime : IUnifiedDisplayControl, IDisplayOperationLifetime
{
    ICandidateAnchorAdmission Admission { get; }
    void BeginClose();
}

// Immutable binding derived from the confirmed single-screen setup.
internal sealed record CandidateAnchorMapping(string ScreenId, string Host, string Peer, string MonitorId, uint HostInput, uint PeerInput);
internal interface IConfiguredCandidateAnchor : ICandidateAnchorLifetime
{
    CandidateAnchorMapping Mapping { get; }
    // A single owner controls one screen and may map several paired devices.
    // Existing one-peer owners retain their original contract.
    IReadOnlyList<CandidateAnchorMapping> Mappings => [Mapping];
    Task<DisplaySwitchOutcome?> WaitForTerminalAsync(CancellationToken ct);
}

// Only a stopped owner with no live helper may release an unknown result
// after the person has checked their keyboard and physical display.
internal interface ICandidateAnchorManualRecovery
{
    bool TryReleaseUnknownAfterUserCheck();
}

// Candidates receive only the admission capability, not runtime lifecycle controls.
internal interface ICandidateAnchorAdmission
{
    bool TryAdmit(Action admission);
    bool TryAdmit(string target, Action admission) => TryAdmit(admission);
}
#endif
public sealed record MultiPeerDeviceEndpoint(string Name, string Platform, int DataPort);
public sealed record MultiPeerClipboardState(bool LocalEnabled, bool RemoteEnabled, bool Connected);
public sealed record MultiPeerCaptureDemand(bool Requested, int Width, int Height, int RefreshSeconds, Guid? RequestId);

/// <summary>Owns isolated multi-device components. LAN binding and product integration remain disabled.</summary>
public sealed partial class MultiPeerRuntime : IMultiPeerRuntime, IAsyncDisposable
{
#if DISPLAY_LINK_CANDIDATE
    // A per-run, loopback-research admission fence. The callback must perform
    // only a bounded synchronous admission, never wait for a driver or process.
    private sealed class CandidateAnchorAdmission : ICandidateAnchorAdmission
    {
        private readonly object gate = new();
        private bool enabled, closed;
        private Func<string, bool>? validateTarget;
        internal void SetTargetValidator(Func<string, bool> validator)
        {
            ArgumentNullException.ThrowIfNull(validator);
            lock (gate)
            {
                if (enabled || closed || validateTarget is not null) throw new InvalidOperationException("The candidate admission is already configured.");
                validateTarget = validator;
            }
        }
        internal void Enable()
        {
            lock (gate)
            {
                if (closed) throw new InvalidOperationException("The candidate admission was closed.");
                enabled = true;
            }
        }
        internal void Close() { lock (gate) closed = true; }
        public bool TryAdmit(Action admission)
        {
            ArgumentNullException.ThrowIfNull(admission);
            lock (gate)
            {
                if (closed || !enabled || validateTarget is not null) return false;
                admission();
                return true;
            }
        }
        public bool TryAdmit(string target, Action admission)
        {
            ArgumentNullException.ThrowIfNull(admission);
            lock (gate)
            {
                if (closed || !enabled) return false;
                try { if (validateTarget is not null && !validateTarget(target)) return false; }
                catch (Exception) { return false; }
                admission();
                return true;
            }
        }
    }
#endif
    private readonly MultiDeviceCredentialVault vault;
    private readonly string root, hostName;
    private readonly IPAddress address;
    private readonly VerifiedLanBinding? lanBinding;
    private readonly int controlPort, dataPortBase;
    private readonly Func<IReadOnlyList<TrustedDeviceIdentity>, IMultiPeerKeyboard> createKeyboard;
    private readonly IUnifiedDisplayControl? displayControl;
    private readonly Func<IMultiPeerKeyboard, IUnifiedDisplayControl>? candidateDisplayFactory;
#if DISPLAY_LINK_CANDIDATE
    private readonly Func<IMultiPeerKeyboard, ICandidateAnchorAdmission, ICandidateAnchorLifetime>? candidateAnchorFactory;
    private CandidateAnchorAdmission? activeAnchorAdmission;
    private ICandidateAnchorLifetime? activeAnchor;
    private IUnifiedDisplayControl? activeHostAnchorDisplay;
    private string? activeAnchorError;
    private CancellationTokenSource? anchorOnlyStopBlockedLifetime;
#endif
    private readonly Func<IMultiPeerKeyboard, CandidateDisplaySession>? candidateGraphFactory;
    private readonly Func<TrustedDeviceIdentity, DisplayOfferCandidate?>? candidateOfferFactory;
    private readonly ConditionalWeakTable<IUnifiedDisplayControl, object> usedCandidateDisplays = new();
#if DISPLAY_LINK_CANDIDATE
    // Only this runtime can record that a receipt actually survived the full
    // disabled-draft write and its post-write checks.
    private readonly ConditionalWeakTable<WindowsDisplaySetupHostService.ConfirmedDraft, object> boundSetupReceipts = new();
#endif
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly List<(MultiPeerDeviceEndpoint Endpoint, CollaborationServer Server)> data = [];
    private readonly Dictionary<string, MultiPeerFileSettings> peerSettings = new(StringComparer.Ordinal);
    private MultiScreenConfiguration? memoryScreens;
    private readonly MultiPeerSettingsStore? settingsStore;
    private readonly ConcurrentDictionary<long, TaskCompletionSource> operations = new();
    private CandidateDisplaySession? activeDisplayGraph;
    private long nextOperation;
    private CancellationTokenSource? activeLifetime;
    private MultiPeerDeviceEndpoint[] publishedDevices = [];
    private IMultiPeerKeyboard? keyboard;
    private MultiPeerControlServer? control;
    private MultiPeerPreviewManager? previewManager;
    private CancellationTokenSource? previewWatchLifetime;
    private Task previewWatch = Task.CompletedTask;
    private bool disposed;
    private CancellationTokenSource? networkWatchLifetime;
    private Task networkWatch = Task.CompletedTask;
    private string? lastError;
    private int networkLossStatus;
    // Set only after an explicit stop acquires the lifecycle gate. A canceled
    // wait must not suppress the genuine network-failure cleanup.
    private CancellationTokenSource? manualStopLifetime;

    public IReadOnlyList<MultiPeerDeviceEndpoint> Devices => Volatile.Read(ref publishedDevices).ToArray();
    public int ControlPort => control?.Port ?? 0;
    public string? CertificateSha256 => control?.CertificateSha256;
    public string? LastError =>
#if DISPLAY_LINK_CANDIDATE
        Volatile.Read(ref activeDisplayGraph)?.ReconciliationError ??
        Volatile.Read(ref activeAnchorError) ??
#endif
        Volatile.Read(ref lastError);
    public HostNetworkLossStatus NetworkLossStatus => (HostNetworkLossStatus)Volatile.Read(ref networkLossStatus);
    private long focusGeneration;
    public long FocusGeneration => Interlocked.Read(ref focusGeneration);
    public bool OwnsLiveKeyboardProcess(int processId) => keyboard is MultiPeerKeyboardSession owned && owned.OwnsLiveProcess(processId);

    public async Task<string> PrepareControlIdentityAsync(CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (control?.CertificateSha256 is { } active) return active;
            var directory = Path.Combine(root, "control");
            var certificatePath = Path.Combine(directory, "multi-control.pem");
            var leasePath = Path.Combine(directory, ".identity.lock");
            RejectLinks(directory); RejectLinks(certificatePath); RejectLinks(leasePath);
            PrivateFiles.EnsureDirectory(directory);
            using var lease = new FileStream(leasePath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            await PrivateFiles.EnsureCertificateAsync(certificatePath, ct);
            using var certificate = PrivateFiles.LoadCertificate(certificatePath);
            return DeskLinkFingerprint.OfCertificate(certificate);
        }
        finally { gate.Release(); }
    }

    // Only the isolated candidate pairing coordinator can use this key; the UI receives no certificate object.
    internal async Task<(string Name, X509Certificate2 Certificate)> OpenPairingIdentityAsync(DiscoveryNetworkBinding network, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(network);
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (lanBinding is null || !network.HasLiveNetworkOrigin || !lanBinding.IsStillAvailable() ||
                !network.IsHardwareAvailable() || !lanBinding.Address.Equals(network.Address) ||
                !lanBinding.MatchesInterface(network.Interface.Name, network.Interface.Id))
                throw new InvalidOperationException("The pairing network no longer matches the prepared host.");
            var directory = Path.Combine(root, "control");
            var certificatePath = Path.Combine(directory, "multi-control.pem");
            RejectLinks(directory); RejectLinks(certificatePath);
            if (!File.Exists(certificatePath)) throw new InvalidOperationException("Prepare the host identity before pairing.");
            var certificate = PrivateFiles.LoadTlsCertificate(certificatePath);
            if (!certificate.HasPrivateKey) { certificate.Dispose(); throw new InvalidOperationException("Host identity is unavailable."); }
            return (hostName, certificate);
        }
        finally { gate.Release(); }
    }

    // The same runtime/vault and user-approved network must back a fileless invitation.
    internal async Task<VerifiedLanBinding> RequirePairingBindingAsync(MultiDeviceCredentialVault expectedVault, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(expectedVault);
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (!ReferenceEquals(vault, expectedVault) || lanBinding is null || !lanBinding.IsStillAvailable())
                throw new InvalidOperationException("The prepared host trust store or approved network changed.");
            return lanBinding;
        }
        finally { gate.Release(); }
    }

    public MultiPeerRuntime(MultiDeviceCredentialVault vault, string root, string hostName, IPAddress address,
        int controlPort, int dataPortBase, Func<IReadOnlyList<TrustedDeviceIdentity>, IMultiPeerKeyboard> createKeyboard,
        MultiPeerSettingsStore? settingsStore = null, IUnifiedDisplayControl? displayControl = null)
        : this(vault, root, hostName, address, controlPort, dataPortBase, createKeyboard, null, settingsStore, displayControl) { }

    public static MultiPeerRuntime CreateForLan(MultiDeviceCredentialVault vault, string root, string hostName,
        VerifiedLanBinding binding, int controlPort, int dataPortBase, string enginePath, string expectedEngineHash,
        MultiPeerSettingsStore? settingsStore = null, IUnifiedDisplayControl? displayControl = null)
    {
        ArgumentNullException.ThrowIfNull(binding);
        if (!DeskLinkFingerprint.Matches(expectedEngineHash, MultiPeerKeyboardSession.ExperimentalEngineSha256))
            throw new InvalidDataException("This engine is not the audited multi-device candidate.");
        return new MultiPeerRuntime(vault, root, hostName, binding.Address, controlPort, dataPortBase,
            peers => MultiPeerKeyboardSession.CreateForLan(enginePath, expectedEngineHash, Path.Combine(root, "keyboard"),
                hostName, peers, binding), binding, settingsStore, displayControl);
    }

    // Test-only session-scope injection. It is loopback-only and does not enable
    // LAN display endpoints or dispatch commands to any hardware by itself.
    internal static MultiPeerRuntime CreateForDisplayCandidate(MultiDeviceCredentialVault vault, string root, string hostName,
        Func<IReadOnlyList<TrustedDeviceIdentity>, IMultiPeerKeyboard> createKeyboard,
        Func<IMultiPeerKeyboard, IUnifiedDisplayControl> createDisplay)
    {
        ArgumentNullException.ThrowIfNull(createDisplay);
        return new MultiPeerRuntime(vault, root, hostName, IPAddress.Loopback, 0, 0, createKeyboard,
            null, null, null, createDisplay);
    }

#if DISPLAY_LINK_CANDIDATE
    // Research only: no LAN listener, UI entry or real display bridge is wired here.
    internal static MultiPeerRuntime CreateForLoopbackAnchorCandidate(MultiDeviceCredentialVault vault, string root, string hostName,
        Func<IReadOnlyList<TrustedDeviceIdentity>, IMultiPeerKeyboard> createKeyboard,
        Func<IMultiPeerKeyboard, ICandidateAnchorAdmission, ICandidateAnchorLifetime> createAnchor)
    {
        ArgumentNullException.ThrowIfNull(createAnchor);
        return new MultiPeerRuntime(vault, root, hostName, IPAddress.Loopback, 0, 0, createKeyboard,
            null, null, null, candidateAnchorFactory: createAnchor);
    }
#endif

    // Only callers with an explicitly approved private interface and a fully
    // constructed, per-session graph can opt into this internal test path.
    // It is not used by the product UI or by the normal LAN factory.
    internal static MultiPeerRuntime CreateForLanDisplayGraphCandidate(MultiDeviceCredentialVault vault, string root, string hostName,
        VerifiedLanBinding binding, Func<IReadOnlyList<TrustedDeviceIdentity>, IMultiPeerKeyboard> createKeyboard,
        Func<IMultiPeerKeyboard, CandidateDisplaySession> createGraph, MultiPeerSettingsStore? settingsStore = null,
        int controlPort = 0, int dataPortBase = 0)
    {
        ArgumentNullException.ThrowIfNull(binding); ArgumentNullException.ThrowIfNull(createGraph);
        if (!binding.IsStillAvailableForDisplay()) throw new InvalidOperationException("The approved display LAN interface is unavailable.");
        return new(vault, root, hostName, binding.Address, controlPort, dataPortBase, createKeyboard, binding, settingsStore, null,
            candidateGraphFactory: createGraph);
    }

    // Loopback-only factories allow transport/focus integration testing without
    // exposing a listener on the user's LAN or invoking native hardware.
    internal static MultiPeerRuntime CreateForLoopbackDisplayGraphCandidate(MultiDeviceCredentialVault vault, string root, string hostName,
        Func<IReadOnlyList<TrustedDeviceIdentity>, IMultiPeerKeyboard> createKeyboard,
        Func<IMultiPeerKeyboard, CandidateDisplaySession> createGraph, MultiPeerSettingsStore? settingsStore = null,
        int controlPort = 0, int dataPortBase = 0)
    {
        ArgumentNullException.ThrowIfNull(createGraph);
        return new(vault, root, hostName, IPAddress.Loopback, controlPort, dataPortBase, createKeyboard, null, settingsStore, null,
            candidateGraphFactory: createGraph);
    }

    internal static MultiPeerRuntime CreateForLoopbackDisplaySetupCandidate(MultiDeviceCredentialVault vault, string root, string hostName,
        Func<IReadOnlyList<TrustedDeviceIdentity>, IMultiPeerKeyboard> createKeyboard,
        Func<TrustedDeviceIdentity, DisplayOfferCandidate?> createOffer, MultiPeerSettingsStore? settingsStore = null,
        int controlPort = 0, int dataPortBase = 0)
    {
        ArgumentNullException.ThrowIfNull(createOffer);
        return new(vault, root, hostName, IPAddress.Loopback, controlPort, dataPortBase, createKeyboard, null, settingsStore, null,
            candidateOfferFactory: createOffer);
    }

    // Setup is a distinct isolated runtime phase: it shares the existing data
    // endpoint and settings, but cannot also host a display execution graph.
    internal static MultiPeerRuntime CreateForLanDisplaySetupCandidate(MultiDeviceCredentialVault vault, string root, string hostName,
        VerifiedLanBinding binding, Func<IReadOnlyList<TrustedDeviceIdentity>, IMultiPeerKeyboard> createKeyboard,
        Func<TrustedDeviceIdentity, DisplayOfferCandidate?> createOffer, MultiPeerSettingsStore? settingsStore = null,
        int controlPort = 0, int dataPortBase = 0)
    {
        ArgumentNullException.ThrowIfNull(binding); ArgumentNullException.ThrowIfNull(createOffer);
        if (!binding.IsStillAvailableForDisplay()) throw new InvalidOperationException("The approved display LAN interface is unavailable.");
        return new(vault, root, hostName, binding.Address, controlPort, dataPortBase, createKeyboard, binding, settingsStore, null,
            candidateOfferFactory: createOffer);
    }

    private MultiPeerRuntime(MultiDeviceCredentialVault vault, string root, string hostName, IPAddress address,
        int controlPort, int dataPortBase, Func<IReadOnlyList<TrustedDeviceIdentity>, IMultiPeerKeyboard> createKeyboard,
        VerifiedLanBinding? binding, MultiPeerSettingsStore? settingsStore, IUnifiedDisplayControl? displayControl,
        Func<IMultiPeerKeyboard, IUnifiedDisplayControl>? candidateDisplayFactory = null,
        Func<IMultiPeerKeyboard, CandidateDisplaySession>? candidateGraphFactory = null,
        Func<TrustedDeviceIdentity, DisplayOfferCandidate?>? candidateOfferFactory = null
#if DISPLAY_LINK_CANDIDATE
        , Func<IMultiPeerKeyboard, ICandidateAnchorAdmission, ICandidateAnchorLifetime>? candidateAnchorFactory = null
#endif
        )
    {
        this.vault = vault ?? throw new ArgumentNullException(nameof(vault));
#if DISPLAY_LINK_CANDIDATE
        this.candidateAnchorFactory = candidateAnchorFactory;
#endif
        if (!Path.IsPathFullyQualified(root)) throw new ArgumentException("An absolute runtime path is required.", nameof(root));
        DeskflowProfile.ValidateName(hostName);
        if (address is null || !IPAddress.IsLoopback(address) && (binding is null || !binding.Address.Equals(address)))
            throw new ArgumentException("A verified LAN interface is required.", nameof(address));
        if (controlPort is < 0 or > 65535 || dataPortBase is < 0 or > 65532 ||
            dataPortBase != 0 && controlPort >= dataPortBase && controlPort < dataPortBase + 4)
            throw new ArgumentException("Invalid or overlapping endpoint ports.");
        this.root = Path.GetFullPath(root); this.hostName = hostName; this.address = address;
        lanBinding = binding;
        this.settingsStore = settingsStore;
        this.displayControl = displayControl;
        this.candidateDisplayFactory = candidateDisplayFactory;
        this.candidateGraphFactory = candidateGraphFactory;
        if (candidateOfferFactory is not null && (candidateGraphFactory is not null || candidateDisplayFactory is not null || displayControl is not null))
            throw new ArgumentException("Display setup and execution candidates require separate sessions.");
        this.candidateOfferFactory = candidateOfferFactory;
        this.controlPort = controlPort; this.dataPortBase = dataPortBase;
        this.createKeyboard = createKeyboard ?? throw new ArgumentNullException(nameof(createKeyboard));
    }

    public async Task StartAsync(IReadOnlyList<TrustedDeviceIdentity> peers, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (NetworkLossStatus == HostNetworkLossStatus.CleanupUnconfirmed)
                throw new InvalidOperationException("Previous sharing stop or keyboard return was not confirmed; inspect device state and restart the test application.");
            if (NetworkLossStatus == HostNetworkLossStatus.AwaitingNetworkApproval)
                throw new InvalidOperationException("The previous approved network is no longer valid; restart the test application and approve the network again.");
            if (lanBinding is not null && !lanBinding.IsStillAvailable())
                throw new InvalidOperationException("The approved LAN interface is unavailable.");
            if (keyboard is not null || control is not null || data.Count != 0) throw new InvalidOperationException("Stop the current runtime first.");
            var approved = vault.GetTrustedDevices();
            if (peers.Count is < 1 or > MultiDeviceCredentials.MaximumPeers ||
                peers.Count != approved.Count || peers.Distinct().Count() != peers.Count || peers.Except(approved).Any() ||
                peers.Any(x => string.Equals(x.Name, hostName, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("Device list no longer matches approved trust.");
            RejectLinks(root);
            PrivateFiles.EnsureDirectory(root);
            try
            {
                activeLifetime = new CancellationTokenSource();
                keyboard = createKeyboard(peers.ToArray());
                await keyboard.StartAsync(ct);
                var sessionGraph = candidateGraphFactory?.Invoke(keyboard);
                activeDisplayGraph = sessionGraph;
                if (candidateGraphFactory is not null && (sessionGraph is null || sessionGraph.PeerEndpoints is null ||
                    sessionGraph.PeerEndpoints.Any(item => !peers.Any(peer => peer.Name == item.Key) ||
                        item.Value is null || !item.Value.IsBoundTo(vault, item.Key))))
                    throw new InvalidOperationException("The candidate display endpoints do not match the approved session.");
                if (sessionGraph is not null && !await sessionGraph.AreGrantsCurrentAsync(vault, hostName, ct).ConfigureAwait(false))
                    throw new UnauthorizedAccessException("显示器候选的设备授权已变化，请重新配置。");
                var sessionDisplay = sessionGraph?.Display ?? (candidateDisplayFactory is null ? displayControl : candidateDisplayFactory(keyboard));
#if DISPLAY_LINK_CANDIDATE
                if (candidateAnchorFactory is not null)
                {
                    var admission = new CandidateAnchorAdmission();
                    activeAnchorAdmission = admission;
                    activeAnchor = candidateAnchorFactory(keyboard, admission) ?? throw new InvalidOperationException("The anchor candidate must fence new display commands.");
                    if (!ReferenceEquals(activeAnchor.Admission, admission)) throw new InvalidOperationException("The anchor candidate has a different admission fence.");
                    sessionDisplay = activeAnchor;
                }
#endif
                var candidateDisplayRequested = candidateDisplayFactory is not null || candidateGraphFactory is not null;
#if DISPLAY_LINK_CANDIDATE
                candidateDisplayRequested |= candidateAnchorFactory is not null;
#endif
                if (candidateDisplayRequested && sessionDisplay is not IDisplayOperationLifetime)
                    throw new InvalidOperationException("The candidate display must report unresolved operations.");
                if (candidateDisplayRequested)
                {
                    // An object tied to an earlier keyboard/session cannot be rebound
                    // to a newer one, even if the factory accidentally returns it.
                    // This does not prove that old native operations have drained.
                    if (usedCandidateDisplays.TryGetValue(sessionDisplay!, out _))
                        throw new InvalidOperationException("The candidate display belongs to an earlier session.");
                    usedCandidateDisplays.Add(sessionDisplay!, new object());
                }
                previewManager = new MultiPeerPreviewManager(hostName, peers.Select(x => x.Name), keyboard, display: sessionDisplay);
                if (keyboard is IMultiPeerKeyboardFocusEvents focusEvents) focusEvents.FocusChanged += OnKeyboardFocus;
                var controlRoot = Path.Combine(root, "control");
                RejectLinks(controlRoot);
                control = lanBinding is null
                    ? new MultiPeerControlServer(controlRoot, address, controlPort, hostName, vault,
                        token => keyboard.GetStateAsync(token),
                        (target, expected, revision, token) => keyboard.SwitchIfCurrentAsync(target, expected, revision, token), previewManager)
                    : MultiPeerControlServer.CreateForLan(controlRoot, lanBinding, controlPort, hostName, vault,
                        token => keyboard.GetStateAsync(token),
                        (target, expected, revision, token) => keyboard.SwitchIfCurrentAsync(target, expected, revision, token), previewManager);
                await control.StartAsync(ct);
                var cert = Path.Combine(controlRoot, "multi-control.pem");
                foreach (var peer in peers)
                {
                    var port = dataPortBase == 0 ? 0 : dataPortBase + peer.Slot - 1;
                    var saved = GetPeerSettings(peer.Name);
                    var offerEndpoint = candidateOfferFactory?.Invoke(peer);
                    if (candidateOfferFactory is not null && (offerEndpoint is null || !offerEndpoint.IsBoundTo(vault, peer.Name)))
                        throw new UnauthorizedAccessException("显示器提议与当前配对设备不匹配。");
                    var endpoint = sessionGraph is not null && sessionGraph.PeerEndpoints.TryGetValue(peer.Name, out var displayEndpoint)
                        ? lanBinding is null
                            ? MultiPeerCollaborationEndpoint.CreateForDisplayCandidate(vault, peer.Name, Path.Combine(root, "data"), cert,
                                displayEndpoint, port, saved.ReceiveDirectory, saved.Shares)
                            : MultiPeerCollaborationEndpoint.CreateForLanDisplayCandidate(vault, peer.Name, Path.Combine(root, "data"), cert,
                                lanBinding, port, displayEndpoint, saved.ReceiveDirectory, saved.Shares)
                        : offerEndpoint is not null
                            ? lanBinding is null
                                ? MultiPeerCollaborationEndpoint.CreateForDisplayOfferCandidate(vault, peer.Name, Path.Combine(root, "data"), cert,
                                    offerEndpoint, port, saved.ReceiveDirectory, saved.Shares)
                                : MultiPeerCollaborationEndpoint.CreateForLanDisplayOfferCandidate(vault, peer.Name, Path.Combine(root, "data"), cert,
                                    lanBinding, port, offerEndpoint, saved.ReceiveDirectory, saved.Shares)
                        : lanBinding is null
                            ? MultiPeerCollaborationEndpoint.Create(vault, peer.Name, Path.Combine(root, "data"), cert, address, port, saved.ReceiveDirectory, saved.Shares)
                            : MultiPeerCollaborationEndpoint.CreateForLan(vault, peer.Name, Path.Combine(root, "data"), cert, lanBinding, port, saved.ReceiveDirectory, saved.Shares);
#if DISPLAY_LINK_CANDIDATE
                    if (sessionGraph is not null && sessionGraph.PeerEndpoints.TryGetValue(peer.Name, out var observationEndpoint))
                        endpoint.BindDisplayObservations(sessionGraph, observationEndpoint, peer.Name, () => ReconcileAfterObservationAsync(sessionGraph));
#endif
                    // Track before startup so a failed bind is still disposed.
                    var item = new MultiPeerDeviceEndpoint(peer.Name, peer.Platform, 0);
                    data.Add((item, endpoint));
                    await endpoint.StartAsync(ct);
                    endpoint.SetLocalClipboardEnabled(saved.ClipboardEnabled);
                    data[^1] = (item with { DataPort = endpoint.Port }, endpoint);
                }
                if (sessionGraph is not null && !await sessionGraph.AreGrantsCurrentAsync(vault, hostName, ct).ConfigureAwait(false))
                    throw new UnauthorizedAccessException("显示器候选的设备授权已变化，请重新配置。");
                var activeSettings = peers.Select(x => PeerSettingsKey(x.Name)).ToHashSet(StringComparer.Ordinal);
                foreach (var key in peerSettings.Keys.Where(x => !activeSettings.Contains(x)).ToArray()) peerSettings.Remove(key);
                if (settingsStore is not null) await settingsStore.RetainAsync(activeSettings, ct);
                else if (memoryScreens is not null && memoryScreens.Peers.Any(peer => !activeSettings.Contains(peer.GrantKey))) memoryScreens = null;
                Volatile.Write(ref publishedDevices, data.Select(x => x.Endpoint).ToArray());
                Volatile.Write(ref lastError, null);
                Volatile.Write(ref networkLossStatus, (int)HostNetworkLossStatus.None);
                previewWatchLifetime = new CancellationTokenSource();
                previewWatch = WatchPreviewAsync(previewWatchLifetime.Token);
                if (lanBinding is not null)
                {
                    networkWatchLifetime = new CancellationTokenSource();
                    networkWatch = WatchNetworkAsync(networkWatchLifetime.Token, CaptureNetworkLoss());
                }
#if DISPLAY_LINK_CANDIDATE
                activeAnchorAdmission?.Enable();
#endif
            }
            catch (Exception startupError)
            {
                try { await StopInsideAsync(); }
                catch (Exception cleanupError)
                { throw new AggregateException("Runtime startup and cleanup both failed.", startupError, cleanupError); }
                throw;
            }
        }
        finally { gate.Release(); }
    }

    public async Task StopAsync(CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
#if DISPLAY_LINK_CANDIDATE
            await ReturnHostAnchorInsideAsync(null, ct, returnUnrelated: true, retire: true).ConfigureAwait(false);
#endif
            manualStopLifetime = activeLifetime;
            try
            {
#if DISPLAY_LINK_CANDIDATE
                var anchorOnlyRefusal = activeLifetime is not null && ReferenceEquals(anchorOnlyStopBlockedLifetime, activeLifetime) &&
                    NetworkLossStatus == HostNetworkLossStatus.CleanupUnconfirmed;
#endif
                await StopInsideAsync();
#if DISPLAY_LINK_CANDIDATE
                // A successful retry proves teardown and keyboard return finished.
                // Do not clear an unrelated cleanup failure or a lost network.
                if (anchorOnlyRefusal && (lanBinding is null ? IPAddress.IsLoopback(address) : lanBinding.IsStillAvailableForDisplay()))
                    Volatile.Write(ref networkLossStatus, (int)HostNetworkLossStatus.None);
#endif
            }
            catch { Volatile.Write(ref networkLossStatus, (int)HostNetworkLossStatus.CleanupUnconfirmed); throw; }
        }
        finally { gate.Release(); }
    }

    public async Task<DeskLinkState> GetKeyboardStateAsync(CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (keyboard is null) return new DeskLinkState();
            return await keyboard.GetStateAsync(ct);
        }
        finally { gate.Release(); }
    }

    // This entry is local to the host. It is never exposed as a remote command.
    public async Task<DeskLinkSwitchResult> ReclaimLocalInputAsync(CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            var manager = previewManager ?? throw new InvalidOperationException("共享尚未运行。");
            return await manager.ReclaimHostInputAsync(ct);
        }
        finally { gate.Release(); }
    }

    public async Task<DeskLinkSwitchResult> SwitchKeyboardAsync(string target, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (keyboard is null) throw new InvalidOperationException("The multi-device session is not running.");
            if (!string.Equals(target, hostName, StringComparison.Ordinal) &&
                !data.Any(x => string.Equals(x.Endpoint.Name, target, StringComparison.Ordinal)))
                throw new ArgumentException("Select an approved device.", nameof(target));
            if (lanBinding is not null && !lanBinding.IsStillAvailable())
                throw new InvalidOperationException("The approved LAN interface is unavailable.");
            if (previewManager is not null) return await previewManager.SwitchNormalAsync(hostName, target, ct);
            var state = await keyboard.GetStateAsync(ct);
            if (state.ProcessState != DeskLinkProcessState.Running || !state.NativeControlAvailable || state.Revision < 0 ||
                state.ActiveComputer is null ||
                (!string.Equals(state.ActiveComputer, hostName, StringComparison.Ordinal) &&
                 !data.Any(x => string.Equals(x.Endpoint.Name, state.ActiveComputer, StringComparison.Ordinal))) ||
                (!string.Equals(target, hostName, StringComparison.Ordinal) &&
                 !state.ConnectedComputers.Contains(target, StringComparer.Ordinal)))
                throw new InvalidOperationException("The chosen device is not connected or the keyboard state is unavailable.");
            return await keyboard.SwitchIfCurrentAsync(target, state.ActiveComputer, state.Revision, ct);
        }
        finally { gate.Release(); }
    }

    public async Task<DeskflowPreviewState> BeginPreviewAsync(string peer, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            return await (previewManager ?? throw new InvalidOperationException("Sharing is not running.")).BeginAsync(hostName, peer, ct);
        }
        finally { gate.Release(); }
    }

    public async Task<DeskflowPreviewState> RenewPreviewAsync(string id, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try { return await (previewManager ?? throw new InvalidOperationException("Sharing is not running.")).RenewAsync(hostName, id, ct); }
        finally { gate.Release(); }
    }

    public async Task<DeskflowPreviewState> EndPreviewAsync(string id, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try { return await (previewManager ?? throw new InvalidOperationException("Sharing is not running.")).EndAsync(hostName, id, ct); }
        finally { gate.Release(); }
    }

    public async Task<DeskflowPreviewState> ReadPreviewAsync(CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try { return await (previewManager ?? throw new InvalidOperationException("Sharing is not running.")).ReadForDeviceAsync(hostName, ct); }
        finally { gate.Release(); }
    }

    public async Task<DeskflowPreviewSession> CreateHostPreviewSessionAsync(string peer, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (previewManager is null) throw new InvalidOperationException("Sharing is not running.");
            var endpoint = GetPeer(peer);
            var source = new RemoteUploadControlLivePreviewSource(() => endpoint, () =>
                endpoint.RemotePassivePreviewGenerationSupported && endpoint.RemotePreviewSourceStatus?.Availability == "enabled");
            return new DeskflowPreviewSession(new HostPreviewControl(this, peer), source);
        }
        finally { gate.Release(); }
    }

    private sealed class HostPreviewControl(MultiPeerRuntime runtime, string peer) : IDeskflowPreviewControl
    {
        public bool PreviewHandoffSupported => true;
        public string PreviewReturnShortcut => runtime.previewManager?.HostReturnShortcut ?? "请使用归还按钮";
        public string PreviewHandoffHint => "请先连接设备并开启画面";
        public Task<DeskflowPreviewState> BeginPreviewAsync(CancellationToken cancellationToken = default) => runtime.BeginPreviewAsync(peer, cancellationToken);
        public Task<DeskflowPreviewState> RenewPreviewAsync(string id, CancellationToken cancellationToken = default) => runtime.RenewPreviewAsync(id, cancellationToken);
        public Task<DeskflowPreviewState> EndPreviewAsync(string id, CancellationToken cancellationToken = default) => runtime.EndPreviewAsync(id, cancellationToken);
        public Task<DeskflowPreviewState> ReadPreviewAsync(CancellationToken cancellationToken = default) => runtime.ReadPreviewAsync(cancellationToken);
    }

    public async Task SetReceiveDirectoryAsync(string peer, string? directory, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            var endpoint = GetPeer(peer);
            var old = GetPeerSettings(peer);
            await ChangeSettingsAsync(peer, old, old with { ReceiveDirectory = directory },
                value => endpoint.UpdateReceiveDirectory(value.ReceiveDirectory), ct);
        }
        finally { gate.Release(); }
    }

    public async Task SetSharedDirectoriesAsync(string peer, IReadOnlyList<SharedDirectory> shares, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            var endpoint = GetPeer(peer);
            var old = GetPeerSettings(peer);
            await ChangeSettingsAsync(peer, old, old with { Shares = shares.ToArray() },
                value => endpoint.UpdateSharedDirectories(value.Shares ?? []), ct);
        }
        finally { gate.Release(); }
    }

    public Task<TransferManifest> QueueFilesAsync(string peer, IEnumerable<string> paths, CancellationToken ct) =>
        WithPeerOperationAsync(peer, (endpoint, token) => endpoint.QueueFilesAsync(paths, token), ct);

    public Task<IReadOnlyList<TransferProgress>> GetTransfersAsync(string peer, CancellationToken ct) =>
        WithPeerOperationAsync(peer, (endpoint, _) => Task.FromResult(endpoint.GetTransfers()), ct);

    public Task<SharedListing> ListLocalSharedAsync(string peer, string? rootId, string relativePath, CancellationToken ct) =>
        WithPeerOperationAsync(peer, (endpoint, _) => Task.FromResult(endpoint.ListLocalShared(rootId, relativePath)), ct);

    public Task<SharedPreview> PreviewLocalSharedAsync(string peer, string rootId, string relativePath, CancellationToken ct) =>
        WithPeerOperationAsync(peer, (endpoint, token) => endpoint.GetLocalSharedPreviewAsync(rootId, relativePath, token), ct);

    public async Task<TransferReceipt> CopyLocalSharedAsync(string peer, string rootId, string relativePath, CancellationToken ct)
    {
        var directory = (await GetFileSettingsAsync(peer, ct)).ReceiveDirectory;
        if (string.IsNullOrEmpty(directory)) throw new InvalidOperationException("请先选择本机收件目录。");
        return await WithPeerOperationAsync(peer, (endpoint, token) => endpoint.CopyLocalSharedAsync(rootId, relativePath, directory, token), ct);
    }

    private async Task<T> WithPeerOperationAsync<T>(string peer, Func<CollaborationServer, CancellationToken, Task<T>> action, CancellationToken ct)
    {
        CollaborationServer endpoint;
        CancellationTokenSource linked;
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        long operationId;
        await gate.WaitAsync(ct);
        try
        {
            endpoint = GetPeer(peer);
            var lifetime = activeLifetime ?? throw new InvalidOperationException("The multi-device session is not running.");
            linked = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.Token);
            operationId = Interlocked.Increment(ref nextOperation);
            operations[operationId] = completion;
        }
        finally { gate.Release(); }
        try { return await action(endpoint, linked.Token); }
        finally
        {
            linked.Dispose();
            operations.TryRemove(operationId, out _);
            completion.TrySetResult();
        }
    }

    public async Task<PreviewFrame> GetPreviewAsync(string peer, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try { return GetPeer(peer).GetRemotePreview(); }
        finally { gate.Release(); }
    }

    public async Task<PreviewSourceStatus?> GetRemotePreviewSourceAsync(string peer, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try { return GetPeer(peer).RemotePreviewSourceStatus; }
        finally { gate.Release(); }
    }

    public async Task<MultiPeerCaptureDemand> GetCaptureDemandAsync(string peer, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            var endpoint = GetPeer(peer);
            return new(endpoint.IsPeerConnected && endpoint.LocalCaptureRequested,
                endpoint.LocalCaptureMaxWidth, endpoint.LocalCaptureMaxHeight, endpoint.LocalCaptureRefreshSeconds, endpoint.LocalCaptureRequestId);
        }
        finally { gate.Release(); }
    }

    public async Task PublishPreviewAsync(string peer, PreviewFrame frame, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try { GetPeer(peer).SetLocalPreview(frame); }
        finally { gate.Release(); }
    }

    public async Task SetPreviewSourceAsync(string peer, PreviewSourceStatus status, CancellationToken ct,
        ILivePreviewCaptureProvider? liveCapture = null)
    {
        await gate.WaitAsync(ct);
        try
        {
            var endpoint = GetPeer(peer);
            // Revocation cancels existing subscribers before publishing the locked/off state.
            if (status.Availability != "enabled") endpoint.LivePreview.SetLocalCaptureProvider(null);
            endpoint.SetLocalPreviewSource(status);
            if (status.Availability == "enabled") endpoint.LivePreview.SetLocalCaptureProvider(liveCapture);
        }
        finally { gate.Release(); }
    }

    public async Task SetPreviewRequestedAsync(string peer, bool enabled, CancellationToken ct, Guid? requestId = null,
        int maxWidth = 960, int maxHeight = 540)
    {
        await gate.WaitAsync(ct);
        try { GetPeer(peer).SetPreviewRequested(enabled, maxWidth, maxHeight, previewRefreshSeconds: GetPeerSettings(peer).PreviewRefreshSeconds, requestId: requestId); }
        finally { gate.Release(); }
    }

    public async Task<int> GetPreviewRefreshSecondsAsync(string peer, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try { _ = GetPeer(peer); return GetPeerSettings(peer).PreviewRefreshSeconds; }
        finally { gate.Release(); }
    }

    public async Task<MultiPeerMonitorSettings?> GetDisplayPreferenceAsync(string peer, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try { _ = GetPeer(peer); return GetPeerSettings(peer).Monitor; }
        finally { gate.Release(); }
    }

    public async Task<MultiPeerFileSettings> GetFileSettingsAsync(string peer, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try { _ = GetPeer(peer); var value = GetPeerSettings(peer); return value with { Shares = value.Shares?.ToArray() }; }
        finally { gate.Release(); }
    }

    public async Task SetPreviewPreferencesAsync(string peer, bool? view, bool? share, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            _ = GetPeer(peer);
            var old = GetPeerSettings(peer);
            await ChangeSettingsAsync(peer, old, old with {
                ViewPreviewEnabled = view ?? old.ViewPreviewEnabled,
                SharePreviewEnabled = share ?? old.SharePreviewEnabled }, _ => { }, ct);
        }
        finally { gate.Release(); }
    }

    public async Task SetDisplayPreferenceAsync(string peer, MultiPeerMonitorSettings? preference, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            _ = GetPeer(peer);
            var old = GetPeerSettings(peer);
            await ChangeSettingsAsync(peer, old, old with { Monitor = preference }, _ => { }, ct);
        }
        finally { gate.Release(); }
    }

    public async Task SetMonitorGroupAsync(IReadOnlyDictionary<string, MultiPeerMonitorSettings> mappings, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(mappings);
        var requested = mappings.ToDictionary(item => item.Key, item => item.Value, StringComparer.Ordinal);
        if (requested.Count > 0) _ = MultiPeerMonitorGroup.Create(hostName, requested);
        await gate.WaitAsync(ct);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            var peers = data.Select(item => item.Endpoint.Name).ToArray();
            if (peers.Length == 0 || requested.Keys.Any(name => !peers.Contains(name, StringComparer.Ordinal)))
                throw new ArgumentException("请选择已配对且已启动的设备。", nameof(mappings));
            var updates = peers.ToDictionary(PeerSettingsKey, name => requested.GetValueOrDefault(name), StringComparer.Ordinal);
            if (settingsStore is not null) await settingsStore.SetMonitorsAsync(updates, ct);
            else
                foreach (var (key, monitor) in updates)
                {
                    var current = peerSettings.TryGetValue(key, out var value) ? value : new MultiPeerFileSettings();
                    peerSettings[key] = current with { Monitor = monitor };
                }
        }
        finally { gate.Release(); }
    }

    public async Task UpdateMonitorGroupSubsetAsync(IReadOnlyDictionary<string, MultiPeerMonitorSettings?> edits, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(edits);
        var requested = edits.ToDictionary(item => item.Key, item => item.Value, StringComparer.Ordinal);
        await gate.WaitAsync(ct);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            var peers = data.Select(item => item.Endpoint.Name).ToArray();
            if (requested.Count == 0 || requested.Keys.Any(name => !peers.Contains(name, StringComparer.Ordinal)))
                throw new ArgumentException("请选择已连接并选为共屏的设备。", nameof(edits));
            var current = peers.Select(name => (Name: name, Monitor: GetPeerSettings(name).Monitor))
                .Where(item => item.Monitor is not null)
                .ToDictionary(item => item.Name, item => item.Monitor!, StringComparer.Ordinal);
            _ = MultiPeerMonitorGroup.MergeSubset(hostName, current, requested);
            var updates = requested.ToDictionary(item => PeerSettingsKey(item.Key), item => item.Value, StringComparer.Ordinal);
            if (settingsStore is not null) await settingsStore.SetMonitorsAsync(updates, ct);
            else foreach (var (key, monitor) in updates)
            {
                var old = peerSettings.TryGetValue(key, out var value) ? value : new MultiPeerFileSettings();
                peerSettings[key] = old with { Monitor = monitor };
            }
        }
        finally { gate.Release(); }
    }

    public async Task<MultiScreenLayout?> GetScreenTopologyAsync(CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            var configuration = (settingsStore?.GetScreenConfiguration() ?? memoryScreens)?.ValidateAndCopy();
            // Settings are tied to pairing grants, not merely device names. A live
            // revocation/re-pair can happen without rebuilding this runtime.
            // Hide stale mappings rather than silently transfer them to the new grant.
            if (configuration is not null && !ScreenGrantsCurrent(configuration))
            {
#if DISPLAY_LINK_CANDIDATE
                if (!string.Equals(configuration.HostName, hostName, StringComparison.Ordinal)) return null;
                var safe = WithoutStaleScreenGrants(configuration);
                // Do not invalidate the running owner's configuration while its
                // display operation is active; expose only a safe projection.
                if (activeAnchor is null && activeDisplayGraph is null)
                {
                    if (settingsStore is not null)
                        await settingsStore.ReplaceScreenConfigurationIfUnchangedAsync(configuration, safe, ct).ConfigureAwait(false);
                    else memoryScreens = safe;
                }
                configuration = safe;
#else
                return null;
#endif
            }
            return configuration is null ? null : new(configuration.HostName,
                Array.AsReadOnly(configuration.Peers.Select(peer => peer.DeviceName).ToArray()), configuration.Screens);
        }
        finally { gate.Release(); }
    }

    public Task SetScreenTopologyAsync(IReadOnlyList<MultiScreenDefinition> screens, CancellationToken ct) =>
        SetScreenTopologyCoreAsync(screens, false, ct);

    /// <summary>Creates an initial configuration without replacing an existing, possibly stale grant's configuration.</summary>
    public Task CreateScreenTopologyIfAbsentAsync(IReadOnlyList<MultiScreenDefinition> screens, CancellationToken ct) =>
        SetScreenTopologyCoreAsync(screens, true, ct);

#if DISPLAY_LINK_CANDIDATE
    // The short-lived confirmation can populate a disabled draft only. It does
    // not prove lasting consent, physical identity or permission to execute DDC.
    internal async Task BindDisabledPeerScreenDraftAsync(MultiScreenLayout expected,
        WindowsDisplaySetupHostService.ConfirmedDraft receipt, string expectedHostMonitor, uint expectedHostInput,
        bool userConfirmedSameScreen, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(expected); ArgumentNullException.ThrowIfNull(receipt);
        if (!userConfirmedSameScreen) throw new InvalidOperationException("请先核对两台电脑连接同一块显示器。");
        if (string.IsNullOrWhiteSpace(expectedHostMonitor) || expectedHostInput is 0 or > 255)
            throw new ArgumentException("主控显示器或接口无效。");
        receipt.Claim();
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            var configuration = (settingsStore?.GetScreenConfiguration() ?? memoryScreens)?.ValidateAndCopy();
            if (configuration is null || !ScreenGrantsCurrent(configuration) || expected.HostName != configuration.HostName ||
                !expected.Peers.SequenceEqual(configuration.Peers.Select(peer => peer.DeviceName)) ||
                expected.Screens.Count != configuration.Screens.Count ||
                !expected.Screens.Zip(configuration.Screens).All(pair => MultiPeerSettingsStore.SameScreen(pair.First, pair.Second)))
                throw new InvalidOperationException("屏幕配置或设备授权已变化，请重新读取。");
            var offer = receipt.Offer;
            var peerGrant = configuration.Peers.SingleOrDefault(item => receipt.Candidate.IsBoundTo(vault, item.DeviceName))
                ?? throw new UnauthorizedAccessException("显示器提议设备不属于当前配置。");
            var endpoint = GetPeer(peerGrant.DeviceName);
            var screen = configuration.Screens.SingleOrDefault(item => item.ScreenId == offer.ScreenId);
            var local = screen?.Attachments.SingleOrDefault(item => item.DeviceName == hostName);
            var remote = screen?.Attachments.SingleOrDefault(item => item.DeviceName == peerGrant.DeviceName);
            if (candidateOfferFactory is null || !CandidateSetupNetworkIsCurrent() ||
                NetworkLossStatus != HostNetworkLossStatus.None || !endpoint.OwnsDisplayOffer(receipt.Candidate) ||
                endpoint.AuthenticatedGrantKey != peerGrant.GrantKey || screen is null || screen.IsBuiltIn ||
                screen.ManualSwitchOnly || screen.AutoSwitchEnabled || local?.LocalMonitorId != expectedHostMonitor ||
                local.Input != expectedHostInput || remote?.Input != offer.SelectedInput ||
                offer.SetupNonce is null || offer.SelectedInput is null || offer.Epoch == Guid.Empty)
                throw new InvalidOperationException("设备、屏幕或接口已变化，请重新核对。");
            if (!await receipt.IsCurrentAsync(ct, claim: true).ConfigureAwait(false))
                throw new InvalidOperationException("显示器核对已失效，请重新发起。");
            var replacement = screen with { Attachments = screen.Attachments.Select(item => item.DeviceName == peerGrant.DeviceName
                ? item with { LocalMonitorId = offer.LocalMonitorId } : item).ToArray() };
            var updated = new MultiScreenConfiguration(configuration.HostName, configuration.Peers,
                configuration.Screens.Select(item => item.ScreenId == screen.ScreenId ? replacement : item).ToArray()).ValidateAndCopy();
            if (settingsStore is not null) await settingsStore.ReplaceScreenConfigurationIfUnchangedAsync(configuration, updated, ct).ConfigureAwait(false);
            else memoryScreens = updated;
            if (!ScreenGrantsCurrent(updated) || !CandidateSetupNetworkIsCurrent() ||
                NetworkLossStatus != HostNetworkLossStatus.None || !endpoint.OwnsDisplayOffer(receipt.Candidate) ||
                !await receipt.IsCurrentAsync(ct).ConfigureAwait(false))
                throw new InvalidOperationException("设置或配对已变化，未启用的草稿需要重新核对。");
            boundSetupReceipts.Add(receipt, new object());
        }
        finally { gate.Release(); }
    }

    // Internal loopback factory is test-only; LAN retains its approved binding.
    private bool CandidateSetupNetworkIsCurrent() => candidateOfferFactory is not null &&
        (lanBinding is null ? IPAddress.IsLoopback(address) : lanBinding.IsStillAvailableForDisplay());

    /// <summary>Adds one disabled screen without replacing any existing screens or grants.</summary>
    public async Task AppendDisabledScreenDraftAsync(MultiScreenLayout expected, MultiScreenDefinition addition, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(expected); ArgumentNullException.ThrowIfNull(addition);
        await gate.WaitAsync(ct);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            var persisted = (settingsStore?.GetScreenConfiguration() ?? memoryScreens)?.ValidateAndCopy();
            var configuration = persisted;
            if (configuration is not null && !ScreenGrantsCurrent(configuration))
            {
                if (activeAnchor is not null || activeDisplayGraph is not null || configuration.HostName != hostName)
                    throw new InvalidOperationException("屏幕配置或设备授权已变化，请重新读取。");
                configuration = WithoutStaleScreenGrants(configuration);
            }
            if (configuration is null || expected.HostName != configuration.HostName ||
                !expected.Peers.SequenceEqual(configuration.Peers.Select(peer => peer.DeviceName)) ||
                expected.Screens.Count != configuration.Screens.Count ||
                !expected.Screens.Zip(configuration.Screens).All(pair => MultiPeerSettingsStore.SameScreen(pair.First, pair.Second)))
                throw new InvalidOperationException("屏幕配置或设备授权已变化，请重新读取。");
            if (addition.IsBuiltIn || addition.AutoSwitchEnabled || addition.ManualSwitchOnly || addition.Attachments is null ||
                addition.Attachments.Count < 2 || addition.Attachments.Count > 5 ||
                addition.Attachments.Count(item => item.DeviceName == hostName && !string.IsNullOrWhiteSpace(item.LocalMonitorId)) != 1 ||
                addition.Attachments.Any(item => item.DeviceName != hostName && item.LocalMonitorId is not null))
                throw new InvalidOperationException("只能追加已确认本机身份、尚未启用的共用屏测试草稿。");
            var peers = data.Select(item => item.Endpoint.Name).ToArray();
            var topology = MultiScreenTopology.Create(hostName, peers, configuration.Screens.Append(addition));
            var attached = topology.Screens.SelectMany(screen => screen.Attachments).Select(item => item.DeviceName).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var grants = peers.Where(attached.Contains).Select(name => new MultiScreenPeerGrant(name, PeerSettingsKey(name))).ToArray();
            foreach (var grant in grants)
                if (!string.Equals(GetPeer(grant.DeviceName).AuthenticatedGrantKey, grant.GrantKey, StringComparison.Ordinal) ||
                    configuration.Peers.FirstOrDefault(old => old.DeviceName == grant.DeviceName) is { } old && old.GrantKey != grant.GrantKey)
                    throw new InvalidOperationException("设备授权已变化，请重新连接后检查。");
            if (!await vault.AreGrantKeysCurrentAsync(grants.Select(peer => (peer.DeviceName, peer.GrantKey)).ToArray(), ct).ConfigureAwait(false))
                throw new InvalidOperationException("配对已变化，请重新连接后检查。");
            var updated = new MultiScreenConfiguration(hostName, grants, topology.Screens.ToArray()).ValidateAndCopy();
            if (settingsStore is not null) await settingsStore.ReplaceScreenConfigurationIfUnchangedAsync(persisted!, updated, ct);
            else memoryScreens = updated;
            if (!await vault.AreGrantKeysCurrentAsync(updated.Peers.Select(peer => (peer.DeviceName, peer.GrantKey)).ToArray(), ct))
                throw new InvalidOperationException("配对已变化，测试配置已保留但不可见，请重新连接后检查。");
        }
        finally { gate.Release(); }
    }

    /// <summary>Correct only an unchanged, grant-current disabled draft without touching other screens.</summary>
    public async Task UpdateDisabledScreenDraftAsync(MultiScreenDefinition expected, MultiScreenDefinition replacement, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(expected); ArgumentNullException.ThrowIfNull(replacement);
        await gate.WaitAsync(ct);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            var persisted = (settingsStore?.GetScreenConfiguration() ?? memoryScreens)?.ValidateAndCopy();
            var configuration = persisted;
            if (configuration is not null && !ScreenGrantsCurrent(configuration))
            {
                if (activeAnchor is not null || activeDisplayGraph is not null || configuration.HostName != hostName)
                    throw new InvalidOperationException("屏幕配置不可见或设备授权已变化，请重新连接后检查。");
                configuration = WithoutStaleScreenGrants(configuration);
            }
            if (configuration is null)
                throw new InvalidOperationException("屏幕配置不可见或设备授权已变化，请重新连接后检查。");
            var old = configuration.Screens.SingleOrDefault(screen => screen.ScreenId == expected.ScreenId);
            if (old is null || !MultiPeerSettingsStore.SameScreen(old, expected) || old.IsBuiltIn || old.AutoSwitchEnabled || old.ManualSwitchOnly ||
                replacement.ScreenId != old.ScreenId || replacement.IsBuiltIn || replacement.AutoSwitchEnabled || replacement.ManualSwitchOnly ||
                replacement.Attachments is null || replacement.Attachments.Count is < 2 or > 5)
                throw new InvalidOperationException("配置已变化或不是可修改的测试草稿，请重新读取。");
            if (MultiPeerSettingsStore.SameScreen(old, replacement))
            {
                if (!ReferenceEquals(configuration, persisted))
                {
                    if (settingsStore is not null) await settingsStore.ReplaceScreenConfigurationIfUnchangedAsync(persisted!, configuration, ct);
                    else memoryScreens = configuration;
                }
                return;
            }
            if (activeAnchor is not null || activeDisplayGraph is not null)
                throw new InvalidOperationException("请先结束当前屏幕联动，再修改连接接口。");
            var oldHost = old.Attachments.SingleOrDefault(item => item.DeviceName == hostName);
            var newHost = replacement.Attachments.SingleOrDefault(item => item.DeviceName == hostName);
            if (oldHost is null || newHost is null || oldHost.LocalMonitorId != newHost.LocalMonitorId || string.IsNullOrWhiteSpace(oldHost.LocalMonitorId))
                throw new InvalidOperationException("本机显示器身份已变化，请重新检测。 ");
            foreach (var item in old.Attachments.Where(item => item.DeviceName != hostName))
            {
                var next = replacement.Attachments.SingleOrDefault(attachment => attachment.DeviceName == item.DeviceName);
                // Editing may only retain an unchanged binding or clear it; a
                // new remote identity requires a fresh authenticated receipt.
                if (next?.LocalMonitorId is not null && (next.LocalMonitorId != item.LocalMonitorId ||
                    oldHost.Input != newHost.Input || item.Input != next.Input))
                    throw new InvalidOperationException("接口变更后需重新核对对方显示器。 ");
            }
            if (replacement.Attachments.Any(item => item.DeviceName != hostName &&
                !old.Attachments.Any(prior => prior.DeviceName == item.DeviceName) && item.LocalMonitorId is not null))
                throw new InvalidOperationException("新设备的显示器身份需要重新核对。 ");
            var peers = data.Select(item => item.Endpoint.Name).ToArray();
            var topology = MultiScreenTopology.Create(hostName, peers,
                configuration.Screens.Select(screen => screen.ScreenId == old.ScreenId ? replacement : screen));
            var attached = topology.Screens.SelectMany(screen => screen.Attachments).Select(item => item.DeviceName).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var grants = peers.Where(attached.Contains).Select(name => new MultiScreenPeerGrant(name, PeerSettingsKey(name))).ToArray();
            foreach (var grant in grants)
                if (!string.Equals(GetPeer(grant.DeviceName).AuthenticatedGrantKey, grant.GrantKey, StringComparison.Ordinal) ||
                    configuration.Peers.FirstOrDefault(prior => prior.DeviceName == grant.DeviceName) is { } prior && prior.GrantKey != grant.GrantKey)
                    throw new InvalidOperationException("设备授权已变化，请重新连接后检查。");
            if (!await vault.AreGrantKeysCurrentAsync(grants.Select(peer => (peer.DeviceName, peer.GrantKey)).ToArray(), ct).ConfigureAwait(false))
                throw new InvalidOperationException("配对已变化，请重新连接后检查。");
            var updated = new MultiScreenConfiguration(configuration.HostName, grants, topology.Screens.ToArray()).ValidateAndCopy();
            if (settingsStore is not null) await settingsStore.ReplaceScreenConfigurationIfUnchangedAsync(persisted!, updated, ct);
            else memoryScreens = updated;
            if (!await vault.AreGrantKeysCurrentAsync(updated.Peers.Select(peer => (peer.DeviceName, peer.GrantKey)).ToArray(), ct))
                throw new InvalidOperationException("配对已变化，测试配置已保留但不可见，请重新连接后检查。");
        }
        finally { gate.Release(); }
    }
#endif

    private async Task SetScreenTopologyCoreAsync(IReadOnlyList<MultiScreenDefinition> screens, bool onlyIfAbsent, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(screens);
        if (screens.Count is 0 or > 16 || screens.Any(screen => screen is null || screen.Attachments is null || screen.Attachments.Count is 0 or > 5))
            throw new ArgumentException("屏幕连接数量无效。", nameof(screens));
        var requested = screens.Select(screen => screen is null ? throw new ArgumentException("屏幕信息无效。", nameof(screens)) :
            screen with { Attachments = Array.AsReadOnly((screen.Attachments ?? throw new ArgumentException("屏幕连接无效。", nameof(screens))).ToArray()) }).ToArray();
        await gate.WaitAsync(ct);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (onlyIfAbsent && (settingsStore?.GetScreenConfiguration() ?? memoryScreens) is not null)
                throw new InvalidOperationException("已存在屏幕配置，未覆盖原设置。");
            var peerNames = data.Select(item => item.Endpoint.Name).ToArray();
            if (peerNames.Length == 0) throw new InvalidOperationException("请先启动共享并添加设备。");
            var topology = MultiScreenTopology.Create(hostName, peerNames, requested);
            var attached = topology.Screens.SelectMany(screen => screen.Attachments).Select(item => item.DeviceName).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var grants = peerNames.Where(attached.Contains).Select(name => new MultiScreenPeerGrant(name, PeerSettingsKey(name))).ToArray();
            foreach (var grant in grants)
                if (!string.Equals(GetPeer(grant.DeviceName).AuthenticatedGrantKey, grant.GrantKey, StringComparison.Ordinal))
                    throw new InvalidOperationException("设备的当前配对已变化，请重新启动共享后配置显示器。");
            var configuration = new MultiScreenConfiguration(hostName, grants, topology.Screens.ToArray()).ValidateAndCopy();
            if (settingsStore is not null)
            {
                if (onlyIfAbsent) await settingsStore.CreateScreenConfigurationIfAbsentAsync(configuration, ct);
                else await settingsStore.SetScreenConfigurationAsync(configuration, ct);
            }
            else memoryScreens = configuration;
            if (onlyIfAbsent && !await vault.AreGrantKeysCurrentAsync(
                configuration.Peers.Select(peer => (peer.DeviceName, peer.GrantKey)).ToArray(), ct))
                throw new InvalidOperationException("配对已变化，测试屏幕配置已保留但未启用，请重新连接后检查。");
        }
        finally { gate.Release(); }
    }

    public async Task ClearScreenTopologyAsync(CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (settingsStore is not null) await settingsStore.SetScreenConfigurationAsync(null, ct);
            else memoryScreens = null;
        }
        finally { gate.Release(); }
    }

    public async Task SetPreviewRefreshSecondsAsync(string peer, int seconds, CancellationToken ct)
    {
        PreviewCaptureCadence.ValidateRefreshSeconds(seconds);
        await gate.WaitAsync(ct);
        try
        {
            _ = GetPeer(peer);
            var old = GetPeerSettings(peer);
            await ChangeSettingsAsync(peer, old, old with { PreviewRefreshSeconds = seconds }, _ => { }, ct);
        }
        finally { gate.Release(); }
    }

    public async Task SetClipboardEnabledAsync(string peer, bool enabled, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            var endpoint = GetPeer(peer);
            var old = GetPeerSettings(peer);
            await ChangeSettingsAsync(peer, old, old with { ClipboardEnabled = enabled },
                value => endpoint.SetLocalClipboardEnabled(value.ClipboardEnabled), ct);
        }
        finally { gate.Release(); }
    }

    public async Task<ClipboardPayload?> GetClipboardAsync(string peer, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try { return GetPeer(peer).GetRemoteClipboard(); }
        finally { gate.Release(); }
    }

    public Task<string?> GetPeerAppVersionAsync(string peer, CancellationToken ct)
    {
        try { return Task.FromResult(GetPeer(peer).RemoteAppVersion); }
        catch (Exception) { return Task.FromResult<string?>(null); }
    }

    public async Task<MultiPeerClipboardState> GetClipboardStateAsync(string peer, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            var endpoint = GetPeer(peer);
            return new(GetPeerSettings(peer).ClipboardEnabled, endpoint.RemoteClipboardEnabled, endpoint.IsPeerConnected);
        }
        finally { gate.Release(); }
    }

    public async Task ClearClipboardAsync(string peer, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try { GetPeer(peer).ClearClipboard(); }
        finally { gate.Release(); }
    }

    public async Task SetClipboardAsync(string peer, ClipboardPayload payload, CancellationToken ct)
    {
        if (payload.PngBytes is not null) throw new ArgumentException("Only text and links are supported.", nameof(payload));
        await gate.WaitAsync(ct);
        try { GetPeer(peer).SetLocalClipboard(payload); }
        finally { gate.Release(); }
    }

    private CollaborationServer GetPeer(string peer)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        return data.FirstOrDefault(x => string.Equals(x.Endpoint.Name, peer, StringComparison.OrdinalIgnoreCase)).Server
            ?? throw new ArgumentException("The selected device is not connected to this runtime.", nameof(peer));
    }

    public async Task<IReadOnlyDictionary<string, string>> UpdateDisplayNamesAsync(string localName, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (endpoint, server) in data)
            {
                server.SetLocalDisplayName(localName);
                if (server.RemoteDisplayName is { } remote) result[endpoint.Name] = remote;
            }
            return result;
        }
        finally { gate.Release(); }
    }

    private string PeerSettingsKey(string peer)
    {
        var token = vault.ReadTokenForEndpoint(peer);
        try { return Convert.ToHexString(SHA256.HashData(token)); }
        finally { CryptographicOperations.ZeroMemory(token); }
    }

    private bool ScreenGrantsCurrent(MultiScreenConfiguration configuration)
    {
        if (!string.Equals(configuration.HostName, hostName, StringComparison.Ordinal)) return false;
        return configuration.Peers.All(ScreenGrantCurrent);
    }

    private bool ScreenGrantCurrent(MultiScreenPeerGrant peer)
    {
        try
        {
            if (!string.Equals(peer.GrantKey, PeerSettingsKey(peer.DeviceName), StringComparison.Ordinal)) return false;
            var endpoint = data.FirstOrDefault(item => string.Equals(item.Endpoint.Name, peer.DeviceName, StringComparison.OrdinalIgnoreCase)).Server;
            return endpoint is null || string.Equals(peer.GrantKey, endpoint.AuthenticatedGrantKey, StringComparison.Ordinal);
        }
        catch (UnauthorizedAccessException)
        {
            // An unavailable or uncertain vault must never be interpreted as a
            // revoked device: preserve the saved configuration in that case.
            _ = vault.GetTrustedDevices();
            return false;
        }
    }

#if DISPLAY_LINK_CANDIDATE
    // Keep the still-authorized devices and unrelated screens, but never carry
    // a revoked grant's attachment to a new pairing with the same name.
    private MultiScreenConfiguration? WithoutStaleScreenGrants(MultiScreenConfiguration configuration)
    {
        var grants = configuration.Peers.Where(ScreenGrantCurrent).ToArray();
        var names = grants.Select(peer => peer.DeviceName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var screens = new List<MultiScreenDefinition>();
        foreach (var screen in configuration.Screens)
        {
            var retained = screen.Attachments.Where(item => item.DeviceName == hostName || names.Contains(item.DeviceName)).ToArray();
            if (retained.Length == 0) continue;
            screens.Add(retained.Length == screen.Attachments.Count ? screen : screen with
            {
                Attachments = Array.AsReadOnly(retained),
                AutoSwitchEnabled = false
            });
        }
        return screens.Count == 0 ? null : new MultiScreenConfiguration(configuration.HostName, grants, screens).ValidateAndCopy();
    }
#endif

    private MultiPeerFileSettings GetPeerSettings(string peer)
    {
        var key = PeerSettingsKey(peer);
        return settingsStore?.Get(key) ?? (peerSettings.TryGetValue(key, out var saved) ? saved : new());
    }

    private async Task ChangeSettingsAsync(string peer, MultiPeerFileSettings old, MultiPeerFileSettings next,
        Action<MultiPeerFileSettings> apply, CancellationToken ct)
    {
        MultiPeerSettingsStore.Validate(next);
        var key = PeerSettingsKey(peer);
        if (settingsStore is not null) await settingsStore.SetAsync(key, next, ct);
        try
        {
            apply(next);
            if (settingsStore is null) peerSettings[key] = next;
        }
        catch (Exception error)
        {
            try
            {
                if (settingsStore is not null) await settingsStore.SetAsync(key, old, CancellationToken.None);
                apply(old);
            }
            catch (Exception recovery) { throw new AggregateException("Device settings could not be applied or restored.", error, recovery); }
            throw;
        }
    }

    private async Task StopInsideAsync()
    {
#if DISPLAY_LINK_CANDIDATE && NIAN_EDGE_RESEARCH && NIAN_EDGE_SYNTHETIC_FIXTURE
        FenceSyntheticEdgeUnderGate();
#endif
#if DISPLAY_LINK_CANDIDATE
        // Close admission before inspecting unresolved work; an already
        // admitted operation stays owned until its own terminal result.
        activeAnchorAdmission?.Close();
        activeAnchor?.BeginClose();
        if (activeAnchor is { HasUnresolvedOperation: true } || activeHostAnchorDisplay is IDisplayOperationLifetime { HasUnresolvedOperation: true })
        {
            // No teardown has begun yet. Remember only this precise host-anchor
            // refusal, never an earlier unrelated cleanup or network failure.
            if (activeHostAnchorDisplay is not null && activeLifetime is not null &&
                (NetworkLossStatus == HostNetworkLossStatus.None || ReferenceEquals(anchorOnlyStopBlockedLifetime, activeLifetime)))
                anchorOnlyStopBlockedLifetime = activeLifetime;
            throw new InvalidOperationException("显示器操作尚未确认，请等待完成后再退出。");
        }
        // Any failure from here belongs to general teardown, not the earlier
        // anchor-only refusal. StopAsync captured the retry eligibility and
        // restores it only if the entire teardown succeeds.
        anchorOnlyStopBlockedLifetime = null;
#endif
        // Fence old local screen confirmations before any potentially slow
        // cleanup; this does not declare a running native driver stopped.
        activeDisplayGraph?.BeginClose();
        // Make every setup invitation unusable before awaiting cleanup of any
        // single peer. Other channels remain alive until the normal safe stop.
        foreach (var item in data) item.Server.BeginDisplayOfferClose();
        // Never dismantle the return channel while preview ownership is unresolved.
        if (previewManager is not null) { await previewManager.DisposeAsync(); previewManager = null; }
        if (keyboard is IMultiPeerKeyboardFocusEvents focusEvents) focusEvents.FocusChanged -= OnKeyboardFocus;
        if (previewWatchLifetime is not null)
        {
            await previewWatchLifetime.CancelAsync();
            try { await previewWatch; } catch (OperationCanceledException) { }
            previewWatchLifetime.Dispose(); previewWatchLifetime = null; previewWatch = Task.CompletedTask;
        }
        Volatile.Write(ref publishedDevices, []);
        var errors = new List<Exception>();
        if (activeLifetime is not null)
        {
            try { await activeLifetime.CancelAsync(); }
            catch (Exception error) { errors.Add(error); }
            try { await Task.WhenAll(operations.Values.Select(x => x.Task)); }
            catch (Exception error) { errors.Add(error); }
            finally { activeLifetime.Dispose(); activeLifetime = null; }
        }
        if (networkWatchLifetime is not null)
        {
            await networkWatchLifetime.CancelAsync();
            try { await networkWatch; } catch (OperationCanceledException) { }
            networkWatchLifetime.Dispose(); networkWatchLifetime = null;
            networkWatch = Task.CompletedTask;
        }
        for (var i = data.Count - 1; i >= 0; i--)
        {
            try { await data[i].Server.DisposeAsync(); data.RemoveAt(i); }
            catch (Exception error) { errors.Add(error); }
        }
        if (control is not null)
        {
            try { await control.DisposeAsync(); control = null; }
            catch (Exception error) { errors.Add(error); }
        }
        if (keyboard is not null)
        {
            try
            {
                var state = await keyboard.GetStateAsync(CancellationToken.None);
                if (state.ProcessState == DeskLinkProcessState.Running && state.NativeControlAvailable &&
                    state.ActiveComputer is { } active && active != hostName)
                {
                    var result = await keyboard.SwitchIfCurrentAsync(hostName, active, state.Revision, CancellationToken.None);
                    if (!result.InputTransferred) errors.Add(new InvalidOperationException("Keyboard return was not confirmed."));
                }
            }
            catch (Exception error) { errors.Add(error); }
            try { await keyboard.StopAsync(CancellationToken.None); await keyboard.DisposeAsync(); keyboard = null; }
            catch (Exception error) { errors.Add(error); }
        }
        if (errors.Count != 0) throw new AggregateException("Multi-device runtime did not stop cleanly.", errors);
        activeDisplayGraph = null;
#if DISPLAY_LINK_CANDIDATE
        activeAnchor = null;
        activeAnchorAdmission = null;
        activeHostAnchorDisplay = null;
        activeAnchorError = null;
        anchorOnlyStopBlockedLifetime = null;
#endif
    }

    private async void OnKeyboardFocus(object? sender, FocusChangedEvent change)
    {
        var coordinator = previewManager; var lifetime = activeLifetime;
        if (coordinator is null || lifetime is null || !ReferenceEquals(sender, keyboard)) return;
        Interlocked.Increment(ref focusGeneration);
        try { await coordinator.OnFocusChangedAsync(change, lifetime.Token); }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
#if DISPLAY_LINK_CANDIDATE
        catch (System.Net.Sockets.SocketException)
        { Volatile.Write(ref lastError, "键鼠状态暂不可用，显示器切换未确认。"); }
#endif
        catch (Exception error) when (error is IOException or InvalidOperationException or TimeoutException)
        { Volatile.Write(ref lastError, "Focus update could not be confirmed."); }
    }

    private async Task WatchPreviewAsync(CancellationToken ct)
    {
        try
        {
            while (true)
            {
                await Task.Delay(TimeSpan.FromSeconds(1), ct);
                var current = previewManager;
                if (current is null) return;
                try { await current.ReadAsync(ct); }
                catch (ObjectDisposedException) { return; }
                catch (Exception error) when (error is IOException or InvalidOperationException or TimeoutException)
                { Volatile.Write(ref lastError, "Preview return requires attention: " + error.Message); }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    // Capture the exact session so a delayed network callback cannot stop a
    // newer session after an explicit stop or subsequent restart.
    internal Func<Task> CaptureNetworkLoss()
    {
        var expected = Volatile.Read(ref activeLifetime);
        return expected is null ? () => Task.CompletedTask : () => StopForNetworkLossAsync(expected);
    }

    private async Task StopForNetworkLossAsync(CancellationTokenSource expected)
    {
        await gate.WaitAsync();
        try
        {
            if (disposed || !ReferenceEquals(activeLifetime, expected) ||
                ReferenceEquals(manualStopLifetime, expected) ||
                NetworkLossStatus != HostNetworkLossStatus.None) return;
            Volatile.Write(ref networkLossStatus, (int)HostNetworkLossStatus.Stopping);
            Volatile.Write(ref lastError, "The approved LAN interface disconnected; sharing is stopping.");
            try
            {
                await StopInsideAsync();
                Volatile.Write(ref networkLossStatus, (int)HostNetworkLossStatus.AwaitingNetworkApproval);
                Volatile.Write(ref lastError, "The approved LAN interface disconnected; sharing stopped and the network must be approved again.");
            }
            catch (Exception error)
            {
                Volatile.Write(ref networkLossStatus, (int)HostNetworkLossStatus.CleanupUnconfirmed);
                Volatile.Write(ref lastError, "LAN disconnected and cleanup failed: " + error.Message);
            }
        }
        finally { gate.Release(); }
    }

    private async Task WatchNetworkAsync(CancellationToken ct, Func<Task> onNetworkLoss)
    {
        try
        {
            while (true)
            {
                await Task.Delay(TimeSpan.FromSeconds(2), ct);
                if (lanBinding!.IsStillAvailable()) continue;
                // The watcher must return before its cleanup is awaited by StopInsideAsync.
                _ = Task.Run(onNetworkLoss);
                return;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    private static void RejectLinks(string path)
    {
        for (var current = Path.GetFullPath(path); current is not null; current = Path.GetDirectoryName(current))
        {
            try { if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) throw new IOException("Runtime path cannot contain links."); }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
    }
    public async ValueTask DisposeAsync()
    {
        await gate.WaitAsync();
        try
        {
            if (!disposed)
            {
                manualStopLifetime = activeLifetime;
                try { await StopInsideAsync(); disposed = true; }
                catch { Volatile.Write(ref networkLossStatus, (int)HostNetworkLossStatus.CleanupUnconfirmed); throw; }
            }
        }
        finally { gate.Release(); }
    }
}
