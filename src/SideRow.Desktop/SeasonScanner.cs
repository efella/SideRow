using System.Globalization;
using System.Text.RegularExpressions;

namespace SideRow.Desktop;

internal sealed record SeasonGroup(int SeasonNumber, string Label, string FolderPath, string[] VideoPaths);

internal static class SeasonScanner
{
    private static readonly Regex PureSeason = new(
        @"^(?:season|sezon|series|staffel|temporada|saison|s)[ ._-]*0*([0-9]{1,3})$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex PrefixedSeason = new(
        @"^(?<stem>.+?)[ ._-]+(?:season|sezon|series|staffel|temporada|saison|s)[ ._-]*0*(?<num>[0-9]{1,3})$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex CompactSeason = new(
        @"^(?<stem>[\p{L}][\p{L}\p{N}_ .-]{1,}?)(?:season|sezon|s)0*(?<num>[0-9]{1,2})$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex NonAlphaNum = new(@"[\s._-]+", RegexOptions.CultureInvariant);
    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".mkv", ".mp4", ".mov", ".m4v", ".webm", ".avi", ".ts" };
    private static readonly HashSet<string> GenericRootNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "film", "films", "dizi", "diziler", "movie", "movies", "series", "tv", "shows",
        "downloads", "download", "videos", "video", "media",
        "siderow", "siderow-downloads", "desktop", "documents", "users", "home"
    };
    private static readonly StringComparer Paths = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    public static string NormalizeStem(string? value) =>
        string.IsNullOrWhiteSpace(value) ? "" : NonAlphaNum.Replace(value.Trim(), "").ToLowerInvariant();

    public static bool TryParseSeasonFolder(string? folderName, out string normalizedStem, out int seasonNumber)
    {
        normalizedStem = "";
        seasonNumber = 0;
        if (string.IsNullOrWhiteSpace(folderName)) return false;
        var name = folderName.Trim();

        var pure = PureSeason.Match(name);
        if (pure.Success && int.TryParse(pure.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var pureNum) && pureNum > 0)
        {
            seasonNumber = pureNum;
            return true;
        }

        var pref = PrefixedSeason.Match(name);
        if (pref.Success && int.TryParse(pref.Groups["num"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var prefNum) && prefNum > 0)
        {
            var stem = NormalizeStem(pref.Groups["stem"].Value);
            if (stem.Length > 0)
            {
                normalizedStem = stem;
                seasonNumber = prefNum;
                return true;
            }
        }

        var compact = CompactSeason.Match(name);
        if (compact.Success && int.TryParse(compact.Groups["num"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var compactNum) && compactNum > 0)
        {
            var stem = NormalizeStem(compact.Groups["stem"].Value);
            if (stem.Length >= 2)
            {
                normalizedStem = stem;
                seasonNumber = compactNum;
                return true;
            }
        }

        return false;
    }

    public static bool IsGenericRoot(string? directoryPath)
    {
        if (string.IsNullOrWhiteSpace(directoryPath)) return true;
        try
        {
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directoryPath));
            var root = Path.TrimEndingDirectorySeparator(Path.GetPathRoot(full) ?? "");
            if (Paths.Equals(full, root)) return true;
            var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrEmpty(profile) && Paths.Equals(full, Path.TrimEndingDirectorySeparator(Path.GetFullPath(profile))))
                return true;
            if (DownloadOrganizer.IsManagedRoot(full)) return true;
            var name = Path.GetFileName(full);
            return name.Length == 0 || GenericRootNames.Contains(name);
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException)
        {
            return true;
        }
    }

    public static SeasonGroup[] DiscoverSeasons(string currentVideoPath, IReadOnlyList<string>? knownPaths = null)
    {
        if (string.IsNullOrWhiteSpace(currentVideoPath)) return [];
        var currentFull = Path.GetFullPath(currentVideoPath);
        var currentDir = Path.GetDirectoryName(currentFull);
        if (string.IsNullOrEmpty(currentDir)) return [];

        var bySeason = new Dictionary<int, (string Folder, HashSet<string> Videos)>();
        void AddVideo(int season, string folder, string video)
        {
            if (season <= 0) return;
            if (!bySeason.TryGetValue(season, out var entry))
                bySeason[season] = entry = (folder, new HashSet<string>(Paths));
            entry.Videos.Add(Path.GetFullPath(video));
        }

        var currentEpisode = Episode.Parse(currentFull);
        var showStem = NormalizeStem(currentEpisode.Series);

        // 1. Sibling season-folder discovery starting from current video's folder.
        var curFolderName = Path.GetFileName(currentDir);
        if (TryParseSeasonFolder(curFolderName, out var folderStem, out var curSeason))
        {
            var parentDir = Path.GetDirectoryName(currentDir);
            if (folderStem.Length > 0 && showStem.Length == 0)
                showStem = folderStem;
            if (!string.IsNullOrEmpty(parentDir) && Directory.Exists(parentDir))
            {
                var parentStem = NormalizeStem(Path.GetFileName(parentDir));
                var allowPureSiblings = !IsGenericRoot(parentDir);
                if (folderStem.Length == 0 && showStem.Length == 0 && allowPureSiblings)
                    showStem = parentStem;

                if (folderStem.Length > 0 || allowPureSiblings)
                {
                    foreach (var sibling in EnumerateSubdirectories(parentDir))
                    {
                        if (!TryParseSeasonFolder(Path.GetFileName(sibling), out var sibStem, out var sibSeason))
                            continue;
                        var matches = folderStem.Length > 0
                            ? sibStem.Length > 0 && sibStem == folderStem
                            : sibStem.Length == 0 || (allowPureSiblings && sibStem == parentStem);
                        if (!matches) continue;
                        foreach (var video in EnumerateVideos(sibling))
                            AddVideo(sibSeason, sibling, video);
                    }
                }
            }

            if (curSeason > 0 && !bySeason.ContainsKey(curSeason))
            {
                foreach (var video in EnumerateVideos(currentDir))
                    AddVideo(curSeason, currentDir, video);
            }
        }

        // 2. Merge known paths belonging to the same show (e.g. parent show folder or Library card).
        if (knownPaths is { Count: > 0 } && (showStem.Length > 0 || currentEpisode.Number != null))
        {
            var targetStem = showStem;
            if (targetStem.Length == 0)
                targetStem = NormalizeStem(currentEpisode.Series);

            if (targetStem.Length > 0)
            {
                foreach (var candidate in knownPaths)
                {
                    if (string.IsNullOrWhiteSpace(candidate) || !IsVideoFile(candidate)) continue;
                    var full = Path.GetFullPath(candidate);
                    var ep = Episode.Parse(full);
                    var candStem = NormalizeStem(ep.Series);
                    var folder = Path.GetDirectoryName(full) ?? "";
                    var candSeason = ep.Season ?? 0;
                    if (TryParseSeasonFolder(Path.GetFileName(folder), out var fStem, out var fSeason))
                    {
                        if (candStem.Length == 0) candStem = fStem;
                        if (candSeason <= 0) candSeason = fSeason;
                    }
                    if (candStem == targetStem && candSeason > 0 && (ep.Number != null || bySeason.ContainsKey(candSeason)))
                        AddVideo(candSeason, folder, full);
                }
            }
        }

        return bySeason
            .OrderBy(kv => kv.Key)
            .Select(kv => new SeasonGroup(
                kv.Key,
                T("library.seasonNumber", ("number", kv.Key)),
                kv.Value.Folder,
                kv.Value.Videos.Order(Comparer<string>.Create(Episode.Compare)).ToArray()))
            .Where(group => group.VideoPaths.Length > 0)
            .ToArray();
    }

    private static bool IsVideoFile(string path) =>
        !MediaReplacement.Staging(path) &&
        VideoExtensions.Contains(Path.GetExtension(path));

    internal static string[] EnumerateSubdirectories(string dir)
    {
        try
        {
            return Directory.EnumerateDirectories(dir, "*", new EnumerationOptions
            {
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint
            }).ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }
    }

    internal static string[] EnumerateVideos(string dir)
    {
        try
        {
            return Directory.EnumerateFiles(dir, "*", new EnumerationOptions
            {
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint
            }).Where(IsVideoFile).ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }
    }
}
