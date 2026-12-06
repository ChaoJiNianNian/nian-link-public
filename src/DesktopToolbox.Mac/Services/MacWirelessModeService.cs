using System.Text.RegularExpressions;
using DesktopToolbox.Mac.Models;

namespace DesktopToolbox.Mac.Services;

/// <summary>系统级无线顺畅模式：守护任务负责保持/恢复 awdl0，用户偏好文件负责即时切换。</summary>
public sealed class MacWirelessModeService : IMacWirelessModeService
{
    private readonly IMacWirelessCommandRunner runner;
    private readonly IMacWirelessFlagStore flags;
    private readonly Func<CancellationToken, Task> pollDelay;
    private readonly SemaphoreSlim gate = new(1, 1);
    private static readonly Regex InterfaceFlags = new(@"^awdl0:\s+flags=[0-9a-fA-F]+<(?<flags>[^>\r\n]*)>", RegexOptions.Multiline | RegexOptions.CultureInvariant);

    public MacWirelessModeService() : this(new MacWirelessCommandRunner(), new MacWirelessFlagFileStore()) { }
    internal MacWirelessModeService(IMacWirelessCommandRunner runner, IMacWirelessFlagStore flagStore)
        : this(runner, flagStore, cancellation => Task.Delay(300, cancellation)) { }
    internal MacWirelessModeService(IMacWirelessCommandRunner runner, IMacWirelessFlagStore flagStore,
        Func<CancellationToken, Task> pollDelay)
    { this.runner = runner; this.flags = flagStore; this.pollDelay = pollDelay; }

    public async Task<MacWirelessSnapshot> RefreshAsync(CancellationToken cancellationToken = default)
    {
        try { await gate.WaitAsync(cancellationToken).ConfigureAwait(false); }
        catch (OperationCanceledException) { return CancelledSnapshot(); }
        try { return (await ReadInsideAsync(cancellationToken).ConfigureAwait(false)).Snapshot; }
        finally { gate.Release(); }
    }

    public async Task<MacWirelessSnapshot> SetSmoothModeAsync(bool enabled, CancellationToken cancellationToken = default)
    {
        try { await gate.WaitAsync(cancellationToken).ConfigureAwait(false); }
        catch (OperationCanceledException) { return CancelledSnapshot(); }
        try
        {
            var before = await ReadInsideAsync(cancellationToken).ConfigureAwait(false);
            var needsInstall = !before.Installed || before.Disabled || before.Legacy || !before.Loaded;
            // 偏好先落盘：新守护任务 RunAtLoad 时能立刻读到。
            if (!flags.TrySet(enabled))
                return before.Snapshot with { Error = "无法写入 /Users/Shared 下的开关文件，请检查目录权限。" };
            if (needsInstall)
            {
                // 只有安装/迁移系统任务需要一次管理员授权；之后切换只改标记文件。
                MacWirelessCommandResult install;
                try { install = await runner.RunAsync(MacWirelessCommand.EnableKeep, cancellationToken).ConfigureAwait(false); }
                catch (OperationCanceledException) { install = new(-1, Cancelled: true); }
                catch (Exception) { install = new(-1, Error: "无法启动系统授权。"); }
                var authError = OperationError(install);
                await pollDelay(CancellationToken.None).ConfigureAwait(false);
                var afterInstall = await ReadInsideAsync(CancellationToken.None).ConfigureAwait(false);
                if (authError.Length > 0) return afterInstall.Snapshot with { Error = authError };
                return await WaitForAppliedAsync(enabled, 8).ConfigureAwait(false);
            }
            flags.Nudge();
            return await WaitForAppliedAsync(enabled, 10).ConfigureAwait(false);
        }
        finally { gate.Release(); }
    }

    private async Task<MacWirelessSnapshot> WaitForAppliedAsync(bool enabled, int attempts)
    {
        MacWirelessSnapshot last = CancelledSnapshot();
        for (var attempt = 0; attempt < attempts; attempt++)
        {
            last = (await ReadInsideAsync(CancellationToken.None).ConfigureAwait(false)).Snapshot;
            if (enabled ? last.State == MacAwdlState.Disabled : last.State == MacAwdlState.Enabled)
                return last with { Error = "" };
            await pollDelay(CancellationToken.None).ConfigureAwait(false);
        }
        return last with { Error = last.Error.Length > 0 ? last.Error : "已切换，等待系统应用无线设置，请稍后刷新确认。" };
    }

    private sealed record WirelessRead(
        MacWirelessSnapshot Snapshot, bool Flag, bool Installed, bool Loaded, bool Disabled, bool Legacy)
    {
        public bool NeedsInstall => !Installed || Disabled || Legacy || !Loaded;
    }

