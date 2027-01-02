using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace SideRow.Desktop;

internal sealed record SubtitleCue(long StartMs, long EndMs, string Text);

internal sealed class SubtitleTrack
{
    private readonly SubtitleCue[] _cues;
    private readonly long[] _prefixMaxEndMs;

    public IReadOnlyList<SubtitleCue> Cues => _cues;
    public int Count => _cues.Length;

    public SubtitleTrack(IEnumerable<SubtitleCue> cues)
    {
        _cues = cues
            .Where(c => c.EndMs > c.StartMs && !string.IsNullOrWhiteSpace(c.Text))
            .OrderBy(c => c.StartMs)
            .ThenBy(c => c.EndMs)
            .ToArray();
        _prefixMaxEndMs = new long[_cues.Length];
        long maxEnd = long.MinValue;
        for (var i = 0; i < _cues.Length; i++)
        {
            if (_cues[i].EndMs > maxEnd)
                maxEnd = _cues[i].EndMs;
            _prefixMaxEndMs[i] = maxEnd;
        }
    }

    public IReadOnlyList<SubtitleCue> GetActiveCues(long playbackMs, long offsetMs = 0)
    {
        if (_cues.Length == 0) return [];
        var target = playbackMs + offsetMs;
        if (target < _cues[0].StartMs) return [];

        // Binary search for the rightmost cue with StartMs <= target.
        int lo = 0, hi = _cues.Length - 1, idx = -1;
        while (lo <= hi)
        {
            var mid = lo + ((hi - lo) >> 1);
            if (_cues[mid].StartMs <= target)
            {
                idx = mid;
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }

        if (idx < 0 || _prefixMaxEndMs[idx] <= target)
            return [];

        var active = new List<SubtitleCue>();
        for (var i = idx; i >= 0 && _prefixMaxEndMs[i] > target; i--)
        {
            var cue = _cues[i];
            if (cue.StartMs <= target && target < cue.EndMs)
                active.Add(cue);
        }

        if (active.Count > 1)
            active.Reverse();
        return active;
    }

    public string GetActiveText(long playbackMs, long offsetMs = 0)
    {
        if (_cues.Length == 0) return "";
        var target = playbackMs + offsetMs;
        if (target < _cues[0].StartMs) return "";

        var idx = FindRightmostStartIndex(target);
        if (idx < 0 || _prefixMaxEndMs[idx] <= target)
            return "";

        string? first = null;
        List<string>? extra = null;
        for (var i = idx; i >= 0 && _prefixMaxEndMs[i] > target; i--)
        {
            var cue = _cues[i];
            if (cue.StartMs <= target && target < cue.EndMs)
            {
                if (first is null)
                    first = cue.Text;
                else
                {
                    extra ??= [first];
                    extra.Add(cue.Text);
                }
            }
        }

        if (extra is null)
            return first ?? "";
        extra.Reverse();
        return string.Join("\n", extra);
    }

    private int FindRightmostStartIndex(long target)
    {
        int lo = 0, hi = _cues.Length - 1, idx = -1;
        while (lo <= hi)
        {
            var mid = lo + ((hi - lo) >> 1);
            if (_cues[mid].StartMs <= target)
            {
                idx = mid;
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }
        return idx;
    }
}

internal static class SubtitleParser
{
    private const int MaxBytes = 25 * 1024 * 1024;
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly EncodingProvider LegacyEncodings = CodePagesEncodingProvider.Instance;

    private static readonly Regex SrtOrVttArrow = new(
        @"^\s*(?<start>(?:\d{1,3}:)?\d{1,2}:\d{2}[,.]\d{1,3})\s*-->\s*(?<end>(?:\d{1,3}:)?\d{1,2}:\d{2}[,.]\d{1,3})(?:\s.*)?$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex AssOverrideBlock = new(@"\{[^}]*\}", RegexOptions.Compiled);
    private static readonly Regex HtmlOrVttTag = new(@"</?(?:i|b|u|s|font|span|ruby|rt|c|v|lang)\b[^>]*>|<\d{1,2}:\d{2}(?::\d{2})?[.,]\d{1,3}>", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex AssDrawingSegment = new(@"\{\\p[1-9][^}]*\}.*?(?=\{\\p0[^}]*\}|$)", RegexOptions.Compiled | RegexOptions.Singleline | RegexOptions.IgnoreCase);

    public static SubtitleTrack ParseFile(string path, int fallbackCodePage = 0, string? languageHint = null)
    {
        var ext = Path.GetExtension(path);
        var info = new FileInfo(path);
        if (!info.Exists) throw new FileNotFoundException("Subtitle file not found.", path);
        if (info.Length == 0) return new SubtitleTrack([]);
        if (info.Length > MaxBytes) throw new InvalidDataException("Subtitle file exceeds the 25 MiB limit.");

        var bytes = File.ReadAllBytes(path);
        var text = DecodeBytes(bytes, fallbackCodePage, languageHint ?? Sidecar.Describe(path).Language);
        return Parse(text, ext);
    }

    public static string DecodeBytes(ReadOnlySpan<byte> bytes, int fallbackCodePage = 0, string? languageHint = null)
    {
        if (bytes.IsEmpty) return "";
        if (bytes.StartsWith(new byte[] { 0xFF, 0xFE, 0, 0 }))
            return new UTF32Encoding(false, false, false).GetString(bytes[4..]);
        if (bytes.StartsWith(new byte[] { 0, 0, 0xFE, 0xFF }))
            return new UTF32Encoding(true, false, false).GetString(bytes[4..]);
        if (bytes.StartsWith(new byte[] { 0xFF, 0xFE }))
            return new UnicodeEncoding(false, false, false).GetString(bytes[2..]);
        if (bytes.StartsWith(new byte[] { 0xFE, 0xFF }))
            return new UnicodeEncoding(true, false, false).GetString(bytes[2..]);
        if (bytes.StartsWith(new byte[] { 0xEF, 0xBB, 0xBF }))
            return Encoding.UTF8.GetString(bytes[3..]);

        try
        {
            return StrictUtf8.GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            var cp = fallbackCodePage != 0
                ? fallbackCodePage
                : DetectLegacyCodePage(bytes, languageHint);
            var encoding = LegacyEncodings.GetEncoding(cp) ?? Encoding.GetEncoding(1252);
            return encoding.GetString(bytes);
        }
    }

    private static int DetectLegacyCodePage(ReadOnlySpan<byte> bytes, string? languageHint)
    {
        if (!string.IsNullOrWhiteSpace(languageHint))
        {
            var lang = languageHint.Trim().ToLowerInvariant();
            if (lang is "fa" or "fas" or "per" or "persian" or "farsi" or "ar" or "ara" or "arabic" or "ur" or "urd" or "urdu")
                return 1256;
            if (lang is "tr" or "tur" or "turkish" or "türkçe" or "turkce")
                return 1254;
        }

        // Arabic/Persian Windows-1256 letters (ا ب پ ت ج چ ح خ د ذ ر ز ژ س ش ص ض ط ظ ع غ ف ق ک گ ل م ن و ه ی)
        // share bytes 0xD0/0xDD/0xDE with Turkish Windows-1254, so check the 1256 letter density first.
        int high = 0, arabicSpecific = 0, turkishSpecific = 0;
        foreach (var b in bytes)
        {
            if (b < 0x80) continue;
            high++;
            if (b is >= 0xC1 and <= 0xDB or >= 0xE0 and <= 0xED or 0x81 or 0x8D or 0x8E or 0x90 or 0x98)
                arabicSpecific++;
            if (b is 0xD0 or 0xDD or 0xDE or 0xF0 or 0xFD or 0xFE)
                turkishSpecific++;
        }

        if (high >= 8 && arabicSpecific * 2 >= high)
            return 1256;
        if (turkishSpecific > 0)
            return 1254;
        return 1252;
    }

    public static SubtitleTrack Parse(string content, string formatOrExtension)
    {
        if (string.IsNullOrWhiteSpace(content)) return new SubtitleTrack([]);
        var norm = NormalizeLines(content);
        var ext = formatOrExtension.Trim().ToLowerInvariant();
        if (ext is ".ass" or ".ssa" or "ass" or "ssa")
            return ParseAss(norm);
        if (ext is ".vtt" or "vtt")
            return ParseVtt(norm);
        if (ext is ".srt" or "srt")
            return ParseSrt(norm);

        // Fallback sniff if extension omitted
        if (norm.TrimStart().StartsWith("WEBVTT", StringComparison.OrdinalIgnoreCase))
            return ParseVtt(norm);
        if (norm.Contains("[Events]", StringComparison.OrdinalIgnoreCase))
            return ParseAss(norm);
        return ParseSrt(norm);
    }

    private static string NormalizeLines(string content)
    {
        if (content.Length > 0 && content[0] == '\uFEFF')
            content = content[1..];
        return content.Replace("\r\n", "\n").Replace('\r', '\n');
    }

    private static SubtitleTrack ParseSrt(string content)
    {
        var cues = new List<SubtitleCue>();
        var blocks = Regex.Split(content, @"\n{2,}");
        foreach (var rawBlock in blocks)
        {
            var lines = rawBlock.Split('\n');
            var timeLineIdx = -1;
            Match? match = null;
            for (var i = 0; i < lines.Length && i < 3; i++)
            {
                var candidate = SrtOrVttArrow.Match(lines[i]);
                if (candidate.Success)
                {
                    timeLineIdx = i;
                    match = candidate;
                    break;
                }
            }
            if (match == null || timeLineIdx < 0) continue;
            if (!TryParseTimestamp(match.Groups["start"].Value, out var startMs) ||
                !TryParseTimestamp(match.Groups["end"].Value, out var endMs) ||
                endMs <= startMs)
                continue;

            var textLines = lines.Skip(timeLineIdx + 1).ToArray();
            if (textLines.Length == 0) continue;
            var cleaned = CleanCueText(string.Join("\n", textLines));
            if (cleaned.Length > 0)
                cues.Add(new SubtitleCue(startMs, endMs, cleaned));
        }
        return new SubtitleTrack(cues);
    }

    private static SubtitleTrack ParseVtt(string content)
    {
        var cues = new List<SubtitleCue>();
        var blocks = Regex.Split(content, @"\n{2,}");
        foreach (var rawBlock in blocks)
        {
            var trimmed = rawBlock.TrimStart();
            if (trimmed.Length == 0) continue;
            if (trimmed.StartsWith("WEBVTT", StringComparison.OrdinalIgnoreCase) && !trimmed.Contains("-->", StringComparison.Ordinal))
                continue;
            if (trimmed.StartsWith("NOTE", StringComparison.OrdinalIgnoreCase) &&
                (trimmed.Length == 4 || char.IsWhiteSpace(trimmed[4])))
                continue;
            if (trimmed.StartsWith("STYLE", StringComparison.OrdinalIgnoreCase) ||
                trimmed.StartsWith("REGION", StringComparison.OrdinalIgnoreCase))
                continue;

            var lines = rawBlock.Split('\n');
            var timeLineIdx = -1;
            Match? match = null;
            for (var i = 0; i < lines.Length && i < 3; i++)
            {
                var candidate = SrtOrVttArrow.Match(lines[i]);
                if (candidate.Success)
                {
                    timeLineIdx = i;
                    match = candidate;
                    break;
                }
            }
            if (match == null || timeLineIdx < 0) continue;
            if (!TryParseTimestamp(match.Groups["start"].Value, out var startMs) ||
                !TryParseTimestamp(match.Groups["end"].Value, out var endMs) ||
                endMs <= startMs)
                continue;

            var textLines = lines.Skip(timeLineIdx + 1).ToArray();
            if (textLines.Length == 0) continue;
            var cleaned = CleanCueText(string.Join("\n", textLines));
            if (cleaned.Length > 0)
                cues.Add(new SubtitleCue(startMs, endMs, cleaned));
        }
        return new SubtitleTrack(cues);
    }

    private static SubtitleTrack ParseAss(string content)
    {
        var cues = new List<SubtitleCue>();
        var inEvents = false;
        int startCol = 1, endCol = 2, textCol = 9, fieldCount = 10;

        foreach (var rawLine in content.Split('\n'))
        {
            var line = rawLine.TrimEnd();
            if (line.Length == 0) continue;
            var trimmed = line.TrimStart();
            if (trimmed.StartsWith('[') && trimmed.EndsWith(']'))
            {
                inEvents = trimmed.Equals("[Events]", StringComparison.OrdinalIgnoreCase);
                continue;
            }
            if (!inEvents) continue;

            if (trimmed.StartsWith("Format:", StringComparison.OrdinalIgnoreCase))
            {
                var cols = trimmed[7..].Split(',').Select(c => c.Trim().ToLowerInvariant()).ToArray();
                if (cols.Length >= 3)
                {
                    var s = Array.IndexOf(cols, "start");
                    var e = Array.IndexOf(cols, "end");
                    var t = Array.IndexOf(cols, "text");
                    if (s >= 0 && e >= 0 && t >= 0)
                    {
                        startCol = s;
                        endCol = e;
                        textCol = t;
                        fieldCount = cols.Length;
                    }
                }
                continue;
            }

            if (!trimmed.StartsWith("Dialogue:", StringComparison.OrdinalIgnoreCase))
                continue;

            var payload = trimmed[9..].TrimStart();
            var parts = payload.Split(',', fieldCount);
            if (parts.Length <= Math.Max(startCol, Math.Max(endCol, textCol)))
                continue;

            if (!TryParseAssTimestamp(parts[startCol].Trim(), out var startMs) ||
                !TryParseAssTimestamp(parts[endCol].Trim(), out var endMs) ||
                endMs <= startMs)
                continue;

            var rawText = parts[textCol];
            var cleaned = CleanCueText(rawText, isAss: true);
            if (cleaned.Length > 0)
                cues.Add(new SubtitleCue(startMs, endMs, cleaned));
        }
        return new SubtitleTrack(cues);
    }

    public static string CleanCueText(string raw, bool isAss = false)
    {
        if (string.IsNullOrEmpty(raw)) return "";
        var text = raw;
        if (isAss || text.Contains('{'))
            text = AssDrawingSegment.Replace(text, "");
        text = text.Replace("\\N", "\n").Replace("\\n", "\n").Replace("\\h", " ");
        text = AssOverrideBlock.Replace(text, "");
        text = HtmlOrVttTag.Replace(text, "");
        text = DecodeBasicEntities(text);
        text = text.Replace("\r\n", "\n").Replace('\r', '\n');

        var lines = text.Split('\n')
            .Select(l => Regex.Replace(l.Trim(), @"[ \t]{2,}", " "))
            .Where(l => l.Length > 0);
        return string.Join("\n", lines);
    }

    private static string DecodeBasicEntities(string input)
    {
        if (input.IndexOf('&') < 0) return input;
        return input
            .Replace("&nbsp;", " ", StringComparison.OrdinalIgnoreCase)
            .Replace("&amp;", "&", StringComparison.OrdinalIgnoreCase)
            .Replace("&lt;", "<", StringComparison.OrdinalIgnoreCase)
            .Replace("&gt;", ">", StringComparison.OrdinalIgnoreCase)
            .Replace("&quot;", "\"", StringComparison.OrdinalIgnoreCase)
            .Replace("&#39;", "'", StringComparison.Ordinal)
            .Replace("&apos;", "'", StringComparison.OrdinalIgnoreCase);
    }

    public static bool TryParseTimestamp(string raw, out long ms)
    {
        ms = 0;
        var s = raw.Trim().Replace(',', '.');
        var dotIdx = s.LastIndexOf('.');
        if (dotIdx < 0) return false;
        var fracStr = s[(dotIdx + 1)..];
        var timeStr = s[..dotIdx];
        if (!int.TryParse(fracStr, NumberStyles.None, CultureInfo.InvariantCulture, out var frac))
            return false;
        var millis = fracStr.Length switch
        {
            1 => frac * 100,
            2 => frac * 10,
            3 => frac,
            _ => (int)Math.Round(frac / Math.Pow(10, fracStr.Length - 3))
        };

        var parts = timeStr.Split(':');
        long hours = 0, minutes, seconds;
        if (parts.Length == 3)
        {
            if (!long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out hours) ||
                !long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out minutes) ||
                !long.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out seconds))
                return false;
        }
        else if (parts.Length == 2)
        {
            if (!long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out minutes) ||
                !long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out seconds))
                return false;
        }
        else return false;

        ms = ((hours * 3600) + (minutes * 60) + seconds) * 1000 + millis;
        return ms >= 0;
    }

    public static bool TryParseAssTimestamp(string raw, out long ms)
    {
        ms = 0;
        var s = raw.Trim();
        var dotIdx = s.LastIndexOf('.');
        if (dotIdx < 0) return false;
        var fracStr = s[(dotIdx + 1)..];
        var timeStr = s[..dotIdx];
        if (!int.TryParse(fracStr, NumberStyles.None, CultureInfo.InvariantCulture, out var frac))
            return false;
        var millis = fracStr.Length switch
        {
            1 => frac * 100,
            2 => frac * 10,
            3 => frac,
            _ => (int)Math.Round(frac / Math.Pow(10, fracStr.Length - 3))
        };
        var parts = timeStr.Split(':');
        if (parts.Length != 3) return false;
        if (!long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var hours) ||
            !long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var minutes) ||
            !long.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var seconds))
            return false;
        ms = ((hours * 3600) + (minutes * 60) + seconds) * 1000 + millis;
        return ms >= 0;
    }

    public static bool IsRtlText(string? text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        foreach (var ch in text)
        {
            if (IsRtlChar(ch)) return true;
            if (char.IsLetter(ch)) return false;
        }
        return false;
    }

    private static bool IsRtlChar(char ch) =>
        ch is (>= '\u0590' and <= '\u08FF')
           or (>= '\uFB1D' and <= '\uFDFF')
           or (>= '\uFE70' and <= '\uFEFF');

    public static string FormatSrtTimestamp(long ms)
    {
        var clamped = Math.Max(0, ms);
        var ts = TimeSpan.FromMilliseconds(clamped);
        var totalHours = (int)ts.TotalHours;
        return $"{totalHours:D2}:{ts.Minutes:D2}:{ts.Seconds:D2},{ts.Milliseconds:D3}";
    }

    public static string WriteSrt(IReadOnlyList<SubtitleCue> cues)
    {
        var sb = new StringBuilder(cues.Count * 64);
        var idx = 1;
        for (var i = 0; i < cues.Count; i++)
        {
            var cue = cues[i];
            if (string.IsNullOrWhiteSpace(cue.Text) || cue.EndMs <= cue.StartMs)
                continue;
            if (idx > 1) sb.Append('\n');
            sb.Append(idx++).Append('\n');
            sb.Append(FormatSrtTimestamp(cue.StartMs))
              .Append(" --> ")
              .Append(FormatSrtTimestamp(cue.EndMs))
              .Append('\n');
            sb.Append(cue.Text.Replace("\r\n", "\n").Replace('\r', '\n').Trim()).Append('\n');
        }
        return sb.ToString();
    }
}
