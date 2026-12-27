namespace SideRow.Desktop;

internal sealed record SeriesEpisodeInfo(
    string Path,
    string Token,
    string Title,
    string DisplayTitle,
    int SeasonNumber,
    int? EpisodeNumber,
    bool IsDownload,
    long Position,
    long Duration,
    bool Watched,
    long Updated)
{
    public bool IsInProgress => PlaybackHistory.IsInProgress(Position, Duration);
}

internal sealed record SeriesSeasonGroup(
    int SeasonNumber,
    string Label,
    SeriesEpisodeInfo[] Episodes)
{
    public int WatchedCount => Episodes.Count(e => e.Watched);
    public bool AllWatched => Episodes.Length > 0 && WatchedCount == Episodes.Length;
}

internal sealed record SeriesPrimaryAction(
    string Label,
    SeriesEpisodeInfo Target,
    bool IsResume);

internal sealed record SeriesDetailState(
    string CardId,
    string Title,
    string? ArtworkRoot,
    bool IsDownload,
    SeriesSeasonGroup[] Seasons,
    int TotalEpisodes,
    int WatchedEpisodes,
    SeriesPrimaryAction PrimaryAction,
    int DefaultSeasonIndex);

internal static class SeriesDetailLogic
{
    private static readonly StringComparer Paths = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    public static string FormatEpisodeDisplayTitle(Episode ep, string fileName)
    {
        if (ep.Token.Length > 0 && ep.Title.Length > 0 && !ep.Title.Equals(ep.Token, StringComparison.OrdinalIgnoreCase))
            return $"{ep.Token} · {ep.Title}";
        if (ep.Token.Length > 0)
            return ep.Token;
        return ep.Title.Length > 0 ? ep.Title : Path.GetFileNameWithoutExtension(fileName);
    }

    public static string FormatHeaderMetadata(int seasonCount, int episodeCount, int watchedCount)
    {
        return $"{Seasons(seasonCount)} · {Episodes(episodeCount)} · {T("library.watchedCount", ("watched", watchedCount), ("total", episodeCount))}";
    }

    internal static string Seasons(int count) => count == 1 ? T("library.oneSeason") : T("library.seasons", ("count", count));
    internal static string Episodes(int count) => count == 1 ? T("library.oneEpisode") : T("library.episodes", ("count", count));

    /// <summary>
    /// The episode that was finished last, and the first one after it that was not watched yet, in the same season or
    /// a later one. A second copy of a watched episode is not a new episode.
    /// </summary>
    private static (SeriesEpisodeInfo? LastWatched, SeriesEpisodeInfo? Next) NextEpisode(IReadOnlyList<SeriesEpisodeInfo> orderedEpisodes)
    {
        var last = -1;
        for (var i = 0; i < orderedEpisodes.Count; i++)
            if (orderedEpisodes[i].Watched && (last < 0 || orderedEpisodes[i].Updated >= orderedEpisodes[last].Updated)) last = i;
        if (last < 0) return (null, null);
        var watched = orderedEpisodes.Where(e => e.Watched && e.EpisodeNumber != null).Select(e => (e.SeasonNumber, e.EpisodeNumber)).ToHashSet();
        return (orderedEpisodes[last], orderedEpisodes.Skip(last + 1).FirstOrDefault(e => !e.Watched && !watched.Contains((e.SeasonNumber, e.EpisodeNumber))));
    }

    /// <summary>
    /// The next episode of a series that was left between two episodes. Nothing when an episode was started since
    /// then, when there is no later one, or when the person removed the series from the row after that.
    /// </summary>
    public static (SeriesEpisodeInfo Episode, long Since)? UpNext(IReadOnlyList<SeriesEpisodeInfo> orderedEpisodes, long hiddenAt = 0)
    {
        var (last, next) = NextEpisode(orderedEpisodes);
        if (last == null || next == null || next.IsInProgress || hiddenAt > 0 && hiddenAt >= last.Updated) return null;
        return orderedEpisodes.Any(e => e.IsInProgress && e.Updated >= last.Updated) ? null : (next, last.Updated);
    }

