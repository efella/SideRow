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

    internal static bool CanAcceptSwitch(bool playing, bool scheduled, bool requested) =>
        requested || (!playing && !scheduled);

    internal static bool ShouldFinishCurrent(bool host, bool isEpisode, bool playing) =>
        !host && isEpisode && playing;
}

internal interface ILocalEpisodeLookup
{
    string? Find(string fingerprint, string episodeToken = "");
    bool Matches(string path, string fingerprint);
}

internal sealed class IndexedEpisodeLookup : ILocalEpisodeLookup
{
    public string? Find(string fingerprint, string episodeToken = "") =>
        MediaIdentity.Locate(fingerprint, episodeToken);

    public bool Matches(string path, string fingerprint) =>
        fingerprint.Length == 64 && MediaIdentity.Cached(path) == fingerprint;
}
