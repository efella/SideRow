using System.Text.Json;
using System.Text.Json.Serialization;

namespace SideRow.Desktop;

/// <summary>A subtitle track inside a video. <paramref name="Index"/> counts the subtitle tracks from zero.</summary>
internal sealed record EmbeddedSubtitle(int Index, string Language, string Name, string Codec);

internal sealed record AlignmentReference(string? Path, int? Index, string Language, string Name);

[JsonConverter(typeof(JsonStringEnumConverter<AlignmentStatus>))]
internal enum AlignmentStatus { Aligned, NoMatch, TooShort, NoReference }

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

/// <summary>Compares the times of a subtitle with those of others for the same video, in subbs-core.</summary>
internal static class Aligner
{
    internal static bool Supports(string path) => Path.GetExtension(path).ToLowerInvariant() is ".srt" or ".vtt" or ".ass" or ".ssa";

    /// <summary>Other files, such as MP4, can only be read with FFmpeg.</summary>
    internal static bool ReadsWithoutFfmpeg(string video) => Path.GetExtension(video).ToLowerInvariant() is ".mkv" or ".webm";

    internal static async Task<EmbeddedSubtitle[]> Embedded(string video, ToolPair? tools, CancellationToken cancel) =>
        (await new SubbsClient(tools).Request("subtitles", cancel, video)).Deserialize<EmbeddedSubtitle[]>(SubbsClient.Json) ?? [];

    /// <param name="embedded">Compare with this track inside the video only.</param>
    internal static async Task<AlignmentResult> Align(string subtitle, string? video, IEnumerable<string> references, int? embedded, ToolPair? tools, CancellationToken cancel) =>
        (await new SubbsClient(tools).Request("align", cancel, subtitle, align: new { video, references = references.ToArray(), embeddedIndex = embedded }))
        .Deserialize<AlignmentResult>(SubbsClient.Json)!;
}
