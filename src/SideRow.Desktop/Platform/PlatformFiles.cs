using System.Diagnostics;
using Microsoft.Win32.SafeHandles;

namespace SideRow.Desktop;

internal readonly record struct OwnedIdentity(uint Volume, ulong Index, long CreationTime);

internal static class PlatformFiles
{
    internal static bool Supported => OperatingSystem.IsWindows() || OperatingSystem.IsMacOS();
    internal static string Identity(string path) => OperatingSystem.IsMacOS()
        ? MacFileOperations.Identity(path) : WindowsFileOperations.Identity(path);

    internal static Task<bool> WaitUnlocked(string path, CancellationToken token)
    {
        if (!OperatingSystem.IsMacOS()) return WindowsFileOperations.WaitUnlocked(path, token);
        // Darwin allows renaming an open file. The host still explicitly releases VLC.
        token.ThrowIfCancellationRequested();
        return Task.FromResult(true);
    }

    internal static void Writable(string path)
    {
        if (!OperatingSystem.IsMacOS()) WindowsFileOperations.Writable(path);
    }

    internal static void Swap(ReplacementJournal tx)
    {
        if (OperatingSystem.IsMacOS()) MacFileOperations.Swap(tx);
        else WindowsFileOperations.Swap(tx);
    }

    internal static void Trash(string path)
    {
        if (OperatingSystem.IsMacOS()) MacTrash.Move(path);
        else WindowsRecycleBin.Move(path);
    }

    internal static SafeFileHandle Open(string path, bool delete) => OperatingSystem.IsMacOS()
        ? MacFileOperations.Open(path) : WindowsReceived.Open(path, delete);

    internal static bool Inspect(SafeFileHandle handle, string path, long size, out OwnedIdentity identity) =>
        OperatingSystem.IsMacOS() ? MacFileOperations.Inspect(handle, path, size, out identity)
            : WindowsReceived.Inspect(handle, path, size, out identity);

    internal static bool Delete(SafeFileHandle handle, string path, long size) => OperatingSystem.IsMacOS()
        ? MacFileOperations.Delete(handle, path, size) : WindowsReceived.Delete(handle);

    internal static void RevealInFileManager(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        try
        {
            var isFile = File.Exists(path);
            if (!isFile && !Directory.Exists(path)) return;
            if (OperatingSystem.IsWindows())
            {
                var safePath = path.Replace("\"", "");
                Process.Start(new ProcessStartInfo("explorer.exe")
                {
                    UseShellExecute = false,
                    Arguments = isFile ? $"/select,\"{safePath}\"" : $"\"{safePath}\""
                });
            }
            else if (OperatingSystem.IsMacOS())
            {
                var info = new ProcessStartInfo("open") { UseShellExecute = false };
                var isBundle = path.TrimEnd('/').EndsWith(".app", StringComparison.OrdinalIgnoreCase);
                if (isFile || isBundle) info.ArgumentList.Add("-R");
                info.ArgumentList.Add(path);
                Process.Start(info);
            }
            else if (OperatingSystem.IsLinux())
            {
                var target = isFile ? (Path.GetDirectoryName(path) ?? path) : path;
                var info = new ProcessStartInfo("xdg-open") { UseShellExecute = false };
                info.ArgumentList.Add(target);
                Process.Start(info);
            }
        }
        catch (Exception) { }
    }
}
