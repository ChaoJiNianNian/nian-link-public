namespace DesktopToolbox.DeskLink.Coordination;

public sealed record MultiScreenPendingSwitch(Guid Id, string TargetDevice, long KeyboardRevision, MultiScreenSwitchPlan Plan);

/// <summary>Tracks confirmed screen sources independently and serializes physical display operations.</summary>
public sealed class MultiScreenDisplayState
{
    private readonly object gate = new();
    private readonly MultiScreenTopology topology;
    private readonly Dictionary<string, string?> visible = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, MultiScreenPendingSwitch> completed = new(StringComparer.OrdinalIgnoreCase);
    private MultiScreenPendingSwitch? pending;
    private long lastRevision = -1;
    internal MultiScreenTopology Topology => topology;
    public MultiScreenPendingSwitch? Pending { get { lock (gate) return pending; } }

    public MultiScreenDisplayState(MultiScreenTopology topology)
    {
        this.topology = topology ?? throw new ArgumentNullException(nameof(topology));
        foreach (var screen in topology.Screens) visible.Add(screen.ScreenId, null);
    }

    public string? VisibleDevice(string screenId)
    {
        lock (gate) return visible.TryGetValue(screenId, out var value) ? value : throw new ArgumentException("屏幕不存在。", nameof(screenId));
    }

    // During dispatch the plan retains the last user-confirmed source; this
    // does not prove the user has not changed the monitor with its own buttons.
    internal bool IsPendingConfirmedSource(string screenId, string device)
    {
        lock (gate) return pending is { } command &&
            string.Equals(command.Plan.ScreenId, screenId, StringComparison.Ordinal) &&
            string.Equals(command.Plan.SourceDevice, device, StringComparison.Ordinal);
    }

    // A completed command is not evidence that the physical screen changed.
    // Keep its source/target only so the same operation can be shown for an
    // explicit user observation. Pending drivers are never offered here.
    internal MultiScreenPendingSwitch? GetUnconfirmedSwitch(string screenId)
    {
        lock (gate)
        {
            var screen = FindScreen(screenId);
            return visible[screen.ScreenId] is null && completed.TryGetValue(screen.ScreenId, out var command)
                ? command : null;
        }
    }

    public void ConfirmVisible(string screenId, string device)
    {
        lock (gate)
        {
            var screen = FindScreen(screenId);
            if (pending is not null && string.Equals(pending.Plan.ScreenId, screen.ScreenId, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("该屏幕的切换尚未结束。");
            if (completed.ContainsKey(screen.ScreenId) && visible[screen.ScreenId] is null)
                throw new InvalidOperationException("请使用与切屏命令绑定的画面确认流程。");
            var attachment = screen.Attachments.SingleOrDefault(item => string.Equals(item.DeviceName, device, StringComparison.OrdinalIgnoreCase))
                ?? throw new ArgumentException("该电脑未连接此屏幕。", nameof(device));
            visible[screen.ScreenId] = attachment.DeviceName;
            completed.Remove(screen.ScreenId);
        }
    }

    public MultiScreenPendingSwitch? Begin(string screenId, string targetDevice, string confirmedKeyboardTarget, long revision)
    {
        lock (gate)
        {
            var screen = FindScreen(screenId);
            if (pending is not null) throw new InvalidOperationException("上一条屏幕切换尚未确认结束。");
            if (!string.Equals(targetDevice, confirmedKeyboardTarget, StringComparison.OrdinalIgnoreCase) || revision < 0 || revision < lastRevision)
                throw new InvalidOperationException("键鼠目标未确认或状态已过期。");
            var attachment = screen.Attachments.SingleOrDefault(item => string.Equals(item.DeviceName, targetDevice, StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidOperationException("目标电脑未连接这块屏幕。");
            var plan = topology.Plan(screen.ScreenId, visible[screen.ScreenId], attachment.DeviceName);
            lastRevision = revision;
            completed.Remove(screen.ScreenId);
            if (plan is null) return null;
            visible[screen.ScreenId] = null;
            return pending = new(Guid.NewGuid(), attachment.DeviceName, revision, plan);
        }
    }

    // Invoke only after the executing device has confirmed that its driver stopped.
    public void Complete(Guid id, string status)
    {
        lock (gate)
        {
            if (pending is null || pending.Id != id) throw new InvalidOperationException("屏幕切换结果已过期。");
            visible[pending.Plan.ScreenId] = status == "verified" ? pending.TargetDevice : null;
            completed[pending.Plan.ScreenId] = pending;
            pending = null;
        }
    }

    // Caller holds the owning candidate's gate and the authorization transaction.
    // Never invoke this for a DDC value or focus event: it represents a fresh,
    // explicit user observation tied to the completed operation's prompt.
    internal void ConfirmObservedAfterCompletion(Guid id, MultiScreenDefinition approved, string device)
    {
        lock (gate)
        {
            var screen = FindScreen(approved.ScreenId);
            if (pending is not null || !completed.TryGetValue(screen.ScreenId, out var latest) || latest.Id != id)
                throw new InvalidOperationException("画面状态尚未完成或确认已过期。");
            if (screen.IsBuiltIn != approved.IsBuiltIn || screen.ManualSwitchOnly != approved.ManualSwitchOnly ||
                screen.AutoSwitchEnabled != approved.AutoSwitchEnabled || screen.Attachments.Count != approved.Attachments.Count ||
                approved.Attachments.Any(saved => !screen.Attachments.Any(actual => actual == saved)))
                throw new UnauthorizedAccessException("屏幕连接配置已变化。");
            var attachment = screen.Attachments.SingleOrDefault(item => string.Equals(item.DeviceName, device, StringComparison.Ordinal))
                ?? throw new ArgumentException("该电脑未连接此屏幕。", nameof(device));
            visible[screen.ScreenId] = attachment.DeviceName;
            completed.Remove(screen.ScreenId);
        }
    }

    internal void CancelBeforeDispatch(Guid id)
    {
        lock (gate)
        {
            if (pending is null || pending.Id != id) throw new InvalidOperationException("屏幕切换状态已变化。");
            visible[pending.Plan.ScreenId] = pending.Plan.SourceDevice;
            pending = null;
        }
    }

    private MultiScreenDefinition FindScreen(string screenId) => topology.Screens.SingleOrDefault(screen => string.Equals(screen.ScreenId, screenId, StringComparison.OrdinalIgnoreCase))
        ?? throw new ArgumentException("屏幕不存在。", nameof(screenId));
}
