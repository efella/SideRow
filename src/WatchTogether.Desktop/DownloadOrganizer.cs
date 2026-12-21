using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace WatchTogether.Desktop;

internal static class DownloadOrganizer
{
    public const string MarkerFileName = ".watchtogether-library.json";
    private const string MarkerJson = "{\"app\":\"WatchTogether\",\"version\":1}\n";
    private static readonly StringComparer Paths = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private static readonly Regex LeadingBracket = new(@"^(?:\[[^\]]+\][ ._-]*)+", RegexOptions.CultureInvariant);
    private static readonly Regex TrailingBracket = new(@"(?:[ ._-]*\[[^\]]+\])+$", RegexOptions.CultureInvariant);
    private static readonly Regex ReleaseTag = new(
        @"(?<![\p{L}\p{N}])(?:[0-9]{3,4}[pi]|4k|uhd|hdr10\+?|hdr|dolby[ ._-]?vision|dv|web[ ._-]?(?:dl|rip)|blu[ ._-]?ray|bdrip|brrip|hdtv|dvd(?:rip)?|remux|(?:[xh][ ._-]?)26[45]|hevc|avc|av1|aac|dts(?:[ ._-]?hd)?|truehd|(?:e?ac3|ddp?|atmos)|10[ ._-]?bit|proper|repack|multi|dual[ ._-]?audio)(?![\p{L}\p{N}])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex InvalidChars = new(
        @"[<>:""/\\|?*\x00-\x1f\x7f-\x9f\u202a-\u202e\u2066-\u2069]",
        RegexOptions.CultureInvariant);
    private static readonly Regex ReservedName = new(
        @"^(con|prn|aux|nul|com[0-9¹²³]|lpt[0-9¹²³]|conin\$|conout\$)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex Separators = new(@"[\s._-]+", RegexOptions.CultureInvariant);

    public static bool IsManagedRoot(string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory)) return false;
        try
        {
            if (!Directory.Exists(directory)) return false;
            if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0) return false;
            var marker = Path.Combine(directory, MarkerFileName);
            var info = new FileInfo(marker);
            if (!info.Exists || info.Length > 4096 || (info.Attributes & FileAttributes.ReparsePoint) != 0)
                return false;
            using var doc = JsonDocument.Parse(File.ReadAllText(marker));
            return doc.RootElement.TryGetProperty("app", out var app) &&
                app.ValueKind == JsonValueKind.String &&
                app.GetString() == "WatchTogether";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            return false;
        }
    }

    public static string ResolveManagedRoot(string chosenDirectory)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(chosenDirectory));
        if (IsManagedRoot(full)) return full;

        foreach (var name in CandidateNames())
        {
            var candidate = Path.Combine(full, name);
            if (IsManagedRoot(candidate)) return candidate;
            if (!Directory.Exists(candidate) && !File.Exists(candidate))
                return candidate;
        }
        throw new IOException("Could not find a non-colliding WatchTogether download folder.");
    }

    public static string EnsureManagedRoot(string chosenDirectory)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(chosenDirectory));
        if (IsManagedRoot(full)) return full;

        Directory.CreateDirectory(full);
        foreach (var name in CandidateNames())
        {
            var candidate = Path.Combine(full, name);
            if (IsManagedRoot(candidate)) return candidate;
            if (Directory.Exists(candidate) || File.Exists(candidate)) continue;
            Directory.CreateDirectory(candidate);
            if ((File.GetAttributes(candidate) & FileAttributes.ReparsePoint) != 0)
                continue;
            var marker = Path.Combine(candidate, MarkerFileName);
            File.WriteAllText(marker, MarkerJson, new UTF8Encoding(false));
            return candidate;
        }
        throw new IOException("Could not create a non-colliding WatchTogether download folder.");
    }

    private static IEnumerable<string> CandidateNames()
    {
        yield return "WatchTogether";
        yield return "WatchTogether-Downloads";
        for (int n = 2; n <= 99; n++)
            yield return $"WatchTogether-{n}";
    }

    public static string? FindManagedRootAncestor(string filePath)
    {
        try
        {
            if (!Path.IsPathFullyQualified(filePath)) return null;
            var current = Path.GetDirectoryName(Path.GetFullPath(filePath));
            for (int depth = 0; depth < 5 && !string.IsNullOrEmpty(current); depth++)
            {
                if (Directory.Exists(current) && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    return null;
                if (IsManagedRoot(current))
                    return Path.TrimEndingDirectorySeparator(current);
                current = Path.GetDirectoryName(current);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
        return null;
    }

    public static string SanitizeSegment(string? text, string fallback = "Media")
    {
        if (string.IsNullOrWhiteSpace(text)) return fallback;
        var clean = LeadingBracket.Replace(text.Trim().Normalize(NormalizationForm.FormC), "");
        var tag = ReleaseTag.Match(clean);
        if (tag.Success && tag.Index > 0) clean = clean[..tag.Index];
        clean = TrailingBracket.Replace(clean, "");
        clean = InvalidChars.Replace(clean, " ");
        clean = Separators.Replace(clean, "_").Trim('.', '_', '-');
        while (Encoding.UTF8.GetByteCount(clean) > 80 && clean.Length > 0)
        {
            var trim = char.IsLowSurrogate(clean[^1]) && clean.Length >= 2 ? 2 : 1;
            clean = clean[..^trim].TrimEnd('.', '_', '-');
        }
        if (clean.Length == 0 || clean is "." or ".." || ReservedName.IsMatch(clean))
            return fallback;
        return clean;
    }

    public static string PreviewTargetDirectory(string chosenDirectory, string fileName, bool isSeason)
    {
        if (string.IsNullOrWhiteSpace(chosenDirectory)) return "";
        try
        {
            var root = ResolveManagedRoot(chosenDirectory);
            var ep = Episode.Parse(fileName);
            if (isSeason || ep.Number != null)
            {
                var series = SanitizeSegment(ep.Series.Length > 0 ? ep.Series : ep.Title, "Series");
                var season = ep.Season ?? 1;
                return Path.Combine(root, "Series", series, $"{series}_Season_{season}");
            }
            var movie = SanitizeSegment(ep.Title.Length > 0 ? ep.Title : Path.GetFileNameWithoutExtension(fileName), "Movie");
            return Path.Combine(root, "Movies", movie);
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException)
        {
            return "";
        }
    }

    public static string[] MergeRoot(IEnumerable<string>? existing, string root)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        return (existing ?? [])
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Append(full)
            .Select(p => Path.TrimEndingDirectorySeparator(Path.GetFullPath(p)))
            .Distinct(Paths)
            .ToArray();
    }

    public static string FormatPathPreview(string fullPath, int maxLength = 68)
    {
        if (string.IsNullOrWhiteSpace(fullPath)) return "";
        var sep = fullPath.Contains('/') && !fullPath.Contains('\\') ? '/' : '\\';
        var sepStr = sep.ToString();
        if (fullPath.Length <= maxLength) return fullPath;

        string root;
        string rest;
        if (fullPath.Length >= 3 && char.IsAsciiLetter(fullPath[0]) && fullPath[1] == ':' &&
            (fullPath[2] == '\\' || fullPath[2] == '/'))
        {
            root = fullPath[..2] + sep;
            rest = fullPath[3..];
        }
        else if (fullPath.StartsWith(@"\\", StringComparison.Ordinal))
        {
            var trimmed = fullPath[2..];
            var shareParts = trimmed.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
            if (shareParts.Length >= 2)
            {
                root = @"\\" + shareParts[0] + sep + shareParts[1] + sep;
                rest = string.Join(sepStr, shareParts.Skip(2));
            }
            else
            {
                root = @"\\";
                rest = trimmed;
            }
        }
        else if (fullPath.StartsWith('/'))
        {
            root = "/";
            rest = fullPath[1..];
        }
        else
        {
            root = "";
            rest = fullPath;
        }

        var segments = rest.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0) return fullPath;

        var tailStart = -1;
        for (int i = segments.Length - 1; i >= 0; i--)
        {
            if (segments[i].StartsWith("WatchTogether", StringComparison.OrdinalIgnoreCase))
            {
                tailStart = i;
                break;
            }
        }
        if (tailStart <= 0)
            tailStart = Math.Max(0, segments.Length - 2);

        if (tailStart == 0)
            return root + string.Join(sepStr, segments);

        var tail = string.Join(sepStr, segments.Skip(tailStart));
        if (tailStart > 1)
        {
            var withFirst = $"{root}{segments[0]}{sep}…{sep}{tail}";
            if (withFirst.Length <= maxLength)
                return withFirst;
        }

        var withRoot = $"{root}…{sep}{tail}";
        if (withRoot.Length <= maxLength)
            return withRoot;

        // Keep as many trailing segments intact as fit; always keep the final leaf intact.
        var kept = new List<string> { segments[^1] };
        for (int i = segments.Length - 2; i >= tailStart; i--)
        {
            var candidate = $"{root}…{sep}{segments[i]}{sep}{string.Join(sepStr, kept)}";
            if (candidate.Length > maxLength) break;
            kept.Insert(0, segments[i]);
        }
        return $"{root}…{sep}{string.Join(sepStr, kept)}";
    }

    public static string InsertPathWrapHints(string path)
    {
        if (string.IsNullOrEmpty(path)) return "";
        return path.Replace("\\", "\\\u200B", StringComparison.Ordinal)
                   .Replace("/", "/\u200B", StringComparison.Ordinal);
    }
}
