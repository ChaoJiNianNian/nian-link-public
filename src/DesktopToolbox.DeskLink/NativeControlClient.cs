using System.Collections.Concurrent;
using System.Text.Json;
namespace DesktopToolbox.DeskLink;

/// <summary>Client for the opt-in current-user-only native control endpoint. No synthetic keystrokes.</summary>
public sealed class NativeControlClient : IAsyncDisposable
{
    private readonly Stream stream;
    private readonly CancellationTokenSource lifetime = new();
    private readonly SemaphoreSlim writeLock = new(1, 1);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<NativeControlReply>> pending = new(StringComparer.Ordinal);
#if NIAN_EDGE_RESEARCH
    private readonly ConcurrentDictionary<string, TaskCompletionSource<EdgeCapabilities>> edgePending = new(StringComparer.Ordinal);
#endif
#if NIAN_EDGE_SYNTHETIC_FIXTURE
    private readonly ConcurrentDictionary<string, TaskCompletionSource<SyntheticEdgeReply>> fixturePending = new(StringComparer.Ordinal);
    private readonly bool syntheticFixture;
#endif
    private readonly Task reader;
    private IOException? terminalError;
    private long revision = -1;
    private int disposed;
    internal bool IsDisconnected => Volatile.Read(ref terminalError) is not null || Volatile.Read(ref disposed) != 0 || reader.IsCompleted;
    public event EventHandler<FocusChangedEvent>? FocusChanged;
    public event EventHandler<Exception>? Disconnected;
    public NativeControlClient(Stream stream) { this.stream = stream ?? throw new ArgumentNullException(nameof(stream)); reader = ReadLoopAsync(); }
#if NIAN_EDGE_SYNTHETIC_FIXTURE
    internal NativeControlClient(Stream stream, bool syntheticFixture) : this(stream) { this.syntheticFixture = syntheticFixture; }
#endif
    public static async Task<NativeControlClient> ConnectAsync(int processId, CancellationToken ct = default)
    {
        if (processId <= 0) throw new ArgumentOutOfRangeException(nameof(processId));
        return new(await LocalControlTransport.ConnectAsync("nian-deskflow-control-" + processId, ct, processId));
    }
    public Task<NativeControlReply> GetStateAsync(CancellationToken ct = default) => RequestAsync("state", null, ct);
#if NIAN_EDGE_RESEARCH
    // Research-only read on the same owned stream. It cannot grant a permit.
    public async Task<EdgeCapabilities> GetEdgeCapabilitiesAsync(CancellationToken ct = default)
    {
        ThrowIfDisconnected();
        var requestId = Guid.NewGuid().ToString("N");
        var completion = new TaskCompletionSource<EdgeCapabilities>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!edgePending.TryAdd(requestId, completion)) throw new InvalidOperationException("Duplicate request identifier.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            await writeLock.WaitAsync(timeout.Token);
            try
            {
                ThrowIfDisconnected();
                await JsonLineProtocol.WriteAsync(stream, new { version = 2, requestId, action = "edge-capabilities" }, timeout.Token);
            }
            finally { writeLock.Release(); }
            return await completion.Task.WaitAsync(timeout.Token);
        }
        finally { edgePending.TryRemove(requestId, out _); }
    }
