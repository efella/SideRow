using System.Globalization;
using System.Text;

namespace WatchTogether.Desktop;

internal static class TransferCompanions
{
    public const int MaxCompanionsPerVideo = 32;
    public const int MaxSeasonFiles = 1024;
    public const long MaxSubtitleBytes = 16L * 1024 * 1024;
    public const long MaxAudioBytes = 2L * 1024 * 1024 * 1024;

    private static StringComparer PathComparer =>
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private sealed record Candidate(string Path, int Tier, int PreferenceIndex, int OriginalIndex, bool IsAudio);

    public static string[] SelectForVideo(
        IReadOnlyList<string> subtitlePaths,
        IReadOnlyList<string> audioPaths,
        IReadOnlyList<string> preferredSubtitleLanguages,
        IReadOnlyList<string> preferredAudioLanguages,
        int maxCompanions = MaxCompanionsPerVideo,
        Func<string, long?>? getFileSize = null)
    {
        if (maxCompanions <= 0)
            return [];

        getFileSize ??= TryGetFileSize;
        var seen = new HashSet<string>(PathComparer);
        var validSubs = new List<string>();
        var validAudios = new List<string>();

        foreach (var path in subtitlePaths)
        {
            if (string.IsNullOrWhiteSpace(path) || !SubtitleShare.IsAllowedExtension(path))
                continue;
            if (!seen.Add(path))
                continue;
            var size = getFileSize(path);
            if (size is > 0 and <= MaxSubtitleBytes)
                validSubs.Add(path);
        }

        foreach (var path in audioPaths)
        {
            if (string.IsNullOrWhiteSpace(path) || !Sidecar.IsAudio(path))
                continue;
            if (!seen.Add(path))
                continue;
            var size = getFileSize(path);
            if (size is > 0 and <= MaxAudioBytes)
                validAudios.Add(path);
        }

        if (validSubs.Count + validAudios.Count <= maxCompanions)
            return validSubs.Concat(validAudios).ToArray();

        var subPref = BuildLanguageRanks(preferredSubtitleLanguages);
        var audioPref = BuildLanguageRanks(preferredAudioLanguages);
        var uiLang = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName.ToLowerInvariant();
        if (uiLang.Length != 2)
            uiLang = "";

        var ranked = new List<Candidate>(validSubs.Count + validAudios.Count);
        for (var i = 0; i < validSubs.Count; i++)
        {
            var path = validSubs[i];
            var lang = Sidecar.Describe(path).Language;
            int tier;
            int prefIdx;
            if (subPref.TryGetValue(lang, out var rank))
            {
                tier = 1;
                prefIdx = rank;
            }
            else if ((uiLang.Length == 2 && string.Equals(lang, uiLang, StringComparison.OrdinalIgnoreCase)) ||
                     string.Equals(lang, "en", StringComparison.OrdinalIgnoreCase))
            {
                tier = 2;
                prefIdx = string.Equals(lang, uiLang, StringComparison.OrdinalIgnoreCase) ? 0 : 1;
            }
            else
            {
                tier = 4;
                prefIdx = int.MaxValue;
            }
            ranked.Add(new Candidate(path, tier, prefIdx, i, IsAudio: false));
        }

        for (var i = 0; i < validAudios.Count; i++)
        {
            var path = validAudios[i];
            var lang = Sidecar.Describe(path).Language;
            int tier;
            int prefIdx;
            if (audioPref.TryGetValue(lang, out var rank))
            {
                tier = 0;
                prefIdx = rank;
            }
            else
            {
                tier = 3;
                prefIdx = int.MaxValue;
            }
            ranked.Add(new Candidate(path, tier, prefIdx, i, IsAudio: true));
        }

        var selected = ranked
            .OrderBy(c => c.Tier)
            .ThenBy(c => c.PreferenceIndex)
            .ThenBy(c => c.OriginalIndex)
            .Take(maxCompanions)
            .ToArray();

        return selected
            .Where(c => !c.IsAudio)
            .OrderBy(c => c.OriginalIndex)
            .Concat(selected.Where(c => c.IsAudio).OrderBy(c => c.OriginalIndex))
            .Select(c => c.Path)
            .ToArray();
    }

    public static string[][] CapSeasonCompanions(
        IReadOnlyList<string[]> perEpisodeCompanions,
        int startIndex = 0,
        int maxTotalFiles = MaxSeasonFiles)
    {
        var count = perEpisodeCompanions.Count;
        if (count == 0)
            return [];

        var result = new string[count][];
        var total = 0;
        for (var i = 0; i < count; i++)
        {
            var list = perEpisodeCompanions[i];
            result[i] = list.Length <= MaxCompanionsPerVideo
                ? list.ToArray()
                : list.Take(MaxCompanionsPerVideo).ToArray();
            total += result[i].Length;
        }

        var budget = Math.Max(0, maxTotalFiles - count);
        if (total <= budget)
            return result;

        var start = ((startIndex % count) + count) % count;
        var baseCap = budget / count;
        var extra = budget % count;

        for (var offset = 0; offset < count; offset++)
        {
            var idx = (start + offset) % count;
            var cap = baseCap + (offset < extra ? 1 : 0);
            if (result[idx].Length > cap)
                result[idx] = result[idx].Take(cap).ToArray();
        }

        return result;
    }

    public static string[] BuildShareNames(string[] paths)
    {
        if (paths.Length == 0)
            return [];

        var stem = Path.GetFileNameWithoutExtension(paths[0]).Normalize(NormalizationForm.FormC).Trim(' ', '.');
        if (stem.Length == 0)
            stem = "video";

        // Keep the entire package discoverable after flattening nested language folders.
        while (Encoding.UTF8.GetByteCount(stem) > 150)
            stem = stem[..(char.IsLowSurrogate(stem[^1]) ? ^2 : ^1)];
        stem = stem.TrimEnd(' ', '.');
        if (stem.Length == 0)
            stem = "video";

        return paths.Select((path, i) =>
        {
            if (i == 0)
                return stem + Path.GetExtension(path);
            var sub = Sidecar.Describe(path);
            return $"{stem}.{i.ToString(CultureInfo.InvariantCulture)}.{sub.Language}" +
                   (sub.Forced ? ".forced" : "") +
                   (sub.Sdh ? ".sdh" : "") +
                   Path.GetExtension(path);
        }).ToArray();
    }

    private static Dictionary<string, int> BuildLanguageRanks(IReadOnlyList<string> languages)
    {
        var map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < languages.Count; i++)
        {
            var lang = languages[i]?.Trim();
            if (string.IsNullOrEmpty(lang) || string.Equals(lang, "off", StringComparison.OrdinalIgnoreCase))
                continue;
            map.TryAdd(lang, i);
        }
        return map;
    }

    private static long? TryGetFileSize(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists ? info.Length : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }
}
