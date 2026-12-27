using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SideRow.Desktop;

/// <summary>A new time for every line: the old one times <paramref name="Scale"/>, plus <paramref name="OffsetMs"/>.</summary>
internal sealed record TimingCorrection(double Scale, long OffsetMs)
{
    internal bool Usable => double.IsFinite(Scale) && Scale is > 0.5 and < 2 && Math.Abs(OffsetMs) < 24 * 3600_000L;
    internal long Apply(long ms) => (long)Math.Round(ms * Scale) + OffsetMs;
}

/// <summary>Changes the times in a subtitle file and leaves everything else, such as ASS styles, as it was.</summary>
internal static partial class SubtitleRetimer
{
    [GeneratedRegex(@"^(?<lead>\s*)(?<start>(?:\d{1,3}:)?\d{1,2}:\d{1,2}[,.]\d{1,3})(?<arrow>\s*-->\s*)(?<end>(?:\d{1,3}:)?\d{1,2}:\d{1,2}[,.]\d{1,3})")]
    private static partial Regex Arrow();
    [GeneratedRegex(@"<(?<time>(?:\d{1,3}:)?\d{1,2}:\d{2}\.\d{3})>")]
    private static partial Regex Inline();

    internal static string Apply(string text, string extension, TimingCorrection correction)
    {
        var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n').ToList();
        return string.Join('\n', extension.ToLowerInvariant() is ".ass" or ".ssa" ? Ass(lines, correction) : Arrows(lines, correction));
    }

    private static List<string> Arrows(List<string> lines, TimingCorrection correction)
    {
        var result = new List<string>(lines.Count);
        for (var i = 0; i < lines.Count; i++)
        {
            var match = Arrow().Match(lines[i]);
            if (!match.Success)
            {
                result.Add(Inline().Replace(lines[i], m => $"<{Shift(m.Groups["time"].Value, correction, out _)}>"));
                continue;
            }
            var start = Shift(match.Groups["start"].Value, correction, out _);
            var end = Shift(match.Groups["end"].Value, correction, out var endMs);
            if (endMs <= 0)
            {
                // The line would end before the video starts. Players show such lines at odd moments.
                if (result.Count > 0 && result[^1].Trim().Length > 0) result.RemoveAt(result.Count - 1);
                while (i + 1 < lines.Count && lines[i + 1].Trim().Length > 0) i++;
                continue;
            }
            result.Add(match.Groups["lead"].Value + start + match.Groups["arrow"].Value + end + lines[i][match.Length..]);
        }
        return result;
    }

    private static List<string> Ass(List<string> lines, TimingCorrection correction)
    {
        int start = 1, end = 2;
        var events = false;
        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i].Trim();
            if (line.StartsWith('['))
            {
                events = line.Equals("[Events]", StringComparison.OrdinalIgnoreCase);
                continue;
            }
            if (!events) continue;
            var colon = lines[i].IndexOf(':');
            if (colon < 0) continue;
            var kind = lines[i][..colon].Trim();
            if (kind.Equals("Format", StringComparison.OrdinalIgnoreCase))
            {
                var names = lines[i][(colon + 1)..].Split(',').Select(n => n.Trim().ToLowerInvariant()).ToList();
                if (names.IndexOf("start") is >= 0 and var s && names.IndexOf("end") is >= 0 and var e) (start, end) = (s, e);
                continue;
            }
            if (!kind.Equals("Dialogue", StringComparison.OrdinalIgnoreCase) && !kind.Equals("Comment", StringComparison.OrdinalIgnoreCase)) continue;
            var parts = lines[i][(colon + 1)..].Split(',', Math.Max(start, end) + 2);
            if (parts.Length <= Math.Max(start, end) ||
                !SubtitleParser.TryParseAssTimestamp(parts[start], out var startMs) ||
                !SubtitleParser.TryParseAssTimestamp(parts[end], out var endMs)) continue;
            var newEnd = correction.Apply(endMs);
            parts[start] = AssTime(correction.Apply(startMs));
            parts[end] = AssTime(newEnd);
            // A line that would end before the video starts is kept, but never shown.
            lines[i] = (newEnd <= 0 ? "Comment" : lines[i][..colon]) + ":" + (parts[0].StartsWith(' ') || start == 0 || end == 0 ? "" : " ") + string.Join(',', parts);
        }
        return lines;
    }

    /// <summary>Keeps the way the time was written: its decimal mark, and hours only where there were some.</summary>
    private static string Shift(string raw, TimingCorrection correction, out long ms)
    {
        SubtitleParser.TryParseTimestamp(raw, out var old);
        ms = correction.Apply(old);
        var time = TimeSpan.FromMilliseconds(Math.Max(0, ms));
        var hours = (int)time.TotalHours;
        var mark = raw.Contains(',') ? ',' : '.';
        return (hours > 0 || raw.Count(c => c == ':') == 2 ? $"{hours:00}:" : "") + $"{time.Minutes:00}:{time.Seconds:00}{mark}{time.Milliseconds:000}";
    }

    private static string AssTime(long ms)
    {
        var time = TimeSpan.FromMilliseconds(Math.Max(0, (ms + 5) / 10 * 10));
        return $"{(int)time.TotalHours}:{time.Minutes:00}:{time.Seconds:00}.{time.Milliseconds / 10:00}";
    }
}

