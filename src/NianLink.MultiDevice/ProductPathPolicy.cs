using System;
using System.IO;
using System.Runtime.InteropServices;
using DesktopToolbox.Core;

namespace NianLink.MultiDevice;

// Product data is tied to a role, not to an installation path or build ID.
// Test and legacy profiles are never adopted or migrated by this policy.
internal static class ProductPathPolicy
{
    internal static string ProfileRoot => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NianLinkProduct", "Profiles");

    internal static bool TryResolveUnderRoot(string[] args, string profileRoot, string appDirectory,
        AutomaticPackageRole role, out string[] resolved)
    {
        resolved = Array.Empty<string>();
        try
        {
            if (args.Length != 1 || args[0] != "--product" || role is not (AutomaticPackageRole.Host or AutomaticPackageRole.Peer) ||
                !Path.IsPathFullyQualified(profileRoot) || !Path.IsPathFullyQualified(appDirectory)) return false;
            var root = Path.GetFullPath(profileRoot);
            var app = Path.TrimEndingDirectorySeparator(Path.GetFullPath(appDirectory));
            var profile = Path.Combine(root, role.ToString());
            var engine = Path.GetFullPath(Path.Combine(app, "..", "Keyboard", "deskflow-core.exe"));
            if (!File.Exists(engine) || !NoLinks(app) || !NoLinks(engine) || !NoLinks(profile)) return false;
            resolved = [profile, engine, "--product"];
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return false; }
    }

    // Returns a pinned lease on every profile ancestor for the application lifetime.
    internal static DataDirectoryLease ClaimUnderRoot(string root, AutomaticPackageRole role)
    {
        if (role is not (AutomaticPackageRole.Host or AutomaticPackageRole.Peer) || !Path.IsPathFullyQualified(root))
            throw new ArgumentException("产品资料目录无效。");
        using var rootLease = DataDirectoryLease.Acquire(root, createIfMissing: true);
        var profile = Path.Combine(Path.GetFullPath(root), role.ToString());
        var owner = Path.Combine(profile, ".product-owner");
        var expected = "NianLinkProduct:" + role;
        if (!Directory.Exists(profile))
        {
            if (!OperatingSystem.IsWindows() || !CreateDirectoryW(profile, IntPtr.Zero))
                throw new IOException("无法创建产品资料目录。");
            using var createdLease = DataDirectoryLease.Acquire(profile);
            if (!createdLease.Exists) throw new IOException("无法确认产品资料目录。");
            using var stream = new FileStream(owner, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            using var writer = new StreamWriter(stream, new System.Text.UTF8Encoding(false));
            writer.Write(expected);
        }
        var lease = DataDirectoryLease.Acquire(profile);
        try
        {
            if (!lease.Exists || !File.Exists(owner) || !NoLinks(owner) || File.ReadAllText(owner) != expected)
                throw new IOException("资料目录已存在但不属于此产品，未修改原有文件。");
            return lease;
        }
        catch { lease.Dispose(); throw; }
    }

    private static bool NoLinks(string path)
    {
        for (string? current = Path.GetFullPath(path); current is not null; current = Path.GetDirectoryName(current))
        {
            try { if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) return false; }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
        return true;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateDirectoryW(string path, IntPtr securityAttributes);
}
