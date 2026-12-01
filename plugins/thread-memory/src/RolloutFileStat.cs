using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace ThreadMemoryHook;

internal readonly partial record struct RolloutFileStat(
    long Length, Int128 ModifiedNanoseconds, ulong Device, UInt128 Inode)
{
    private const long UnixEpochFileTime = 116444736000000000L;
    private const int FileIdInfoClass = 18;

    internal static RolloutFileStat Capture(FileStream stream)
    {
        SafeFileHandle handle = stream.SafeFileHandle;
        if (!GetFileInformationByHandle(handle, out HandleInfo info))
        {
            throw new IOException("Could not read the rollout file's metadata.",
                new Win32Exception(Marshal.GetLastPInvokeError()));
        }

        long length = checked((long)(((ulong)info.SizeHigh << 32) | info.SizeLow));
        Int128 modified = ((Int128)info.LastWriteTime.Value - UnixEpochFileTime) * 100;
        // Modern CPython exposes the volume serial and full 128-bit FILE_ID_INFO.
        if (GetFileInformationByHandleEx(handle, FileIdInfoClass, out FileIdInfo id, 24))
        {
            return new RolloutFileStat(length, modified, id.Device, ((UInt128)id.IdHigh << 64) | id.IdLow);
        }

        ulong inode = ((ulong)info.IdHigh << 32) | info.IdLow;
        return new RolloutFileStat(length, modified, info.Device, inode);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileTime
    {
        public uint Low;
        public uint High;
        public readonly ulong Value => ((ulong)High << 32) | Low;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HandleInfo
    {
        public uint Attributes;
        public FileTime CreationTime;
        public FileTime LastAccessTime;
        public FileTime LastWriteTime;
        public uint Device;
        public uint SizeHigh;
        public uint SizeLow;
        public uint LinkCount;
        public uint IdHigh;
        public uint IdLow;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileIdInfo
    {
        public ulong Device;
        public ulong IdLow;
        public ulong IdHigh;
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetFileInformationByHandle(SafeFileHandle handle, out HandleInfo info);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetFileInformationByHandleEx(
        SafeFileHandle handle, int informationClass, out FileIdInfo info, uint size);
}