/// <summary>
/// Remembers the timing correction of each subtitle file. The files themselves are never changed:
/// the player gets a corrected copy. Files are told apart by their content, so a correction still
/// applies after a file is moved or renamed.
/// </summary>
internal sealed class SubtitleTimingStore(string file, string copies)
{
    private const int MaxEntries = 1000;
    private const long MaxBytes = 25 * 1024 * 1024;
    private readonly Lock gate = new();
    private Dictionary<string, TimingCorrection>? entries;

    internal int CodePage { get; set; }

    internal TimingCorrection? Get(string path)
    {
        try
        {
            lock (gate)
                return Load().Count == 0 ? null : Load().GetValueOrDefault(Key(File.ReadAllBytes(path)));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>Saves a correction, or forgets it when it is null.</summary>
    internal void Set(string path, TimingCorrection? correction)
    {
        var key = Key(File.ReadAllBytes(path));
        lock (gate)
        {
            var all = Load();
            all.Remove(key);
            if (correction is { Usable: true }) all[key] = correction;
            foreach (var old in all.Keys.Take(all.Count - MaxEntries).ToArray()) all.Remove(old);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            var temporary = file + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(all));
            File.Move(temporary, file, true);
        }
    }

    /// <summary>The corrected copy, or the file itself when its timing is fine as it is.</summary>
    internal string Corrected(string path)
    {
        try
        {
            if (!Aligner.Supports(path) || !File.Exists(path) || new FileInfo(path).Length > MaxBytes) return path;
            lock (gate) if (Load().Count == 0) return path;
            var bytes = File.ReadAllBytes(path);
            TimingCorrection? correction;
            lock (gate) correction = Load().GetValueOrDefault(Key(bytes));
            if (correction is not { Usable: true }) return path;
            var name = string.Create(CultureInfo.InvariantCulture, $"{Key(bytes)} {correction.Scale:R} {correction.OffsetMs} {CodePage} {Sidecar.Describe(path).Language}");
            // The copy keeps the name, which carries the language.
            var copy = Path.Combine(copies, Key(Encoding.UTF8.GetBytes(name))[..24], Path.GetFileName(path));
            if (File.Exists(copy)) return copy;
            var text = SubtitleParser.DecodeBytes(bytes, CodePage, Sidecar.Describe(path).Language);
            Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
            var temporary = copy + ".tmp";
            File.WriteAllText(temporary, SubtitleRetimer.Apply(text, Path.GetExtension(path), correction));
            File.Move(temporary, copy, true);
            return copy;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return path; }
    }

    private Dictionary<string, TimingCorrection> Load()
    {
        if (entries != null) return entries;
        try { entries = JsonSerializer.Deserialize<Dictionary<string, TimingCorrection>>(File.ReadAllText(file)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { }
        entries ??= [];
        foreach (var (key, value) in entries.ToArray()) if (value is not { Usable: true }) entries.Remove(key);
        return entries;
    }

    private static string Key(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
}
