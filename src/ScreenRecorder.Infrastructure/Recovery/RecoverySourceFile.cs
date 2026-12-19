// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace ScreenRecorder.Infrastructure.Recovery;

/// <summary>Volatile preview identity only. Never substitutes for an export or recovery fingerprint.</summary>
public readonly record struct PreviewSourceStamp(ulong Device, ulong File, long Size,
    long Write, long WriteNs, long Change, long ChangeNs, long Created, long CreatedNs)
{
    public static PreviewSourceStamp? Read(FileStream source) => RecoverySourceFile.ReadStamp(source.SafeFileHandle);
}

internal static class RecoverySourceFile
{
    internal static FileStream FromUnixHandle(SafeFileHandle handle)
    {
        try { ValidateUnixHandle(handle); return new FileStream(handle, FileAccess.Read); }
        catch { handle.Dispose(); throw; }
    }

    internal static void ValidateUnixHandle(SafeFileHandle handle)
    {
        var valid = OperatingSystem.IsMacOS()
            ? fstat(handle, out var mac) == 0 && (mac.Mode & 0xF000) == 0x8000 && mac.Links == 1
            : statx(handle, "", 0x1000, 0x5, out var linux) == 0 && (linux.Mask & 5) == 5 && (linux.Mode & 0xF000) == 0x8000 && linux.Links == 1;
        if (!valid) throw new InvalidDataException("Session file must be regular and singly linked.");
    }
    // Validate the opened object, not only its name. Keep this handle until the
    // private snapshot is finished, so a later rename cannot redirect the copy.
    public static FileStream Open(string path, bool shareWrite = false)
    {
        SafeFileHandle handle;
        if (OperatingSystem.IsMacOS())
        {
            var fd = open(path, 0x100 | 0x4); // O_NOFOLLOW | O_NONBLOCK | O_RDONLY
            if (fd < 0) throw new IOException("Cannot safely open recovery source.");
            handle = new SafeFileHandle((IntPtr)fd, ownsHandle: true);
            if (fstat(handle, out var info) != 0 || (info.Mode & 0xF000) != 0x8000 || info.Links != 1)
            {
                handle.Dispose();
                throw new InvalidDataException("Recovery source must be a regular, singly linked file.");
            }
        }
        else if (OperatingSystem.IsWindows())
        {
            handle = CreateFile(path, 0x80000000, shareWrite ? 3u : 1u, IntPtr.Zero, 3, 0x00200000, IntPtr.Zero);
            if (handle.IsInvalid && Marshal.GetLastWin32Error() is 2 or 3)
            { handle.Dispose(); throw new FileNotFoundException("Session file does not exist.", path); }
            if (handle.IsInvalid || !GetFileInformationByHandle(handle, out var info) ||
                (info.Attributes & (0x400u | 0x10u)) != 0 || info.Links != 1)
            {
                handle.Dispose();
                throw new InvalidDataException("Recovery source must be a regular, singly linked file.");
            }
        }
        else if (OperatingSystem.IsLinux())
        {
            // Linux is also used by the repository's media-test CI job.
            var fd = open(path, 0x20000 | 0x800); // O_NOFOLLOW | O_NONBLOCK
            if (fd < 0) throw new IOException("Cannot safely open recovery source.");
            handle = new SafeFileHandle((IntPtr)fd, ownsHandle: true);
            if (statx(handle, "", 0x1000, 0x5, out var info) != 0 ||
                (info.Mask & 0x5) != 0x5 || (info.Mode & 0xF000) != 0x8000 || info.Links != 1)
            {
                handle.Dispose();
                throw new InvalidDataException("Recovery source must be a regular, singly linked file.");
            }
        }
        else
        {
            throw new PlatformNotSupportedException("Safe recovery is supported on macOS and Windows.");
        }
        return new FileStream(handle, FileAccess.Read);
    }

