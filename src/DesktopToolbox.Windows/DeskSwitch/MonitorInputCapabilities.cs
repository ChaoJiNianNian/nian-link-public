using System.Globalization;
using System.Text.RegularExpressions;

namespace DesktopToolbox.Windows.DeskSwitch;

public sealed record MonitorInput(uint Value, string Label);
/// <summary>InferredInputs=true 表示显示器没有返回 MCCS 能力清单，接口列表来自常见数字接口推断，需用户核对实际接线。</summary>
public sealed record DisplayMonitorInfo(string Id, string Name, uint? CurrentInput, MonitorInput[] Inputs, bool CanReadInput, string Message, bool InferredInputs = false)
{
    public override string ToString() => CurrentInput is { } input ? $"{Name}（当前输入 {input}）" : Name;
}

public static class MonitorInputCapabilities
{
    // VCP 0x60 identifies an input using a nonzero one-byte code.  Some
    // drivers return success while delivering 0 or an out-of-range value.
    internal static uint? ValidCurrentInput(bool apiSucceeded, uint current) =>
        apiSucceeded && current is > 0 and <= 255 ? current : null;

    // 部分显示器（或经过某些 USB-C/HDMI 转接器时）能读取当前输入编号，却拒绝返回 MCCS 能力清单，
    // 于是「可用接口」列表为空、用户无法选择 DisplayPort 等接口。此时给出常见数字接口作为候选，
    // 并标记为推断值（InferredInputs），界面提示用户按实际接线核对。
    private static readonly uint[] CommonDigitalInputs = [0x0F, 0x10, 0x11, 0x12];

    internal static DisplayMonitorInfo FromObservation(string id, string name, bool apiSucceeded, uint current,
        int error, MonitorInput[] inputs)
    {
        var valid = ValidCurrentInput(apiSucceeded, current);
        var inferred = false;
        if (inputs.Length == 0 && valid.HasValue)
        {
            inputs = CommonDigitalInputs.Select(code => new MonitorInput(code, Label(code))).ToArray();
            inferred = true;
        }
        var message = valid.HasValue ? "显示器报告了有效输入编号；这不代表实际画面已确认，请核对接线和画面。" :
            apiSucceeded ? "显示器返回了无效输入编号，暂时无法确认当前画面。" :
            "无法读取输入源，请检查显示器 DDC/CI、视频线与转接器。错误 " + error;
        if (inferred) message += "显示器未返回接口清单，已列出常见数字接口（DP 1/DP 2/HDMI 1/HDMI 2）供选择，切换后请核对画面。";
        return new(id, name, valid, inputs, valid.HasValue, message, inferred);
    }

    public static MonitorInput[] Parse(string capabilities)
    {
        if (capabilities.Length > 65536) return [];
        var vcp = Regex.Match(capabilities, @"\bvcp\s*\(", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
        if (!vcp.Success) return [];
        var start = vcp.Index + vcp.Length;
        var end = start;
        var depth = 1;
        while (end < capabilities.Length && depth > 0)
        {
            if (capabilities[end] == '(') depth++;
            if (capabilities[end] == ')') depth--;
            end++;
        }
        if (depth != 0) return [];
        var block = capabilities[start..(end - 1)];
        var feature = Regex.Match(block, @"(?:^|\s)60\s*\(([^()]*)\)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
        if (!feature.Success) return [];
        return feature.Groups[1].Value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Select(code => uint.TryParse(code, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var value) ? value : 0)
            .Where(value => value is > 0 and <= 255).Distinct().Select(value => new MonitorInput(value, Label(value))).ToArray();
    }

    // MCCS names are only suggestions. Displays can reuse codes for different
    // connectors, and USB-C has no universal input code.
    public static string Label(uint input)
    {
        var common = input switch
        {
            1 => "VGA 1", 2 => "VGA 2", 3 => "DVI 1", 4 => "DVI 2",
            15 => "DisplayPort 1", 16 => "DisplayPort 2", 17 => "HDMI 1", 18 => "HDMI 2",
            _ => null
        };
        return common is null
            ? $"设备输入 0x{input:X2}（需确认） ({input})"
            : $"{common}（常见名称，需确认） ({input})";
    }
}
