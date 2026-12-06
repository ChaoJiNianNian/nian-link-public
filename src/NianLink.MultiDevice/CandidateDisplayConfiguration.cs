using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using DesktopToolbox.Core;
using DesktopToolbox.Windows.DeskSwitch;

namespace NianLink.MultiDevice;

// This writer only prepares a candidate profile. The caller must hold the same
// operation guard as the display bridge, and establish actual screen visibility.
internal sealed class CandidateDisplayConfiguration
{
    private const string Owner = "nian-link-display-candidate-v1";
    private readonly string profile, role, localName, remoteName, monitor;
    private readonly uint source;
    private readonly HashSet<uint> approvedInputs;

    internal CandidateDisplayConfiguration(string profile, string profileRoot, string role,
        string localName, string remoteName, string monitor, uint source, IEnumerable<uint> approvedInputs)
    {
        if (!Path.IsPathFullyQualified(profile) || !Path.IsPathFullyQualified(profileRoot))
            throw new ArgumentException("候选资料目录必须使用绝对路径。");
        this.profile = Path.TrimEndingDirectorySeparator(Path.GetFullPath(profile));
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(profileRoot));
        var name = Path.GetFileName(this.profile);
        if (!string.Equals(Path.GetDirectoryName(this.profile), root, StringComparison.OrdinalIgnoreCase) ||
            name.Length != 37 || !name.StartsWith("test-", StringComparison.Ordinal) ||
            name.Substring(5).Any(c => !(c >= '0' && c <= '9' || c >= 'a' && c <= 'f')))
            throw new ArgumentException("候选资料目录不符合隔离要求。");
        if (role is not ("host" or "peer")) throw new ArgumentException("候选设备角色无效。", nameof(role));
        this.role = role;
        this.localName = localName;
        this.remoteName = remoteName;
        this.monitor = monitor;
        this.source = source;
        this.approvedInputs = new HashSet<uint>(approvedInputs ?? throw new ArgumentNullException(nameof(approvedInputs)));
        if (this.approvedInputs.Any(value => value is 0 or > 255) || !this.approvedInputs.Contains(source))
            throw new ArgumentException("已核对的显示器输入无效。", nameof(approvedInputs));
    }

    internal async Task<string> PrepareAsync(string requestedMonitor, uint target, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!string.Equals(monitor, requestedMonitor, StringComparison.Ordinal) || !approvedInputs.Contains(target) || target == source)
            throw new InvalidOperationException("显示器或输入源与已核对信息不一致。");
        var settings = new DeskSwitchSettings { LocalName = localName, RemoteName = remoteName,
            MonitorId = monitor, LocalInput = source, RemoteInput = target, LinkDisplay = true, ClipboardEnabled = false }.Validate();
        using var profileLease = DataDirectoryLease.Acquire(profile);
        if (!profileLease.Exists) throw new InvalidOperationException("候选资料目录不存在。");
        var profileOwner = Path.Combine(profile, ".discovery-owner");
        RequireRegularFile(profileOwner);
        if (!string.Equals(File.ReadAllText(profileOwner), Path.GetFileName(profile).Substring(5), StringComparison.Ordinal))
            throw new InvalidDataException("候选资料目录归属校验失败。");
        var container = Path.Combine(profile, "display-link-candidate");
        using var containerLease = DataDirectoryLease.Acquire(container, createIfMissing: true);
        var directory = Path.Combine(container, role);
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        bool created = CreateDirectoryW(directory, IntPtr.Zero);
        if (!created && Marshal.GetLastWin32Error() != 183) throw new IOException("无法建立候选显示器配置目录。");
        using var directoryLease = DataDirectoryLease.Acquire(directory);
        if (!directoryLease.Exists) throw new IOException("候选显示器配置目录不可用。");
        var owner = Path.Combine(directory, ".owner");
        if (created)
        {
            using var file = new FileStream(owner, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            using var writer = new StreamWriter(file, new UTF8Encoding(false));
            writer.Write(Owner);
        }
        RequireRegularFile(owner);
        if (!string.Equals(File.ReadAllText(owner), Owner, StringComparison.Ordinal))
            throw new InvalidDataException("候选显示器配置目录归属校验失败。");
        var destination = Path.Combine(directory, "desk-switch.json");
        if (File.Exists(destination)) RequireRegularFile(destination);
        var temp = Path.Combine(directory, ".desk-switch-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            await using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, true))
                await JsonSerializer.SerializeAsync(file, settings, new JsonSerializerOptions(JsonSerializerDefaults.Web), ct);
            ct.ThrowIfCancellationRequested();
            File.Move(temp, destination, overwrite: true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
        return destination;
    }

    private static void RequireRegularFile(string path)
    {
        var attributes = File.GetAttributes(path);
        if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
            throw new InvalidDataException("候选配置文件不能是链接或目录。");
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateDirectoryW(string path, IntPtr securityAttributes);
}
