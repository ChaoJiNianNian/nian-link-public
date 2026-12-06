namespace DesktopToolbox.Mac.Services;

/// <summary>
/// 系统级无线顺畅模式守护任务：开启时保持 awdl0 关闭，关闭时恢复 awdl0。
/// 用户偏好存在 /Users/Shared 下的标记文件里，因此首次授权安装后，日常切换不需要再输入管理员密码。
/// </summary>
internal static class MacWirelessKeepDefinition
{
    internal const string Label = "com.nian.desktoptoolbox.wireless-smooth";
    internal const string PlistPath = "/Library/LaunchDaemons/" + Label + ".plist";
    internal const string ServiceTarget = "system/" + Label;
    internal const string FlagPath = "/Users/Shared/niandesklink-wireless-smooth";
    internal const string FlagDirectory = "/Users/Shared";

    internal const string Plist = """
        <?xml version="1.0" encoding="UTF-8"?>
        <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
        <plist version="1.0"><dict>
        <key>Label</key><string>com.nian.desktoptoolbox.wireless-smooth</string>
        <key>ProgramArguments</key><array><string>/bin/sh</string><string>-c</string><string>if [ -f /Users/Shared/niandesklink-wireless-smooth ]; then /sbin/ifconfig awdl0 down; else /sbin/ifconfig awdl0 up; fi</string></array>
        <key>RunAtLoad</key><true/>
        <key>StartInterval</key><integer>3</integer>
        <key>ThrottleInterval</key><integer>1</integer>
        <key>WatchPaths</key><array><string>/Users/Shared</string></array>
        </dict></plist>
        """;

    private static string Header => $$"""
        set -eu
        PATH=/usr/bin:/bin:/usr/sbin:/sbin
        export PATH
        umask 077
        plist='{{PlistPath}}'
        service='{{ServiceTarget}}'
        flag='{{FlagPath}}'
        fail() { /usr/bin/printf '%s\n' "$1" >&2; exit 73; }
        safe_dir() {
            [ -d "$1" ] && [ ! -L "$1" ] || fail 'Unsafe system directory.'
            owner=$(/usr/bin/stat -f '%u' "$1")
            mode=$(/usr/bin/stat -f '%Lp' "$1")
            [ "$owner" = 0 ] && [ "$((0$mode & 022))" -eq 0 ] || fail 'Unsafe system directory permissions.'
        }
        safe_dir /Library
        safe_dir /Library/LaunchDaemons
        read_job() {
            job_status=0
            /bin/launchctl print "$service" >/dev/null 2>&1 || job_status=$?
            case "$job_status" in
                0) loaded=1 ;;
                113) loaded=0 ;;
                *) fail 'Cannot verify wireless system job.' ;;
            esac
        }
        read_disabled() {
            disabled_output=$(/bin/launchctl print-disabled system) || fail 'Cannot verify wireless disabled setting.'
            disabled=$(/usr/bin/printf '%s\n' "$disabled_output" | /usr/bin/awk '
                BEGIN { key="\"{{Label}}\""; value=0 }
                /^[[:space:]]*disabled services = \{/ { header++ }
                /^[[:space:]]*\}[[:space:]]*$/ { footer++ }
                $1 == key {
                    matches++
                    if (NF != 3 || $2 != "=>") invalid=1
                    else if ($3 == "disabled" || $3 == "true") value=1
                    else if ($3 != "enabled" && $3 != "false") invalid=1
                }
                END { if (header != 1 || footer != 1 || matches > 1 || invalid) exit 1; print value }
            ') || fail 'Cannot recognize wireless disabled setting.'
        }
        """;

    private const string Lock = """

        lock='/Library/LaunchDaemons/.com.nian.desktoptoolbox.wireless-smooth.lock'
        if [ ! -e "$lock" ] && [ ! -L "$lock" ]; then
            (set -C; : >"$lock") 2>/dev/null || true
        fi
        [ ! -L "$lock" ] && [ -f "$lock" ] || fail 'Unsafe wireless transaction lock.'
        [ "$(/usr/bin/stat -f '%u:%g:%Lp' "$lock")" = '0:0:600' ] || fail 'Unsafe wireless transaction lock permissions.'
        exec 9<>"$lock"
        /usr/bin/lockf -s -t 5 9 || fail 'Another wireless transaction is running.'
        """;

