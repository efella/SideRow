using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Styling;
using Microsoft.Win32.SafeHandles;

namespace WatchTogether.Desktop;

public sealed class ReceivedStorage
{
    public sealed record Created(string Path, string Hash, long Size);
    private sealed record Owned(Created File, uint Volume, ulong Index, long CreationTime);
    private sealed record Episode(string Video, Owned[] Files);
    private sealed record Candidate(string RegistryPath, Episode Episode, Owned Owned);

    private static readonly object RegistryLock = new();
    private static readonly Regex SeasonPattern = new(@"\AWatch Together Season [0-9a-f]{16}\z");
    private static readonly Regex EpisodePattern = new(@"\AWatch Together [0-9a-f]{20}\z");
    private static readonly StringComparer Paths = StringComparer.OrdinalIgnoreCase;
    private readonly string RegistryDirectory;
    public ReceivedStorage() : this(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "WatchTogether", "received-seasons")) {}
    internal ReceivedStorage(string registryDirectory) => RegistryDirectory=registryDirectory;
    private const uint GenericRead = 0x80000000;
    private const uint DeleteAccess = 0x00010000;
    private const uint OpenExisting = 3;
    private const uint OpenReparsePoint = 0x00200000;
    private const int FileDispositionInfo = 4;

    public void Register(string video, Created[] created)
    {
        if (!OperatingSystem.IsWindows() || created.Length == 0)
            return;

        lock (RegistryLock)
        {
            var files = new List<Owned>();
            foreach (var file in created)
            {
                if (!IsManagedPath(file.Path) || file.Size < 0 ||
                    file.Hash.Length != 64 || !file.Hash.All(Uri.IsHexDigit))
                    continue;

                using var handle = Open(file.Path, delete: false);
                if (TryInspect(handle, file, out var owned))
                    files.Add(owned);
            }

            if (files.Count == 0)
                return;

            var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(video)));
            var registryPath = Path.Combine(RegistryDirectory, key + ".json");
            var existing = ReadEpisode(registryPath);
            if (existing is not null)
                files.AddRange(existing.Files.Where(old => !files.Any(
                    current => Paths.Equals(old.File.Path, current.File.Path))));

            Directory.CreateDirectory(RegistryDirectory);
            WriteEpisode(registryPath, new Episode(video, files.ToArray()));
        }
    }

    internal Func<string,Task>? Migration(string video)
    {
        if(!IsManagedPath(video)) return null;
        var path=Path.Combine(RegistryDirectory,Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(video)))+".json");
        var entry=ReadEpisode(path);
        if(entry==null) return null;
        var owned=entry.Files.FirstOrDefault(e=>Paths.Equals(e.File.Path,video));
        if(owned!=null)
        {
            using var handle=Open(video,false);
            if(!Matches(handle,owned)) return null;
        }
        return async target=>
        {
            var files=entry.Files.Where(e=>e!=owned).ToList();
            if(owned!=null)
            {
                using var input=File.OpenRead(target);
                var hash=Convert.ToHexString(await SHA256.HashDataAsync(input));
                if(!TryInspect(input.SafeFileHandle,new Created(target,hash,input.Length),out var current)) return;
                files.Add(current);
            }
            lock(RegistryLock)
            {
                var next=Path.Combine(RegistryDirectory,Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(target)))+".json");
                WriteEpisode(next,new Episode(target,files.ToArray()));
                if(next!=path) File.Delete(path);
            }
        };
    }

    public string Summary()
    {
        if (!OperatingSystem.IsWindows())
            return "Received-file disk usage is unavailable on this platform.";

        var count = 0;
        long bytes = 0;
        var folders = new Dictionary<string,long>(Paths);
        foreach (var candidate in Snapshot())
        {
            using var handle = Open(candidate.Owned.File.Path, delete: false);
            if (!Matches(handle, candidate.Owned))
                continue;
            count++;
            bytes += candidate.Owned.File.Size;
            var folder=Path.GetDirectoryName(candidate.Owned.File.Path)!;
            var parent=Path.GetDirectoryName(folder);
            if(parent!=null && SeasonPattern.IsMatch(Path.GetFileName(parent))) folder=parent;
            folders[folder]=folders.GetValueOrDefault(folder)+candidate.Owned.File.Size;
        }

        return $"{count} registered received file{(count == 1 ? "" : "s")} · {FormatSize(bytes)}"+string.Concat(folders.Select(f=>$"\n{f.Key} · {FormatSize(f.Value)}"));
    }

    public async Task<string> RemoveWatchedAsync(
        Window owner, Func<string, bool> watched, Func<string, bool> protectedFile, bool all=false)
    {
        if (!OperatingSystem.IsWindows())
            return "Safe received-file removal is unavailable on this platform.";

        var candidates = Snapshot().Where(candidate =>
            watched(candidate.Episode.Video) && !protectedFile(candidate.Owned.File.Path)).ToArray();
        var preview = await Task.Run(async () =>
        {
            var result = new List<Candidate>();
            foreach (var candidate in candidates)
            {
                using var handle = Open(candidate.Owned.File.Path, delete: true);
                if (await HasOriginalContentsAsync(handle, candidate.Owned).ConfigureAwait(false))
                    result.Add(candidate);
            }

            return result;
        });

        if (preview.Count == 0)
            return all?"No received files are eligible for removal.":"No watched received files are eligible for removal.";

        if (!await ConfirmAsync(owner, preview, all))
            return "Received-file removal canceled.";

        var removed = 0;
        long bytes = 0;
        foreach (var candidate in preview)
        {
            var file = candidate.Owned.File;
            if (!watched(candidate.Episode.Video) || protectedFile(file.Path))
                continue;

            using var handle = Open(file.Path, delete: true);
            var verified = await Task.Run(() => HasOriginalContentsAsync(handle, candidate.Owned));
            if (!verified || !watched(candidate.Episode.Video) || protectedFile(file.Path))
                continue;

            lock (RegistryLock)
            {
                var current = ReadEpisode(candidate.RegistryPath);
                if (current is null || current.Video != candidate.Episode.Video ||
                    !current.Files.Contains(candidate.Owned) || !Matches(handle, candidate.Owned))
                    continue;

                byte delete = 1;
                if (!SetFileInformationByHandle(handle, FileDispositionInfo, ref delete, 1))
                    continue;

                handle.Dispose();
                MediaIdentity.Invalidate(file.Path);
                removed++;
                bytes += file.Size;
                try
                {
                    WriteEpisode(candidate.RegistryPath, current with
                    {
                        Files = current.Files.Where(entry => entry != candidate.Owned).ToArray()
                    });
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // A stale record cannot match the removed file's identity.
                }
            }
        }

        var skipped = preview.Count - removed;
        return $"Removed {removed} received file{(removed == 1 ? "" : "s")} ({FormatSize(bytes)})." +
            (skipped == 0 ? "" : $" Skipped {skipped} file{(skipped == 1 ? "" : "s")}.");
    }

    private Candidate[] Snapshot()
    {
        if (!OperatingSystem.IsWindows())
            return [];

        lock (RegistryLock)
        {
            try
            {
                if (!Directory.Exists(RegistryDirectory))
                    return [];

                return Directory.GetFiles(RegistryDirectory, "*.json").SelectMany(path =>
                {
                    var episode = ReadEpisode(path);
                    return episode is null ? [] : episode.Files
                        .Where(entry => IsManagedPath(entry.File.Path))
                        .Select(entry => new Candidate(path, episode, entry));
                }).ToArray();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return [];
            }
        }
    }

    private static Episode? ReadEpisode(string path)
    {
        try
        {
            var episode = JsonSerializer.Deserialize<Episode>(File.ReadAllText(path));
            return episode is { Video: not null, Files: not null } &&
                episode.Files.All(entry => entry?.File?.Path is not null && entry.File.Hash is not null)
                ? episode : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private static void WriteEpisode(string path, Episode episode)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(episode));
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    private static bool IsManagedPath(string path)
    {
        try
        {
            if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\?\", StringComparison.Ordinal) ||
                path.StartsWith(@"\\.\", StringComparison.Ordinal) ||
                !Paths.Equals(Path.GetFullPath(path), path) ||
                Path.GetFileName(path).IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                return false;

            var episode = Path.GetDirectoryName(path);
            var season = Path.GetDirectoryName(episode);
            return episode is not null && season is not null &&
                EpisodePattern.IsMatch(Path.GetFileName(episode));
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    // Sharing reads only prevents concurrent writes and renames while this handle is open.
    private static SafeFileHandle Open(string path, bool delete) =>
        CreateFileW(path, GenericRead | (delete ? DeleteAccess : 0),
            FileShare.Read, IntPtr.Zero, OpenExisting, OpenReparsePoint, IntPtr.Zero);

    private static bool TryInspect(SafeFileHandle handle, Created file, out Owned owned)
    {
        owned = null!;
        if (handle.IsInvalid || !GetFileInformationByHandle(handle, out var info) ||
            info.Links != 1 || (info.Attributes & (uint)(FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0 ||
            (((ulong)info.SizeHigh << 32) | info.SizeLow) != (ulong)file.Size)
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

        if (!Paths.Equals(normalized, file.Path))
            return false;

        try
        {
            for (var directory = Path.GetDirectoryName(file.Path);
                directory is not null; directory = Path.GetDirectoryName(directory))
            {
                if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
                    return false;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }

        owned = new Owned(file, info.Volume, ((ulong)info.IndexHigh << 32) | info.IndexLow,
            ((long)info.CreationHigh << 32) | info.CreationLow);
        return true;
    }

    private static bool Matches(SafeFileHandle handle, Owned expected) =>
        TryInspect(handle, expected.File, out var actual) && actual == expected;

    private static async Task<bool> HasOriginalContentsAsync(SafeFileHandle handle, Owned expected)
    {
        if (!Matches(handle, expected))
            return false;

        try
        {
            using var borrowedHandle = new SafeFileHandle(handle.DangerousGetHandle(), ownsHandle: false);
            using var stream = new FileStream(borrowedHandle, FileAccess.Read);
            var digest = await SHA256.HashDataAsync(stream).ConfigureAwait(false);
            return Paths.Equals(Convert.ToHexString(digest), expected.File.Hash) && Matches(handle, expected);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static string FormatSize(long bytes) =>
        bytes >= 1024L * 1024 * 1024 ? $"{bytes / (1024d * 1024 * 1024):0.##} GiB" :
        bytes >= 1024L * 1024 ? $"{bytes / (1024d * 1024):0.##} MiB" :
        bytes >= 1024 ? $"{bytes / 1024d:0.##} KiB" : $"{bytes} B";

    private static Task<bool> ConfirmAsync(Window owner, List<Candidate> files, bool all)
    {
        var dialog = new Window
        {
            Title = all?"Clear received media, including unwatched files":"Remove watched received files",
            Width = 580,
            Height = 350,
            MinWidth = 440,
            MinHeight = 260,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            RequestedThemeVariant = ThemeVariant.Dark
        };
        var cancel = new Button { Content = "Cancel", IsCancel = true };
        var remove = new Button { Content = $"Remove {files.Count} file{(files.Count == 1 ? "" : "s")}" };
        cancel.Click += (_, _) => dialog.Close(false);
        remove.Click += (_, _) => dialog.Close(true);

        var rows = new StackPanel { Spacing = 10 };
        foreach (var candidate in files)
        {
            var file = candidate.Owned.File;
            var row = new StackPanel { Spacing = 2 };
            row.Children.Add(new TextBlock { Text = $"{Path.GetFileName(file.Path)} · {FormatSize(file.Size)}" });
            row.Children.Add(new TextBlock
            {
                Text = Path.GetDirectoryName(file.Path),
                FontSize = 11,
                Opacity = 0.7,
                TextWrapping = Avalonia.Media.TextWrapping.Wrap
            });
            rows.Children.Add(row);
        }

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 8,
            Children = { cancel, remove }
        };
        var header = new TextBlock
        {
            Text = $"Permanently remove {FormatSize(files.Sum(candidate => candidate.Owned.File.Size))}?",
            Margin = new Thickness(0, 0, 0, 12)
        };
        var grid = new Grid { Margin = new Thickness(16), RowDefinitions = new RowDefinitions("Auto,*,Auto") };
        var scroll = new ScrollViewer { Content = rows, Margin = new Thickness(0, 0, 0, 12) };
        Grid.SetRow(scroll, 1);
        Grid.SetRow(buttons, 2);
        grid.Children.Add(header);
        grid.Children.Add(scroll);
        grid.Children.Add(buttons);
        dialog.Content = grid;
        return dialog.ShowDialog<bool>(owner);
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
