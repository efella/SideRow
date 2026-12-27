using System.Globalization;
using System.Text.Json;

namespace SideRow.Desktop;

/// <summary>
/// Picks the stream to play from the list that yt-dlp returns. Sites such as YouTube send picture and sound
/// separately above 360p, and LibVLC plays such a pair as one video.
/// </summary>
internal static class UrlFormats
{
    /// <param name="InPieces">The site slows down a player that asks for the whole file at once.</param>
    internal sealed record Choice(JsonElement Video, JsonElement? Audio, int Height, bool InPieces);

    private enum Delivery { SplitPlaylist, Playlist, SplitFile, File }

    internal static Choice? Select(JsonElement formats, int maxHeight)
    {
        var playable = formats.EnumerateArray().Where(f => f.ValueKind == JsonValueKind.Object && !Is(f, "has_drm") && HasUrl(f)).ToArray();
        // HasVideo and HasAudio are false when yt-dlp does not know the codec. Those formats are not guessed at here.
        var audios = playable.Where(f => HasAudio(f) && !HasVideo(f)).ToArray();
        var audio = audios
            .OrderBy(IsPlaylist)
            // The original language of a video that also has dubbed sound.
            .ThenByDescending(f => Number(f, "language_preference", -1))
            // A second version with its loud parts turned down.
            .ThenBy(f => Text(f, "format_id").Contains("drc", StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(f => Text(f, "ext") == "m4a")
            .ThenByDescending(f => Number(f, "abr", Number(f, "tbr")))
            .Select(f => (JsonElement?)f).FirstOrDefault();

        var videos = playable.Where(HasVideo)
            .Select(f => (Format: f, Height: (int)Number(f, "height"), Kind: (HasAudio(f), IsPlaylist(f)) switch
            {
                (true, false) => Delivery.File,
                (true, true) => Delivery.Playlist,
                (false, false) => Delivery.SplitFile,
                _ => Delivery.SplitPlaylist
            }))
            // A picture without any sound is only right when the site has no sound at all for this video.
            .Where(v => v.Kind is Delivery.File or Delivery.Playlist || audio != null || !playable.Any(HasAudio))
            .ToArray();
        if (videos.Length == 0) return null;

        var best = videos
            // Two playlists as one video do not seek well, so they are the last resort.
            .OrderBy(v => v.Kind == Delivery.SplitPlaylist)
            .ThenBy(v => v.Height > maxHeight)
            // Closest to the limit: the highest one below it, or else the lowest one above it.
            .ThenBy(v => Math.Abs(maxHeight - v.Height))
            .ThenBy(v => Text(v.Format, "dynamic_range") is not ("" or "SDR"))
            .ThenByDescending(v => v.Kind)
            .ThenByDescending(v => Codec(Text(v.Format, "vcodec")))
            .ThenByDescending(v => Number(v.Format, "tbr"))
            .First();
        return new(best.Format, best.Kind is Delivery.SplitFile or Delivery.SplitPlaylist ? audio : null, best.Height,
            !IsPlaylist(best.Format) && best.Format.TryGetProperty("downloader_options", out var options) && options.ValueKind == JsonValueKind.Object && Number(options, "http_chunk_size") > 0);
    }

    /// <summary>H.264 first, since every computer decodes it in hardware.</summary>
    private static int Codec(string name) => name.Split('.')[0].ToLowerInvariant() switch
    {
        "avc1" or "avc3" or "h264" => 4,
        "vp9" or "vp09" or "vp8" => 3,
        "hev1" or "hvc1" or "hevc" or "h265" => 2,
        "av01" => 1,
        _ => 0
    };

    private static bool HasVideo(JsonElement f) => Text(f, "vcodec") is not ("" or "none" or "images");
    private static bool HasAudio(JsonElement f) => Text(f, "acodec") is not ("" or "none");
    private static bool IsPlaylist(JsonElement f) =>
        Text(f, "protocol").Contains("m3u8", StringComparison.OrdinalIgnoreCase) || Text(f, "url").Contains(".m3u8", StringComparison.OrdinalIgnoreCase);
    private static bool HasUrl(JsonElement f) =>
        !Text(f, "protocol").Contains("mhtml", StringComparison.OrdinalIgnoreCase) && UrlPlayback.TryNormalizeUrl(Text(f, "url"), out _, out _, out _);
    private static bool Is(JsonElement f, string name) => f.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;
    internal static string Text(JsonElement f, string name) => f.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";
    private static double Number(JsonElement f, string name, double missing = 0) =>
        f.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number) ? number : missing;
}