#endif
#if NIAN_EDGE_SYNTHETIC_FIXTURE
    // Synthetic constructor only. Edge poll/commit share the candidate wire
    // schema; fixture-* control exists only in the synthetic Qt helper.
    internal async Task<SyntheticEdgeReply> SendSyntheticFixtureAsync(string action, string? operationId = null,
        string? target = null, long? session = null, long? ticket = null, string? from = null, string? to = null,
        CancellationToken ct = default, long? expectedRevision = null)
    {
        if (!syntheticFixture) throw new InvalidOperationException("The connection is not a synthetic fixture.");
        var fields = new Dictionary<string, object?> { ["version"] = 2, ["requestId"] = Guid.NewGuid().ToString("N"), ["action"] = action };
        switch (action)
        {
            case "fixture-begin":
            case "fixture-revoke":
                if (operationId is not { Length: 32 } || operationId.All(c => c == '0') || operationId.Any(c => c is not (>= '0' and <= '9') and not (>= 'a' and <= 'f')))
                    throw new ArgumentException("Invalid synthetic operation identifier.");
                fields["operationId"] = operationId;
                if (action == "fixture-begin") { DeskflowProfile.ValidateName(target!); fields["target"] = target; }
                break;
            case "fixture-arm":
            case "fixture-move":
            case "fixture-trigger":
            case "fixture-commit":
            case "edge-commit":
                if (session is not > 0 or > 9007199254740991L) throw new ArgumentOutOfRangeException(nameof(session));
                DeskflowProfile.ValidateName(from!); DeskflowProfile.ValidateName(to!);
                fields["session"] = session; fields["from"] = from; fields["to"] = to;
                if (action is "fixture-arm" or "fixture-trigger" or "fixture-commit" or "edge-commit")
                {
                    if (ticket is not > 0 or > 9007199254740991L) throw new ArgumentOutOfRangeException(nameof(ticket));
                    fields["ticket"] = ticket;
                }
                if (action is "fixture-commit" or "edge-commit")
                {
                    if (expectedRevision is not >= 0 or > 9007199254740991L) throw new ArgumentOutOfRangeException(nameof(expectedRevision));
                    fields["expectedRevision"] = expectedRevision;
                }
                break;
            case "fixture-poll":
            case "edge-poll":
                if (session is not > 0 or > 9007199254740991L) throw new ArgumentOutOfRangeException(nameof(session));
                fields["session"] = session;
                break;
            case "fixture-confirm-display":
                if (session is not > 0 or > 9007199254740991L || ticket is not > 0 or > 9007199254740991L)
                    throw new ArgumentOutOfRangeException(nameof(session));
                fields["session"] = session; fields["ticket"] = ticket;
                break;
            case "fixture-return":
            case "fixture-return-fail":
                if (session is not > 0 or > 9007199254740991L) throw new ArgumentOutOfRangeException(nameof(session));
                fields["session"] = session;
                break;
            case "fixture-confirm-host": break;
            default: throw new ArgumentException("Unsupported synthetic fixture action.", nameof(action));
        }
        ThrowIfDisconnected();
        var id = (string)fields["requestId"]!;
        var completion = new TaskCompletionSource<SyntheticEdgeReply>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!fixturePending.TryAdd(id, completion)) throw new InvalidOperationException("Duplicate request identifier.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            await writeLock.WaitAsync(timeout.Token);
            try { ThrowIfDisconnected(); await JsonLineProtocol.WriteAsync(stream, fields, timeout.Token); }
            finally { writeLock.Release(); }
            return await completion.Task.WaitAsync(timeout.Token);
        }
        finally { fixturePending.TryRemove(id, out _); }
    }
