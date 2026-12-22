using System.Globalization;
using System.Text.RegularExpressions;

namespace WatchTogether.Desktop;

internal enum LibraryKind { Movie, Series }

internal sealed record LibraryEntry(
    string Path,
    string Root,
    bool IsDownload,
    Episode Parsed,
    long Size,
    long LastWriteTicks);

internal sealed record LibraryCard(
    string Id,
    LibraryKind Kind,
    string Title,
    string Subtitle,
    string PrimaryPath,
    string? ArtworkRoot,
    bool IsDownload,
    int SeasonCount,
    int EpisodeCount,
    string[] AllVideoPaths,
    long LatestUpdated,
    long ResumePosition,
    long ResumeDuration,
    int WatchedCount = 0)
{
    public bool IsFullyWatched => EpisodeCount > 0 && WatchedCount >= EpisodeCount;
}

internal sealed record ContinueWatchingItem(
    string Path,
    string Title,
    string Badge,
    long Position,
    long Duration,
    long Updated,
    bool IsSeries,
    string? SeriesCardId = null);

internal sealed record LibrarySnapshot(
    LibraryCard[] Cards,
    ContinueWatchingItem[] ContinueWatching,
    LibraryEntry[] AllEntries,
    string[] ActiveRoots);

internal static class LibraryService
{
    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".mkv", ".mp4", ".mov", ".m4v", ".webm", ".avi", ".ts" };
    private static readonly Regex SkipDirectoryName = new(
        @"^(\..*|_original_subs|Audio|Subs|Subtitles|Dubs)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly StringComparer Paths = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    public static Task<LibrarySnapshot> ScanAsync(
        IEnumerable<string> libraryFolders,
        IEnumerable<string> downloadRoots,
        Func<string, (long Position, long Duration, bool Watched, long Updated)> progressLookup,
        CancellationToken ct = default) =>
        Task.Run(() => Scan(libraryFolders, downloadRoots, progressLookup, ct), ct);

    public static string[] ResolveDownloadRoots(
        IEnumerable<string> libraryFolders,
        IEnumerable<string> downloadRoots)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in libraryFolders)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(raw));
            if (Directory.Exists(full))
                seen.Add(full);
        }

        var result = new List<string>();
        foreach (var raw in downloadRoots)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(raw));
            if (!Directory.Exists(full)) continue;

            string? resolved = null;
            if (DownloadOrganizer.IsManagedRoot(full))
                resolved = full;
            else
            {
                var managed = DownloadOrganizer.ResolveManagedRoot(full);
                if (Directory.Exists(managed))
                    resolved = Path.TrimEndingDirectorySeparator(Path.GetFullPath(managed));
                else if (ReceivedStorage.IsLegacyReceivedFolder(full))
                    resolved = full;
            }

            if (resolved != null && seen.Add(resolved))
                result.Add(resolved);
        }

        return result.ToArray();
    }

    public static LibrarySnapshot Scan(
        IEnumerable<string> libraryFolders,
        IEnumerable<string> downloadRoots,
        Func<string, (long Position, long Duration, bool Watched, long Updated)> progressLookup,
        CancellationToken ct = default)
    {
        var roots = new List<(string Path, bool IsDownload)>();
        var seenRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in libraryFolders)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(raw));
            if (Directory.Exists(full) && seenRoots.Add(full))
                roots.Add((full, DownloadOrganizer.IsManagedRoot(full) || ReceivedStorage.IsLegacyReceivedFolder(full)));
        }
        foreach (var resolved in ResolveDownloadRoots(roots.Select(r => r.Path), downloadRoots))
        {
            if (seenRoots.Add(resolved))
                roots.Add((resolved, true));
        }

        var entries = new List<LibraryEntry>();
        var seenFiles = new HashSet<string>(Paths);
        foreach (var (root, isDownload) in roots)
        {
            ct.ThrowIfCancellationRequested();
            foreach (var file in EnumerateVideosSafe(root, ct))
            {
                var full = Path.GetFullPath(file);
                if (!seenFiles.Add(full)) continue;
                try
                {
                    var info = new FileInfo(full);
                    if (!info.Exists || info.Length <= 0) continue;
                    var parsed = Episode.Parse(full);
                    var entryIsDownload = isDownload || DownloadOrganizer.FindManagedRootAncestor(full) != null;
                    entries.Add(new LibraryEntry(full, root, entryIsDownload, parsed, info.Length, info.LastWriteTimeUtc.Ticks));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
            }
        }

        var progressByPath = new Dictionary<string, (long Position, long Duration, bool Watched, long Updated)>(Paths);
        foreach (var entry in entries)
        {
            ct.ThrowIfCancellationRequested();
            progressByPath[entry.Path] = progressLookup(entry.Path);
        }

        var cards = new List<LibraryCard>();
        var seriesGroups = new Dictionary<string, List<LibraryEntry>>(StringComparer.OrdinalIgnoreCase);
        var seriesCardIdByPath = new Dictionary<string, string>(Paths);

        foreach (var entry in entries)
        {
            if (entry.Parsed.Number != null)
            {
                var seriesName = entry.Parsed.Series.Length > 0
                    ? entry.Parsed.Series
                    : InferSeriesNameFromFolder(entry.Path, entry.Root);
                var key = $"{SeasonScanner.NormalizeStem(seriesName)}|{(entry.IsDownload ? "dl" : "lib")}";
                if (!seriesGroups.TryGetValue(key, out var list))
                    seriesGroups[key] = list = [];
                list.Add(entry);
                seriesCardIdByPath[entry.Path] = "series:" + key;
            }
            else
            {
                var p = progressByPath[entry.Path];
                var inProgress = PlaybackHistory.IsInProgress(p.Position, p.Duration);
                var title = entry.Parsed.Title.Length > 0
                    ? entry.Parsed.Title
                    : Path.GetFileNameWithoutExtension(entry.Path);
                var subtitle = entry.IsDownload ? "Downloaded movie" : "Movie";
                if (entry.Parsed.Badges.Length > 0) subtitle += $" · {entry.Parsed.Badges}";
                cards.Add(new LibraryCard(
                    "movie:" + entry.Path,
                    LibraryKind.Movie,
                    title,
                    subtitle,
                    entry.Path,
                    Path.GetDirectoryName(entry.Path),
                    entry.IsDownload,
                    0,
                    1,
                    [entry.Path],
                    p.Updated,
                    inProgress ? p.Position : 0,
                    p.Duration,
                    p.Watched ? 1 : 0));
            }
        }

        var continueWatching = entries
            .Select(e => (Entry: e, Progress: progressByPath[e.Path]))
            .Where(x => PlaybackHistory.IsInProgress(x.Progress.Position, x.Progress.Duration))
            .OrderByDescending(x => x.Progress.Updated)
            .Take(10)
            .Select(x =>
            {
                var ep = x.Entry.Parsed;
                var isSeries = ep.Number != null;
                var title = isSeries && ep.Series.Length > 0 ? ep.Series : ep.Title.Length > 0 ? ep.Title : Path.GetFileNameWithoutExtension(x.Entry.Path);
                var badge = isSeries && ep.Token.Length > 0 ? ep.Token : "Movie";
                seriesCardIdByPath.TryGetValue(x.Entry.Path, out var seriesCardId);
                return new ContinueWatchingItem(x.Entry.Path, title, badge, x.Progress.Position, x.Progress.Duration, x.Progress.Updated, isSeries, seriesCardId);
            })
            .ToArray();

        foreach (var (key, list) in seriesGroups)
        {
            var ordered = list.OrderBy(e => e.Path, Comparer<string>.Create(Episode.Compare)).ToArray();
            var title = ordered.Select(e => e.Parsed.Series).FirstOrDefault(s => s.Length > 0)
                ?? InferSeriesNameFromFolder(ordered[0].Path, ordered[0].Root);
            var seasons = ordered.Select(e => e.Parsed.Season ?? 1).Distinct().Count();
            var epCount = ordered.Length;
            var episodeInfos = ordered.Select(e =>
            {
                var pr = progressByPath[e.Path];
                return new SeriesEpisodeInfo(
                    e.Path,
                    e.Parsed.Token,
                    e.Parsed.Title,
                    SeriesDetailLogic.FormatEpisodeDisplayTitle(e.Parsed, e.Path),
                    e.Parsed.Season ?? 1,
                    e.Parsed.Number,
                    e.IsDownload,
                    pr.Position,
                    pr.Duration,
                    pr.Watched,
                    pr.Updated);
            }).ToArray();
            var action = SeriesDetailLogic.SelectPrimaryAction(episodeInfos);
            var primary = ordered.First(e => Paths.Equals(e.Path, action.Target.Path));
            var primaryProg = progressByPath[primary.Path];
            var artworkRoot = FindShowRoot(primary.Path, primary.Root);
            var isDownload = ordered.Any(e => e.IsDownload);
            var watchedCount = episodeInfos.Count(e => e.Watched);
            var seasonLabel = seasons == 1 ? "1 Season" : $"{seasons} Seasons";
            var epLabel = epCount == 1 ? "1 Episode" : $"{epCount} Episodes";
            var subtitle = watchedCount == 0
                ? $"{seasonLabel} · {epLabel}"
                : watchedCount >= epCount
                    ? $"{seasonLabel} · {epLabel} · Watched"
                    : $"{seasonLabel} · {epLabel} · {watchedCount}/{epCount} Watched";
            cards.Add(new LibraryCard(
                "series:" + key,
                LibraryKind.Series,
                title,
                subtitle,
                primary.Path,
                artworkRoot,
                isDownload,
                seasons,
                epCount,
                ordered.Select(e => e.Path).ToArray(),
                ordered.Max(e => progressByPath[e.Path].Updated),
                PlaybackHistory.IsInProgress(primaryProg.Position, primaryProg.Duration) ? primaryProg.Position : 0,
                primaryProg.Duration,
                watchedCount));
        }

        var sortedCards = cards
            .OrderByDescending(c => c.LatestUpdated)
            .ThenBy(c => c.Title, StringComparer.Create(CultureInfo.CurrentCulture, CompareOptions.IgnoreCase | CompareOptions.NumericOrdering))
            .ToArray();

        return new LibrarySnapshot(sortedCards, continueWatching, entries.ToArray(), roots.Select(r => r.Path).ToArray());
    }

    private static string InferSeriesNameFromFolder(string videoPath, string root)
    {
        var dir = Path.GetDirectoryName(videoPath);
        if (string.IsNullOrEmpty(dir)) return "Series";
        var dirName = Path.GetFileName(dir);
        if (SeasonScanner.TryParseSeasonFolder(dirName, out var stem, out _))
        {
            if (stem.Length == 0)
            {
                var parent = Path.GetDirectoryName(dir);
                if (!string.IsNullOrEmpty(parent) && !SeasonScanner.IsGenericRoot(parent))
                    return Path.GetFileName(parent).Replace('_', ' ').Replace('.', ' ').Trim();
            }
            return dirName.Replace('_', ' ').Replace('.', ' ').Trim();
        }
        return dirName.Length > 0 && !Paths.Equals(dir, root)
            ? dirName.Replace('_', ' ').Replace('.', ' ').Trim()
            : "Series";
    }

    private static string? FindShowRoot(string videoPath, string libraryRoot)
    {
        var dir = Path.GetDirectoryName(videoPath);
        if (string.IsNullOrEmpty(dir)) return null;
        if (SeasonScanner.TryParseSeasonFolder(Path.GetFileName(dir), out _, out _))
        {
            var parent = Path.GetDirectoryName(dir);
            if (!string.IsNullOrEmpty(parent) && !SeasonScanner.IsGenericRoot(parent) &&
                parent.Length >= libraryRoot.Length)
                return parent;
        }
        return dir;
    }

    private static IEnumerable<string> EnumerateVideosSafe(string root, CancellationToken ct)
    {
        var stack = new Stack<string>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var dir = stack.Pop();
            IEnumerable<string> files;
            try
            {
                files = Directory.EnumerateFiles(dir, "*", new EnumerationOptions
                {
                    IgnoreInaccessible = true,
                    AttributesToSkip = FileAttributes.ReparsePoint
                });
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }

            foreach (var file in files)
            {
                if (!MediaReplacement.Staging(file) && VideoExtensions.Contains(Path.GetExtension(file)))
                    yield return file;
            }

            IEnumerable<string> subdirs;
            try
            {
                subdirs = Directory.EnumerateDirectories(dir, "*", new EnumerationOptions
                {
                    IgnoreInaccessible = true,
                    AttributesToSkip = FileAttributes.ReparsePoint
                });
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }

            foreach (var sub in subdirs)
            {
                var name = Path.GetFileName(sub);
                if (string.IsNullOrEmpty(name) || SkipDirectoryName.IsMatch(name) || name.Contains(".subbs_", StringComparison.OrdinalIgnoreCase))
                    continue;
                stack.Push(sub);
            }
        }
    }
}