    public static SeriesPrimaryAction SelectPrimaryAction(IReadOnlyList<SeriesEpisodeInfo> orderedEpisodes)
    {
        if (orderedEpisodes.Count == 0)
            throw new ArgumentException("Series must contain at least one episode.", nameof(orderedEpisodes));

        // 1. Most recently updated in-progress episode (tie-break by earliest index).
        SeriesEpisodeInfo? inProgress = null;
        for (int i = 0; i < orderedEpisodes.Count; i++)
        {
            var ep = orderedEpisodes[i];
            if (!ep.IsInProgress) continue;
            if (inProgress == null || ep.Updated > inProgress.Updated)
                inProgress = ep;
        }
        if (inProgress != null)
        {
            var label = inProgress.Token.Length > 0 ? $"{T("library.resume")} · {inProgress.Token}" : T("library.resume");
            return new SeriesPrimaryAction(label, inProgress, IsResume: true);
        }

        // 2. If some episodes are watched and another remains, pick the next unwatched after the last watched.
        var (lastWatched, next) = NextEpisode(orderedEpisodes);
        if (lastWatched != null && (next ?? orderedEpisodes.FirstOrDefault(e => !e.Watched)) is { } target)
        {
            var label = target.Token.Length > 0 ? $"{T("playlist.playNext")} · {target.Token}" : T("playlist.playNext");
            return new SeriesPrimaryAction(label, target, IsResume: false);
        }

        // 3. None watched or all watched: start from the first episode.
        var first = orderedEpisodes[0];
        var firstLabel = first.Token.Length > 0 ? $"{T("player.play")} · {first.Token}" : T("player.play");
        return new SeriesPrimaryAction(firstLabel, first, IsResume: false);
    }

    public static int SelectDefaultSeasonIndex(IReadOnlyList<SeriesSeasonGroup> seasons, SeriesPrimaryAction action)
    {
        for (int i = 0; i < seasons.Count; i++)
        {
            if (seasons[i].Episodes.Any(e => Paths.Equals(e.Path, action.Target.Path)))
                return i;
        }
        for (int i = 0; i < seasons.Count; i++)
        {
            if (seasons[i].SeasonNumber == action.Target.SeasonNumber)
                return i;
        }
        return 0;
    }

    public static SeriesDetailState BuildFromEpisodes(
        string cardId,
        string title,
        string? artworkRoot,
        bool isDownload,
        IReadOnlyList<SeriesEpisodeInfo> orderedEpisodes)
    {
        var seasons = orderedEpisodes
            .GroupBy(e => e.SeasonNumber)
            .OrderBy(g => g.Key)
            .Select(g => new SeriesSeasonGroup(g.Key, T("library.seasonNumber", ("number", g.Key)), g.ToArray()))
            .ToArray();

        var action = SelectPrimaryAction(orderedEpisodes);
        var defaultSeason = SelectDefaultSeasonIndex(seasons, action);
        var watchedCount = orderedEpisodes.Count(e => e.Watched);

        return new SeriesDetailState(
            cardId,
            title,
            artworkRoot,
            isDownload,
            seasons,
            orderedEpisodes.Count,
            watchedCount,
            action,
            defaultSeason);
    }

    public static SeriesDetailState Build(
        LibraryCard card,
        IReadOnlyDictionary<string, bool>? downloadMap,
        Func<string, PlaybackProgress> progressLookup)
    {
        var orderedPaths = card.AllVideoPaths
            .Distinct(Paths)
            .OrderBy(p => p, Comparer<string>.Create(Episode.Compare))
            .ToArray();

        var episodes = new List<SeriesEpisodeInfo>(orderedPaths.Length);
        foreach (var path in orderedPaths)
        {
            var ep = Episode.Parse(path);
            var seasonNum = ep.Season ?? TryParseFolderSeason(path) ?? 1;
            var prog = progressLookup(path);
            var isDl = downloadMap != null && downloadMap.TryGetValue(path, out var dl)
                ? dl
                : card.IsDownload || DownloadOrganizer.FindManagedRootAncestor(path) != null;
            episodes.Add(new SeriesEpisodeInfo(
                path,
                ep.Token,
                ep.Title,
                FormatEpisodeDisplayTitle(ep, path),
                seasonNum,
                ep.Number,
                isDl,
                prog.Position,
                prog.Duration,
                prog.Watched,
                prog.Updated));
        }

        return BuildFromEpisodes(card.Id, card.Title, card.ArtworkRoot, card.IsDownload, episodes);
    }

    private static int? TryParseFolderSeason(string videoPath)
    {
        var dir = Path.GetDirectoryName(videoPath);
        if (string.IsNullOrEmpty(dir)) return null;
        return SeasonScanner.TryParseSeasonFolder(Path.GetFileName(dir), out _, out var num) && num > 0
            ? num
            : null;
    }
}
