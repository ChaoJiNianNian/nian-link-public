namespace NianLink.MultiDevice;

internal readonly record struct DisplayModePresentation(bool ShowModeChoice, bool ShowSharedScreenControls);

internal static class DisplayModePolicy
{
    internal static DisplayModePresentation For(bool hasConnectedDevice, bool sharedScreenSelected) =>
        new(hasConnectedDevice, hasConnectedDevice && sharedScreenSelected);

    internal const string NoInputsMessage = "未能识别可用的显示器接口，可选择下方的“各用各自显示器”继续共享键鼠。";

    internal static bool ObservationSelectionMatches(string? currentMonitor, string capturedMonitor, long currentGeneration, long capturedGeneration) =>
        currentMonitor is not null && currentGeneration == capturedGeneration &&
        System.String.Equals(currentMonitor, capturedMonitor, System.StringComparison.Ordinal);

    internal static string? RecoveryScreenLabel(string screenId, System.Collections.Generic.IReadOnlyList<(string ScreenId, string Name)> screens)
    {
        string? label = null;
        var matches = 0;
        foreach (var screen in screens)
            if (System.String.Equals(screen.ScreenId, screenId, System.StringComparison.Ordinal)) { label = screen.Name; matches++; }
        if (matches != 1 || System.String.IsNullOrWhiteSpace(label)) return null;
        var names = 0;
        foreach (var screen in screens)
            if (System.String.Equals(screen.Name?.Trim(), label.Trim(), System.StringComparison.OrdinalIgnoreCase)) names++;
        return names == 1 ? label : null;
    }
}

// UI preference for the current host only; this is not display authorization.
internal sealed class DisplayModeSelections
{
    private sealed class Choice(string fingerprint, bool shared)
    {
        internal readonly string Fingerprint = fingerprint;
        internal readonly bool Shared = shared;
        internal long Revision;
        internal void Invalidate() => System.Threading.Interlocked.Increment(ref Revision);
    }
    private readonly System.Collections.Generic.Dictionary<string, Choice> choices = new(System.StringComparer.OrdinalIgnoreCase);
    private object? host;

    internal void SetHost(object? current)
    {
        if (System.Object.ReferenceEquals(host, current)) return;
        foreach (var choice in choices.Values) choice.Invalidate();
        choices.Clear();
        host = current;
    }

    internal void Set(string name, string fingerprint, bool shared)
    {
        if (choices.TryGetValue(name, out var old))
        {
            if (old.Shared == shared && System.String.Equals(old.Fingerprint, fingerprint, System.StringComparison.OrdinalIgnoreCase)) return;
            old.Invalidate();
        }
        choices[name] = new Choice(fingerprint, shared);
    }
    internal bool TryGet(string name, string fingerprint, out bool shared)
    {
        if (choices.TryGetValue(name, out var choice) && System.String.Equals(choice.Fingerprint, fingerprint, System.StringComparison.OrdinalIgnoreCase))
        { shared = choice.Shared; return true; }
        shared = false;
        return false;
    }
    internal bool IsShared(string name, string fingerprint) => choices.TryGetValue(name, out var choice) &&
        System.String.Equals(choice.Fingerprint, fingerprint, System.StringComparison.OrdinalIgnoreCase) && choice.Shared;
    internal bool IsExplicitlySeparate(string name, string fingerprint) => choices.TryGetValue(name, out var choice) &&
        System.String.Equals(choice.Fingerprint, fingerprint, System.StringComparison.OrdinalIgnoreCase) && !choice.Shared;
    internal void Forget(string name)
    {
        if (choices.Remove(name, out var choice)) choice.Invalidate();
    }

    // Capture on the UI thread. The returned revision can be read on a worker
    // thread and never becomes current again after the choice is replaced.
    internal System.Func<long> CaptureSharedMode(string name, string fingerprint)
    {
        if (!choices.TryGetValue(name, out var choice) || !choice.Shared ||
            !System.String.Equals(choice.Fingerprint, fingerprint, System.StringComparison.OrdinalIgnoreCase))
            throw new System.InvalidOperationException("设备未选择共用显示器。");
        return () => System.Threading.Interlocked.Read(ref choice.Revision);
    }

    internal string[] SharedConnectedNames(System.Collections.Generic.IEnumerable<(string Name, string Fingerprint, bool Connected)> devices)
    {
        var result = new System.Collections.Generic.List<string>();
        foreach (var device in devices)
            if (device.Connected && IsShared(device.Name, device.Fingerprint)) result.Add(device.Name);
        return result.ToArray();
    }
}