    private async Task<WirelessRead> ReadInsideAsync(CancellationToken token)
    {
        MacWirelessCommandResult choice;
        try { choice = await runner.RunAsync(MacWirelessCommand.ReadKeepState, token).ConfigureAwait(false); }
        catch (OperationCanceledException) { return new(CancelledSnapshot(), false, false, false, false, false); }
        catch (Exception) { choice = new(-1, Error: "读取自动保持设置失败，请刷新重试。"); }
        if (choice.Unsupported) return new(new(MacAwdlState.Unavailable, "此功能仅支持 macOS"), false, false, false, false, false);
        bool? keepChoice = choice.KeepEnabled;
        var flag = choice.SmoothKeep == true;
        var installed = choice.SmoothInstalled == true;
        var loaded = choice.SmoothLoaded == true;
        var disabled = choice.SmoothDisabled == true;
        var legacy = !installed && loaded;
        var actual = await ReadInterfaceAsync(token).ConfigureAwait(false);
        if (legacy) { flag = true; keepChoice = true; }
        var errors = new List<string>();
        var choiceError = choice.Cancelled ? "操作已取消，请刷新确认当前设置。"
            : choice.TimedOut ? "读取自动保持设置超时，请刷新重试。"
            : choice.Error.Length > 0 ? choice.Error
            : choice.ExitCode != 0 || choice.KeepEnabled is null ? "暂未确认自动保持设置，请刷新重试。" : "";
        if (choiceError.Length > 0) errors.Add(choiceError);
        if (actual.Error.Length > 0) errors.Add(actual.Error);
        if (legacy) errors.Add("系统里是旧版无线保持任务，首次切换会请求一次管理员授权，之后可即时开关。");
        else if (installed && (!loaded || disabled)) errors.Add("无线保持任务未运行，切换一次可重新安装。");
        else if (!installed && flag) errors.Add("无线保持任务未安装，切换一次可重新安装。");
        return new(actual with { KeepEnabled = keepChoice, Error = string.Join(" ", errors.Distinct()) },
            flag, installed, loaded, disabled, legacy);
    }

    private async Task<MacWirelessSnapshot> ReadInterfaceAsync(CancellationToken token)
    {
        MacWirelessCommandResult result;
        try { result = await runner.RunAsync(MacWirelessCommand.ReadState, token).ConfigureAwait(false); }
        catch (OperationCanceledException) { return CancelledSnapshot(); }
        catch (Exception) { return new(MacAwdlState.Unknown, "无线状态未确认", "读取无线状态失败，请刷新重试。"); }
        if (result.Unsupported) return new(MacAwdlState.Unavailable, "此功能仅支持 macOS");
        if (result.Cancelled) return CancelledSnapshot();
        if (result.TimedOut) return new(MacAwdlState.Unknown, "无线状态未确认", "读取无线状态超时，请刷新重试。");
        if (result.ExitCode != 0)
        {
            if (result.Error.Contains("interface awdl0 does not exist", StringComparison.OrdinalIgnoreCase))
                return new(MacAwdlState.Unavailable, "当前 Mac 没有可用的苹果设备互联通道");
            return new(MacAwdlState.Unknown, "无线状态未确认", "读取无线状态失败，请刷新重试。");
        }
        var match = InterfaceFlags.Match(result.Output);
        if (!match.Success) return new(MacAwdlState.Unknown, "无线状态未确认", "无法识别无线状态，请刷新重试。");
        var up = match.Groups["flags"].Value.Split(',').Contains("UP", StringComparer.Ordinal);
        return up ? new(MacAwdlState.Enabled, "苹果设备互联已开启")
            : new(MacAwdlState.Disabled, "苹果设备互联已暂停");
    }

    private static MacWirelessSnapshot CancelledSnapshot() => new(MacAwdlState.Unknown, "无线状态未确认", "操作已取消，请刷新确认当前状态。");

    private static string OperationError(MacWirelessCommandResult result)
    {
        if (result.AuthorizationPending) return "系统授权尚未结束，请关闭 Mac 上的授权窗口后刷新确认。";
        if (result.Cancelled || result.Error.Contains("(-128)", StringComparison.Ordinal)) return "已取消切换，请根据当前状态确认。";
        if (result.TimedOut) return "系统授权超时，请根据当前状态确认后重试。";
        if (result.Unsupported) return "此功能仅支持 macOS。";
        if (result.ExitCode == 0) return "";
        if (result.Error.Contains("(-60007)", StringComparison.Ordinal)) return "无法显示系统授权，请在 Mac 本机应用内操作。";
        return "切换失败，请在 Mac 本机完成系统授权后重试。";
    }
}

/// <summary>用户偏好开关：存在标记文件=保持 awdl0 关闭，删除=恢复。由守护任务读取。</summary>
internal interface IMacWirelessFlagStore
{
    bool TrySet(bool enabled);
    void Nudge();
}

internal sealed class MacWirelessFlagFileStore : IMacWirelessFlagStore
{
    public bool TrySet(bool enabled)
    {
        try
        {
            if (enabled)
            {
                if (!File.Exists(MacWirelessKeepDefinition.FlagPath))
                    File.WriteAllText(MacWirelessKeepDefinition.FlagPath, "on\n");
                File.SetUnixFileMode(MacWirelessKeepDefinition.FlagPath,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
            }
            else if (File.Exists(MacWirelessKeepDefinition.FlagPath))
            {
                File.Delete(MacWirelessKeepDefinition.FlagPath);
            }
            return true;
        }
        catch (Exception) { return false; }
    }

    public void Nudge()
    {
        // WatchPaths 监听 /Users/Shared：写一个临时文件再删掉，让守护任务立刻跑一次。
        try
        {
            var probe = Path.Combine(MacWirelessKeepDefinition.FlagDirectory, ".niandesklink-wireless-probe");
            File.WriteAllText(probe, DateTime.UtcNow.Ticks.ToString());
            File.Delete(probe);
        }
        catch (Exception) { }
    }
}
