namespace SideRow.Desktop;

/// <param name="Identical">The content matches. Otherwise only the show and episode number do.</param>
internal sealed record NearbyEpisode(string Path, bool Identical);

/// <summary>
/// Finds the episode a room moved on to next to one the viewer already opened, so that a show works
/// without adding its folder to the Library first.
/// </summary>
internal static class NearbyEpisodes
{
    private const int MaxUnnumbered = 60;

    /// <param name="opened">A file the viewer opened in this room.</param>
    /// <param name="openedTitle">What the host called that episode, or "" if the two never matched.
    /// It allows for a show whose files the host and the viewer named differently.</param>
    public static async Task<NearbyEpisode?> FindAsync(LocalEpisodeQuery wanted, string opened, string openedTitle,
        CancellationToken cancel)
    {
        if (wanted.EpisodeToken.Length == 0 || wanted.Fingerprint.Length != 64) return null;
        var folder = Path.GetDirectoryName(Path.GetFullPath(opened)) ?? "";
        var files = Candidates(opened, folder, wanted.EpisodeToken);
        var numbered = files.Where(file => HasToken(file, wanted.EpisodeToken)).ToArray();
        var unnumbered = files.Where(file => Episode.Parse(file).Token.Length == 0).Take(MaxUnnumbered);
        foreach (var file in numbered.Concat(unnumbered))
        {
            cancel.ThrowIfCancellationRequested();
            try
            {
                if (await MediaIdentity.ComputeAsync(file, cancel).ConfigureAwait(false) == wanted.Fingerprint)
                    return new(file, Identical: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        var show = Show(wanted.Title);
        var openedShow = Show(Path.GetFullPath(opened));
        var sameShowAsBefore = show == Show(openedTitle) && openedTitle.Length > 0;
        var name = Path.GetFileName(opened);
        var best = numbered
            .Where(file => Show(file) is var candidate &&
                (candidate.Length > 0 && candidate == show ||
                 candidate == openedShow && (show.Length == 0 || candidate.Length == 0 || sameShowAsBefore)))
            // With several copies of one episode, prefer the one that sits and is named like the opened file.
            .OrderByDescending(file => Path.GetDirectoryName(file) == folder)
            .ThenByDescending(file => Path.GetExtension(file).Equals(Path.GetExtension(opened), StringComparison.OrdinalIgnoreCase))
            .ThenBy(file => Math.Abs(Path.GetFileName(file).Length - name.Length))
            .ThenBy(file => file, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault();
        return best == null ? null : new(best, Identical: false);
    }

    private static string[] Candidates(string opened, string folder, string token)
    {
        IEnumerable<string> files = SeasonScanner.EnumerateVideos(folder);
        // Show/Season 1/… next to Show/Season 2/…
        files = files.Concat(SeasonScanner.DiscoverSeasons(opened).SelectMany(season => season.VideoPaths));
        if (!SeasonScanner.IsGenericRoot(folder))
            files = files.Concat(SeasonScanner.EnumerateSubdirectories(folder)
                .Where(child => SeasonScanner.TryParseSeasonFolder(Path.GetFileName(child), out _, out _))
                .SelectMany(SeasonScanner.EnumerateVideos));
        // One folder per episode: Show.S01E01/… next to Show.S01E02/…
        if (Path.GetDirectoryName(folder) is { Length: > 0 } parent && HasNumber(folder))
            files = files.Concat(SeasonScanner.EnumerateSubdirectories(parent)
                .Where(sibling => FolderToken(sibling) == token)
                .SelectMany(SeasonScanner.EnumerateVideos));
        var paths = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        return files.Select(Path.GetFullPath).Where(file => !paths.Equals(file, Path.GetFullPath(opened))).Distinct(paths).ToArray();
    }

    private static bool HasNumber(string folder) => FolderToken(folder).Length > 0;

    // Folder names contain dots, so Episode would take the last part for a file extension.
    private static string FolderToken(string folder) => Episode.Parse(Path.GetFileName(folder) + ".folder").Token;

    private static bool HasToken(string file, string token) =>
        Episode.Parse(file).Token == token || Episode.Parse(Path.GetFileName(file)).Token == token;

    // Titles from the host read "Show — S01E02", so punctuation and spaces do not count.
    private static string Show(string name) => name.Length == 0 ? "" :
        string.Concat(SeasonScanner.NormalizeStem(Episode.Parse(name).Series)
            .Where(c => !char.IsPunctuation(c) && !char.IsWhiteSpace(c)));
}
