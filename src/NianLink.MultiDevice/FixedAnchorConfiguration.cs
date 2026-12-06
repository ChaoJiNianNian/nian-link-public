#if DISPLAY_LINK_CANDIDATE
using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using DesktopToolbox.Core;
using DesktopToolbox.DeskLink;
using DesktopToolbox.Windows.DeskSwitch;

namespace NianLink.MultiDevice;

// One fresh, private file per candidate. It never replaces a previous setup.
internal sealed class FixedAnchorConfiguration
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly string directory, path;
    private readonly DeskSwitchSettings expected;
    private FixedAnchorConfiguration(string directory, string path, DeskSwitchSettings expected)
    { this.directory = directory; this.path = path; this.expected = expected; }

    internal static async Task<FixedAnchorConfiguration> CreateAsync(string profile, string profileRoot, CandidateAnchorMapping mapping, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(mapping);
        // Reuse the candidate's profile, input and role validation without using its updating writer.
        _ = new CandidateDisplayConfiguration(profile, profileRoot, "host", mapping.Host, mapping.Peer,
            mapping.MonitorId, mapping.HostInput, [mapping.HostInput, mapping.PeerInput]);
        var settings = new DeskSwitchSettings { LocalName = mapping.Host, RemoteName = mapping.Peer, MonitorId = mapping.MonitorId,
            LocalInput = mapping.HostInput, RemoteInput = mapping.PeerInput, LinkDisplay = true, ClipboardEnabled = false }.Validate();
        using var profileLease = DataDirectoryLease.Acquire(profile);
        if (!profileLease.Exists) throw new InvalidOperationException("测试资料目录不存在。");
        var marker = Path.Combine(profile, ".discovery-owner");
        if ((File.GetAttributes(marker) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0 ||
            File.ReadAllText(marker) != Path.GetFileName(profile).Substring(5))
            throw new InvalidDataException("测试资料目录归属校验失败。");
        ct.ThrowIfCancellationRequested();
        var directory = Path.Combine(profile, "display-anchor-" + Guid.NewGuid().ToString("N"));
        if (!CreateDirectoryW(directory, IntPtr.Zero)) throw new IOException("无法创建独立显示器配置目录。");
        using var lease = DataDirectoryLease.Acquire(directory);
        if (!lease.Exists) throw new IOException("显示器配置目录不可用。");
        var path = Path.Combine(directory, "desk-switch.json");
        await using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, true))
            await JsonSerializer.SerializeAsync(output, settings, Json, ct).ConfigureAwait(false);
        return new(directory, path, settings);
    }

    // Keep directory and file handles until the bridge task reaches a terminal result.
    internal async Task<HeldFile> HoldAsync(CancellationToken ct)
    {
        var lease = DataDirectoryLease.Acquire(directory);
        try
        {
            if (!lease.Exists || (File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                throw new InvalidDataException("显示器配置不可用。");
            var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, true);
            try
            {
                if (stream.Length > 16384 || await JsonSerializer.DeserializeAsync<DeskSwitchSettings>(stream, Json, ct).ConfigureAwait(false) != expected)
                    throw new InvalidDataException("显示器配置与已确认接口不一致。");
                return new HeldFile(path, lease, stream);
            }
            catch { stream.Dispose(); throw; }
        }
        catch { lease.Dispose(); throw; }
    }

    internal sealed class HeldFile(string path, DataDirectoryLease lease, FileStream stream) : IDisposable
    {
        internal string Path => path;
        public void Dispose() { stream.Dispose(); lease.Dispose(); }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateDirectoryW(string path, IntPtr securityAttributes);
}
#endif
