using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using DesktopToolbox.DeskLink.Coordination;
using DesktopToolbox.Windows.DeskSwitch;

namespace NianLink.MultiDevice;

/// <summary>Stores only the connections explicitly selected for this local display.</summary>
internal static class MultiDeviceDisplayTopologyDraft
{
    internal static uint ParseManualInput(string text)
    {
        var value = text.Trim();
        var hex = value.StartsWith("0x", StringComparison.OrdinalIgnoreCase);
        if (!uint.TryParse(hex ? value[2..] : value, hex ? System.Globalization.NumberStyles.AllowHexSpecifier : System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture, out var code) || code is 0 or > 255)
            throw new InvalidOperationException("接口编号请填写 1 至 255 的十进制数字，或 0x 开头的十六进制数字。");
        return code;
    }

    internal static MultiScreenDefinition Create(DisplayMonitorInfo monitor, string host, IEnumerable<string> peers,
        IReadOnlyDictionary<string, uint> inputs, bool confirmed)
    {
        if (!confirmed) throw new InvalidOperationException("请先确认各电脑实际连接的接口。");
        var mapping = MultiDeviceDisplaySelection.Validate(monitor, host, peers, inputs);
        return Build(mapping.MonitorId, host, mapping.Inputs);
    }

    internal static MultiScreenDefinition CreateManual(DisplayMonitorInfo monitor, string host, IEnumerable<string> peers,
        IReadOnlyDictionary<string, uint> inputs, bool confirmed)
    {
        ArgumentNullException.ThrowIfNull(monitor); ArgumentNullException.ThrowIfNull(peers); ArgumentNullException.ThrowIfNull(inputs);
        if (!confirmed) throw new InvalidOperationException("请先确认各电脑实际连接的接口编号。");
        var allowed = new HashSet<string>(peers, StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(monitor.Id) || string.IsNullOrWhiteSpace(host) ||
            allowed.Count is < 1 or > 4 || allowed.Contains(host) || allowed.Any(string.IsNullOrWhiteSpace) ||
            !inputs.ContainsKey(host) || inputs.Count < 2 || inputs.Count > allowed.Count + 1 ||
            inputs.Keys.Any(name => name != host && !allowed.Contains(name)) ||
            inputs.Values.Any(value => value is 0 or > 255) || inputs.Values.Distinct().Count() != inputs.Count)
            throw new InvalidOperationException("请为主控和已配对设备填写不同的 1 至 255 接口编号。");
        return Build(monitor.Id, host, inputs);
    }

    // An existing remote identity describes only the previously confirmed
    // wiring; edits clear the affected binding until that peer is rechecked.
    internal static MultiScreenDefinition PreserveUnchangedBindings(MultiScreenDefinition previous, MultiScreenDefinition replacement, string host)
    {
        ArgumentNullException.ThrowIfNull(previous); ArgumentNullException.ThrowIfNull(replacement);
        var oldHost = previous.Attachments.SingleOrDefault(item => item.DeviceName == host);
        var newHost = replacement.Attachments.SingleOrDefault(item => item.DeviceName == host);
        var sameHost = oldHost is not null && newHost is not null && oldHost.LocalMonitorId == newHost.LocalMonitorId && oldHost.Input == newHost.Input;
        return replacement with { Attachments = Array.AsReadOnly(replacement.Attachments.Select(item =>
        {
            if (item.DeviceName == host) return item;
            var old = previous.Attachments.SingleOrDefault(prior => prior.DeviceName == item.DeviceName);
            return item with { LocalMonitorId = sameHost && old is not null && old.Input == item.Input ? old.LocalMonitorId : null };
        }).ToArray()) };
    }

    internal static MultiScreenDefinition MergeUnedited(MultiScreenDefinition previous, MultiScreenDefinition replacement,
        string host, IEnumerable<string> editedPeers)
    {
        ArgumentNullException.ThrowIfNull(previous); ArgumentNullException.ThrowIfNull(replacement); ArgumentNullException.ThrowIfNull(editedPeers);
        var edited = new HashSet<string>(editedPeers, StringComparer.Ordinal);
        var unedited = previous.Attachments.Where(item => item.DeviceName != host && !edited.Contains(item.DeviceName)).ToArray();
        var oldHost = previous.Attachments.SingleOrDefault(item => item.DeviceName == host);
        var newHost = replacement.Attachments.SingleOrDefault(item => item.DeviceName == host);
        if (unedited.Length != 0 && (oldHost is null || newHost is null || oldHost.LocalMonitorId != newHost.LocalMonitorId || oldHost.Input != newHost.Input))
            throw new InvalidOperationException("主控接口变化会影响未编辑的设备，原测试配置已保留。请先核对全部连接。");
        if (previous.ScreenId != replacement.ScreenId || previous.AutoSwitchEnabled || replacement.AutoSwitchEnabled ||
            unedited.Any(item => replacement.Attachments.Any(next => next.DeviceName == item.DeviceName)))
            throw new InvalidOperationException("显示器测试配置已变化，请重新检测。");
        var merged = replacement with { Attachments = Array.AsReadOnly(replacement.Attachments.Concat(unedited).ToArray()) };
        return PreserveUnchangedBindings(previous, merged, host);
    }

    private static MultiScreenDefinition Build(string monitorId, string host, IReadOnlyDictionary<string, uint> inputs)
    {
        // This is a stable local key, not a claim that the remote monitor has the same identity.
        var screenId = ScreenIdFor(monitorId);
        var attachments = inputs.Select(item => new MultiScreenAttachment(item.Key,
            item.Key == host ? monitorId : null, item.Value)).ToArray();
        return new MultiScreenDefinition(screenId, false, Array.AsReadOnly(attachments)) { AutoSwitchEnabled = false };
    }

    internal static string ScreenIdFor(string monitorId) => "screen_" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(monitorId)).AsSpan(0, 16));
}
