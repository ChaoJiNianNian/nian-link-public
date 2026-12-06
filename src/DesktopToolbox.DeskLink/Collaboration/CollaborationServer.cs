using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using DesktopToolbox.DeskLink.Collaboration.LivePreview;
using DesktopToolbox.DeskLink.Coordination;
namespace DesktopToolbox.DeskLink.Collaboration;

/// <summary>Separate authenticated data endpoint. Only explicitly selected shares and queued files are readable.</summary>
public sealed partial class CollaborationServer : IAsyncDisposable
{
    private readonly CollaborationServerOptions options;
    private readonly SharedCatalog shares;
    private readonly CollaborationPreviewExchange previews;
    private readonly TimeProvider clock;
    private readonly object peerGate = new();
    private string? localDisplayName;
    private string? remoteDisplayName;
    public string? RemoteDisplayName { get { lock (peerGate) return remoteDisplayName; } }
    public void SetLocalDisplayName(string value)
    {
        if (!DisplayNameWire.Valid(value)) throw new ArgumentException("Invalid display name.", nameof(value));
        lock (peerGate) localDisplayName = value;
    }
    private readonly CollaborationClipboardExchange clipboard = new();
    private readonly ConcurrentDictionary<string, PreparedTransfer> outgoing = new();
    private readonly ConcurrentDictionary<string, TransferProgress> transfers = new();
    private string? remoteAppVersion;
    private readonly ConcurrentDictionary<string, TransferReceiver> incoming = new();
    private readonly ConcurrentDictionary<int, Task> clients = new();
    private readonly SemaphoreSlim clientLimit = new(8, 8);
    private readonly SemaphoreSlim displayCandidateLifecycle = new(1, 1);
#if DISPLAY_LINK_CANDIDATE
    private readonly object displayPromotionGate = new();
    private GrantBoundDisplayCandidate? promotedDisplayCandidate;
    private int promotedDisplayCommitted;
    private Action? closePromotedDisplay;
    private sealed record DisplayObservationBinding(CandidateDisplaySession Graph, GrantBoundDisplayCandidate Endpoint, string Peer, Func<Task>? AfterConfirmation);
    private DisplayObservationBinding? displayObservationBinding;
#endif
    private readonly CollaborationBandwidth bandwidth;
    private TransferReceiver? receiver;
    private CancellationTokenSource? running;
    private TcpListener? listener;
    private X509Certificate2? certificate;
    private Task accepting = Task.CompletedTask;
    private int clientId;
    private long lastSeenTicks;
    private DateTimeOffset? passivePeerSeen;
    private byte[]? passivePeerToken;
    private readonly MultiPeerDisplayQueue? experimentalDisplayQueue;
#if !NIAN_PRODUCT_BUILD
    internal Func<string, Task>? DisplayCandidateBeforeDispatchForTest { get; set; }
#endif
#if !NIAN_PRODUCT_BUILD
    internal Func<Task>? DisplayCandidateAfterDeliveryForTest { get; set; }
#endif
#if !NIAN_PRODUCT_BUILD
    internal Func<Task>? DisplayCandidateAfterCompletionForTest { get; set; }
#endif
#if !NIAN_PRODUCT_BUILD
    internal Func<Task>? DisplayCandidateAfterOfferForTest { get; set; }
#endif
#if DISPLAY_LINK_CANDIDATE
    internal void BindDisplayObservations(CandidateDisplaySession graph, GrantBoundDisplayCandidate endpoint, string peer, Func<Task>? afterConfirmation = null)
    {
        if (!graph.PeerEndpoints.TryGetValue(peer, out var bound) || !ReferenceEquals(bound, endpoint) || !ReferenceEquals(ActiveDisplayCandidate, endpoint))
            throw new UnauthorizedAccessException("显示器会话与配对连接不匹配。");
        Volatile.Write(ref displayObservationBinding, new(graph, endpoint, peer, afterConfirmation));
    }
    internal void ClearDisplayObservations(CandidateDisplaySession graph)
    {
        var current = Volatile.Read(ref displayObservationBinding);
        if (current is not null && ReferenceEquals(current.Graph, graph)) Interlocked.CompareExchange(ref displayObservationBinding, null, current);
    }
#if !NIAN_PRODUCT_BUILD
    internal Func<Task>? DisplayCandidateAfterHandoffForTest { get; set; }
#endif
#if !NIAN_PRODUCT_BUILD
    internal Func<Task>? DisplayCandidateAfterGuardRegistrationForTest { get; set; }
#endif
#if !NIAN_PRODUCT_BUILD
    internal Func<bool>? DisplayObservationInterfaceForTest { get; set; }
#endif
    internal static bool AllowsDisplayObservationTransport(bool loopback, bool hasBinding) => loopback && !hasBinding;
#endif
    private long displayCandidateGeneration;
    private int displayCandidateClosed;
    private bool experimentalDisplayInvalidated;
    internal string? AuthenticatedGrantKey => options.AuthenticatedGrantKey;
    private Guid? experimentalPeerEpoch;
    private DateTimeOffset? experimentalPeerSeen;
    internal MultiPeerDisplayQueue? ExperimentalDisplayQueue { get { lock (peerGate) return experimentalDisplayInvalidated ? null : experimentalDisplayQueue; } }
    internal Guid? ExperimentalPeerDisplayEpoch
    {
        get
        {
            lock (peerGate)
            {
                var now = clock.GetUtcNow();
                return !experimentalDisplayInvalidated && experimentalDisplayQueue is not null && experimentalPeerSeen is { } seen && now >= seen && now - seen < TimeSpan.FromSeconds(4)
                    ? experimentalPeerEpoch : null;
            }
        }
    }
    private bool HasDisplayCandidate => options.DisplayCandidate is not null || options.DisplayOfferCandidate is not null;
#if DISPLAY_LINK_CANDIDATE
    private GrantBoundDisplayCandidate? ActiveDisplayCandidate => Volatile.Read(ref promotedDisplayCandidate) ?? options.DisplayCandidate;
    private DisplayOfferCandidate? ActiveDisplayOffer => Volatile.Read(ref promotedDisplayCandidate) is null ? options.DisplayOfferCandidate : null;
    private VerifiedLanBinding? ActiveDisplayBinding => options.DisplayCandidateBinding ??
        (Volatile.Read(ref promotedDisplayCandidate) is not null ? options.DisplayOfferBinding : null);
#else
    private GrantBoundDisplayCandidate? ActiveDisplayCandidate => options.DisplayCandidate;
    private DisplayOfferCandidate? ActiveDisplayOffer => options.DisplayOfferCandidate;
    private VerifiedLanBinding? ActiveDisplayBinding => options.DisplayCandidateBinding;
#endif
    public event EventHandler<Exception>? PeerError;
    public int Port => (listener?.LocalEndpoint as IPEndPoint)?.Port ?? options.Port;
    public DateTimeOffset? LastPeerSeenUtc => Interlocked.Read(ref lastSeenTicks) is var value && value != 0 ? new DateTimeOffset(value, TimeSpan.Zero) : null;
    public bool IsPeerConnected => LastPeerSeenUtc is { } seen && clock.GetUtcNow() - seen < TimeSpan.FromSeconds(8);
    public bool LocalCaptureRequested => previews.LocalCaptureRequested;
    public int LocalCaptureMaxWidth => previews.LocalCaptureMaxWidth;
    public int LocalCaptureMaxHeight => previews.LocalCaptureMaxHeight;
    public int LocalCaptureRefreshSeconds => previews.LocalCaptureRefreshSeconds;
    public bool RemoteClipboardEnabled => clipboard.RemoteEnabled && IsPeerConnected;
    public string? RemoteAppVersion { get { lock (peerGate) return remoteAppVersion; } }
    public CollaborationServer(CollaborationServerOptions options, TimeProvider? clock = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!Path.IsPathFullyQualified(options.ProfileDirectory) || options.Port is < 0 or > 65535 || options.BytesPerSecond is < 65536 or > 64 * 1024 * 1024) throw new ArgumentException("Invalid collaboration endpoint options.");
        if ((options.ReverseShareTestVault is null) != (options.ReverseShareTestPeer is null) ||
            options.ReverseShareTestVault is not null && (!IPAddress.IsLoopback(options.BindAddress) || options.TokenProvider is null))
            throw new ArgumentException("Reverse-share experiment requires an isolated paired loopback endpoint.");
        if (options.DisplayCandidate is not null && (options.TokenProvider is null || options.EnableExperimentalDisplay ||
            options.ReverseShareTestVault is not null ||
            !(IPAddress.IsLoopback(options.BindAddress) && options.DisplayCandidateBinding is null ||
              options.DisplayCandidateBinding is { } approved && approved.Address.Equals(options.BindAddress) && approved.IsStillAvailableForDisplay())))
            throw new ArgumentException("Display candidate requires a separate authenticated loopback or approved private LAN endpoint.");
        if (options.DisplayCandidate is null && options.DisplayCandidateBinding is not null)
            throw new ArgumentException("Display binding requires a display candidate.");
        if (options.DisplayOfferCandidate is not null && (options.TokenProvider is null || options.DisplayCandidate is not null ||
            options.EnableExperimentalDisplay || options.ReverseShareTestVault is not null ||
            !(IPAddress.IsLoopback(options.BindAddress) && options.DisplayOfferBinding is null ||
              options.DisplayOfferBinding is { } approvedOffer && approvedOffer.Address.Equals(options.BindAddress) && approvedOffer.IsStillAvailableForDisplay())))
            throw new ArgumentException("Display offer candidate requires a separate authenticated loopback or approved private LAN endpoint.");
        if (options.DisplayOfferCandidate is null && options.DisplayOfferBinding is not null)
            throw new ArgumentException("Display offer binding requires an offer candidate.");
        this.clock = clock ?? TimeProvider.System; previews = new(this.clock);
        livePreview = new(this, HasDisplayCandidateOption(options) ? CloseDisplayCandidateSessionAsync : null);
        this.options = options; shares = new(options.SharedDirectories); bandwidth = new(options.BytesPerSecond); UpdateReceiveDirectory(options.ReceiveDirectory);
        experimentalDisplayQueue = options.EnableExperimentalDisplay ? new MultiPeerDisplayQueue(() => this.clock.GetUtcNow()) : null;
        options.DisplayCandidate?.AttachTransport(this);
        options.DisplayOfferCandidate?.AttachTransport(this, options.DisplayOfferBinding is { } offerBinding ? offerBinding.IsStillAvailableForDisplay : null);
    }

    private static bool HasDisplayCandidateOption(CollaborationServerOptions value) => value.DisplayCandidate is not null || value.DisplayOfferCandidate is not null;

    // Runtime shutdown first revokes all offer admissions, before waiting on
    // any one peer. This is a synchronous latch only: it does not tear down
    // preview, file or keyboard return channels.
    internal void BeginDisplayOfferClose() => options.DisplayOfferCandidate?.BeginClose();
