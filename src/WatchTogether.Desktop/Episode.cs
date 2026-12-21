using System.Globalization;
using System.Text.RegularExpressions;

namespace WatchTogether.Desktop;

public sealed record Episode(string Title, string Series, int? Season, int? Number, int? Last, string Token, string Badges)
{
    static readonly Regex Numbering = new(
        @"(?<![\p{L}\p{N}])(?:(?:s(?<season>[0-9]{1,3})[ ._-]*e|(?<season>[0-9]{1,3})x|e(?:p(?:isode)?[ ._-]*)?)(?<number>[0-9]{1,4}))(?:(?:[ ._]*e|[ ._]*-[ ._]*e?)(?<last>[0-9]{1,4}))?(?![\p{L}\p{N}])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    static readonly Regex SeasonFolder = new(@"^(?:season|sezon|series|s)[ ._-]*([0-9]{1,3})$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    static readonly Regex PrefixedSeasonFolder = new(@"^(?<stem>.+?)[ ._-]+(?:season|sezon|series|s)[ ._-]*0*(?<num>[0-9]{1,3})$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    static readonly Regex CompactSeasonFolder = new(@"^(?<stem>[\p{L}][\p{L}\p{N}_ .-]{1,}?)(?:season|sezon|s)0*(?<num>[0-9]{1,2})$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    static readonly Regex ReleaseTag = new(
        @"(?<![\p{L}\p{N}])(?:[0-9]{3,4}[pi]|4k|uhd|hdr10\+?|hdr|dolby[ ._-]?vision|dv|web[ ._-]?(?:dl|rip)|blu[ ._-]?ray|bdrip|brrip|hdtv|dvd(?:rip)?|remux|(?:[xh][ ._-]?)26[45]|hevc|avc|av1|aac|dts(?:[ ._-]?hd)?|truehd|(?:e?ac3|ddp?|atmos)|10[ ._-]?bit|proper|repack|multi|dual[ ._-]?audio)(?![\p{L}\p{N}])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static Episode Parse(string path)
    {
        var stem = Path.GetFileNameWithoutExtension(path);
        var numbering = Numbering.Match(stem);
        if (!numbering.Success)
            return new Episode(Clean(stem), "", null, null, null, "", GetBadges(stem));

        var season = Read(numbering.Groups["season"]);
        var series = Clean(stem[..numbering.Index]);
        var parent = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(parent))
        {
            var parentName = Path.GetFileName(parent);
            var folder = SeasonFolder.Match(parentName);
            if (folder.Success)
            {
                season ??= Read(folder.Groups[1]);
                if (series.Length == 0)
                    series = Clean(Path.GetFileName(Path.GetDirectoryName(parent) ?? ""));
            }
            else
            {
                var prefixed = PrefixedSeasonFolder.Match(parentName);
                var compact = prefixed.Success ? prefixed : CompactSeasonFolder.Match(parentName);
                if (compact.Success && Read(compact.Groups["num"]) is int num and > 0)
                {
                    season ??= num;
                    if (series.Length == 0)
                        series = Clean(compact.Groups["stem"].Value);
                }
            }
        }

        var number = Read(numbering.Groups["number"]);
        var last = Read(numbering.Groups["last"]);
        var token = (season is int value ? $"S{value:00}" : "") + $"E{number:00}";
        if (last is int end)
            token += $"E{end:00}";
        var title = Clean(stem[(numbering.Index + numbering.Length)..]);
        return new Episode(title.Length > 0 ? title : series.Length > 0 ? series : token,
            series, season, number, last, token, GetBadges(stem));
    }

    static int? Read(Group group) => group.Success
        ? int.Parse(group.Value, CultureInfo.InvariantCulture) : null;

    static string Clean(string text)
    {
        text = Regex.Replace(text.Trim(), @"^(?:\[[^\]]+\][ ._-]*)+", "");
        var tag = ReleaseTag.Match(text);
        if (tag.Success)
            text = text[..tag.Index];
        text = Regex.Replace(text, @"(?:[ ._-]*\[[^\]]+\])+$", "");
        return Regex.Replace(text, @"[._\s]+", " ").Trim(' ', '-', '[', '(', '{');
    }

    static string GetBadges(string stem) => string.Join(" ", ReleaseTag.Matches(stem)
        .Select(match => Regex.Replace(match.Value, @"[ ._-]", "").ToLowerInvariant() switch
        {
            "webdl" => "WEB-DL",
            "webrip" => "WEBRip",
            "bluray" => "Blu-ray",
            var name when name.EndsWith('p') && char.IsDigit(name[0]) => name,
            var name when name.EndsWith('i') && char.IsDigit(name[0]) => name,
            "x264" or "h264" => "H.264",
            "x265" or "h265" => "HEVC",
            var name => name.ToUpperInvariant()
        }).Distinct(StringComparer.OrdinalIgnoreCase));

    public static int Compare(string a, string b)
    {
        var left = Parse(a);
        var right = Parse(b);
        var bySeries = NaturalCompare(left.Number.HasValue ? left.Series : left.Title,
            right.Number.HasValue ? right.Series : right.Title);
        if (bySeries != 0)
            return bySeries;
        var bySeason = Nullable.Compare(left.Season, right.Season);
        if (bySeason != 0)
            return bySeason;
        var byNumber = Nullable.Compare(left.Number, right.Number);
        if (byNumber != 0)
            return byNumber;
        var byEnd = Nullable.Compare(left.Last, right.Last);
        return byEnd != 0 ? byEnd : NaturalCompare(a, b);
    }

    static int NaturalCompare(string a, string b) =>
        CultureInfo.InvariantCulture.CompareInfo.Compare(a, b,
            CompareOptions.IgnoreCase | CompareOptions.NumericOrdering);
}

public sealed record Sidecar(string Path, string Language, bool Forced, bool Sdh)
{
    static readonly HashSet<string> Extensions = new(StringComparer.OrdinalIgnoreCase) { ".srt", ".ass", ".ssa", ".vtt" };
    static readonly Dictionary<string, string> Languages = BuildLanguages();
    public string Label
    {
        get
        {
            var name = Language is "und" or "" ? "Unknown language"
                : Language == "off" ? "Off" : CultureInfo.GetCultureInfo(Language).EnglishName;
            return name + (Forced ? " · Forced" : "") + (Sdh ? " · SDH" : "");
        }
    }

    static Dictionary<string, string> BuildLanguages()
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["und"] = "und", ["unknown"] = "und", ["off"] = "off",
            ["tur"] = "tr", ["turkish"] = "tr", ["türkçe"] = "tr",
            ["eng"] = "en", ["english"] = "en"
        };
        foreach (var culture in CultureInfo.GetCultures(CultureTypes.NeutralCultures))
        {
            var iso = culture.TwoLetterISOLanguageName;
            if (iso.Length != 2 || culture.Name.Length == 0)
                continue;
            result.TryAdd(iso, iso);
            result.TryAdd(culture.Name, iso);
            result.TryAdd(culture.ThreeLetterISOLanguageName, iso);
            result.TryAdd(culture.EnglishName, iso);
            result.TryAdd(culture.NativeName, iso);
        }
        return result;
    }

