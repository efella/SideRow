using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace SideRow.Desktop;

internal sealed record DiscordFormattedMedia(
    bool IsSeries,
    string Title,
    string EpisodeTag,
    string EpisodeTitle,
    int? Season = null);

internal sealed record DiscordPresenceSnapshot(
    DiscordPresenceMode Mode,
    bool HasMedia,
    string MediaPathOrName,
    bool IsPlaying,
    bool IsPaused,
    bool IsBuffering,
    bool IsEnded,
    long PositionMs,
    long DurationMs,
    double Rate,
    bool InRoom,
    bool IsHost,
    string RoomId,
    int MemberCount,
    int Capacity,
    bool AllowInvites,
    string? CompactInviteCode,
    long InviteExpiresMs,
    long NowMs,
    int? EpisodeIndex = null,
    int? EpisodeCount = null,
    int? SeasonNumber = null,
    int? SeasonCount = null);

internal sealed record DiscordActivityPayload(
    int Type,
    string Details,
    string State,
    long? StartUnix,
    long? EndUnix,
    string LargeImage,
    string LargeText,
    string? SmallImage,
    string? SmallText,
    string? PartyId,
    int? PartyCurrent,
    int? PartyMax,
    string? JoinSecret,
    bool Instance = false)
{
    public JsonObject ToJsonObject()
    {
        var assets = new JsonObject
        {
            ["large_image"] = LargeImage,
            ["large_text"] = LargeText
        };
        if (!string.IsNullOrEmpty(SmallImage))
        {
            assets["small_image"] = SmallImage;
            if (!string.IsNullOrEmpty(SmallText))
                assets["small_text"] = SmallText;
        }

        var activity = new JsonObject
        {
            ["type"] = Type,
            ["details"] = Details,
            ["state"] = State,
            ["assets"] = assets
        };

        if (StartUnix is long start && EndUnix is long end)
        {
            activity["timestamps"] = new JsonObject
            {
                ["start"] = start,
                ["end"] = end
            };
        }

        if (!string.IsNullOrEmpty(PartyId) && PartyCurrent is int current && PartyMax is int max)
        {
            activity["party"] = new JsonObject
            {
                ["id"] = PartyId,
                ["size"] = new JsonArray(current, max)
            };
        }

        if (!string.IsNullOrEmpty(JoinSecret))
        {
            activity["secrets"] = new JsonObject
            {
                ["join"] = JoinSecret
            };
        }

        if (Instance)
            activity["instance"] = true;

        return activity;
    }
}

internal static class DiscordMediaFormatter
{
    public const string LargeImageKey = "app_logo";
    public const string LargeImageText = "SideRow";
    public const string SmallPlayKey = "play";
    public const string SmallPauseKey = "pause";
    public const string SmallRoomKey = "room";

    private const int MinFieldLength = 2;
    private const int MaxFieldLength = 128;

    private static readonly Regex LeadingBracketTags = new(@"^(?:\[[^\]]+\][ ._-]*)+", RegexOptions.CultureInvariant);
    private static readonly Regex TrailingBracketTags = new(@"(?:[ ._-]*\[[^\]]+\])+$", RegexOptions.CultureInvariant);
    private static readonly Regex EpisodeNumbering = new(
        @"(?<![\p{L}\p{N}])(?:(?:s(?<season>[0-9]{1,3})[ ._-]*e|(?<season>[0-9]{1,3})x|e(?:p(?:isode)?[ ._-]*)?)(?<number>[0-9]{1,4}))(?:(?:[ ._]*e|[ ._]*-[ ._]*e?)(?<last>[0-9]{1,4}))?(?![\p{L}\p{N}])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex AnimeFansub = new(
        @"^(?<series>.+?)\s+-\s+(?<ep>[0-9]{1,3})(?:v[0-9]+)?(?=$|[\s(\[\.-])(?<rest>.*)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex ExtraReleaseTag = new(
        @"(?<![\p{L}\p{N}])(?:[0-9]{3,4}[pi]|4k|uhd|hdr10\+?|hdr|dolby[ ._-]?vision|dovi|dv|hlg|web[ ._-]?(?:dl|rip)|blu[ ._-]?ray|bdrip|brrip|hdtv|dvd(?:rip)?|remux|(?:[xh][ ._-]?)26[45]|hevc|avc|av1|xvid|divx|aac|opus|flac|mp3|dts(?:[ ._-]?hd)?|truehd|(?:e?ac3|ddp?|atmos)|[257]\.1|2\.0|(?:8|10)[ ._-]?bit|proper|repack|multi|dual[ ._-]?audio|amzn|nf|dsnp|hmax|atvp|hulu|cr|remastered|extended|unrated|imax|hybrid|dubbed|subbed|vostfr)(?![\p{L}\p{N}])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex ParenTechTag = new(
        @"\(([^)]*)\)",
        RegexOptions.CultureInvariant);
    private static readonly Regex YearOnly = new(@"^(?:19|20)[0-9]{2}$", RegexOptions.CultureInvariant);
    private static readonly Regex BareTrailingYear = new(
        @"^(?<title>.+?)\s+(?<year>(?:19|20)[0-9]{2})$",
        RegexOptions.CultureInvariant);
    private static readonly Regex ReleaseGroupSuffix = new(
        @"(?<sep>[ ._\)\]])-(?<grp>[A-Za-z0-9]{2,20})$",
        RegexOptions.CultureInvariant);
    private static readonly Regex SimpleReleaseGroupSuffix = new(
        @"^(?<head>.+?\S)-(?<grp>[A-Za-z0-9]{2,20})$",
        RegexOptions.CultureInvariant);
    private static readonly Regex MultiSpace = new(@"[._\s]+", RegexOptions.CultureInvariant);

