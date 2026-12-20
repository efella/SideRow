using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;

namespace WatchTogether.Desktop;

internal static class WindowsFileOperations
{
    [StructLayout(LayoutKind.Sequential)]
    struct Info
    {
        public uint Attributes, CreatedLow, CreatedHigh, AccessLow, AccessHigh, ModifiedLow, ModifiedHigh,
            Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GetFileInformationByHandle(SafeFileHandle file, out Info info);

    public static string Identity(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new IOException("Cannot replace a linked file.");
        using var file = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (!GetFileInformationByHandle(file, out var i) || i.Links != 1) throw new IOException("Expected an unshared regular file.");
        return $"{i.Volume:X8}{i.IndexHigh:X8}{i.IndexLow:X8}-{i.SizeHigh:X8}{i.SizeLow:X8}-{i.ModifiedHigh:X8}{i.ModifiedLow:X8}";
    }

    public static async Task<bool> WaitUnlocked(string path, CancellationToken token)
    {
        foreach (var delay in new[] { 0, 50, 100, 200, 400, 800, 1600 })
        {
            await Task.Delay(delay, token);
            try { using var file = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.None); return true; }
            catch (IOException ex) when ((ex.HResult & 65535) is 32 or 33) { }
        }
        return false;
    }

    public static void Writable(string path)
    {
        var attrs = File.GetAttributes(path);
        if (attrs.HasFlag(FileAttributes.ReadOnly)) File.SetAttributes(path, attrs & ~FileAttributes.ReadOnly);
    }

    public static void Swap(ReplacementJournal tx)
    {
        Writable(tx.Source);
        if (tx.Same) File.Replace(tx.Temp, tx.Source, tx.Backup);
        else
        {
            File.Move(tx.Source, tx.Backup);
            File.Move(tx.Temp, tx.Target);
        }
        File.SetAttributes(tx.Target, tx.Attributes);
    }
}
