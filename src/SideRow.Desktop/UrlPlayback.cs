using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SideRow.Desktop;

internal sealed record ResolvedUrlMedia(
    string CanonicalUrl,
    string StreamUrl,
    string Title,
    long DurationMs,
    bool IsLive = false,
    string? AudioStreamUrl = null,
    string? UserAgent = null,
    string? Referrer = null,
    int Height = 0,
    bool MissingRuntime = false,
    bool InPieces = false);

internal sealed record RoomUrlState(
    string Url,
    string Title,
    long DurationMs,
    long Revision);

internal sealed class UrlPlaybackException(string messageKey, string? details = null, Exception? inner = null)
    : IOException(details ?? messageKey, inner)
{
    internal string MessageKey { get; } = messageKey;
}

internal static class UrlPlayback
{
    public const int MaxUrlLength = 2048;

    private static readonly HashSet<string> DirectMediaExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".m4v", ".mkv", ".webm", ".mov", ".m3u8", ".mpd", ".ts", ".ogg", ".ogv"
    };

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    internal static bool TryNormalizeUrl(string? raw, out Uri? uri, out string normalized, out string errorKey)
    {
        uri = null;
        normalized = "";
        errorKey = "url.errorInvalid";

        if (string.IsNullOrWhiteSpace(raw))
            return false;

        var trimmed = raw.Trim();
        if (trimmed.Length == 0 || trimmed.Length > MaxUrlLength || trimmed.StartsWith('-'))
            return false;

        foreach (var ch in trimmed)
        {
            if (char.IsControl(ch))
                return false;
        }

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var parsed))
            return false;

        if (!string.Equals(parsed.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(parsed.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            return false;

        if (string.IsNullOrWhiteSpace(parsed.Host) || !string.IsNullOrEmpty(parsed.UserInfo))
            return false;

        uri = parsed;
        normalized = parsed.AbsoluteUri;
        errorKey = "";
        return true;
    }

    internal static bool IsDirectMediaUrl(Uri uri)
    {
        var path = uri.AbsolutePath;
        if (string.IsNullOrEmpty(path)) return false;
        var ext = Path.GetExtension(path);
        return !string.IsNullOrEmpty(ext) && DirectMediaExtensions.Contains(ext);
    }

    internal static bool IsYouTube(string? url) =>
        TryNormalizeUrl(url, out var uri, out _, out _) && uri!.Host.ToLowerInvariant() is var host
        && (host is "youtu.be" or "youtube.com" or "youtube-nocookie.com" || host.EndsWith(".youtube.com", StringComparison.Ordinal) || host.EndsWith(".youtube-nocookie.com", StringComparison.Ordinal));

    internal static string ComputeUrlIdentity(string canonicalUrl)
    {
        var bytes = Encoding.UTF8.GetBytes("url:" + canonicalUrl);
        return Convert.ToHexString(SHA256.HashData(bytes));
    }

    internal static string DefaultTitleFromUri(Uri uri)
    {
        var segment = Path.GetFileName(uri.AbsolutePath.TrimEnd('/'));
        if (!string.IsNullOrEmpty(segment))
        {
            try { segment = Uri.UnescapeDataString(segment); }
            catch (UriFormatException) { }
            var clean = RoomPlaylistManager.SanitizeTitle(segment);
            if (clean.Length > 0) return clean;
        }
        var host = RoomPlaylistManager.SanitizeTitle(uri.Host);
        return host.Length > 0 ? host : "Stream";
    }

    internal static ResolvedUrlMedia BuildDirectMedia(Uri uri, string? titleOverride = null, long durationMs = 0)
    {
        var cleanTitle = RoomPlaylistManager.SanitizeTitle(titleOverride);
        if (cleanTitle.Length == 0) cleanTitle = DefaultTitleFromUri(uri);
        return new ResolvedUrlMedia(uri.AbsoluteUri, uri.AbsoluteUri, cleanTitle, Math.Max(0, durationMs));
    }

    internal static RoomUrlState? SanitizeRoomUrl(RoomUrlState? state)
    {
        if (state == null) return null;
        if (!TryNormalizeUrl(state.Url, out var uri, out var normalized, out _) || uri == null)
            return null;
        var title = RoomPlaylistManager.SanitizeTitle(state.Title);
        if (title.Length == 0) title = DefaultTitleFromUri(uri);
        return new RoomUrlState(normalized, title, Math.Max(0, state.DurationMs), Math.Max(0, state.Revision));
    }

    internal static RoomUrlState? FromRoomJsonElement(JsonElement el)
    {
        if (el.ValueKind != JsonValueKind.Object) return null;
        try
        {
            var parsed = JsonSerializer.Deserialize<RoomUrlState>(el.GetRawText(), JsonOptions);
            return SanitizeRoomUrl(parsed);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
