using System.Globalization;

namespace SideRow.Desktop;

/// <summary>Readable names for what VLC reports about a file, for the Media Info tab.</summary>
internal static class MediaDetails
{
    private static readonly Dictionary<string, string> Codecs = new(StringComparer.OrdinalIgnoreCase)
    {
        ["H264"] = "H.264 (AVC)", ["AVC1"] = "H.264 (AVC)", ["X264"] = "H.264 (AVC)",
        ["HEVC"] = "H.265 (HEVC)", ["H265"] = "H.265 (HEVC)", ["HVC1"] = "H.265 (HEVC)", ["HEV1"] = "H.265 (HEVC)",
        ["AV01"] = "AV1", ["VP80"] = "VP8", ["VP90"] = "VP9", ["MPGV"] = "MPEG-2", ["MP1V"] = "MPEG-1", ["MP2V"] = "MPEG-2",
        ["MP4V"] = "MPEG-4 Part 2", ["XVID"] = "Xvid", ["DIVX"] = "DivX", ["DX50"] = "DivX 5", ["WMV3"] = "WMV 9", ["VC-1"] = "VC-1", ["WVC1"] = "VC-1",
        ["MJPG"] = "Motion JPEG", ["THEO"] = "Theora",
        ["MP4A"] = "AAC", ["AAC"] = "AAC", ["A52"] = "Dolby Digital (AC-3)", ["AC-3"] = "Dolby Digital (AC-3)",
        ["EAC3"] = "Dolby Digital Plus (E-AC-3)", ["EC-3"] = "Dolby Digital Plus (E-AC-3)", ["TRHD"] = "Dolby TrueHD", ["MLP"] = "MLP",
        ["DTS"] = "DTS", ["FLAC"] = "FLAC", ["OPUS"] = "Opus", ["VORB"] = "Vorbis", ["ALAC"] = "Apple Lossless",
        ["MPGA"] = "MP3", ["MP3"] = "MP3", ["MP2"] = "MP2", ["WMA2"] = "WMA", ["WMAP"] = "WMA Pro",
        ["S16L"] = "PCM", ["S24L"] = "PCM", ["S32L"] = "PCM", ["ARAW"] = "PCM", ["LPCM"] = "PCM", ["BPCM"] = "PCM", ["F32L"] = "PCM",
        ["BDPG"] = "PGS (Blu-ray)", ["SPU"] = "VobSub (DVD)", ["SUBT"] = "SubRip (SRT)", ["SUBS"] = "SubRip (SRT)", ["SSA"] = "ASS/SSA", ["ASS"] = "ASS/SSA",
        ["WVTT"] = "WebVTT", ["VTT"] = "WebVTT", ["TX3G"] = "Timed Text", ["DVBS"] = "DVB", ["TELX"] = "Teletext", ["USF"] = "USF", ["CC"] = "CC", ["C608"] = "CC"
    };

    /// <summary>The name people use for a format. An unknown one falls back to VLC's description, then to the raw code.</summary>
    internal static string Codec(string fourcc, string description = "")
    {
        if (Codecs.TryGetValue(fourcc, out var name)) return name;
        return string.IsNullOrWhiteSpace(description) || description.Equals("Undefined", StringComparison.OrdinalIgnoreCase) ? fourcc : description.Trim();
    }

    /// <summary>Subtitles made of pictures cannot be restyled, searched or translated.</summary>
    internal static bool Bitmap(string fourcc) => fourcc.ToUpperInvariant() is "BDPG" or "SPU" or "DVBS";

    /// <summary>English shows English names. Any other language shows each one in its own words, which .NET always has.</summary>
    internal static string Language(string? code, bool english)
    {
        if (string.IsNullOrWhiteSpace(code)) return "";
        code = code.Trim().ToLowerInvariant();
        if (code is "und" or "mul" or "mis" or "zxx") return "";
        var known = Sidecar.LanguageCode(code);
        if (known is not ("und" or "off")) code = known;
        if (Bibliographic.TryGetValue(code, out var modern)) code = modern;
        if (!Cultures.Value.TryGetValue(code, out var culture) && !Cultures.Value.TryGetValue(code.Split('-', '_')[0], out culture)) return "";
        var name = english ? culture.EnglishName : culture.NativeName;
        return name.Length > 0 ? char.ToUpper(name[0], culture) + name[1..] : "";
    }

    /// <summary>Neutral cultures by their two and three letter codes and English names, since files use all of them.</summary>
    private static readonly Lazy<Dictionary<string, CultureInfo>> Cultures = new(() =>
    {
        var found = new Dictionary<string, CultureInfo>(StringComparer.OrdinalIgnoreCase);
        foreach (var culture in CultureInfo.GetCultures(CultureTypes.NeutralCultures).Where(culture => culture.Name.Length > 0).OrderBy(culture => culture.Name.Length))
            foreach (var key in new[] { culture.Name, culture.TwoLetterISOLanguageName, culture.ThreeLetterISOLanguageName, culture.EnglishName })
                found.TryAdd(key, culture);
        return found;
    });

    /// <summary>The older ISO 639-2 codes that Matroska files use.</summary>
    private static readonly Dictionary<string, string> Bibliographic = new()
    {
        ["alb"] = "sq", ["arm"] = "hy", ["baq"] = "eu", ["bur"] = "my", ["chi"] = "zh", ["cze"] = "cs", ["dut"] = "nl", ["fre"] = "fr", ["geo"] = "ka", ["ger"] = "de",
        ["gre"] = "el", ["ice"] = "is", ["mac"] = "mk", ["may"] = "ms", ["per"] = "fa", ["rum"] = "ro", ["slo"] = "sk", ["tib"] = "bo", ["wel"] = "cy"
    };

    internal static string Channels(uint count, Func<string, string> text) => count switch
    {
        0 => "",
        1 => text("mediaInfo.mono"),
        2 => text("mediaInfo.stereo"),
        6 => "5.1",
        7 => "6.1",
        8 => "7.1",
        _ => count.ToString(CultureInfo.InvariantCulture) + " ch"
    };

    internal static string SampleRate(uint hertz) => hertz == 0 ? "" : (hertz / 1000d).ToString("0.#") + " kHz";

    internal static string Bitrate(uint bitsPerSecond) => bitsPerSecond switch
    {
        0 => "",
        >= 1_000_000 => (bitsPerSecond / 1_000_000d).ToString("0.#") + " Mbps",
        _ => (bitsPerSecond / 1000).ToString(CultureInfo.InvariantCulture) + " kbps"
    };

    /// <summary>The usual name for a picture size, from its width so that letterboxed films keep theirs.</summary>
    internal static string Resolution(int width, int height)
    {
        if (width <= 0 || height <= 0) return "";
        var (w, h) = width >= height ? (width, height) : (height, width);
        return w >= 7000 || h >= 4000 ? "8K" : w >= 3500 || h >= 2000 ? "4K" : w >= 2500 || h >= 1400 ? "1440p" :
            w >= 1800 || h >= 1000 ? "1080p" : w >= 1200 || h >= 700 ? "720p" : h >= 560 ? "576p" : h >= 460 ? "480p" : "SD";
    }

    internal static string FrameRate(double fps) => fps <= 0 ? "" : fps.ToString("0.###") + " fps";

    internal static string Join(params string[] parts) => string.Join(" · ", parts.Where(part => part.Length > 0));

    /// <summary>Four characters at a time, so two people can read it to each other.</summary>
    internal static string Fingerprint(string hash) => string.Join(' ', hash.Chunk(4).Select(part => new string(part)));
}
