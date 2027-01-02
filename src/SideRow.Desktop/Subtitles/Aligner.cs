using System.Text.Json;
using System.Text.Json.Serialization;

namespace SideRow.Desktop;

/// <summary>A subtitle track inside a video. <paramref name="Index"/> counts the subtitle tracks from zero.</summary>
internal sealed record EmbeddedSubtitle(int Index, string Language, string Name, string Codec);

/// <param name="Sound">Set when the speech in the video was the reference.</param>
internal sealed record AlignmentReference(string? Path, int? Index, string Language, string Name, HeardParts? Sound = null);

/// <summary>How many of the parts of the video with speech agree on the result.</summary>
internal sealed record HeardParts(int Fits, int Parts);

/// <summary>An audio track, counted from zero, in the video or in a file with only its sound.</summary>
internal sealed record AlignmentSound(string Path, int Index)
{
    /// <summary>The track that plays. VLC lists the tracks of the video first and then those of the separate files.</summary>
    internal static AlignmentSound Playing(string video, IReadOnlyList<string> files, int[] tracks, int current)
    {
        var at = Array.IndexOf(tracks, current);
        var inside = tracks.Length - files.Count;
        return inside >= 0 && at >= inside ? new(files[at - inside], 0) : new(video, Math.Max(at, 0));
    }
}

[JsonConverter(typeof(JsonStringEnumConverter<AlignmentStatus>))]
internal enum AlignmentStatus { Aligned, NoMatch, TooShort, NoReference, NoSound, LittleSpeech, VideoTooShort }

internal sealed record AlignmentResult(AlignmentStatus Status, double Scale = 1, long OffsetMs = 0, string? FromFps = null, string? ToFps = null,
    long FirstShiftMs = 0, long LastShiftMs = 0, double Matched = 0, bool Confident = false, bool Uneven = false, AlignmentReference? Reference = null)
{
    internal TimingCorrection Correction => new(Scale, OffsetMs);

    /// <summary>Whether a correction would change nothing that anyone could notice.</summary>
    internal bool SameAs(TimingCorrection? current, long delayMs)
    {
        // The first and last line say it all, since the change in between is even.
        current ??= new(1, 0);
        var first = Scale == 1 ? 0 : (FirstShiftMs - OffsetMs) / (Scale - 1);
        var last = Scale == 1 ? 0 : (LastShiftMs - OffsetMs) / (Scale - 1);
        return Off(first) && Off(last) && Math.Abs(current.Scale - Scale) < 0.0001;
        bool Off(double time) => Math.Abs(time * Scale + OffsetMs - (time * current.Scale + current.OffsetMs + delayMs)) <= 80;
    }
}

/// <summary>Compares the times of a subtitle with those of others for the same video, or with its speech, in subbs-core.</summary>
internal static class Aligner
{
    internal static bool Supports(string path) => Path.GetExtension(path).ToLowerInvariant() is ".srt" or ".vtt" or ".ass" or ".ssa";

    internal static async Task<EmbeddedSubtitle[]> Embedded(string video, ToolPair? tools, CancellationToken cancel) =>
        (await new SubbsClient(tools).Request("subtitles", cancel, video)).Deserialize<EmbeddedSubtitle[]>(SubbsClient.Json) ?? [];

    /// <param name="embedded">Compare with this track inside the video only.</param>
    /// <param name="sound">Listen to this when no other subtitle can be used.</param>
    /// <param name="listening">Gets the finished share, from 0 to 100, while it does.</param>
    internal static async Task<AlignmentResult> Align(string subtitle, string? video, IEnumerable<string> references, int? embedded, AlignmentSound? sound,
        ToolPair? tools, CancellationToken cancel, Action<double>? listening = null) =>
        (await new SubbsClient(tools).Request("align", cancel, subtitle, progress: (percent, _) => listening?.Invoke(percent),
            align: new { video, references = references.ToArray(), embeddedIndex = embedded, sound }))
        .Deserialize<AlignmentResult>(SubbsClient.Json)!;
}
