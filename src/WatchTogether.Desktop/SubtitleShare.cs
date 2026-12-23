using System.Text;
using System.Text.RegularExpressions;

namespace WatchTogether.Desktop;

internal static class SubtitleShare
{
    public const long MaxSubtitleBytes = 25L * 1024 * 1024;
    public static readonly string[] AllowedExtensions = [".srt", ".ass", ".ssa", ".vtt"];

    private static readonly Regex ReservedName = new(
        @"^(con|prn|aux|nul|com[0-9¹²³]|lpt[0-9¹²³]|conin\$|conout\$)(?:\..*)?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static bool IsAllowedExtension(string? pathOrName)
    {
        if (string.IsNullOrWhiteSpace(pathOrName)) return false;
        var ext = Path.GetExtension(pathOrName);
        return AllowedExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase);
    }

    public static bool IsValidSize(long bytes) => bytes > 0 && bytes <= MaxSubtitleBytes;

    public static bool TrySanitizeFileName(string? rawName, out string sanitized)
    {
        sanitized = "";
        if (string.IsNullOrWhiteSpace(rawName)) return false;
        if (rawName.Contains("..", StringComparison.Ordinal) ||
            rawName.Contains('/') ||
            rawName.Contains('\\') ||
            Path.IsPathRooted(rawName) ||
            (rawName.Length >= 2 && rawName[1] == ':'))
            return false;

        var leaf = Path.GetFileName(rawName).Normalize(NormalizationForm.FormC);
        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(leaf.Length);
        foreach (var ch in leaf)
        {
            if (char.IsControl(ch) || IsBidiOverride(ch) || invalid.Contains(ch) || ch is '<' or '>' or ':' or '"' or '|' or '?' or '*')
                continue;
            sb.Append(ch);
        }

        var clean = sb.ToString().Trim(' ', '.');
        if (clean.Length == 0 || clean.Contains("..", StringComparison.Ordinal)) return false;
        if (ReservedName.IsMatch(clean)) return false;
        if (!IsAllowedExtension(clean)) return false;
        var stem = Path.GetFileNameWithoutExtension(clean).Trim(' ', '.');
        if (stem.Length == 0) return false;
        if (Encoding.UTF8.GetByteCount(clean) > 180) return false;

        sanitized = clean;
        return true;
    }

    public static bool TryResolveDestinationPath(string managedRoot, string? rawName, out string destinationPath)
    {
        destinationPath = "";
        if (string.IsNullOrWhiteSpace(managedRoot) || !TrySanitizeFileName(rawName, out var clean))
            return false;
        try
        {
            var rootFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(managedRoot));
            var candidate = Path.GetFullPath(Path.Combine(rootFull, clean));
            var parent = Path.TrimEndingDirectorySeparator(Path.GetDirectoryName(candidate) ?? "");
            var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
            if (!comparer.Equals(parent, rootFull))
                return false;
            destinationPath = candidate;
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    public static bool TryValidateFileForSend(string? filePath, out string error)
    {
        error = "";
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            error = "Subtitle file not found.";
            return false;
        }
        if (!IsAllowedExtension(filePath))
        {
            error = "Only .srt, .ass, .ssa, and .vtt subtitles can be shared.";
            return false;
        }
        try
        {
            var info = new FileInfo(filePath);
            if (info.Length <= 0)
            {
                error = "Subtitle file is empty.";
                return false;
            }
            if (info.Length > MaxSubtitleBytes)
            {
                error = "Subtitle file exceeds the 25 MiB limit.";
                return false;
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = "Could not read the subtitle file.";
            return false;
        }
    }

    public static bool TryValidateReceivedFile(string? filePath, string managedRoot, out string fullPath)
    {
        fullPath = "";
        if (string.IsNullOrWhiteSpace(filePath) || string.IsNullOrWhiteSpace(managedRoot))
            return false;
        try
        {
            var rootFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(managedRoot));
            var candidate = Path.GetFullPath(filePath);
            var parent = Path.TrimEndingDirectorySeparator(Path.GetDirectoryName(candidate) ?? "");
            var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
            if (!comparer.Equals(parent, rootFull))
                return false;
            if (!IsAllowedExtension(candidate) || !File.Exists(candidate))
                return false;
            var info = new FileInfo(candidate);
            if (!IsValidSize(info.Length))
                return false;
            fullPath = candidate;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or PathTooLongException)
        {
            return false;
        }
    }

    public static string GetReceivedSubtitlesDirectory(string dataRoot) =>
        Path.Combine(dataRoot, "received-subtitles");

    private static bool IsBidiOverride(char ch) =>
        ch is >= '\u202A' and <= '\u202E' or >= '\u2066' and <= '\u2069';
}
