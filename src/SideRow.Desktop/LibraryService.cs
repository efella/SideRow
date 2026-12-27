using System.Globalization;
using System.Text.RegularExpressions;

namespace SideRow.Desktop;

internal enum LibraryKind { Movie, Series }

internal sealed record LibraryEntry(
    string Path,
    string Root,
    bool IsDownload,
    Episode Parsed,
    long Size,
    long LastWriteTicks,
    long AddedTicks = 0);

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
    public LibraryStatus Status => IsFullyWatched ? LibraryStatus.Watched
        : WatchedCount > 0 || ResumePosition > 0 ? LibraryStatus.InProgress : LibraryStatus.Unwatched;

    /// <summary>When the newest file came to this computer, in UTC ticks.</summary>
    public long Added { get; init; }
    /// <summary>The titles that the file and its folder can stand for, the most precise one first.</summary>
    public MediaTitle[] Names { get; init; } = [];
    public ImdbTitle? Imdb { get; init; }
    public LetterboxdFilm? Letterboxd { get; init; }
    public int? ReleaseYear => Imdb?.Year ?? Letterboxd?.Year ?? Names.FirstOrDefault(n => n.Year != null).Year;

    /// <summary>Every word has to be in the title or in the name of one and the same file.</summary>
    public bool Finds(string[] words)
    {
        if (words.Length == 0) return true;
        var title = MediaTitle.Normalize($"{Title} {Imdb?.Title} {Imdb?.OriginalTitle}");
        return AllVideoPaths.Any(path =>
        {
            var text = title + " " + MediaTitle.Normalize(System.IO.Path.GetFileNameWithoutExtension(path));
            return words.All(word => text.Contains(word, StringComparison.Ordinal));
        });
    }
}

internal sealed record ContinueWatchingItem(
    string Path,
    string Title,
    string Badge,
    long Position,
    long Duration,
    long Updated,
    bool IsSeries,
    string? SeriesCardId = null,
    string? UpNext = null)
{
    /// <summary>The next episode of a series whose last started episode was finished. UpNext holds its title.</summary>
    public bool IsUpNext => UpNext != null;
}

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
        CancellationToken ct = default,
        LibraryRatings? ratings = null,
        Func<string, long>? hiddenAt = null) =>
        Task.Run(() =>
        {
            var snapshot = Scan(libraryFolders, downloadRoots, progressLookup, ct, hiddenAt);
            return ratings == null ? snapshot : snapshot with { Cards = ratings.Attach(snapshot.Cards) };
        }, ct);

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
        CancellationToken ct = default,
        Func<string, long>? hiddenAt = null)
    {
        var roots = new List<(string Path, bool IsDownload)>();
        var seenRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in libraryFolders)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(raw));
            if (Directory.Exists(full) && seenRoots.Add(full))
                roots.Add((full, DownloadOrganizer.IsManagedRoot(full)));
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
                    entries.Add(new LibraryEntry(full, root, entryIsDownload, parsed, info.Length, info.LastWriteTimeUtc.Ticks, info.CreationTimeUtc.Ticks));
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
        var upNext = new List<ContinueWatchingItem>();
        // A folder names a film only when it holds a single one.
        var filmsPerFolder = entries.Where(e => e.Parsed.Number == null)
            .GroupBy(e => Path.GetDirectoryName(e.Path) ?? "", Paths).ToDictionary(g => g.Key, g => g.Count(), Paths);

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
                var subtitle = T(entry.IsDownload ? "library.downloadedMovie" : "library.movie");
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
                    p.Watched ? 1 : 0)
                {
                    Added = entry.AddedTicks,
                    Names = NamesOf(title, Path.GetDirectoryName(entry.Path) is { } folder && filmsPerFolder[folder] == 1 && !Paths.Equals(folder, entry.Root) ? folder : null)
                });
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
                var badge = isSeries && ep.Token.Length > 0 ? ep.Token : T("library.movie");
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
            var seasonLabel = SeriesDetailLogic.Seasons(seasons);
            var epLabel = SeriesDetailLogic.Episodes(epCount);
            var subtitle = watchedCount == 0
                ? $"{seasonLabel} · {epLabel}"
                : watchedCount >= epCount
                    ? $"{seasonLabel} · {epLabel} · {T("library.watched")}"
                    : $"{seasonLabel} · {epLabel} · {T("library.watchedCount", ("watched", watchedCount), ("total", epCount))}";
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
                watchedCount)
            {
                Added = ordered.Max(e => e.AddedTicks),
                Names = NamesOf(title, Paths.Equals(artworkRoot, primary.Root) ? null : artworkRoot)
            });
            if (SeriesDetailLogic.UpNext(episodeInfos, hiddenAt?.Invoke("series:" + key) ?? 0) is { } next)
                upNext.Add(new ContinueWatchingItem(next.Episode.Path, title, next.Episode.Token, 0, 0, next.Since, true, "series:" + key,
                    next.Episode.Title.Equals(title, StringComparison.OrdinalIgnoreCase) || next.Episode.Title == next.Episode.Token ? "" : next.Episode.Title));
        }
        continueWatching = continueWatching.Concat(upNext.OrderByDescending(i => i.Updated).Take(10)).OrderByDescending(i => i.Updated).ToArray();

        var sortedCards = cards
            .OrderByDescending(c => c.LatestUpdated)
            .ThenBy(c => c.Title, StringComparer.Create(CultureInfo.CurrentCulture, CompareOptions.IgnoreCase | CompareOptions.NumericOrdering))
            .ToArray();

        return new LibrarySnapshot(sortedCards, continueWatching, entries.ToArray(), roots.Select(r => r.Path).ToArray());
    }

    /// <summary>A folder counts only when it has a year, because most folder names say nothing about one title.</summary>
    private static MediaTitle[] NamesOf(string title, string? folder)
    {
        var names = new List<MediaTitle> { MediaTitle.Read(title) };
        // A folder can be named like a release, and Episode cleans that up for file names.
        if (folder != null && MediaTitle.Read(Episode.Parse(Path.GetFileName(folder) + ".mkv").Title) is { Year: not null } named) names.Add(named);
        return names.OrderByDescending(n => n.Year != null).ToArray();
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
