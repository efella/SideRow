using System.Text.Json;

namespace WatchTogether.Desktop;

internal sealed class MuxTrack
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public int Index { get; set; }
    public int SourceStreamIndex => Index;
    public string SourcePath { get; set; } = "";
    public bool IsOriginal { get; set; }
    public bool Enabled { get; set; } = true;
    public string TrackType { get; set; } = "";
    public string CodecName { get; set; } = "";
    // Probe-only display information. Keep these out of the mux request.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWriting)]
    public int? Height { get; set; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWriting)]
    public int? Channels { get; set; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWriting)]
    public string? ChannelLayout { get; set; }
    public string? Language { get; set; }
    public string? Title { get; set; }
    public bool IsDefault { get; set; }
    public bool IsForced { get; set; }
    public bool IsHearingImpaired { get; set; }
    public bool IsAttachedPic { get; set; }
    public long DelayMs { get; set; }
    public string SubtitleMode { get; set; } = "soft";
    public object? AudioAction { get; set; }
}

internal sealed record MuxChapter(string Id, string Title, long StartMs, long? EndMs);
internal sealed class MuxMetadata
{
    public string? Title { get; set; }
    public string? Show { get; set; }
    public int? SeasonNumber { get; set; }
    public int? EpisodeNumber { get; set; }
    public string? Year { get; set; }
    public string? Genre { get; set; }
    public string? Comment { get; set; }
}
internal sealed record MuxJob(string PrimaryInput, long TotalDurationMs, List<MuxTrack> Tracks, MuxMetadata Metadata)
{
    [System.Text.Json.Serialization.JsonIgnore] public string SourceId { get; init; } = "";
    public string Id { get; } = Guid.NewGuid().ToString("N");
    public string OutputPath { get; set; } = "";
    public string OutputContainer => Path.GetExtension(OutputPath).TrimStart('.').ToLowerInvariant();
    public bool ReplaceOriginal => false;
    public bool Faststart => true;
    public MuxChapter[]? Chapters { get; set; }
}
internal sealed record Companion(string Path, string? Language, bool IsForced, bool IsHearingImpaired);
internal sealed record SeasonRow(string VideoPath, Companion[] Subtitles);
internal sealed record MuxIssue(string Severity, string Message, string Suggestion);
internal sealed record MuxPlan(string[] SummaryPills, MuxIssue[] Issues, bool HasBlockingErrors, string DisplayCommand)
{
    internal string Summary => string.Join("   ·   ", SummaryPills) + "\n" +
        string.Join("\n", Issues.Select(i => $"{i.Severity.ToUpperInvariant()}   {i.Message} {i.Suggestion}"));
}

internal sealed class MuxCoordinator(ToolPair tools)
{
    internal ToolPair Tools => tools;
    readonly SubbsClient client = new(tools);
    internal bool BurnIn => tools.BurnIn;
    internal async Task<SeasonRow[]> Scan(string folder, CancellationToken token) =>
        (await client.Request("probe", token, folder)).Deserialize<SeasonRow[]>(SubbsClient.Json)!
            .Where(r => !MediaReplacement.Staging(r.VideoPath))
            .Select(r => r with { Subtitles = r.Subtitles.Where(s => !MediaReplacement.Staging(s.Path) &&
                !EmbeddedSubtitleRegistry.Suppressed(r.VideoPath, s.Path)).ToArray() }).ToArray();

    async Task<(JsonElement Data, List<MuxTrack> Tracks)> Read(string path, bool original, CancellationToken token)
    {
        var data = await client.Request("probe", token, path);
        var tracks = data.GetProperty("streams").Deserialize<List<MuxTrack>>(SubbsClient.Json)!;
        foreach (var track in tracks)
        {
            track.SourcePath = path;
            track.IsOriginal = original;
            track.Enabled = !track.IsAttachedPic && track.TrackType is "video" or "audio" or "subtitle" or "attachment";
        }
        return (data, tracks);
    }

    internal async Task<MuxJob> Open(string path, CancellationToken token)
    {
        string id;
        try { id = WindowsFileOperations.Identity(path); }
        catch (IOException) { id = ""; } // Linked inputs remain usable for Save As only.
        var (data, tracks) = await Read(path, true, token);
        if (!tracks.Any(t => t.Enabled && t.TrackType == "video")) throw new InvalidDataException("No video stream found.");
        return new(path, data.GetProperty("durationMs").GetInt64(), tracks, data.GetProperty("metadata").Deserialize<MuxMetadata>(SubbsClient.Json)!)
        {
            SourceId = id,
            Chapters = data.GetProperty("chapters").Deserialize<MuxChapter[]>(SubbsClient.Json)
        };
    }

    internal async Task Add(MuxJob job, Companion source, CancellationToken token)
    {
        var (_, tracks) = await Read(source.Path, false, token);
        var additions = tracks.Where(t => t.TrackType is "subtitle" or "audio").ToArray();
        if (additions.Length == 0) throw new InvalidDataException("No subtitle or audio track in " + source.Path);
        foreach (var t in additions)
        {
            t.Language = source.Language ?? t.Language;
            t.IsForced |= source.IsForced;
            t.IsHearingImpaired |= source.IsHearingImpaired;
            job.Tracks.Add(t);
        }
    }

    internal async Task<MuxPlan> Plan(MuxJob job, CancellationToken token)
    {
        if (!BurnIn && job.Tracks.Any(t => t.Enabled && t.SubtitleMode == "burnIn"))
            throw new InvalidOperationException("Burn-in requires libx264 and the subtitles filter.");
        return (await client.Request("plan", token, job: job)).Deserialize<MuxPlan>(SubbsClient.Json)!;
    }

    internal async Task SaveAs(MuxJob job, CancellationToken token, Action<double, string> progress)
    {
        if (Path.Exists(job.OutputPath)) throw new IOException("That destination already exists. Choose a new name.");
        var plan = await Plan(job, token);
        if (plan.HasBlockingErrors) throw new InvalidOperationException(plan.Summary);
        // Keep the sidecar unaware of the final destination. A same-directory
        // move with overwrite disabled also handles a late Save As collision.
        var staging = job with
        {
            OutputPath = Path.Combine(Path.GetDirectoryName(job.OutputPath)!,
            $".subbs-{Guid.NewGuid():N}.{job.OutputContainer}")
        };
        await client.Request("mux", token, job: staging, progress: progress);
        try
        {
            token.ThrowIfCancellationRequested();
            File.Move(staging.OutputPath, job.OutputPath, overwrite: false);
        }
        catch { File.Delete(staging.OutputPath); throw; }
    }
}