    internal static string ReadScript => Header + $$"""

        installed=0
        if [ -e "$plist" ] || [ -L "$plist" ]; then
            if [ ! -L "$plist" ] && [ -f "$plist" ] && /usr/bin/cmp -s "$plist" - <<'NIAN_WIRELESS_PLIST'
        {{Plist}}
        NIAN_WIRELESS_PLIST
            then installed=1; fi
        fi
        keep=0
        if [ -f "$flag" ]; then keep=1; fi
        read_job
        read_disabled
        if [ "$installed" -eq 0 ] && [ "$loaded" -eq 1 ]; then keep=1; fi
        /usr/bin/printf 'NIAN_WIRELESS_KEEP_V3:%s:%s:%s:%s\n' "$keep" "$installed" "$loaded" "$disabled"
        """ + "\n";

    internal static string EnableScript => Header + Lock + $$"""

        read_job
        if [ "$loaded" -eq 1 ]; then
            /bin/launchctl bootout "$service" || fail 'Cannot unload existing wireless job.'
        fi
        temporary=''
        cleanup() {
            outcome=$?
            trap - EXIT
            [ -z "$temporary" ] || /bin/rm -f "$temporary"
            exit "$outcome"
        }
        trap cleanup EXIT
        temporary=$(/usr/bin/mktemp '/Library/LaunchDaemons/.com.nian.desktoptoolbox.wireless-smooth.XXXXXX')
        /bin/cat >"$temporary" <<'NIAN_WIRELESS_PLIST'
        {{Plist}}
        NIAN_WIRELESS_PLIST
        /usr/sbin/chown 0:0 "$temporary"
        /bin/chmod 644 "$temporary"
        /usr/bin/plutil -lint "$temporary" >/dev/null
        /bin/rm -f "$plist"
        /bin/mv -f "$temporary" "$plist"
        temporary=''
        /bin/launchctl enable "$service"
        /bin/launchctl bootstrap system "$plist"
        read_job
        [ "$loaded" -eq 1 ] || fail 'Wireless system job did not load.'
        if [ -f "$flag" ]; then /sbin/ifconfig awdl0 down; else /sbin/ifconfig awdl0 up; fi
        """ + "\n";

    internal static MacWirelessCommandResult ParseReadResult(MacWirelessCommandResult result)
    {
        if (result.Unsupported || result.Cancelled || result.TimedOut || result.AuthorizationPending) return result;
        if (result.ExitCode != 0)
            return result with { KeepEnabled = null, Error = result.ExitCode == 73
                ? "自动保持配置异常，请检查系统任务。" : "自动保持状态未确认，请刷新重试。" };
        const string prefix = "NIAN_WIRELESS_KEEP_V3:";
        var value = result.Output.Trim();
        if (!value.StartsWith(prefix, StringComparison.Ordinal))
            return result with { KeepEnabled = null, Error = "无法识别自动保持状态，请刷新重试。" };
        var parts = value[prefix.Length..].Split(':');
        if (parts.Length != 4 || parts.Any(part => part != "0" && part != "1"))
            return result with { KeepEnabled = null, Error = "无法识别自动保持状态，请刷新重试。" };
        bool keep = parts[0] == "1", installed = parts[1] == "1", loaded = parts[2] == "1", disabled = parts[3] == "1";
        return result with
        {
            KeepEnabled = keep,
            SmoothKeep = keep,
            SmoothInstalled = installed,
            SmoothLoaded = loaded,
            SmoothDisabled = disabled,
        };
    }

    internal static string AppleScriptLiteral(string value) => "\"" + value.Replace("\\", "\\\\", StringComparison.Ordinal)
        .Replace("\"", "\\\"", StringComparison.Ordinal).Replace("\r", "\\r", StringComparison.Ordinal)
        .Replace("\n", "\\n", StringComparison.Ordinal) + "\"";
}