#if DISPLAY_LINK_CANDIDATE
    internal bool OwnsDisplayOffer(DisplayOfferCandidate candidate) => ReferenceEquals(ActiveDisplayOffer, candidate);
#endif

    private Task<bool> CloseDisplayCandidateSessionAsync(CancellationToken ct)
    {
        Interlocked.Exchange(ref displayCandidateClosed, 1);
#if DISPLAY_LINK_CANDIDATE
        lock (displayPromotionGate)
        {
            closePromotedDisplay?.Invoke();
            if (ActiveDisplayCandidate is { } candidate) return candidate.CloseTransportAsync(candidate.SessionId, ct);
            if (ActiveDisplayOffer is { } offer) { offer.BeginClose(); return offer.CloseTransportAsync(ct); }
        }
#else
        if (ActiveDisplayCandidate is { } candidate) return candidate.CloseTransportAsync(candidate.SessionId, ct);
        if (ActiveDisplayOffer is { } offer) { offer.BeginClose(); return offer.CloseTransportAsync(ct); }
#endif
        return Task.FromResult(true);
    }

    private void RequireCandidateInterface()
    {
        if (ActiveDisplayBinding is { } binding && !binding.IsStillAvailableForDisplay())
            throw new UnauthorizedAccessException("已确认的局域网已不可用。");
    }
#if DISPLAY_LINK_CANDIDATE
    // Offer requests are first fenced and drained by the caller.  Auth reset
    // marks the endpoint closed before taking the same lock, so no reset can
    // close an old slot and then allow a new slot to appear afterwards.
    internal void PromoteDisplayCandidate(DisplayOfferCandidate prior, GrantBoundDisplayCandidate next, Action closeGraph)
    {
        ArgumentNullException.ThrowIfNull(prior); ArgumentNullException.ThrowIfNull(next);
        ArgumentNullException.ThrowIfNull(closeGraph);
        lock (displayPromotionGate)
        {
            if (Volatile.Read(ref displayCandidateClosed) != 0 || !ReferenceEquals(ActiveDisplayOffer, prior) || !prior.IsClosing)
                throw new InvalidOperationException("显示器设置通道已变化。");
            next.AttachTransport(this);
            closePromotedDisplay = closeGraph;
            Volatile.Write(ref promotedDisplayCandidate, next);
        }
    }

    internal void CommitPromotedDisplay(GrantBoundDisplayCandidate candidate, Action publish, Action rollback)
    {
        ArgumentNullException.ThrowIfNull(candidate); ArgumentNullException.ThrowIfNull(publish); ArgumentNullException.ThrowIfNull(rollback);
        lock (displayPromotionGate)
        {
            if (Volatile.Read(ref displayCandidateClosed) != 0 || !ReferenceEquals(promotedDisplayCandidate, candidate))
                throw new InvalidOperationException("显示器连接已关闭，请重新启动共享并设置。");
            publish();
            // Reset marks the endpoint closed before acquiring this gate. If it
            // raced with publication, undo publication before reporting success.
            if (Volatile.Read(ref displayCandidateClosed) != 0)
            {
                rollback();
                throw new InvalidOperationException("显示器连接已关闭，请重新启动共享并设置。");
            }
            Volatile.Write(ref promotedDisplayCommitted, 1);
        }
    }