    public static DiscordFormattedMedia FormatMedia(string? mediaPathOrName)
    {
        if (string.IsNullOrWhiteSpace(mediaPathOrName))
            return new DiscordFormattedMedia(false, "", "", "");

        var stem = Path.GetFileNameWithoutExtension(mediaPathOrName);
        if (string.IsNullOrWhiteSpace(stem))
            stem = mediaPathOrName.Trim();

        var ep = Episode.Parse(mediaPathOrName);
        if (ep.Number != null)
        {
            var series = CleanTitle(ep.Series, isMovie: false);
            var epTag = ep.Token;
            var epTitle = "";
            var numbering = EpisodeNumbering.Match(stem);
            if (numbering.Success)
            {
                var after = stem[(numbering.Index + numbering.Length)..];
                epTitle = CleanTitle(after, isMovie: false);
                if (string.Equals(epTitle, series, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(epTitle, epTag, StringComparison.OrdinalIgnoreCase))
                {
                    epTitle = "";
                }
            }
            else if (!string.IsNullOrWhiteSpace(ep.Title) &&
                     !string.Equals(ep.Title, ep.Series, StringComparison.OrdinalIgnoreCase) &&
                     !string.Equals(ep.Title, epTag, StringComparison.OrdinalIgnoreCase))
            {
                epTitle = CleanTitle(ep.Title, isMovie: false);
            }

            if (series.Length == 0)
                series = epTag;

            return new DiscordFormattedMedia(true, series, epTag, epTitle, ep.Season);
        }

        // Check anime fansub pattern: [Group] Show Name - 05 (1080p) [CRC32].mkv
        var hasLeadingBracket = LeadingBracketTags.IsMatch(stem.TrimStart());
        var hasTrailingBracket = TrailingBracketTags.IsMatch(stem.TrimEnd());
        var strippedLeading = LeadingBracketTags.Replace(stem.Trim(), "");
        if (hasLeadingBracket || hasTrailingBracket)
        {
            var anime = AnimeFansub.Match(strippedLeading);
            if (anime.Success && int.TryParse(anime.Groups["ep"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var num))
            {
                var series = CleanTitle(anime.Groups["series"].Value, isMovie: false);
                var epTag = num < 100 ? $"E{num:00}" : $"E{num}";
                var epTitle = CleanTitle(anime.Groups["rest"].Value, isMovie: false);
                if (series.Length > 0)
                    return new DiscordFormattedMedia(true, series, epTag, epTitle, ep.Season);
            }
        }

        var movieTitle = CleanTitle(stem, isMovie: true);
        return new DiscordFormattedMedia(false, movieTitle, "", "");
    }

    public static string CleanTitle(string? raw, bool isMovie)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return "";

        var text = raw.Trim();
        text = LeadingBracketTags.Replace(text, "");
        text = TrailingBracketTags.Replace(text, "");

        // Strip trailing release group suffix before removing tags if preceded by a separator/tag.
        text = StripReleaseGroup(text);

        // Preserve (YYYY) year tags while stripping parenthetical technical tags like (1080p), (FLAC), (Dual Audio), (10bit).
        text = ParenTechTag.Replace(text, match =>
        {
            var inner = match.Groups[1].Value.Trim();
            if (isMovie && YearOnly.IsMatch(inner))
                return match.Value;
            if (ExtraReleaseTag.IsMatch(inner) ||
                inner.Equals("dual audio", StringComparison.OrdinalIgnoreCase) ||
                inner.Equals("multi audio", StringComparison.OrdinalIgnoreCase) ||
                inner.Equals("multi sub", StringComparison.OrdinalIgnoreCase) ||
                inner.Equals("director's cut", StringComparison.OrdinalIgnoreCase))
            {
                return " ";
            }
            return match.Value;
        });

        // Strip trailing [group] again in case paren tech tags were between them.
        text = TrailingBracketTags.Replace(text, "");

        // Cut at the first standalone release/codec/streaming/audio tag.
        var tag = ExtraReleaseTag.Match(text);
        if (tag.Success)
        {
            var prefix = TrimUnmatchedBrackets(text[..tag.Index].Trim(' ', '.', '_', '-'));
            if (prefix.Length > 0)
                text = prefix;
            else
                text = text[(tag.Index + tag.Length)..];
        }

        // Strip release group again in case it sat right after the title with no tech tag.
        text = StripReleaseGroup(text);
        text = TrailingBracketTags.Replace(text, "");

        text = MultiSpace.Replace(text, " ").Trim(' ', '-', '·');
        text = TrimUnmatchedBrackets(text);

        if (isMovie)
        {
            var yearMatch = BareTrailingYear.Match(text);
            if (yearMatch.Success)
            {
                var head = yearMatch.Groups["title"].Value.Trim(' ', '-', '·');
                if (head.Length > 0)
                    text = $"{head} ({yearMatch.Groups["year"].Value})";
            }
        }

        return text.Trim();
    }

    private static string TrimUnmatchedBrackets(string text)
    {
        text = text.Trim(' ', '.', '_', '-');
        text = text.TrimStart('[', '(', '{', ']', ')', '}').TrimEnd('[', '(', '{');
        while (text.Length > 0 && text[^1] is ')' or ']' or '}')
        {
            var open = text[^1] switch { ')' => '(', ']' => '[', _ => '{' };
            if (text.Contains(open))
                break;
            text = text[..^1].TrimEnd(' ', '.', '_', '-');
        }
        return text.Trim();
    }

    private static string StripReleaseGroup(string text)
    {
        text = text.TrimEnd();
        var sepMatch = ReleaseGroupSuffix.Match(text);
        if (sepMatch.Success)
            return text[..(sepMatch.Index + 1)].TrimEnd();

        var simple = SimpleReleaseGroupSuffix.Match(text);
        if (simple.Success)
        {
            var grp = simple.Groups["grp"].Value;
            if (LooksLikeReleaseGroup(grp))
                return simple.Groups["head"].Value.TrimEnd();
        }
        return text;
    }

    private static bool LooksLikeReleaseGroup(string group)
    {
        if (group.Length < 2)
            return false;

        var allUpperOrDigit = true;
        var hasUpperAfterFirst = false;
        var hasLower = false;
        for (var i = 0; i < group.Length; i++)
        {
            var c = group[i];
            if (char.IsLower(c))
            {
                allUpperOrDigit = false;
                hasLower = true;
            }
            else if (char.IsUpper(c) && i > 0)
            {
                hasUpperAfterFirst = true;
            }
        }

        // Matches tags like SPARKS, YIFY, NTb, SubsPlease, RARBG, Erai-raws-style tokens.
        return allUpperOrDigit || (hasUpperAfterFirst && hasLower);
    }

    public static string ClampField(string? value, string fallback)
    {
        var text = (value ?? "").Trim();
        if (text.Length < MinFieldLength)
            return fallback;

        if (text.Length <= MaxFieldLength)
            return text;

        var sliceLen = MaxFieldLength - 1;
        if (char.IsHighSurrogate(text[sliceLen - 1]))
            sliceLen--;

        var truncated = text[..sliceLen].TrimEnd() + "…";
        return truncated.Length < MinFieldLength ? fallback : truncated;
    }

    public static string HashPartyId(string roomId)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes("wt-party:" + roomId));
        return Convert.ToHexStringLower(bytes)[..32];
    }

    public static DiscordActivityPayload? BuildActivity(DiscordPresenceSnapshot snapshot)
    {
        if (snapshot.Mode == DiscordPresenceMode.Off)
            return null;

        var memberCount = Math.Max(1, snapshot.MemberCount);
        var capacity = Math.Max(memberCount, snapshot.Capacity);
        var hasParty = snapshot.InRoom && !string.IsNullOrEmpty(snapshot.RoomId);
        var partyId = hasParty ? HashPartyId(snapshot.RoomId) : null;
        int? partyCurrent = hasParty ? memberCount : null;
        int? partyMax = hasParty ? capacity : null;

        string? joinSecret = null;
        if (snapshot.InRoom &&
            snapshot.IsHost &&
            snapshot.AllowInvites &&
            memberCount < capacity &&
            !string.IsNullOrEmpty(snapshot.CompactInviteCode) &&
            snapshot.CompactInviteCode.Length <= DiscordInviteCodec.MaxCompactLength &&
            snapshot.NowMs < snapshot.InviteExpiresMs)
        {
            joinSecret = snapshot.CompactInviteCode;
        }

        // Discord desktop renders Join / Invite buttons only on type 0 (Playing).
        var activityType = joinSecret != null ? 0 : 3;
        var hasInstance = joinSecret != null;
        var rate = double.IsFinite(snapshot.Rate) && snapshot.Rate > 0 ? snapshot.Rate : 1.0;

        if (!snapshot.HasMedia)
        {
            if (snapshot.InRoom)
            {
                return new DiscordActivityPayload(
                    Type: activityType,
                    Details: T("discord.inRoom"),
                    State: T("discord.waitingForMovie"),
                    StartUnix: null,
                    EndUnix: null,
                    LargeImage: LargeImageKey,
                    LargeText: LargeImageText,
                    SmallImage: SmallRoomKey,
                    SmallText: T("discord.inRoom"),
                    PartyId: partyId,
                    PartyCurrent: partyCurrent,
                    PartyMax: partyMax,
                    JoinSecret: joinSecret,
                    Instance: hasInstance);
            }

            return new DiscordActivityPayload(
                Type: 3,
                Details: T("discord.browsing"),
                State: T("discord.idle"),
                StartUnix: null,
                EndUnix: null,
                LargeImage: LargeImageKey,
                LargeText: LargeImageText,
                SmallImage: null,
                SmallText: null,
                PartyId: null,
                PartyCurrent: null,
                PartyMax: null,
                JoinSecret: null,
                Instance: false);
        }

        var activelyPlaying = snapshot.IsPlaying && !snapshot.IsPaused && !snapshot.IsBuffering && !snapshot.IsEnded;
        long? startUnix = null;
        long? endUnix = null;
        if (activelyPlaying && snapshot.DurationMs > 0)
        {
            var clampedPos = Math.Clamp(snapshot.PositionMs, 0, snapshot.DurationMs);
            var elapsedWallSec = (long)Math.Round(clampedPos / (1000.0 * rate));
            var remainingWallSec = (long)Math.Round((snapshot.DurationMs - clampedPos) / (1000.0 * rate));
            var nowSec = snapshot.NowMs / 1000L;
            startUnix = nowSec - elapsedWallSec;
            endUnix = nowSec + remainingWallSec;
        }

        var media = FormatMedia(snapshot.MediaPathOrName);
        var hasEpCount = snapshot.EpisodeIndex is int ei && ei > 0 && snapshot.EpisodeCount is int ec && ec > 1 && ei <= ec;
        var seasonNum = snapshot.SeasonNumber ?? media.Season;
        var hasMultiSeason = seasonNum is int sn && sn > 0 && snapshot.SeasonCount is int sc && sc > 1;
        var isSeries = media.IsSeries || hasEpCount || hasMultiSeason || snapshot.EpisodeIndex is > 0;
        var isMovie = !isSeries && !string.IsNullOrWhiteSpace(snapshot.MediaPathOrName);

        if (snapshot.Mode == DiscordPresenceMode.ActivityOnly)
        {
            var statusWord = snapshot.IsBuffering ? T("discord.buffering") : (!activelyPlaying ? T("discord.paused") : (snapshot.InRoom ? T("discord.together") : T("discord.playing")));
            var smallImg = activelyPlaying ? SmallPlayKey : SmallPauseKey;
            var smallTxt = activelyPlaying ? T("discord.playing") : (snapshot.IsBuffering ? T("discord.buffering") : T("discord.paused"));

            if (isSeries)
            {
                string hiddenState;
                if (hasEpCount)
                {
                    var core = T("transfer.episodeOf", ("number", snapshot.EpisodeIndex!.Value), ("total", snapshot.EpisodeCount!.Value));
                    if (hasMultiSeason)
                        core = $"{T("discord.seasonOf", ("number", seasonNum!.Value), ("total", snapshot.SeasonCount!.Value))} · {core}";
                    else if (seasonNum is int sNum && sNum > 0)
                        core = $"{T("library.seasonNumber", ("number", sNum))} · {core}";
                    hiddenState = activelyPlaying
                        ? core
                        : $"{statusWord} · {core}";
                }
                else
                {
                    var tag = media.EpisodeTag;
                    if (activelyPlaying)
                        hiddenState = tag.Length > 0 ? $"{tag} · {statusWord}" : statusWord;
                    else
                        hiddenState = tag.Length > 0 ? $"{statusWord} · {tag}" : statusWord;
                }

                return new DiscordActivityPayload(
                    Type: activityType,
                    Details: T("discord.series"),
                    State: ClampField(hiddenState, statusWord),
                    StartUnix: startUnix,
                    EndUnix: endUnix,
                    LargeImage: LargeImageKey,
                    LargeText: LargeImageText,
                    SmallImage: smallImg,
                    SmallText: smallTxt,
                    PartyId: partyId,
                    PartyCurrent: partyCurrent,
                    PartyMax: partyMax,
                    JoinSecret: joinSecret,
                    Instance: hasInstance);
            }

            return new DiscordActivityPayload(
                Type: activityType,
                Details: isMovie ? T("discord.movie") : T("discord.video"),
                State: statusWord,
                StartUnix: startUnix,
                EndUnix: endUnix,
                LargeImage: LargeImageKey,
                LargeText: LargeImageText,
                SmallImage: smallImg,
                SmallText: smallTxt,
                PartyId: partyId,
                PartyCurrent: partyCurrent,
                PartyMax: partyMax,
                JoinSecret: joinSecret,
                Instance: hasInstance);
        }

        var detailsFallback = media.IsSeries && !string.IsNullOrEmpty(media.EpisodeTag)
            ? media.EpisodeTag
            : (isSeries ? T("discord.series") : (isMovie ? T("discord.movie") : T("discord.video")));
        var details = ClampField(media.Title, detailsFallback);

        string state;
        string smallImage;
        string smallText;
        if (isSeries)
        {
            string baseEp;
            if (hasMultiSeason && hasEpCount)
            {
                var countTag = $"S{seasonNum!.Value}/{snapshot.SeasonCount!.Value} · E{snapshot.EpisodeIndex!.Value}/{snapshot.EpisodeCount!.Value}";
                baseEp = !string.IsNullOrEmpty(media.EpisodeTitle) ? $"{countTag} · {media.EpisodeTitle}" : countTag;
            }
            else if (hasEpCount)
            {
                var tag = !string.IsNullOrEmpty(media.EpisodeTag) ? media.EpisodeTag : $"E{snapshot.EpisodeIndex!.Value:00}";
                var countTag = $"{tag} ({snapshot.EpisodeIndex!.Value}/{snapshot.EpisodeCount!.Value})";
                baseEp = !string.IsNullOrEmpty(media.EpisodeTitle) ? $"{countTag} · {media.EpisodeTitle}" : countTag;
            }
            else
            {
                var tag = media.EpisodeTag;
                baseEp = (!string.IsNullOrEmpty(tag) && !string.IsNullOrEmpty(media.EpisodeTitle))
                    ? $"{tag} · {media.EpisodeTitle}"
                    : (!string.IsNullOrEmpty(tag) ? tag : media.EpisodeTitle);
            }

            if (activelyPlaying)
            {
                smallImage = SmallPlayKey;
                state = ClampField(baseEp, snapshot.InRoom ? T("discord.together") : T("discord.solo"));
                smallText = Math.Abs(rate - 1.0) > 0.001
                    ? string.Format(CultureInfo.InvariantCulture, "{0:0.##}×", rate)
                    : T("discord.playing");
            }
            else
            {
                smallImage = SmallPauseKey;
                var statusPrefix = snapshot.IsBuffering ? T("discord.buffering") : T("discord.paused");
                state = ClampField(!string.IsNullOrEmpty(baseEp) ? $"{statusPrefix} · {baseEp}" : statusPrefix, statusPrefix);
                smallText = statusPrefix;
            }
        }
        else if (activelyPlaying)
        {
            smallImage = SmallPlayKey;
            state = snapshot.InRoom ? T("discord.together") : T("discord.solo");
            smallText = T("discord.playing");
        }
        else
        {
            smallImage = SmallPauseKey;
            if (snapshot.IsBuffering)
            {
                state = T("discord.buffering");
                smallText = T("discord.buffering");
            }
            else
            {
                state = T("discord.paused");
                smallText = T("discord.paused");
            }
        }

        return new DiscordActivityPayload(
            Type: activityType,
            Details: details,
            State: state,
            StartUnix: startUnix,
            EndUnix: endUnix,
            LargeImage: LargeImageKey,
            LargeText: LargeImageText,
            SmallImage: smallImage,
            SmallText: smallText,
            PartyId: partyId,
            PartyCurrent: partyCurrent,
            PartyMax: partyMax,
            JoinSecret: joinSecret,
            Instance: hasInstance);
    }
}

