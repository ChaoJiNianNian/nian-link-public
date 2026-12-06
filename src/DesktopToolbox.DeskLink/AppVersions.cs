using System;
using System.Reflection;

namespace DesktopToolbox.DeskLink;

/// <summary>Entry-assembly product version shared by the collaboration handshake.</summary>
public static class AppVersions
{
    public static string Current { get; } = Read();

    private static string Read()
    {
        try
        {
            var assembly = Assembly.GetEntryAssembly() ?? typeof(AppVersions).Assembly;
            var version = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                ?? assembly.GetName().Version?.ToString() ?? "0.0.0";
            var plus = version.IndexOf('+');
            return plus > 0 ? version[..plus] : version;
        }
        catch (Exception) { return "0.0.0"; }
    }

    /// <summary>Major mismatch is incompatible; minor mismatch is a soft warning.</summary>
    public static VersionCompatibility Compare(string? other)
    {
        if (string.IsNullOrWhiteSpace(other)) return VersionCompatibility.Unknown;
        var own = Parse(Current);
        var remote = Parse(other);
        if (own is null || remote is null) return VersionCompatibility.Unknown;
        if (own.Major != remote.Major) return VersionCompatibility.Incompatible;
        if (own.Minor != remote.Minor) return VersionCompatibility.NewerOrOlder;
        // 同一个 major.minor 内的补丁版本不一致也给软提示，避免新旧包混装悄悄工作。
        if (own.Build != remote.Build) return VersionCompatibility.NewerOrOlder;
        return VersionCompatibility.Compatible;
    }

    private static Version? Parse(string value)
    {
        var parts = value.Split('-', '+')[0].Split('.');
        if (parts.Length < 2) return null;
        if (!int.TryParse(parts[0], out var major) || !int.TryParse(parts[1], out var minor)) return null;
        var build = parts.Length > 2 && int.TryParse(parts[2], out var patch) ? patch : 0;
        return new Version(major, minor, build);
    }
}

public enum VersionCompatibility { Unknown, Compatible, NewerOrOlder, Incompatible }