#endif
    public Task<NativeControlReply> SwitchAsync(string target, CancellationToken ct = default)
    {
        DeskflowProfile.ValidateName(target); return RequestAsync("switch", target, ct);
    }
    public Task<NativeControlReply> SwitchIfCurrentAsync(string target, string expectedActive, long expectedRevision, CancellationToken ct = default)
    {
        DeskflowProfile.ValidateName(target);
        DeskflowProfile.ValidateName(expectedActive);
        if (expectedRevision < 0) throw new ArgumentOutOfRangeException(nameof(expectedRevision));
        return RequestAsync("switch-if-current", target, ct, expectedActive, expectedRevision);
    }
    private void ThrowIfDisconnected()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        lifetime.Token.ThrowIfCancellationRequested();
        if (Volatile.Read(ref terminalError) is { } error) throw new IOException("Native control is disconnected.", error);
    }
    private async Task<NativeControlReply> RequestAsync(string action, string? target, CancellationToken ct,
        string? expectedActive = null, long? expectedRevision = null)
    {
        ThrowIfDisconnected();
        var requestId = Guid.NewGuid().ToString("N");
        var completion = new TaskCompletionSource<NativeControlReply>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!pending.TryAdd(requestId, completion)) throw new InvalidOperationException("Duplicate request identifier.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            await writeLock.WaitAsync(timeout.Token);
            try
            {
                ThrowIfDisconnected();
                if (expectedRevision is null)
                    await JsonLineProtocol.WriteAsync(stream, new { version = 1, requestId, action, target }, timeout.Token);
                else
                    await JsonLineProtocol.WriteAsync(stream, new { version = 1, requestId, action, target, expectedActive, expectedRevision }, timeout.Token);
            }
            finally { writeLock.Release(); }
            return await completion.Task.WaitAsync(timeout.Token);
        }
        finally { pending.TryRemove(requestId, out _); }
    }
    private static void ValidateReply(NativeControlReply reply)
    {
        if (reply.RequestId is not { Length: 32 } id || id.Any(c => !Uri.IsHexDigit(c)) || reply.Revision < 0)
            throw new InvalidDataException("Invalid native response identifier or revision.");
        if (reply.ActiveComputer is { } active) DeskflowProfile.ValidateName(active);
        if (reply.ConnectedComputers is null || reply.ConnectedComputers.Length > 16) throw new InvalidDataException("Invalid native connected computer list.");
        foreach (var name in reply.ConnectedComputers) DeskflowProfile.ValidateName(name);
        if (reply.ConnectedComputers.Distinct(StringComparer.Ordinal).Count() != reply.ConnectedComputers.Length)
            throw new InvalidDataException("Duplicate native connected computer.");
    }
    private async Task ReadLoopAsync()
    {
        try
        {
            while (!lifetime.IsCancellationRequested)
            {
                var line = await JsonLineProtocol.ReadAsync(stream, lifetime.Token) ?? throw new EndOfStreamException("Native control disconnected.");
                using var document = JsonDocument.Parse(line);
                var root = document.RootElement;
                if (!root.TryGetProperty("version", out var version)) throw new InvalidDataException("Unsupported native control protocol version.");
#if NIAN_EDGE_RESEARCH
                if (version.GetInt32() == 2)
                {
                    var names = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var property in root.EnumerateObject())
                        if (!names.Add(property.Name)) throw new InvalidDataException("Duplicate edge response field.");
                    var id = root.GetProperty("requestId").GetString();
                    if (id is not { Length: 32 } || id.Any(c => !Uri.IsHexDigit(c))) throw new InvalidDataException("Invalid edge response identifier.");
#if NIAN_EDGE_SYNTHETIC_FIXTURE
                    if (fixturePending.ContainsKey(id))
                    {
                        var ok = root.GetProperty("ok").GetBoolean();
                        var active = root.GetProperty("active").GetBoolean();
                        var session = root.GetProperty("session").GetInt64();
                        var focus = root.GetProperty("focus").GetString();
                        var fixtureRevision = root.GetProperty("revision").GetInt64();
                        if (session < 0 || session > 9007199254740991L || fixtureRevision < 0 || focus is null)
                            throw new InvalidDataException("Invalid synthetic fixture response.");
                        DeskflowProfile.ValidateName(focus);
                        var hasEvent = root.TryGetProperty("event", out var evt) && evt.GetBoolean();
                        long eventTicket = 0; string? eventFrom = null, eventTo = null;
                        if (hasEvent)
                        {
                            eventTicket = root.GetProperty("ticket").GetInt64();
                            eventFrom = root.GetProperty("from").GetString(); eventTo = root.GetProperty("to").GetString();
                            if (session <= 0 || eventTicket is <= 0 or > 9007199254740991L || eventFrom is null || eventTo is null)
                                throw new InvalidDataException("Invalid synthetic edge event.");
                            DeskflowProfile.ValidateName(eventFrom); DeskflowProfile.ValidateName(eventTo);
                        }
                        if (fixturePending.TryRemove(id, out var fixtureCompletion)) fixtureCompletion.TrySetResult(new SyntheticEdgeReply(ok, active, session, focus, fixtureRevision, hasEvent, eventTicket, eventFrom, eventTo));
                        continue;
                    }
#endif
                    if (!edgePending.ContainsKey(id)) continue;
                    if (!root.GetProperty("ok").GetBoolean() || !root.GetProperty("research").GetBoolean() ||
                        root.GetProperty("available").GetBoolean() || root.GetProperty("active").GetBoolean())
                        throw new InvalidDataException("The research edge capability must be disabled.");
                    if (edgePending.TryRemove(id, out var edgeCompletion)) edgeCompletion.TrySetResult(new EdgeCapabilities(true, false, true, false));
                    continue;
                }
#endif
                if (version.GetInt32() != 1) throw new InvalidDataException("Unsupported native control protocol version.");
                if (root.TryGetProperty("event", out var eventName))
                {
                    if (eventName.GetString() == "focusChanged")
                    {
                        var active = root.GetProperty("activeComputer").GetString() ?? throw new InvalidDataException("Missing active computer.");
                        DeskflowProfile.ValidateName(active);
                        var next = root.GetProperty("revision").GetInt64();
                        if (next < 0) throw new InvalidDataException("Invalid native focus revision.");
                        if (next > Interlocked.Read(ref revision))
                        {
                            Interlocked.Exchange(ref revision, next);
                            var isolated = root.TryGetProperty("previewInputIsolated", out var capability) && capability.GetBoolean();
                            FocusChanged?.Invoke(this, new(active, next) { PreviewInputIsolated = isolated });
                        }
                    }
                    continue;
                }
                var reply = root.Deserialize<NativeControlReply>(JsonLineProtocol.Json) ?? throw new InvalidDataException("Empty native control response.");
                // Legacy core rejects unsupported requests with an empty active
                // computer; preserve the rejection without treating it as focus.
                if (!reply.Ok && reply.ActiveComputer == "") reply = reply with { ActiveComputer = null };
                ValidateReply(reply);
#if NIAN_EDGE_RESEARCH
                if (edgePending.ContainsKey(reply.RequestId!))
                {
                    if (reply.Ok || reply.Error != "unsupported_version") throw new InvalidDataException("Unexpected legacy edge capability response.");
                    if (edgePending.TryRemove(reply.RequestId!, out var legacy)) legacy.TrySetResult(new EdgeCapabilities(false, false, false, false));
                    continue;
                }
#endif
                if (pending.TryRemove(reply.RequestId!, out var completion)) completion.TrySetResult(reply);
            }
        }
        catch (Exception error) when (error is IOException or InvalidDataException or JsonException or InvalidOperationException or ArgumentException or OperationCanceledException or ObjectDisposedException or KeyNotFoundException or FormatException)
        {
            var failure = error as IOException ?? new IOException("Native control protocol failed.", error);
            Volatile.Write(ref terminalError, failure);
            foreach (var completion in pending.Values) completion.TrySetException(failure);
#if NIAN_EDGE_RESEARCH
            foreach (var completion in edgePending.Values) completion.TrySetException(failure);
#endif
#if NIAN_EDGE_SYNTHETIC_FIXTURE
            foreach (var completion in fixturePending.Values) completion.TrySetException(failure);
#endif
            if (!lifetime.IsCancellationRequested) Disconnected?.Invoke(this, failure);
        }
    }
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        lifetime.Cancel(); stream.Dispose();
        try { await reader; } catch (OperationCanceledException) { }
        lifetime.Dispose();
        // Concurrent requests can still release writeLock while cancellation unwinds.
    }
}
#if NIAN_EDGE_RESEARCH
public sealed record EdgeCapabilities(bool Supported, bool Available, bool Research, bool Active);
// An internal point-in-time recheck for a read result. It is not permission to
// perform an input or display operation.
internal sealed class EdgeCapabilityReadEvidence
{
    private readonly Func<string, string, long, long, bool> current;
    internal EdgeCapabilityReadEvidence(EdgeCapabilities capabilities, Func<string, string, long, long, bool> current)
    { Capabilities = capabilities; this.current = current; }
#if NIAN_EDGE_SYNTHETIC_FIXTURE
    private readonly Func<SyntheticEdgeRequest, CancellationToken, Task<SyntheticEdgeReply>>? fixtureSender;
    private readonly Func<bool>? fixtureConnectionCurrent;
    internal EdgeCapabilityReadEvidence(EdgeCapabilities capabilities, Func<string, string, long, long, bool> current,
        Func<SyntheticEdgeRequest, CancellationToken, Task<SyntheticEdgeReply>> fixtureSender, Func<bool>? connectionCurrent = null) : this(capabilities, current)
    { this.fixtureSender = fixtureSender; fixtureConnectionCurrent = connectionCurrent; }
    internal Task<SyntheticEdgeReply> SendFixtureAsync(SyntheticEdgeRequest request, CancellationToken ct) =>
        fixtureSender?.Invoke(request, ct) ?? throw new InvalidOperationException("The snapshot is not bound to a synthetic fixture.");
    internal bool IsFixtureConnectionCurrent() => fixtureConnectionCurrent?.Invoke() ?? false;
#endif
    internal EdgeCapabilities Capabilities { get; }
    internal bool IsCurrent(string host, string peer, long revision, long stateVersion) => current(host, peer, revision, stateVersion);
}
#endif
#if NIAN_EDGE_SYNTHETIC_FIXTURE
internal sealed record SyntheticEdgeReply(bool Ok, bool Active, long Session, string Focus, long Revision,
    bool HasEvent = false, long Ticket = 0, string? From = null, string? To = null);
internal sealed record SyntheticEdgeRequest(string Action, string? OperationId = null, string? Target = null,
    long? Session = null, long? Ticket = null, string? From = null, string? To = null, long? ExpectedRevision = null);
#endif