internal sealed class DiscordPresenceRateLimiter
{
    public const int TrailingDebounceMs = 1500;
    public const int MinIntervalMs = 4000;
    public const long TimestampToleranceSec = 2;

    private bool hasSent;
    private DiscordActivityPayload? lastSent;
    private long lastSentAtMs;
    private bool hasPending;
    private DiscordActivityPayload? pending;
    private long pendingDueAtMs;

    public static bool AreEquivalent(
        DiscordActivityPayload? a,
        DiscordActivityPayload? b,
        long timestampToleranceSec = TimestampToleranceSec)
    {
        if (ReferenceEquals(a, b))
            return true;
        if (a is null || b is null)
            return false;

        if (a.Type != b.Type ||
            a.Instance != b.Instance ||
            !string.Equals(a.Details, b.Details, StringComparison.Ordinal) ||
            !string.Equals(a.State, b.State, StringComparison.Ordinal) ||
            !string.Equals(a.LargeImage, b.LargeImage, StringComparison.Ordinal) ||
            !string.Equals(a.LargeText, b.LargeText, StringComparison.Ordinal) ||
            !string.Equals(a.SmallImage, b.SmallImage, StringComparison.Ordinal) ||
            !string.Equals(a.SmallText, b.SmallText, StringComparison.Ordinal) ||
            !string.Equals(a.PartyId, b.PartyId, StringComparison.Ordinal) ||
            a.PartyCurrent != b.PartyCurrent ||
            a.PartyMax != b.PartyMax ||
            !string.Equals(a.JoinSecret, b.JoinSecret, StringComparison.Ordinal))
        {
            return false;
        }

        if (a.StartUnix.HasValue != b.StartUnix.HasValue || a.EndUnix.HasValue != b.EndUnix.HasValue)
            return false;

        if (a.StartUnix is long aStart && b.StartUnix is long bStart &&
            Math.Abs(aStart - bStart) > timestampToleranceSec)
            return false;

        if (a.EndUnix is long aEnd && b.EndUnix is long bEnd &&
            Math.Abs(aEnd - bEnd) > timestampToleranceSec)
            return false;

        return true;
    }

