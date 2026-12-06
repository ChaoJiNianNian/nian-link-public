#if PEER_LOCAL_REVOCATION_RESEARCH
using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using DesktopToolbox.Core;
using DesktopToolbox.DeskLink;
using Microsoft.Win32.SafeHandles;

namespace NianLink.MultiDevice;

// Synthetic experiment only: does not stop a session, archive trust, clean up or
// authorize new pairing. This file is included only by the isolated test project.
internal static class PeerLocalRevocationResearch
{
    // Synthetic UI-owner model only. The delegate must eventually be wired to
    // the actual UI owner under the same lifecycle gate; no product calls this.
    internal static Task<bool> PublishWithOwnerForResearchAsync(string root, PeerInvitationStore store,
        PeerInvitationStore.LocalRevocationReview review, PeerConnectionLifecycle lifecycle,
        Func<WindowsPeerLink?> currentOwner, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows()) return Task.FromResult(false);
        return lifecycle.RunPairingCommitResearchAsync(async tryCommit =>
        {
            var owner = currentOwner();
            if (owner is null || !await store.IsCurrentWindowsProfileReviewForResearchAsync(root, review, ct)) return false;
            using var trust = DataDirectoryLease.Acquire(Path.Combine(root, "client", "trust"));
            using var keyboard = DataDirectoryLease.Acquire(Path.Combine(root, "client", "keyboard"));
            if (!trust.Exists || !keyboard.Exists) return false;
            await using var stopped = await owner.AcquireStoppedResearchLeaseAsync(keyboard.DirectoryPath, ct);
            if (stopped is null) return false;
            using var session = OpenSessionLock(Path.Combine(keyboard.DirectoryPath, ".session.lock"));
            if (!await store.IsCurrentWindowsProfileReviewForResearchAsync(root, review, ct)) return false;
            return await store.PublishLocalRevocationMarkerWithCommitForResearchAsync(review, action =>
            {
                var sameOwner = false;
                var accepted = tryCommit(() =>
                {
                    if (!ReferenceEquals(currentOwner(), owner)) return;
                    sameOwner = true;
                    action();
                });
                return accepted && sameOwner;
            }, ct);
        });
    }

    internal static async Task<bool> PublishWithLeasesAsync(string root, PeerInvitationStore store,
        PeerInvitationStore.LocalRevocationReview review, PeerConnectionLifecycle lifecycle, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows()) return false;
        using var pairing = lifecycle.TryBeginPairing();
        if (pairing is null) return false;
        using var trust = DataDirectoryLease.Acquire(Path.Combine(root, "client", "trust"));
        using var keyboard = DataDirectoryLease.Acquire(Path.Combine(root, "client", "keyboard"));
        if (!trust.Exists || !keyboard.Exists) return false;
        using var session = OpenSessionLock(Path.Combine(keyboard.DirectoryPath, ".session.lock"));
        if (!await store.IsCurrentWindowsProfileReviewForResearchAsync(root, review, ct).ConfigureAwait(false)) return false;
        // The lifecycle lease excludes starts, but does not prove an already
        // running owned connection stopped. No publication until a real stopped
        // capability is supplied by the owner and checked while this lease lives.
        return false;
    }

    private static SafeFileHandle OpenSessionLock(string path)
    {
        var handle = CreateFileW(path, 0xC0000000, 0, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastWin32Error(); handle.Dispose();
            throw new IOException("Unable to acquire the keyboard session lock.", new Win32Exception(error));
        }
        if (!GetFileInformationByHandle(handle, out var info))
        {
            var error = Marshal.GetLastWin32Error(); handle.Dispose();
            throw new IOException("Unable to inspect the keyboard session lock.", new Win32Exception(error));
        }
        if ((info.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
        {
            handle.Dispose();
            throw new IOException("The keyboard session lock must be an ordinary file.");
        }
        return handle;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ByHandleFileInformation
    {
        public FileAttributes Attributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME CreationTime, LastAccessTime, LastWriteTime;
        public uint VolumeSerialNumber, FileSizeHigh, FileSizeLow, NumberOfLinks, FileIndexHigh, FileIndexLow;
    }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out ByHandleFileInformation information);
}
#endif
