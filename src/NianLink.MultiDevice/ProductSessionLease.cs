using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using DesktopToolbox.Core;
using Microsoft.Win32.SafeHandles;

namespace NianLink.MultiDevice;

// Held by app and installer for their entire lifetime. Unlike a Local mutex,
// this protects the same user's product across Windows logon sessions.
internal sealed class ProductSessionLease : IDisposable
{
    private readonly DataDirectoryLease directory;
    private readonly SafeFileHandle file;
    private ProductSessionLease(DataDirectoryLease directory, SafeFileHandle file) { this.directory = directory; this.file = file; }

    internal static ProductSessionLease Acquire(string root, AutomaticPackageRole role)
    {
        if (!OperatingSystem.IsWindows() || !Path.IsPathFullyQualified(root) || role is not (AutomaticPackageRole.Host or AutomaticPackageRole.Peer))
            throw new ArgumentException("产品锁目录无效。");
        var directory = DataDirectoryLease.Acquire(root, createIfMissing: true);
        SafeFileHandle? file = null;
        try
        {
            var path = Path.Combine(Path.GetFullPath(root), role + ".lock");
            // OPEN_REPARSE_POINT checks the file itself rather than following a link.
            // Share mode zero also prevents deletion/renaming until this handle closes.
            file = CreateFileW(path, 0xC0000000, 0, IntPtr.Zero, 4, 0x00200080, IntPtr.Zero);
            if (file.IsInvalid) throw new IOException("无法独占产品锁，请关闭正在运行的年年互联或安装程序。", new Win32Exception(Marshal.GetLastWin32Error()));
            if (!GetFileInformationByHandle(file, out var info))
                throw new IOException("无法检查产品锁。", new Win32Exception(Marshal.GetLastWin32Error()));
            if ((info.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
                throw new IOException("产品锁必须是普通文件。");
            return new ProductSessionLease(directory, file);
        }
        catch { file?.Dispose(); directory.Dispose(); throw; }
    }

    public void Dispose() { file.Dispose(); directory.Dispose(); }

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