    public static string LanguageCode(string text) => Languages.GetValueOrDefault(text.Trim(), "und");

    public static Sidecar Describe(string path) => Describe(path, System.IO.Path.GetFileNameWithoutExtension(path));

    static Sidecar Describe(string path, string name)
    {
        name = Regex.Replace(name, @"^\d+[ ._-]+", "");
        var parts = Regex.Split(name.Trim(' ', '.', '_', '-'), @"[._\s\[\]()]+");
        var language = "und";
        var forced = false;
        var sdh = false;
        for (var index = parts.Length - 1; index >= 0; index--)
        {
            if (parts[index].Equals("forced", StringComparison.OrdinalIgnoreCase))
                forced = true;
            else if (parts[index].Equals("sdh", StringComparison.OrdinalIgnoreCase)
                || parts[index].Equals("cc", StringComparison.OrdinalIgnoreCase))
                sdh = true;
            else
            {
                var code = LanguageCode(parts[index]);
                if (language != "und" || code is "und" or "off")
                    break;
                language = code;
            }
        }
        return new Sidecar(path, language, forced, sdh);
    }

    public static Sidecar[] Find(string movie,bool includeEmbedded=false) =>
        FindCompanions(movie, IsSubtitle, ["Subs", "Subtitles"])
            .Where(s => includeEmbedded || !EmbeddedSubtitleRegistry.Suppressed(movie, s.Path)).ToArray();

