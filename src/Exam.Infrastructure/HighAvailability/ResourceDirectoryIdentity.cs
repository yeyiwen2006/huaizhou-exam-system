using System.Runtime.InteropServices;
using Exam.Infrastructure.ServiceManagement;
using Microsoft.Win32.SafeHandles;

namespace Exam.Infrastructure.HighAvailability;

internal static class ResourceDirectoryIdentity
{
    // The path can refer to a new directory while a watcher still follows the old object.
    // Reading its identity is constant cost, independent of the number of exam resources.
    internal static string Read(string path)
    {
        if (OperatingSystem.IsLinux())
        {
            // Birth times can be missing or identical, and ctime changes on rename.
            const uint inode = 0x100, basicStats = 0x7ff;
            if (Statx(-100, path, 0x100, basicStats, out var stat) != 0 ||
                (stat.Mask & inode) == 0 || (stat.Mode & 0xf000) != 0x4000)
                throw new IOException("无法核实 Linux 资源目录的设备号和 inode。");
            return $"{stat.DeviceMajor:X8}:{stat.DeviceMinor:X8}:{stat.Inode:X16}";
        }
        if (!OperatingSystem.IsWindows())
            return Directory.GetCreationTimeUtc(path).Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture);
        using var handle = CreateFile(PathBoundary.Win32Path(path), 0, FileShare.ReadWrite | FileShare.Delete, IntPtr.Zero, 3, 0x02000000, IntPtr.Zero);
        if (handle.IsInvalid || !GetFileInformationByHandle(handle, out var info))
            throw new IOException("无法核实资源目录身份。", Marshal.GetExceptionForHR(Marshal.GetHRForLastWin32Error()));
        return $"{info.Volume:X8}:{info.IndexHigh:X8}{info.IndexLow:X8}";
    }

    // Linux statx has a common ABI on x86-64 and arm64.
    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct LinuxStat
    {
        [FieldOffset(0)] public uint Mask;
        [FieldOffset(28)] public ushort Mode;
        [FieldOffset(32)] public ulong Inode;
        [FieldOffset(136)] public uint DeviceMajor;
        [FieldOffset(140)] public uint DeviceMinor;
    }

    [DllImport("libc", EntryPoint = "statx", SetLastError = true)]
    private static extern int Statx(int dirfd, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags, uint mask, out LinuxStat stat);

    [StructLayout(LayoutKind.Sequential)]
    private struct Information
    {
        public uint Attributes, CreationLow, CreationHigh, AccessLow, AccessHigh, WriteLow, WriteHigh,
            Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string path, uint access, FileShare share,
        IntPtr security, uint disposition, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out Information information);
}
