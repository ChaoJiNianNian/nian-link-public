using DesktopToolbox.Windows.DeskSwitch;

namespace NianLink.Windows;

internal sealed record DisplayInputChoice(uint Code, string Label)
{
    public override string ToString() => Label;
}

/// <summary>Only offer interfaces reported by this monitor; the user identifies the connected computer.</summary>
internal static class DisplayInputSelection
{
    internal static DisplayInputChoice[] Choices(DisplayMonitorInfo monitor, bool includeUnverified = false)
    {
        var inputs = monitor.Inputs ?? [];
        var hasValidReport = HasValidReportedInput(monitor);
        if ((!hasValidReport && !includeUnverified) || inputs.Length < 2 || inputs.Any(x => x is null || x.Value is 0 or > 255) ||
            inputs.Select(x => x.Value).Distinct().Count() != inputs.Length) return [];
        return inputs.Select((input, index) => new DisplayInputChoice(input.Value,
            FriendlyName(input, index) + (hasValidReport ? "" : "（未确认）"))).ToArray();
    }

    // A syntactically valid response does not prove which picture is visible.
    internal static bool HasValidReportedInput(DisplayMonitorInfo monitor) =>
        monitor.CanReadInput && monitor.CurrentInput is > 0 and <= 255;

    internal static void EnsureSavedChoicesUnchanged(DeskSwitchSettings saved, uint? windows, uint? mac)
    {
        if ((windows is not null && windows != saved.LocalInput) || (mac is not null && mac != saved.RemoteInput))
            throw new InvalidOperationException("显示器未报告有效输入编号，暂不能使用新选择。请重新检测，或恢复已保存的接口。");
    }

    internal static (uint Windows, uint Mac) Validate(DisplayMonitorInfo monitor, uint? windows, uint? mac)
    {
        var choices = Choices(monitor);
        if (choices.Length < 2) throw new InvalidOperationException("显示器未报告有效输入编号或接口清单不足，暂不能保存自动切换；请检查连接后重新检测。");
        if (windows is null || mac is null || !choices.Any(x => x.Code == windows) || !choices.Any(x => x.Code == mac))
            throw new InvalidOperationException("请选择 Windows 和 Mac 各自连接的显示器接口。");
        if (windows == mac) throw new InvalidOperationException("Windows 和 Mac 不能选择同一个显示器接口。");
        return (windows.Value, mac.Value);
    }

    // A temporary detection failure must not prevent the user from starting their
    // already configured keyboard sharing. This never creates or saves a mapping.
    internal static bool CanUseSavedForStart(DeskSwitchSettings saved, DisplayMonitorInfo? selected, DisplayMonitorInfo[]? detected)
    {
        if (!saved.LinkDisplay || string.IsNullOrWhiteSpace(saved.MonitorId) || saved.LocalInput is 0 or > 255 ||
            saved.RemoteInput is 0 or > 255 || saved.LocalInput == saved.RemoteInput) return false;
        if (selected is null) return detected is null || detected.Length == 0;
        return detected is not null && detected.Count(x => x is not null && string.Equals(x.Id, saved.MonitorId, StringComparison.Ordinal)) == 1 &&
            string.Equals(selected.Id, saved.MonitorId, StringComparison.Ordinal) && Choices(selected).Length == 0;
    }

    private static string FriendlyName(MonitorInput input, int index)
    {
        // Existing labels contain an internal VCP number in parentheses and a long
        // "common name, unconfirmed" suffix; the dropdown should stay clean, the
        // "names are display hints" caveat is shown once in the page status line.
        var label = (input.Label ?? "").Trim();
        var suffix = " (" + input.Value + ")";
        if (label.EndsWith(suffix, StringComparison.Ordinal)) label = label[..^suffix.Length].Trim();
        foreach (var extra in new[] { "（常见名称，需确认）", "（设备报告，未确认）", "（需确认）" })
            label = label.Replace(extra, "").Trim();
        if (string.IsNullOrWhiteSpace(label))
            return "其他接口 " + (char)('A' + Math.Min(index, 25));
        return label;
    }
}