    public long? Submit(DiscordActivityPayload? payload, long nowMs, bool immediate = false, bool force = false)
    {
        if (!force && hasSent && AreEquivalent(lastSent, payload))
        {
            hasPending = false;
            pending = null;
            return null;
        }

        if (immediate || force)
        {
            hasSent = true;
            lastSent = payload;
            lastSentAtMs = nowMs;
            hasPending = false;
            pending = null;
            return 0;
        }

        var debounceDue = nowMs + TrailingDebounceMs;
        var intervalDue = hasSent ? lastSentAtMs + MinIntervalMs : nowMs;
        var dueAt = Math.Max(debounceDue, intervalDue);
        hasPending = true;
        pending = payload;
        pendingDueAtMs = dueAt;
        return Math.Max(0, dueAt - nowMs);
    }

    public bool TryTakeDue(long nowMs, out DiscordActivityPayload? payload)
    {
        if (!hasPending || nowMs < pendingDueAtMs)
        {
            payload = null;
            return false;
        }

        payload = pending;
        hasPending = false;
        pending = null;

        if (hasSent && AreEquivalent(lastSent, payload))
            return false;

        hasSent = true;
        lastSent = payload;
        lastSentAtMs = nowMs;
        return true;
    }

    public void Reset()
    {
        hasSent = false;
        lastSent = null;
        lastSentAtMs = 0;
        hasPending = false;
        pending = null;
        pendingDueAtMs = 0;
    }
}
