namespace WatchTogether.Desktop;

internal enum EpisodeStage { NotSent, Queued, Transferring, EarlyStartReady, Completed, Verified }

internal readonly record struct EpisodeFlow(EpisodeStage Stage, int Percent = 0)
{
    internal bool CanSend => Stage == EpisodeStage.NotSent;

    internal static EpisodeFlow Resolve(bool verified, bool completed, bool early, bool queued, int? progress)
    {
        if (verified) return new(EpisodeStage.Verified, 100);
        if (completed) return new(EpisodeStage.Completed, 100);
        if (early) return new(EpisodeStage.EarlyStartReady);
        if (progress is int value) return new(EpisodeStage.Transferring, Math.Clamp(value, 0, 100));
        return new(queued ? EpisodeStage.Queued : EpisodeStage.NotSent);
    }

    internal static bool MayAdvance(bool local, bool host, bool synchronized) =>
        local && (host || synchronized);

    // Names, durations and queue positions never establish identity. The episode
    // token disambiguates repeated content (e.g. the same file in two slots).
    internal static bool CanOpen(bool active, bool playable, string key, string target,
        string token, string targetToken) =>
        !active && playable && key.Length == 64 && key == target &&
        (targetToken == "" || token == targetToken);

    // A delivered queue file may match the host's quick fingerprint before the
    // host's updated season manifest frame arrives across the control channel.
    internal static bool CanOpenQueued(bool active, bool playable, string manifestKey, string remoteManifest,
        bool useManifest, string quickKey, string remoteQuick, bool useQuick, string token, string targetToken) =>
        (useManifest && CanOpen(active, playable, manifestKey, remoteManifest, token, targetToken)) ||
        (useQuick && CanOpen(active, playable, quickKey, remoteQuick, token, targetToken));

    // Never let automatic local-file opening overwrite an active season queue.
    internal static bool CanAutoOpenLocated(bool activeSeasonTransfer, bool inQueue) =>
        !activeSeasonTransfer && !inQueue;

    internal static bool CanAcceptSwitch(bool playing, bool scheduled, bool requested) =>
        requested || (!playing && !scheduled);

    internal static bool ShouldFinishCurrent(bool host, bool isEpisode, bool playing) =>
        !host && isEpisode && playing;
}

internal readonly record struct LocalEpisodeQuery(
    string Fingerprint,
    string EpisodeToken = "",
    string Title = "",
    long Size = 0);

internal interface ILocalEpisodeLookup
{
    string? Find(string fingerprint, string episodeToken = "");
    string? Find(LocalEpisodeQuery query) => Find(query.Fingerprint, query.EpisodeToken);
    bool Matches(string path, string fingerprint);
}

internal sealed class IndexedEpisodeLookup : ILocalEpisodeLookup
{
    public string? Find(string fingerprint, string episodeToken = "") =>
        MediaIdentity.Locate(fingerprint, episodeToken);

    public bool Matches(string path, string fingerprint) =>
        fingerprint.Length == 64 && MediaIdentity.Cached(path) == fingerprint;
}

internal sealed class LibraryEpisodeLookup : ILocalEpisodeLookup
{
    private readonly object _gate = new();
    private LibraryEntry[] _entries = [];

    public void UpdateEntries(LibraryEntry[] entries)
    {
        lock (_gate) _entries = entries;
    }

    public LibraryEntry[] Snapshot()
    {
        lock (_gate) return _entries;
    }

    public string? Find(string fingerprint, string episodeToken = "") =>
        Find(new LocalEpisodeQuery(fingerprint, episodeToken));

    public string? Find(LocalEpisodeQuery query)
    {
        // 1. Content fingerprint / quick hash first (with episodeToken disambiguation).
        if (query.Fingerprint.Length == 64)
        {
            var indexed = MediaIdentity.Locate(query.Fingerprint, query.EpisodeToken);
            if (indexed != null) return indexed;
        }

        // 2. Search indexed user Library + managed Downloads entries.
        var entries = Snapshot();
        if (entries.Length == 0) return null;

        var targetTitle = NormalizeTitle(query.Title);
        var hasToken = !string.IsNullOrEmpty(query.EpisodeToken);
        var hasSize = query.Size > 0;

        foreach (var entry in entries)
        {
            if (hasToken && entry.Parsed.Token != query.EpisodeToken) continue;
            if (hasSize && entry.Size != query.Size) continue;
            if (!File.Exists(entry.Path)) continue;

            if (query.Fingerprint.Length == 64)
            {
                var fp = MediaIdentity.Cached(entry.Path);
                if (fp.Length == 0)
                {
                    try { fp = MediaIdentity.ComputeAsync(entry.Path, CancellationToken.None).GetAwaiter().GetResult(); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
                }
                if (fp == query.Fingerprint) return entry.Path;
            }
            else if (hasSize && targetTitle.Length > 0 && MatchesTitle(entry, targetTitle))
            {
                return entry.Path;
            }
        }
        return null;
    }

    public bool Matches(string path, string fingerprint)
    {
        if (fingerprint.Length != 64) return false;
        var cached = MediaIdentity.Cached(path);
        if (cached.Length == 64) return cached == fingerprint;
        if (!File.Exists(path)) return false;
        try { return MediaIdentity.ComputeAsync(path, CancellationToken.None).GetAwaiter().GetResult() == fingerprint; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    private static string NormalizeTitle(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        var ep = Episode.Parse(raw);
        var text = ep.Series.Length > 0 ? ep.Series : ep.Title.Length > 0 ? ep.Title : raw;
        return SeasonScanner.NormalizeStem(text);
    }

    private static bool MatchesTitle(LibraryEntry entry, string normalizedTarget)
    {
        var series = SeasonScanner.NormalizeStem(entry.Parsed.Series);
        var title = SeasonScanner.NormalizeStem(entry.Parsed.Title);
        return (series.Length > 0 && series == normalizedTarget) ||
            (title.Length > 0 && title == normalizedTarget);
    }
}