    // Both handles must stay open through the comparison. A matching name
    // or byte count is insufficient if a staged file has been replaced.
    internal static bool SameFile(SafeFileHandle first, SafeFileHandle second)
    {
        if (OperatingSystem.IsWindows())
            return GetFileInformationByHandle(first, out var a) && GetFileInformationByHandle(second, out var b)
                && (a.Volume, a.IndexHigh, a.IndexLow) == (b.Volume, b.IndexHigh, b.IndexLow);
        if (OperatingSystem.IsMacOS())
            return fstat(first, out var x) == 0 && fstat(second, out var y) == 0
                && (x.Device, x.Inode) == (y.Device, y.Inode);
        const uint inode = 0x100; // STATX_INO via AT_EMPTY_PATH
        return OperatingSystem.IsLinux() && statx(first, "", 0x1000, inode, out var l) == 0
            && statx(second, "", 0x1000, inode, out var r) == 0 && (l.Mask & r.Mask & inode) != 0
            && (l.DeviceMajor, l.DeviceMinor, l.Inode) == (r.DeviceMajor, r.DeviceMinor, r.Inode);
    }

    internal static PreviewSourceStamp? ReadStamp(SafeFileHandle handle)
    {
        if (OperatingSystem.IsMacOS() && fstat(handle, out var m) == 0 && m.Links == 1 && m.Inode != 0)
            return new((uint)m.Device, m.Inode, m.Size, m.Write, m.WriteNs, m.Change, m.ChangeNs, m.Birth, m.BirthNs);
        const uint fields = 0x3c4; // STATX_NLINK | MTIME | CTIME | INO | SIZE
        if (OperatingSystem.IsLinux() && statx(handle, "", 0x1000, fields, out var l) == 0 &&
            (l.Mask & fields) == fields && l.Links == 1 && l.Inode != 0)
            return new(((ulong)l.DeviceMajor << 32) | l.DeviceMinor, l.Inode, l.Size, l.Write,
                l.WriteNs, l.Change, l.ChangeNs, 0, 0);
        if (OperatingSystem.IsWindows() && GetFileInformationByHandle(handle, out var w) && w.Links == 1 &&
            (w.IndexHigh | w.IndexLow) != 0 && GetFileInformationByHandleEx(handle, 0, out var b, 40) && b.Change > 0)
            return new(w.Volume, ((ulong)w.IndexHigh << 32) | w.IndexLow, ((long)w.SizeHigh << 32) | w.SizeLow,
                b.Write, 0, b.Change, 0, b.Creation, 0);
        return null;
    }

    [StructLayout(LayoutKind.Sequential, Size = 40)]
    private struct WindowsBasicInfo
    {
        public long Creation, Access, Write, Change;
        public uint Attributes;
    }
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int kind, out WindowsBasicInfo basic, uint size);

    // Darwin's public 64-bit struct stat layout (arm64 and x86_64).
    [StructLayout(LayoutKind.Explicit, Size = 144)]
    private struct MacStat
    {
        [FieldOffset(0)] public int Device;
        [FieldOffset(4)] public ushort Mode;
        [FieldOffset(6)] public ushort Links;
        [FieldOffset(8)] public ulong Inode;
        [FieldOffset(48)] public long Write;
        [FieldOffset(56)] public long WriteNs;
        [FieldOffset(64)] public long Change;
        [FieldOffset(72)] public long ChangeNs;
        [FieldOffset(80)] public long Birth;
        [FieldOffset(88)] public long BirthNs;
        [FieldOffset(96)] public long Size;
    }
    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct LinuxStatx
    {
        [FieldOffset(0)] public uint Mask;
        [FieldOffset(16)] public uint Links;
        [FieldOffset(28)] public ushort Mode;
        [FieldOffset(32)] public ulong Inode;
        [FieldOffset(40)] public long Size;
        [FieldOffset(96)] public long Change;
        [FieldOffset(104)] public uint ChangeNs;
        [FieldOffset(112)] public long Write;
        [FieldOffset(120)] public uint WriteNs;
        [FieldOffset(136)] public uint DeviceMajor;
        [FieldOffset(140)] public uint DeviceMinor;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct WindowsFileInfo
    {
        public uint Attributes, CreationLow, CreationHigh, AccessLow, AccessHigh,
            WriteLow, WriteHigh, Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }
    [DllImport("libc", SetLastError = true)]
    private static extern int open(string path, int flags);
    [DllImport("libc", SetLastError = true)]
    private static extern int fstat(SafeFileHandle handle, out MacStat stat);
    [DllImport("libc", SetLastError = true)]
    private static extern int statx(SafeFileHandle directory, string path, int flags, uint mask, out LinuxStatx stat);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "CreateFileW", SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out WindowsFileInfo info);
}
