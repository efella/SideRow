using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;

namespace WatchTogether.Desktop;

internal static class MacFileOperations
{
    // Darwin arm64 struct stat (64-bit inode ABI).
    [StructLayout(LayoutKind.Explicit, Size = 144)]
    struct Stat
    {
        [FieldOffset(0)] public uint Device;
        [FieldOffset(4)] public ushort Mode;
        [FieldOffset(6)] public ushort Links;
        [FieldOffset(8)] public ulong Inode;
        [FieldOffset(48)] public long Modified;
        [FieldOffset(56)] public long ModifiedNs;
        [FieldOffset(80)] public long Birth;
        [FieldOffset(88)] public long BirthNs;
        [FieldOffset(96)] public long Size;
        public readonly bool Regular => (Mode & 0xf000) == 0x8000;
        public readonly string Id => $"{Device:X8}{Inode:X16}-{Size:X16}-{Modified:X16}{ModifiedNs:X8}";
    }

    [DllImport("libc")] static extern int lstat(string path, out Stat info);
    [DllImport("libc")] static extern int fstat(SafeFileHandle handle, out Stat info);
    [DllImport("libc")] static extern int open(string path, int flags);
    [DllImport("libc", SetLastError = true)] static extern int link(string source, string backup);
    [DllImport("libc", SetLastError = true)] static extern int rename(string from, string to);
    [DllImport("libc", SetLastError = true)] static extern int renamex_np(string from, string to, uint flags);
    [DllImport("libc", SetLastError = true)] static extern int kill(int pid, int signal);

    internal static string Identity(string path)
    {
        if (lstat(path, out var info) != 0 || !info.Regular || info.Links != 1)
            throw new IOException("Expected an unshared regular file.");
        return info.Id;
    }

    internal static SafeFileHandle Open(string path)
    {
        const int NoFollowAny = 0x20000000, CloseOnExec = 0x01000000, NonBlocking = 4;
        return new SafeFileHandle(open(path, NoFollowAny | CloseOnExec | NonBlocking), true);
    }

    internal static bool Inspect(SafeFileHandle handle, string path, long size, out OwnedIdentity identity)
    {
        identity = default;
        if (handle.IsInvalid || fstat(handle, out var file) != 0 || !file.Regular || file.Links != 1 ||
            file.Size != size || lstat(path, out var named) != 0 || !named.Regular || named.Id != file.Id)
            return false;
        identity = new(file.Device, file.Inode, file.Birth * 1_000_000_000 + file.BirthNs);
        return true;
    }

    internal static bool Delete(SafeFileHandle handle, string path, long size)
    {
        // Isolate the name before unlinking. Never delete a late substitute.
        var staged = Path.Combine(Path.GetDirectoryName(path)!, ".subbs-" + Guid.NewGuid().ToString("N"));
        if (!Inspect(handle, path, size, out _) || renamex_np(path, staged, Exclusive) != 0) return false;
        try
        {
            if (Inspect(handle, staged, size, out _))
            {
                File.Delete(staged);
                return true;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        Move(staged, path, false);
        return false;
    }

    const uint Exclusive = 4; // RENAME_EXCL
    static void Move(string from, string to, bool replace)
    {
        if ((replace ? rename(from, to) : renamex_np(from, to, Exclusive)) != 0)
            throw new IOException($"Could not rename {from} to {to} (errno {Marshal.GetLastPInvokeError()}).");
    }

    internal static void Swap(ReplacementJournal tx)
    {
        if (tx.Same)
        {
            // Hard-link the original inode in the same directory before atomic replacement.
            if (link(tx.Source, tx.Backup) != 0)
                throw new IOException($"Cannot back up original (errno {Marshal.GetLastPInvokeError()}).");
            if (!LinkedBackup(tx)) throw new IOException("Source changed during backup.");
        }
        else Move(tx.Source, tx.Backup, false);
        Move(tx.Temp, tx.Target, tx.Same);
        File.SetAttributes(tx.Target, tx.Attributes);
    }

    static bool LinkedBackup(ReplacementJournal tx) =>
        lstat(tx.Source, out var a) == 0 && lstat(tx.Backup, out var b) == 0 &&
        a.Regular && b.Regular && a.Links == 2 && b.Links == 2 && a.Id == tx.OriginalId && b.Id == a.Id;

    internal static void Rollback(ReplacementJournal tx)
    {
        if (!Path.Exists(tx.Backup)) return;
        if (tx.Same && LinkedBackup(tx))
        {
            // Interrupted after link but before rename.
            File.Delete(tx.Backup);
            return;
        }
        if (Identity(tx.Backup) != tx.OriginalId) throw new IOException("Backup changed.");
        var replace = Path.Exists(tx.Target) && Identity(tx.Target) == tx.OutputId;
        if (!tx.Same && replace) Move(tx.Target, tx.Temp, false);
        Move(tx.Backup, tx.Source, tx.Same && replace);
    }

    internal static bool Alive(int pid) => pid > 0 && (kill(pid, 0) == 0 || Marshal.GetLastPInvokeError() == 1);

    sealed class Reservation(FileStream stream) : IDisposable
    {
        public void Dispose()
        {
            try { stream.SetLength(0); }
            finally { stream.Dispose(); }
        }
    }

    internal static IDisposable Reserve(string path)
    {
        // FileShare.None uses flock. Keep a stable inode so a contender cannot
        // acquire a second lock between close and unlink. A crash releases flock.
        var file = File.Open(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        try
        {
            if (file.Length == sizeof(int) && Alive(new BinaryReader(file).ReadInt32()))
                throw new IOException("Replacement already active.");
            file.Position = 0;
            new BinaryWriter(file).Write(Environment.ProcessId);
            file.Flush();
            return new Reservation(file);
        }
        catch { file.Dispose(); throw; }
    }
}
