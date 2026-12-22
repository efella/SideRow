using static WatchTogether.Desktop.PlatformFiles;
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
    private static readonly StringComparer Paths = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private readonly string RegistryDirectory;
    public ReceivedStorage() : this(Path.Combine(
        ToolPlatform.DataRoot, "received-seasons")) {}
    internal ReceivedStorage(string registryDirectory) => RegistryDirectory=registryDirectory;
    public void Register(string video, Created[] created)
    {
        if (!PlatformFiles.Supported || created.Length == 0)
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

    internal static bool IsLegacyReceivedFolder(string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory)) return false;
        var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(directory));
        return SeasonPattern.IsMatch(name) || EpisodePattern.IsMatch(name);
    }

    internal string[] DiscoveredRoots()
    {
        if (!PlatformFiles.Supported)
            return [];

        var roots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var candidate in Snapshot())
        {
            var path = candidate.Owned.File.Path;
            if (!File.Exists(path))
                continue;

            try
            {
                var managed = DownloadOrganizer.FindManagedRootAncestor(path);
                if (!string.IsNullOrEmpty(managed) && Directory.Exists(managed))
                {
                    roots.Add(Path.TrimEndingDirectorySeparator(Path.GetFullPath(managed)));
                    continue;
                }

                var dir = Path.GetDirectoryName(path);
                if (string.IsNullOrEmpty(dir)) continue;
                var dirName = Path.GetFileName(dir);
                if (dirName.Equals("Audio", StringComparison.OrdinalIgnoreCase) ||
                    dirName.Equals("Subs", StringComparison.OrdinalIgnoreCase))
                {
                    dir = Path.GetDirectoryName(dir);
                    if (string.IsNullOrEmpty(dir)) continue;
                }

                var parent = Path.GetDirectoryName(dir);
                string? target = null;
                if (!string.IsNullOrEmpty(parent) && SeasonPattern.IsMatch(Path.GetFileName(parent)))
                    target = parent;
                else if (EpisodePattern.IsMatch(Path.GetFileName(dir)))
                    target = dir;

                if (!string.IsNullOrEmpty(target) && Directory.Exists(target))
                    roots.Add(Path.TrimEndingDirectorySeparator(Path.GetFullPath(target)));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
        }

        return roots.ToArray();
    }

    public string Summary()
    {
        if (!PlatformFiles.Supported)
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
            var folderName=Path.GetFileName(folder);
            var parent=Path.GetDirectoryName(folder);
            if(parent!=null && (SeasonPattern.IsMatch(Path.GetFileName(parent)) ||
                folderName.Equals("Audio",StringComparison.OrdinalIgnoreCase) ||
                folderName.Equals("Subs",StringComparison.OrdinalIgnoreCase)))
                folder=parent;
            folders[folder]=folders.GetValueOrDefault(folder)+candidate.Owned.File.Size;
        }

        return $"{count} registered received file{(count == 1 ? "" : "s")} · {FormatSize(bytes)}"+string.Concat(folders.Select(f=>$"\n{f.Key} · {FormatSize(f.Value)}"));
    }

    public async Task<string> RemoveWatchedAsync(
        Window owner, Func<string, bool> watched, Func<string, bool> protectedFile, bool all=false)
    {
        if (!PlatformFiles.Supported)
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

                if (!PlatformFiles.Delete(handle, file.Path, file.Size))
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
        if (!PlatformFiles.Supported)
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
            if (episode is not null && season is not null && EpisodePattern.IsMatch(Path.GetFileName(episode)))
                return true;
            return DownloadOrganizer.FindManagedRootAncestor(path) is not null;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static bool TryInspect(SafeFileHandle handle, Created file, out Owned owned)
    {
        owned = null!;
        if (!Inspect(handle, file.Path, file.Size, out var info)) return false;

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

        owned = new Owned(file, info.Volume, info.Index, info.CreationTime);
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
            return StringComparer.OrdinalIgnoreCase.Equals(Convert.ToHexString(digest), expected.File.Hash) && Matches(handle, expected);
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

}