    static readonly HashSet<string> AudioExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".aac", ".ac3", ".eac3", ".dts", ".flac", ".m4a", ".mka", ".mp3",
        ".ogg", ".opus", ".wav", ".wma", ".aiff", ".aif", ".alac"
    };

    internal static bool IsAudio(string file) => AudioExtensions.Contains(System.IO.Path.GetExtension(file));

    internal static Sidecar[] FindAudio(string movie) =>
        FindCompanions(movie, IsAudio, ["Audio", "Dubs"]).ToArray();

    static List<Sidecar> FindCompanions(string movie, Func<string,bool> accepts, string[] folders)
    {
        var fullPath = System.IO.Path.GetFullPath(movie);
        var directory = System.IO.Path.GetDirectoryName(fullPath);
        if (directory is null || !Directory.Exists(directory))
            return [];

        var stem = System.IO.Path.GetFileNameWithoutExtension(fullPath);
        var episode = Episode.Parse(fullPath);
        var result = new List<Sidecar>();
        foreach (var file in Entries(directory, false).Where(accepts))
            if (StemSuffix(file, stem) is string suffix)
                result.Add(Describe(file, suffix));

        var directories = Entries(directory, true).Where(folder =>
            folders.Contains(System.IO.Path.GetFileName(folder), StringComparer.OrdinalIgnoreCase)).ToArray();
        foreach (var folder in directories)
            foreach (var file in Entries(folder, false).Where(accepts))
                if (StemSuffix(file, stem) is string suffix)
                    result.Add(Describe(file, suffix));
                else if (MatchesEpisode(file, episode))
                    result.Add(Describe(file));

        foreach (var folder in directories)
            foreach (var nested in Entries(folder, true))
                if (System.IO.Path.GetFileName(nested).Equals(stem, StringComparison.OrdinalIgnoreCase)
                    || MatchesEpisode(nested + ".folder", episode))
                    result.AddRange(Entries(nested, false).Where(accepts).Select(Describe));
        return result;
    }

    static string? StemSuffix(string file, string stem)
    {
        var name = System.IO.Path.GetFileNameWithoutExtension(file);
        if (name.Equals(stem, StringComparison.OrdinalIgnoreCase))
            return "";
        return name.StartsWith(stem + ".", StringComparison.OrdinalIgnoreCase)
            ? name[(stem.Length + 1)..] : null;
    }

    static bool MatchesEpisode(string path, Episode movie)
    {
        if (movie.Number is null)
            return false;
        var candidate = Episode.Parse(path);
        return candidate.Number == movie.Number && candidate.Last == movie.Last
            && (candidate.Season is null || candidate.Season == movie.Season)
            && (candidate.Series.Length == 0 || candidate.Series.Equals(movie.Series, StringComparison.OrdinalIgnoreCase));
    }

    static bool IsSubtitle(string file) => Extensions.Contains(System.IO.Path.GetExtension(file));

    static string[] Entries(string folder, bool directories)
    {
        try
        {
            return Directory.EnumerateFileSystemEntries(folder, "*", new EnumerationOptions
            {
                AttributesToSkip = FileAttributes.ReparsePoint,
                IgnoreInaccessible = true
            }).Where(path => Directory.Exists(path) == directories)
                .OrderBy(path => path, StringComparer.OrdinalIgnoreCase).ToArray();
        }
        catch (IOException) { return []; }
        catch (UnauthorizedAccessException) { return []; }
    }
}
