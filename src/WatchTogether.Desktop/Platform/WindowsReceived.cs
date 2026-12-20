using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace WatchTogether.Desktop;

internal static class WindowsReceived
{
    internal static bool Delete(SafeFileHandle handle)
    {
        byte delete = 1;
        return SetFileInformationByHandle(handle, FileDispositionInfo, ref delete, 1);
    }

    private const uint GenericRead = 0x80000000;
    private const uint DeleteAccess = 0x00010000;
    private const uint OpenExisting = 3;
    private const uint OpenReparsePoint = 0x00200000;
    private const int FileDispositionInfo = 4;

    // Sharing reads only prevents concurrent writes and renames while this handle is open.
    internal static SafeFileHandle Open(string path, bool delete) =>
        CreateFileW(path, GenericRead | (delete ? DeleteAccess : 0),
            FileShare.Read, IntPtr.Zero, OpenExisting, OpenReparsePoint, IntPtr.Zero);

    internal static bool Inspect(SafeFileHandle handle, string path, long size, out OwnedIdentity owned)
    {
        owned = default;
        if (handle.IsInvalid || !GetFileInformationByHandle(handle, out var info) ||
            info.Links != 1 || (info.Attributes & (uint)(FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0 ||
            (((ulong)info.SizeHigh << 32) | info.SizeLow) != (ulong)size)
            return false;

        var resolved = new StringBuilder(32768);
        var length = GetFinalPathNameByHandleW(handle, resolved, (uint)resolved.Capacity, 0);
        if (length == 0 || length >= resolved.Capacity)
            return false;

        var normalized = resolved.ToString();
        if (normalized.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
            normalized = @"\\" + normalized[8..];
        else if (normalized.StartsWith(@"\\?\", StringComparison.Ordinal))
            normalized = normalized[4..];

        if (!StringComparer.OrdinalIgnoreCase.Equals(normalized, path))
            return false;

        owned = new OwnedIdentity(info.Volume, ((ulong)info.IndexHigh << 32) | info.IndexLow,
            ((long)info.CreationHigh << 32) | info.CreationLow);
        return true;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInformation
    {
        public uint Attributes, CreationLow, CreationHigh, AccessLow, AccessHigh, WriteLow, WriteHigh;
        public uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share,
        IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll")]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out FileInformation information);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle file, StringBuilder path,
        uint size, uint flags);

    [DllImport("kernel32.dll")]
    private static extern bool SetFileInformationByHandle(SafeFileHandle file, int informationClass,
        ref byte information, uint size);
}