#endif

    private void BindDisplayCandidateGeneration(long generation)
    {
        var prior = Interlocked.CompareExchange(ref displayCandidateGeneration, generation, 0);
        if (generation <= 0 || prior != 0 && prior != generation)
            throw new UnauthorizedAccessException("显示器传输会话已变化。");
    }
    public async Task StartAsync(CancellationToken ct = default)
    {
        if (HasDisplayCandidate) await displayCandidateLifecycle.WaitAsync(ct);
        try
        {
        if (running is not null) return;
        if (HasDisplayCandidate && Volatile.Read(ref displayCandidateClosed) != 0)
            throw new InvalidOperationException("显示器候选会话已结束，不能重用。");
        RequireCandidateInterface();
        var certificatePath = options.CertificateFile ?? Path.Combine(options.ProfileDirectory, "control.pem");
        if (!File.Exists(certificatePath) || options.TokenProvider is null && !File.Exists(Path.Combine(options.ProfileDirectory, "pair-token"))) throw new InvalidOperationException("Pair the computers before enabling file collaboration.");
        certificate = PrivateFiles.LoadTlsCertificate(certificatePath);
        await ReadTokenAsync(ct);
        var queueDirectory = Path.Combine(options.ProfileDirectory, "collaboration-outgoing");
        if (Directory.Exists(queueDirectory))
        {
            foreach (var file in Directory.EnumerateFiles(queueDirectory, "*.json").Take(128))
            {
                try { var item = JsonSerializer.Deserialize<PreparedTransfer>(await File.ReadAllTextAsync(file, ct), JsonLineProtocol.Json); if (item is not null) { TransferReceiver.ValidateManifest(item.Manifest); ValidateSharedOffer(item); outgoing[item.Manifest.Id] = item; transfers[item.Manifest.Id] = Progress(item.Manifest, 0, "queued"); } }
                catch (Exception e) when (e is IOException or JsonException or ArgumentException or UnauthorizedAccessException) { PeerError?.Invoke(this, e); }
            }
        }
        listener = new(options.BindAddress, options.Port); listener.Start(8); running = new(); StartReverseShareTest(); accepting = AcceptAsync(running.Token);
        }
        finally { if (HasDisplayCandidate) displayCandidateLifecycle.Release(); }
    }
    public void UpdateReceiveDirectory(string? path)
    {
        var next = string.IsNullOrWhiteSpace(path) ? null : new TransferReceiver(path); Interlocked.Exchange(ref receiver, next);
        foreach (var id in incoming.Keys)
        {
            if (transfers.TryGetValue(id, out var progress) && progress.State == "complete") continue;
            if (next is null) incoming.TryRemove(id, out _); else incoming[id] = next;
        }
    }
    public void UpdateSharedDirectories(IReadOnlyList<SharedDirectory> directories)
    {
        shares.Update(directories);
        foreach (var item in outgoing.Values.Where(x => x.SharedRootId is not null))
        {
            try { ValidateSharedOffer(item); } catch (Exception e) when (e is UnauthorizedAccessException or ArgumentException) { CancelTransfer(item.Manifest.Id); }
        }
    }
    public SharedListing ListLocalShared(string? rootId = null, string relativePath = "") => shares.List(rootId, relativePath);
    public Task<SharedPreview> GetLocalSharedPreviewAsync(string rootId, string relativePath, CancellationToken ct = default) => shares.PreviewAsync(rootId, relativePath, ct);
    public string ResolveLocalSharedPath(string rootId, string relativePath) => shares.Resolve(rootId, relativePath);
    public async Task<TransferReceipt> CopyLocalSharedAsync(string rootId, string relativePath, string receiveDirectory, CancellationToken ct = default)
    {
        var source = shares.Resolve(rootId, relativePath);
        var targetPath = CollaborationPaths.Resolve(receiveDirectory);
        if (Directory.Exists(source) && (targetPath.Equals(source, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal) ||
            targetPath.StartsWith(source.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)))
            throw new ArgumentException("Choose a receive directory outside the source folder.");
        var item = await PreparedTransfer.CreateAsync([source], ct);
        var target = new TransferReceiver(receiveDirectory); var resume = await target.BeginAsync(item.Manifest, ct);
        foreach (var cursor in resume.Files)
        {
            var entry = item.Manifest.Entries.Single(x => x.RelativePath == cursor.RelativePath); var offset = cursor.Offset;
            while (offset < entry.Length)
            {
                var chunk = await item.ReadChunkAsync(cursor.RelativePath, offset, ct); await target.WriteChunkAsync(item.Manifest.Id, cursor.RelativePath, offset, chunk.Bytes, chunk.Sha256, ct); offset += chunk.Bytes.Length;
            }
        }
        return await target.CompleteAsync(item.Manifest.Id, ct);
    }
    public Guid? LocalCaptureRequestId => previews.LocalCaptureRequestId;
    public Guid? RemoteCaptureRequestId => previews.RemoteCaptureRequestId;
    public bool RemotePassivePreviewGenerationSupported { get { lock (peerGate) return passivePeerSeen is { } seen && clock.GetUtcNow() - seen < TimeSpan.FromSeconds(4); } }
    public PreviewSourceStatus? RemotePreviewSourceStatus => previews.RemotePreviewSourceStatus;
    public void SetLocalPreviewSource(PreviewSourceStatus status) => previews.SetLocalSource(status);
    public void SetPreviewRequested(bool enabled, int maxWidth = 960, int maxHeight = 540, int previewRefreshSeconds = PreviewCaptureCadence.DefaultRefreshSeconds, Guid? requestId = null) => previews.SetRequested(enabled, maxWidth, maxHeight, previewRefreshSeconds, requestId);
    public void SetLocalPreview(PreviewFrame frame) => previews.SetLocal(frame);
    public PreviewFrame GetRemotePreview()
    {
        lock (peerGate)
        {
            if (IsPeerConnected) return previews.GetRemote();
            previews.ClearFrames(); return PreviewFrame.Off("offline");
        }
    }
    public void SetLocalClipboardEnabled(bool enabled) => clipboard.SetLocalEnabled(enabled);
    public void SetLocalClipboard(ClipboardPayload value) => clipboard.SetLocal(value);
    public void ClearClipboard() => clipboard.ClearSharedCurrent();
    public ClipboardPayload? GetRemoteClipboard() => IsPeerConnected ? clipboard.GetRemote() : null;
    public IReadOnlyList<TransferProgress> GetTransfers() => transfers.Values.OrderBy(x => x.State == "complete").Take(100).ToArray();
    public async Task<TransferManifest> QueueFilesAsync(IEnumerable<string> paths, CancellationToken ct = default)
    {
        if (outgoing.Count >= 128) throw new InvalidOperationException("Transfer queue is full.");
        var item = await PreparedTransfer.CreateAsync(paths, ct);
        return await QueuePreparedAsync(item, ct);
    }
    private async Task<TransferManifest> QueuePreparedAsync(PreparedTransfer item, CancellationToken ct)
    {
        if (outgoing.Count >= 128) throw new InvalidOperationException("Transfer queue is full.");
        await PrivateFiles.WriteAsync(QueuePath(item.Manifest.Id), JsonSerializer.Serialize(item, JsonLineProtocol.Json), ct);
        outgoing[item.Manifest.Id] = item; transfers[item.Manifest.Id] = Progress(item.Manifest, 0, "queued"); return item.Manifest;
    }
    private void ValidateSharedOffer(PreparedTransfer item)
    {
        if (item.SharedRootId is null) return;
        var current = shares.Resolve(item.SharedRootId, item.SharedRelativePath ?? "");
        if (!current.Equals(item.SharedSourcePath, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)) throw new UnauthorizedAccessException("The shared directory was changed.");
    }
    public void CancelTransfer(string id)
    {
        if (outgoing.TryRemove(id, out var item)) { transfers[id] = Progress(item.Manifest, 0, "cancelled"); if (File.Exists(QueuePath(id))) File.Delete(QueuePath(id)); }
    }
    private string QueuePath(string id) => Path.Combine(options.ProfileDirectory, "collaboration-outgoing", id + ".json");
    private static TransferProgress Progress(TransferManifest manifest, long bytes, string state) => new(manifest.Id, manifest.Entries[0].RelativePath.Split('/')[0], bytes, manifest.TotalBytes, state);
    private async Task AcceptAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var client = await listener!.AcceptTcpClientAsync(ct);
                if (!await clientLimit.WaitAsync(0, ct)) { client.Dispose(); continue; }
                var id = Interlocked.Increment(ref clientId); var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); clients[id] = done.Task;
                _ = HandleTrackedAsync(id, client, done, ct);
            }
        }
        catch (Exception e) when (ct.IsCancellationRequested && e is OperationCanceledException or SocketException or ObjectDisposedException) { }
    }
    private async Task HandleTrackedAsync(int id, TcpClient client, TaskCompletionSource done, CancellationToken ct)
    {
        try { await HandleAsync(client, ct); }
        finally { clients.TryRemove(id, out _); clientLimit.Release(); done.TrySetResult(); }
    }
    private async Task HandleAsync(TcpClient client, CancellationToken serverToken)
    {
        using (client)
        using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(serverToken))
        {
            deadline.CancelAfter(TimeSpan.FromSeconds(10));
            await using var secure = new SslStream(client.GetStream(), false);
            try
            {
                await secure.AuthenticateAsServerAsync(new() { ServerCertificate = certificate, EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13, EncryptionPolicy = EncryptionPolicy.RequireEncryption }, deadline.Token);
                var request = await CollaborationProtocol.ReadAsync<CollaborationRequest>(secure, deadline.Token);
                if (request.Version != 1 || request.Id is null || request.Id.Length != 32 || !request.Id.All(Uri.IsHexDigit)) throw new InvalidDataException("Invalid data request identifier.");
                byte[] expected;
                try { expected = await ReadTokenAsync(deadline.Token); }
                catch (UnauthorizedAccessException)
                {
                    await CollaborationProtocol.WriteAsync(secure, new CollaborationResponse(1, request.Id, false, CollaborationProtocol.Element(false), "unauthorized", "Pairing was revoked."), deadline.Token);
                    return;
                }
                byte[] supplied;
                try { supplied = Convert.FromBase64String(request.Token); } catch (FormatException) { supplied = []; }
                if (supplied.Length != 32 || !CryptographicOperations.FixedTimeEquals(expected, supplied))
                {
                    await CollaborationProtocol.WriteAsync(secure, new CollaborationResponse(1, request.Id, false, CollaborationProtocol.Element(false), "unauthorized", "Pairing was revoked. Import the new pairing file."), deadline.Token); return;
                }
                long authGeneration;
                try { authGeneration = await LivePreview.ObserveAuthenticatedTokenAsync(expected, deadline.Token); }
                catch (UnauthorizedAccessException)
                {
                    await CollaborationProtocol.WriteAsync(secure, new CollaborationResponse(1, request.Id, false, CollaborationProtocol.Element(false), "unauthorized", "Pairing was revoked. Import the new pairing file."), deadline.Token);
                    return;
                }
                deadline.CancelAfter(TimeSpan.FromMinutes(5));
                if (!LivePreview.TryCommitAuthenticated(authGeneration, () =>
                {
                    lock (peerGate)
                    {
                        if (passivePeerToken is not null && !CryptographicOperations.FixedTimeEquals(passivePeerToken, expected))
                        {
                            passivePeerSeen = null;
                            experimentalDisplayInvalidated = true;
                            experimentalPeerEpoch = null; experimentalPeerSeen = null;
                            clipboard.ClearCurrent();
                            previews.InvalidatePeer();
                        }
                        passivePeerToken = expected.ToArray();
                        // A new TLS request is normal. Clear only when the previous peer session actually expired.
                        if (!IsPeerConnected) { clipboard.ClearCurrent(); previews.ClearFrames(); }
                        Interlocked.Exchange(ref lastSeenTicks, clock.GetUtcNow().UtcTicks);
                    }
                }))
                {
                    await CollaborationProtocol.WriteAsync(secure, new CollaborationResponse(1, request.Id, false, CollaborationProtocol.Element(false), "unauthorized", "Pairing was revoked. Import the new pairing file."), deadline.Token);
                    return;
                }
                if (request.Action is "preview-live-subscribe" or "preview-live-upload")
                {
                    deadline.CancelAfter(Timeout.InfiniteTimeSpan);
                    await LivePreview.HandleAsync(request, secure, expected, authGeneration, deadline.Token);
                    return;
                }
                CollaborationResponse response;
                try
                {
                    if (IsPreviewAction(request.Action))
                    {
                        JsonElement result = default;
                        var reverseStatusRequested = request.Action == "status" && request.Data.ValueKind == JsonValueKind.Object &&
                            request.Data.TryGetProperty("supportsReverseShareTest", out var reverse) && reverse.ValueKind == JsonValueKind.True;
#if DISPLAY_LINK_CANDIDATE
                        if (request.Action is "display-observation-get" or "display-observation-confirm")
                        {
                            var observationBinding = Volatile.Read(ref displayObservationBinding) ?? throw new NotSupportedException("画面确认未启用。");
                            // The strict LAN interface check involves OS I/O and cannot
                            // be made atomic inside the vault's in-memory transaction.
                            // Until that boundary is resolved, expose this path only
                            // to isolated loopback tests, never on an approved LAN.
                            if (!AllowsDisplayObservationTransport(IPAddress.IsLoopback(options.BindAddress), ActiveDisplayBinding is not null))
                                throw new NotSupportedException("被控端画面确认仍在测试，请手动处理屏幕。");
                            RequireCandidateInterface();
#if !NIAN_PRODUCT_BUILD
                            if (DisplayObservationInterfaceForTest is { } testInterface && (!IPAddress.IsLoopback(options.BindAddress) || !testInterface()))
                                throw new UnauthorizedAccessException("显示器网络已不可用。");
#endif
#if !NIAN_PRODUCT_BUILD
                            if (DisplayCandidateBeforeDispatchForTest is { } beforeObservation)
                                await beforeObservation(request.Action).WaitAsync(deadline.Token);
#endif
                            bool Commit(Action action) => LivePreview.TryCommitAuthenticated(authGeneration, () =>
                            {
                                if (Volatile.Read(ref displayCandidateClosed) != 0 || !ReferenceEquals(Volatile.Read(ref displayObservationBinding), observationBinding) ||
                                    !ReferenceEquals(ActiveDisplayCandidate, observationBinding.Endpoint) ||
                                    (!ReferenceEquals(observationBinding.Endpoint, options.DisplayCandidate) && Volatile.Read(ref promotedDisplayCommitted) == 0)
#if !NIAN_PRODUCT_BUILD
                                    || DisplayObservationInterfaceForTest is { } currentTest && !currentTest()
#endif
                                    )
                                    throw new UnauthorizedAccessException("显示器连接已关闭。");
                                action();
                            });
                            if (!Commit(() => { })) throw new UnauthorizedAccessException("配对已变化。");
                            if (request.Action == "display-observation-get")
                                result = CollaborationProtocol.Element(await observationBinding.Graph.GetPeerObservationsAsync(observationBinding.Peer, observationBinding.Endpoint, Commit, deadline.Token));
                            else
                            {
                                var confirmation = CollaborationProtocol.Parse<DisplayObservationConfirmation>(request.Data);
                                result = CollaborationProtocol.Element(await observationBinding.Graph.ConfirmPeerObservationAsync(observationBinding.Peer,
                                    observationBinding.Endpoint, confirmation.Observation, confirmation.VisibleDevice, Commit, deadline.Token));
                                // All graph, vault and authentication transactions have
                                // completed before any keyboard/display reconciliation.
                                if (observationBinding.AfterConfirmation is { } reconcile)
                                    await reconcile().ConfigureAwait(false);
                            }
                        }
                        else
                        if (request.Action == "display-execution-ready")
                        {
                            if (!LivePreview.TryCommitAuthenticated(authGeneration, () => { })) throw new UnauthorizedAccessException("Pairing was revoked.");
                            BindDisplayCandidateGeneration(authGeneration);
                            RequireCandidateInterface();
                            var registration = CollaborationProtocol.Parse<DisplayGuardRegistration>(request.Data);
                            if (ActiveDisplayCandidate is { } executionCandidate)
                            {
                                await executionCandidate.VerifyExecutionRegistrationAsync(registration, expected, deadline.Token,
                                    ActiveDisplayBinding is { } readyBinding ? readyBinding.IsStillAvailableForDisplay : null);
                                if (Volatile.Read(ref displayCandidateClosed) != 0 || !ReferenceEquals(executionCandidate, ActiveDisplayCandidate))
                                    throw new InvalidOperationException("显示器连接已关闭。");
                                result = CollaborationProtocol.Element(ReferenceEquals(executionCandidate, options.DisplayCandidate) ||
                                    Volatile.Read(ref promotedDisplayCommitted) != 0);
                            }
                            else if (ActiveDisplayOffer is { } setupCandidate &&
                                await setupCandidate.IsGuardRegistrationReadyAsync(registration, expected, deadline.Token))
                                result = CollaborationProtocol.Element(false);
                            else throw new UnauthorizedAccessException("显示器登记已失效。");
                        }
                        else if (request.Action == "display-guard-get" && ActiveDisplayOffer is { } guardOffer)
                        {
                            if (!LivePreview.TryCommitAuthenticated(authGeneration, () => { })) throw new UnauthorizedAccessException("Pairing was revoked.");
                            BindDisplayCandidateGeneration(authGeneration);
                            result = CollaborationProtocol.Element(new DisplayGuardOfferReply(await guardOffer.GetGuardOfferAsync(expected, deadline.Token)));
                        }
                        else if (request.Action == "display-guard-register" && ActiveDisplayOffer is { } guardRegistration)
                        {
                            if (!LivePreview.TryCommitAuthenticated(authGeneration, () => { })) throw new UnauthorizedAccessException("Pairing was revoked.");
                            BindDisplayCandidateGeneration(authGeneration);
                            var registration = CollaborationProtocol.Parse<DisplayGuardRegistration>(request.Data);
                            var accepted = await guardRegistration.CompleteGuardRegistrationAsync(registration, expected, deadline.Token);
#if !NIAN_PRODUCT_BUILD
                            if (DisplayCandidateAfterGuardRegistrationForTest is { } afterGuard) await afterGuard().WaitAsync(deadline.Token);
#endif
                            result = CollaborationProtocol.Element(accepted);
                        }
                        else if (request.Action == "display-guard-status" && ActiveDisplayOffer is { } guardStatus)
                        {
                            if (!LivePreview.TryCommitAuthenticated(authGeneration, () => { })) throw new UnauthorizedAccessException("Pairing was revoked.");
                            BindDisplayCandidateGeneration(authGeneration);
                            var registration = CollaborationProtocol.Parse<DisplayGuardRegistration>(request.Data);
                            result = CollaborationProtocol.Element(await guardStatus.IsGuardRegistrationReadyAsync(registration, expected, deadline.Token));
                        }
                        else if (request.Action == "display-handoff-get" && ActiveDisplayOffer is { } handoffOffer)
                        {
                            if (!LivePreview.TryCommitAuthenticated(authGeneration, () => { })) throw new UnauthorizedAccessException("Pairing was revoked.");
                            BindDisplayCandidateGeneration(authGeneration);
                            var handoff = await handoffOffer.GetHandoffAsync(expected, deadline.Token);
                            result = CollaborationProtocol.Element(new DisplaySetupHandoffReply(handoff));
                        }
                        else if (request.Action == "display-handoff-ready" && ActiveDisplayOffer is { } handoffReady)
                        {
                            if (!LivePreview.TryCommitAuthenticated(authGeneration, () => { })) throw new UnauthorizedAccessException("Pairing was revoked.");
                            BindDisplayCandidateGeneration(authGeneration);
                            var proof = CollaborationProtocol.Parse<DisplaySetupHandoff>(request.Data);
#if !NIAN_PRODUCT_BUILD
                            if (DisplayCandidateBeforeDispatchForTest is { } beforeHandoff) await beforeHandoff(request.Action).WaitAsync(deadline.Token);
#endif
                            var accepted = await handoffReady.CompleteHandoffAsync(proof, expected, deadline.Token);
#if !NIAN_PRODUCT_BUILD
                            if (DisplayCandidateAfterHandoffForTest is { } afterHandoff) await afterHandoff().WaitAsync(deadline.Token);
#endif
                            result = CollaborationProtocol.Element(accepted);
                        }
                        else if (request.Action == "display-handoff-status" && ActiveDisplayOffer is { } handoffStatus)
                        {
                            if (!LivePreview.TryCommitAuthenticated(authGeneration, () => { })) throw new UnauthorizedAccessException("Pairing was revoked.");
                            BindDisplayCandidateGeneration(authGeneration);
                            var proof = CollaborationProtocol.Parse<DisplaySetupHandoff>(request.Data);
                            result = CollaborationProtocol.Element(await handoffStatus.IsHandoffReadyAsync(proof, deadline.Token));
                        }
                        else
#endif
                        if (request.Action == "display-windows-setup" && ActiveDisplayOffer is { } setupOffer)
                        {
                            if (!LivePreview.TryCommitAuthenticated(authGeneration, () => { }))
                                throw new UnauthorizedAccessException("Pairing was revoked.");
                            BindDisplayCandidateGeneration(authGeneration);
                            var invitation = await setupOffer.GetWindowsSetupAsync(expected, deadline.Token);
                            result = CollaborationProtocol.Element(new WindowsDisplaySetupReply(invitation));
                        }
                        else if (request.Action == "display-offer" && ActiveDisplayOffer is { } displayOffer)
                        {
                            if (!LivePreview.TryCommitAuthenticated(authGeneration, () => { }))
                                throw new UnauthorizedAccessException("Pairing was revoked.");
                            BindDisplayCandidateGeneration(authGeneration);
                            var offer = CollaborationProtocol.Parse<DisplayOfferRequest>(request.Data);
#if !NIAN_PRODUCT_BUILD
                            if (DisplayCandidateBeforeDispatchForTest is { } beforeOffer)
                                await beforeOffer(request.Action).WaitAsync(deadline.Token);
#endif
                            await displayOffer.PublishAsync(offer, expected, deadline.Token);
#if !NIAN_PRODUCT_BUILD
                            if (DisplayCandidateAfterOfferForTest is { } afterOffer)
                                await afterOffer().WaitAsync(deadline.Token);
#endif
                            result = CollaborationProtocol.Element(true);
                        }
                        else if (request.Action == "display-offer-withdraw" && ActiveDisplayOffer is { } withdrawOffer)
                        {
                            if (!LivePreview.TryCommitAuthenticated(authGeneration, () => { }))
                                throw new UnauthorizedAccessException("Pairing was revoked.");
                            BindDisplayCandidateGeneration(authGeneration);
                            var withdrawal = CollaborationProtocol.Parse<DisplayOfferWithdrawal>(request.Data);
#if !NIAN_PRODUCT_BUILD
                            if (DisplayCandidateBeforeDispatchForTest is { } beforeWithdrawal)
                                await beforeWithdrawal(request.Action).WaitAsync(deadline.Token);
#endif
                            await withdrawOffer.WithdrawAsync(withdrawal, expected, deadline.Token);
                            result = CollaborationProtocol.Element(true);
                        }
                        else if (request.Action == "display-offer-response" && ActiveDisplayOffer is { } responseOffer)
                        {
                            if (!LivePreview.TryCommitAuthenticated(authGeneration, () => { }))
                                throw new UnauthorizedAccessException("Pairing was revoked.");
                            BindDisplayCandidateGeneration(authGeneration);
                            var challenge = CollaborationProtocol.Parse<DisplayOfferChallenge>(request.Data);
#if !NIAN_PRODUCT_BUILD
                            if (DisplayCandidateBeforeDispatchForTest is { } beforeResponse)
                                await beforeResponse(request.Action).WaitAsync(deadline.Token);
#endif
                            await responseOffer.CompleteChallengeAsync(challenge, expected, deadline.Token);
                            result = CollaborationProtocol.Element(true);
                        }
                        else if (request.Action == "display-complete" && ActiveDisplayCandidate is { } displayCandidate)
                        {
                            if (!LivePreview.TryCommitAuthenticated(authGeneration, () => { }))
                                throw new UnauthorizedAccessException("Pairing was revoked.");
                            BindDisplayCandidateGeneration(authGeneration);
                            var completion = CollaborationProtocol.Parse<DisplayCommandResult>(request.Data);
#if !NIAN_PRODUCT_BUILD
                            if (DisplayCandidateBeforeDispatchForTest is { } beforeComplete)
                                await beforeComplete(request.Action).WaitAsync(deadline.Token);
#endif
                            RequireCandidateInterface();
                            await displayCandidate.CompleteAsync(displayCandidate.SessionId, completion.Id, completion.Status, expected, deadline.Token,
                                ActiveDisplayBinding is { } completeBinding ? completeBinding.IsStillAvailableForDisplay : null);
#if !NIAN_PRODUCT_BUILD
                            if (DisplayCandidateAfterCompletionForTest is { } afterCompletion)
                                await afterCompletion().WaitAsync(deadline.Token);
#endif
                            result = CollaborationProtocol.Element(true);
                        }
                        else if (request.Action == "display-receipt" && ActiveDisplayCandidate is { } receiptCandidate)
                        {
                            if (!LivePreview.TryCommitAuthenticated(authGeneration, () => { }))
                                throw new UnauthorizedAccessException("Pairing was revoked.");
                            BindDisplayCandidateGeneration(authGeneration);
                            var query = CollaborationProtocol.Parse<DisplayReceiptQuery>(request.Data);
#if !NIAN_PRODUCT_BUILD
                            if (DisplayCandidateBeforeDispatchForTest is { } beforeReceipt)
                                await beforeReceipt(request.Action).WaitAsync(deadline.Token);
#endif
                            RequireCandidateInterface();
                            var receipt = await receiptCandidate.InspectReceiptAsync(receiptCandidate.SessionId, query.Id, expected, deadline.Token,
                                ActiveDisplayBinding is { } receiptBinding ? receiptBinding.IsStillAvailableForDisplay : null);
                            result = CollaborationProtocol.Element(receipt);
                        }
                        else if (request.Action == "reverse-share-test-complete")
                        {
                            if (!HasReverseTest) throw new NotSupportedException("Reverse-share test is disabled.");
                            var completion = CollaborationProtocol.Parse<ReverseShareTestCompletion>(request.Data);
                            if (completion.Data is null || completion.Data.Length > ReverseTestMaximumResponseBytes) throw new ArgumentException("Test response exceeds the limit.");
                            var accepted = false;
                            if (!await options.ReverseShareTestVault!.TryCommitAuthorizedAsync(options.ReverseShareTestPeer!, expected,
                                () => accepted = LivePreview.TryCommitAuthenticated(authGeneration, () => CompleteReverseShareTest(completion)), deadline.Token) || !accepted)
                                throw new UnauthorizedAccessException("Pairing was revoked.");
                            result = CollaborationProtocol.Element(true);
                        }
                        else
                        {
                            if (!LivePreview.TryCommitAuthenticated(authGeneration, () => result = DispatchPreview(request)))
                                throw new UnauthorizedAccessException("Pairing was revoked.");
                            if (request.Action == "status" && ActiveDisplayCandidate is { } statusCandidate &&
                                request.Data.ValueKind == JsonValueKind.Object && request.Data.TryGetProperty("displayEpoch", out var candidateEpoch) &&
                                candidateEpoch.ValueKind == JsonValueKind.String && candidateEpoch.TryGetGuid(out var epoch) && epoch != Guid.Empty)
                            {
                                BindDisplayCandidateGeneration(authGeneration);
#if !NIAN_PRODUCT_BUILD
                                if (DisplayCandidateBeforeDispatchForTest is { } beforeStatus)
                                    await beforeStatus(request.Action).WaitAsync(deadline.Token);
#endif
                                RequireCandidateInterface();
                                var command = await statusCandidate.DeliverAsync(statusCandidate.SessionId, epoch, expected, deadline.Token,
                                    ActiveDisplayBinding is { } statusBinding ? statusBinding.IsStillAvailableForDisplay : null);
#if !NIAN_PRODUCT_BUILD
                                if (command is not null && DisplayCandidateAfterDeliveryForTest is { } afterDelivery)
                                    await afterDelivery().WaitAsync(deadline.Token);
#endif
                                var status = CollaborationProtocol.Parse<CollaborationStatus>(result);
                                result = CollaborationProtocol.Element(status with { DisplayRequest = command });
                            }
                            if (request.Action == "status" && ActiveDisplayOffer is { } offerCandidate &&
                                request.Data.ValueKind == JsonValueKind.Object && request.Data.TryGetProperty("displayEpoch", out var offerEpoch) &&
                                offerEpoch.ValueKind == JsonValueKind.String && offerEpoch.TryGetGuid(out var epochForOffer) && epochForOffer != Guid.Empty)
                            {
                                BindDisplayCandidateGeneration(authGeneration);
#if !NIAN_PRODUCT_BUILD
                                if (DisplayCandidateBeforeDispatchForTest is { } beforeOfferStatus)
                                    await beforeOfferStatus("display-offer-status").WaitAsync(deadline.Token);
#endif
                                var challenge = await offerCandidate.GetChallengeAsync(epochForOffer, expected, deadline.Token);
                                if (challenge is not null)
                                {
                                    var status = CollaborationProtocol.Parse<CollaborationStatus>(result);
                                    result = CollaborationProtocol.Element(status with { DisplayOfferChallengeId = challenge.OfferId,
                                        DisplayOfferChallengeEpoch = challenge.Epoch, DisplayOfferChallengeNonce = challenge.Nonce });
                                }
                            }
                            if (reverseStatusRequested && HasReverseTest)
                            {
                                (bool Supported, ReverseShareRequest? Request, long Sequence) reverseStatus = default;
                                var accepted = false;
                                if (!await options.ReverseShareTestVault!.TryCommitAuthorizedAsync(options.ReverseShareTestPeer!, expected,
                                    () => accepted = LivePreview.TryCommitAuthenticated(authGeneration, () => reverseStatus = DeliverReverseShareTest()), deadline.Token) || !accepted)
                                    throw new UnauthorizedAccessException("Pairing was revoked.");
                                var status = CollaborationProtocol.Parse<CollaborationStatus>(result);
                                result = CollaborationProtocol.Element(status with { ReverseShareTestSupported = reverseStatus.Supported, ReverseShareRequest = reverseStatus.Request, ReverseShareTestSequence = reverseStatus.Sequence });
                            }
                        }
                        response = new(1, request.Id, true, result);
                    }
                    else response = new(1, request.Id, true, await DispatchAsync(request, deadline.Token));
                }
                catch (Exception e) when (e is IOException or ArgumentException or InvalidOperationException or UnauthorizedAccessException or NotSupportedException)
                {
                    PeerError?.Invoke(this, e);
                    var code = e is TransferSourceUnavailableException ? "source-changed" : e is UnauthorizedAccessException ? "denied" : e is NotSupportedException ? "unsupported" : e is FileNotFoundException or DirectoryNotFoundException ? "missing" : e is InvalidDataException ? "checksum" : e is IOException && (e.HResult & 0xffff) is 0x70 or 0x27 ? "disk-full" : "unavailable";
                    var message = code switch { "source-changed" => "The source file changed or was moved. Choose it again to send a new copy.", "denied" => "The selected location is not authorized.", "unsupported" => e.Message, "missing" => "The source file or folder is unavailable.", "checksum" => "File contents changed or the transfer is incomplete. Retry this transfer.", "disk-full" => "The receiving disk is full. Choose another receive folder.", _ => e is InvalidOperationException or ArgumentException ? e.Message : "File access failed. Check the disk and permissions, then retry." };
                    response = new(1, request.Id, false, CollaborationProtocol.Element(false), code, message);
                }
                await CollaborationProtocol.WriteAsync(secure, response, deadline.Token);
            }
            catch (Exception e) when (e is IOException or SocketException or AuthenticationException or OperationCanceledException or JsonException or ArgumentException) { PeerError?.Invoke(this, e); }
        }
    }
    private async Task<byte[]> ReadTokenAsync(CancellationToken ct)
    {
        if (options.TokenProvider is { } provider)
        {
            var current = await provider(ct);
            return current is { Length: 32 } ? current : throw new InvalidDataException("Stored pairing token is invalid.");
        }
        byte[] value;
        try { value = Convert.FromBase64String((await File.ReadAllTextAsync(Path.Combine(options.ProfileDirectory, "pair-token"), ct)).Trim()); }
        catch (FormatException) { throw new InvalidDataException("Stored pairing token is invalid."); }
        return value.Length == 32 ? value : throw new InvalidDataException("Stored pairing token is invalid.");
    }
    private static bool IsPreviewAction(string action) => action is "status" or "preview-request" or "preview-source-status" or "preview-get" or "preview-publish" or "display-complete" or "display-receipt" or "display-windows-setup" or "display-offer" or "display-offer-response" or "display-offer-withdraw" or "display-handoff-get" or "display-handoff-ready" or "display-handoff-status" or "display-guard-get" or "display-guard-register" or "display-guard-status" or "display-execution-ready" or "display-observation-get" or "display-observation-confirm" or "reverse-share-test-complete";
    // Kept synchronous so the authenticated-generation guard spans each short
    // state mutation, without serializing a media stream or file I/O.
    private JsonElement DispatchPreview(CollaborationRequest request)
    {
        switch (request.Action)
        {
            case "status":
                if (request.Data.ValueKind == JsonValueKind.Object && request.Data.TryGetProperty("appVersion", out var appVersionValue) &&
                    appVersionValue.ValueKind == JsonValueKind.String && appVersionValue.GetString() is { Length: > 0 and <= 64 } appVersion)
                    lock (peerGate) remoteAppVersion = appVersion;
                if (request.Data.ValueKind == JsonValueKind.Object && request.Data.TryGetProperty("displayName", out var nameValue) &&
                    nameValue.ValueKind == JsonValueKind.String && nameValue.GetString() is { } name && DisplayNameWire.Valid(name))
                    lock (peerGate) remoteDisplayName = name;
                if (request.Data.ValueKind == JsonValueKind.Object && request.Data.TryGetProperty("supportsLivePreview", out var capability) && capability.ValueKind == JsonValueKind.True) LivePreview.AdvertisePeer();
                if (request.Data.ValueKind == JsonValueKind.Object && request.Data.TryGetProperty("supportsPassivePreviewGeneration", out var passive) && passive.ValueKind == JsonValueKind.True) lock (peerGate) passivePeerSeen = clock.GetUtcNow();
                MultiPeerDisplayRequest? display = null;
                if (request.Data.ValueKind == JsonValueKind.Object && request.Data.TryGetProperty("displayEpoch", out var epochValue))
                {
                    var epoch = Guid.Empty;
                    var valid = epochValue.ValueKind == JsonValueKind.String && epochValue.TryGetGuid(out epoch) && epoch != Guid.Empty;
                    lock (peerGate)
                    {
                        if (!experimentalDisplayInvalidated && experimentalDisplayQueue is not null && valid)
                        { experimentalPeerEpoch = epoch; experimentalPeerSeen = clock.GetUtcNow(); }
                        else { experimentalPeerEpoch = null; experimentalPeerSeen = null; }
                    }
                    if (valid) display = ExperimentalDisplayQueue?.Deliver(epoch);
                }
                string? currentDisplayName; lock (peerGate) currentDisplayName = localDisplayName;
                return CollaborationProtocol.Element(new CollaborationStatus(previews.RemoteCaptureRequested, outgoing.Values.Take(2).Select(x => x.Manifest).ToArray(), clipboard.LocalEnabled) { DisplayName = currentDisplayName, AppVersion = AppVersions.Current, PeerAppVersion = remoteAppVersion, CaptureMaxWidth = previews.RemoteCaptureMaxWidth, CaptureMaxHeight = previews.RemoteCaptureMaxHeight, PreviewRefreshSeconds = previews.RemoteCaptureRefreshSeconds, LivePreviewSupported = true, RequestedLivePreview = LivePreview.Demand, PassivePreviewGenerationSupported = true, CaptureRequestId = previews.RemoteCaptureRequestId, LocalPreviewSourceStatus = previews.LocalPreviewSourceStatus, DisplayRequest = display });
            case "display-complete": { var result = CollaborationProtocol.Parse<DisplayCommandResult>(request.Data); (ExperimentalDisplayQueue ?? throw new NotSupportedException("显示器控制未启用。 ")).Complete(result.Id, result.Status); return CollaborationProtocol.Element(true); }
            case "preview-request": { var demand = CollaborationProtocol.Parse<PreviewRequest>(request.Data); previews.SetRemoteRequested(demand.Enabled, demand.MaxWidth, demand.MaxHeight, demand.PreviewRefreshSeconds, demand.RequestId); return CollaborationProtocol.Element(true); }
            case "preview-source-status": previews.SetRemoteSource(CollaborationProtocol.Parse<PreviewSourceStatus>(request.Data)); return CollaborationProtocol.Element(true);
            case "preview-get": return CollaborationProtocol.Element(previews.GetLocal());
            case "preview-publish": previews.SetRemote(CollaborationProtocol.Parse<PreviewFrame>(request.Data)); return CollaborationProtocol.Element(true);
            default: throw new ArgumentException("Unsupported preview action.");
        }
    }
    private async Task<JsonElement> DispatchAsync(CollaborationRequest request, CancellationToken ct)
    {
        switch (request.Action)
        {
            case "clipboard-enabled": clipboard.SetRemoteEnabled(CollaborationProtocol.Parse<bool>(request.Data)); return CollaborationProtocol.Element(true);
            case "clipboard-publish": clipboard.SetRemote(CollaborationProtocol.Parse<ClipboardPayload>(request.Data)); return CollaborationProtocol.Element(true);
            case "clipboard-clear": clipboard.ClearSharedCurrent(); return CollaborationProtocol.Element(true);
            case "clipboard-get": return CollaborationProtocol.Element(clipboard.GetLocal());
            case "shared-list": { var args = CollaborationProtocol.Parse<SharedRequest>(request.Data); return CollaborationProtocol.Element(shares.List(args.RootId, args.RelativePath)); }
            case "shared-preview": { var args = CollaborationProtocol.Parse<SharedRequest>(request.Data); return CollaborationProtocol.Element(await shares.PreviewAsync(args.RootId ?? "", args.RelativePath, ct)); }
            case "shared-offer":
            {
                var args = CollaborationProtocol.Parse<SharedRequest>(request.Data); var path = shares.Resolve(args.RootId ?? "", args.RelativePath);
                var item = await PreparedTransfer.CreateAsync([path], ct);
                item = item with { SharedRootId = args.RootId, SharedRelativePath = args.RelativePath, SharedSourcePath = path }; ValidateSharedOffer(item);
                return CollaborationProtocol.Element(await QueuePreparedAsync(item, ct));
            }
            case "receive-begin":
            {
                var manifest = CollaborationProtocol.Parse<TransferManifest>(request.Data); TransferReceiver.ValidateManifest(manifest);
                var current = incoming.TryGetValue(manifest.Id, out var previous) ? previous : receiver ?? throw new InvalidOperationException("请先在 Windows 互联设置中选择收件文件夹，然后重试。");
                current = incoming.GetOrAdd(manifest.Id, current); var status = await current.BeginAsync(manifest, ct);
                transfers[manifest.Id] = Progress(manifest, status.Files.Sum(x => x.Offset), status.Receipt is null ? "receiving" : "complete"); return CollaborationProtocol.Element(status);
            }
            case "receive-chunk":
            {
                var args = CollaborationProtocol.Parse<TransferFileRequest>(request.Data);
                await bandwidth.WaitAsync(args.Bytes?.Length ?? 0, ct);
                await (incoming.TryGetValue(args.Id, out var receiving) ? receiving : throw new InvalidOperationException("Begin the transfer before sending chunks.")).WriteChunkAsync(args.Id, args.RelativePath, args.Offset, args.Bytes ?? [], args.Sha256 ?? "", ct);
                if (transfers.TryGetValue(args.Id, out var progress)) transfers[args.Id] = progress with { BytesTransferred = progress.BytesTransferred + (args.Bytes?.Length ?? 0), State = "receiving" }; return CollaborationProtocol.Element(true);
            }
            case "receive-reset":
            {
                var args = CollaborationProtocol.Parse<TransferFileRequest>(request.Data);
                await (incoming.TryGetValue(args.Id, out var receiving) ? receiving : throw new InvalidOperationException("Begin the transfer before resetting it.")).ResetFileAsync(args.Id, args.RelativePath, ct);
                if (transfers.TryGetValue(args.Id, out var progress)) transfers[args.Id] = progress with { BytesTransferred = Math.Max(0, progress.BytesTransferred - Math.Max(0, args.Offset)), State = "receiving" };
                return CollaborationProtocol.Element(true);
            }
            case "receive-complete":
            {
                var id = CollaborationProtocol.Parse<string>(request.Data); var receipt = await (incoming.TryGetValue(id, out var receiving) ? receiving : throw new InvalidOperationException("Begin the transfer before committing it.")).CompleteAsync(id, ct);
                if (transfers.TryGetValue(id, out var progress)) transfers[id] = progress with { BytesTransferred = receipt.TotalBytes, State = "complete" }; return CollaborationProtocol.Element(receipt);
            }
            case "outgoing-chunk":
            {
                var args = CollaborationProtocol.Parse<TransferFileRequest>(request.Data);
                var item = outgoing.TryGetValue(args.Id, out var offered) ? offered : throw new FileNotFoundException("Transfer was cancelled.");
                ValidateSharedOffer(item); FileChunk chunk;
                try { chunk = await item.ReadChunkAsync(args.RelativePath, args.Offset, ct); }
                catch (Exception error) when (error is TransferSourceUnavailableException or FileNotFoundException or DirectoryNotFoundException)
                {
                    outgoing.TryRemove(args.Id, out _); transfers[args.Id] = Progress(item.Manifest, 0, "failed") with { Error = "Source file changed or was moved. Choose it again to send a new copy." };
                    if (File.Exists(QueuePath(args.Id))) File.Delete(QueuePath(args.Id));
                    throw new TransferSourceUnavailableException("The source file is no longer available.");
                }
                await bandwidth.WaitAsync(chunk.Bytes.Length, ct);
                var previous = item.Manifest.Entries.TakeWhile(x => x.RelativePath != args.RelativePath).Sum(x => x.Length);
                transfers[args.Id] = Progress(item.Manifest, previous + args.Offset + chunk.Bytes.Length, "sending"); return CollaborationProtocol.Element(chunk);
            }
            case "outgoing-complete":
            {
                var id = CollaborationProtocol.Parse<string>(request.Data);
                if (outgoing.TryRemove(id, out var item)) { transfers[id] = Progress(item.Manifest, item.Manifest.TotalBytes, "complete"); if (File.Exists(QueuePath(id))) File.Delete(QueuePath(id)); }
                return CollaborationProtocol.Element(true);
            }
            default: throw new ArgumentException("Unsupported collaboration action.");
        }
    }
    public async Task StopAsync(CancellationToken ct = default)
    {
        if (HasDisplayCandidate) await displayCandidateLifecycle.WaitAsync(ct);
        try
        {
        if (running is null)
        {
            if (HasDisplayCandidate && !await CloseDisplayCandidateSessionAsync(ct))
                throw new InvalidOperationException("显示器操作尚未确认，不能认为会话已安全结束。");
            return;
        }
        var displaySettled = await livePreview.ResetAsync(ct);
        StopReverseShareTest(); running.Cancel(); listener?.Stop(); await accepting; await Task.WhenAll(clients.Values).WaitAsync(ct);
        running.Dispose(); running = null; listener = null; certificate?.Dispose(); certificate = null;
        previews.InvalidatePeer(); clipboard.SetRemoteEnabled(false); Interlocked.Exchange(ref lastSeenTicks, 0);
        lock (peerGate) { passivePeerSeen = null; passivePeerToken = null; }
        if (!displaySettled) throw new InvalidOperationException("显示器操作尚未确认，不能认为会话已安全结束。");
        }
        finally { if (HasDisplayCandidate) displayCandidateLifecycle.Release(); }
    }
    public async ValueTask DisposeAsync() { await StopAsync(); clientLimit.Dispose(); displayCandidateLifecycle.Dispose(); }
}
