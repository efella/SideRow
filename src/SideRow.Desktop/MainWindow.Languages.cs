using LibVLCSharp.Shared;

namespace SideRow.Desktop;

public partial class MainWindow
{
    private sealed record Languages(string[] Audio,string[] Subtitles,int Encoding);
    private Languages languages=new([],[],0);
    private readonly SubtitleCache subtitles=new();
    private Dictionary<int, SubtitleChoice> subtitleChoices = [];
    private SeriesTrackPreference? activeSeriesTrackPref;
    private string? activeSeriesKey;
    private bool chooseAudio,chooseSubs;
    private static string LanguagePath => Path.Combine(Path.GetDirectoryName(PreferencesFile)!,"languages.json");

    private void SetupLanguages()
    {
        languages=new(prefs.Audio,prefs.Subtitles,prefs.Encoding);
        subtitles.CodePage=prefs.Encoding;
        browser.PreferredLanguages=prefs.Subtitles;
        browser.Progress=ProgressOf;
    }

    private string PlaybackPath(string path)=>subtitles.ForPlayback(TimedSubtitle(path),Sidecar.Describe(path).Language,style.Percent);

    private sealed record SubtitleChoice(string Label, string Language);

    // VLC may reorder slaves and interleave their ES IDs with embedded tracks.
    // The description owns both the menu name and ID. Metadata only augments
    // that same ID for preferred-language selection and drawer badges.
    private static Dictionary<int, SubtitleChoice> MapSubtitles(
        IEnumerable<(int Id, string? Name)> entries,
        IEnumerable<(int Id, string? Language)> metadata)
    {
        var languages = metadata.ToLookup(t => t.Id, t => Sidecar.LanguageCode(t.Language ?? ""));
        var result = new Dictionary<int, SubtitleChoice>();
        foreach (var (id, name) in entries)
        {
            var label = TrackKey(id, name);
            var codes = languages[id].Distinct().ToArray();
            result[id] = new(label, id >= 0 && codes.Length == 1 ? codes[0] : "und");
        }
        return result;
    }

    private static int? PreferredSubtitle(Dictionary<int, SubtitleChoice> choices, string[] order)
    {
        foreach (var language in order)
        {
            if (language == "off") return -1;
            foreach (var (id, choice) in choices.OrderBy(c =>
                c.Value.Label.Contains("forced", StringComparison.OrdinalIgnoreCase)))
                if (id >= 0 && choice.Language == language) return id;
        }
        return null;
    }

    /// <summary>The name saved for a series. It stays the same in every app language.</summary>
    private static string TrackKey(int id, string? name) => id < 0 ? "Off" : string.IsNullOrWhiteSpace(name) ? $"Track {id}" : name;

    private static string TrackLabel(int id, string? name) =>
        id < 0 ? T("app.off") : string.IsNullOrWhiteSpace(name) ? T("player.trackNumber", ("number", id)) : name;

    private void SelectSubtitleTrack(int id)
    {
        chooseSubs = false;
        player.SetSpu(id);
        string? label = null;
        string? lang = null;
        if (id >= 0 && subtitleChoices.TryGetValue(id, out var choice))
        {
            label = choice.Label;
            if (choice.Language is not ("und" or "" or "off"))
                lang = choice.Language;
        }
        if (useHistory && activeSeriesKey != null)
        {
            activeSeriesTrackPref = SeriesTrackStore.Update(HistoryRoot, activeSeriesKey, prev => prev with
            {
                SubtitlesOff = id < 0,
                SubtitleLabel = id < 0 ? null : label,
                SubtitleLanguage = id < 0 ? null : (lang ?? prev.SubtitleLanguage)
            });
        }
        if (!settingsEnabled) return;
        if (id < 0)
        {
            ScheduleSaveSettings(prefs with { SubtitlesEnabled = false });
        }
        else
        {
            ScheduleSaveSettings(prefs with { SubtitlesEnabled = true, LastSubtitleLanguage = lang ?? prefs.LastSubtitleLanguage });
        }
    }

    private void SelectAudioTrack(int id)
    {
        player.SetAudioTrack(id);
        string? label = null;
        string? code = null;
        try
        {
            var desc = player.AudioTrackDescription?.FirstOrDefault(t => t.Id == id);
            if (id >= 0 && desc != null) label = TrackKey(id, desc.Value.Name);
            using var media = player.Media;
            code = media?.Tracks?
                .Where(t => t.TrackType == TrackType.Audio && t.Id == id)
                .Select(t => Sidecar.LanguageCode(t.Language ?? ""))
                .FirstOrDefault(c => c is not ("und" or "" or "off"));
        }
        catch (Exception) { }
        if (useHistory && activeSeriesKey != null)
        {
            activeSeriesTrackPref = SeriesTrackStore.Update(HistoryRoot, activeSeriesKey, prev => prev with
            {
                AudioLabel = id < 0 ? "Off" : label,
                AudioLanguage = id < 0 ? "off" : (code ?? prev.AudioLanguage)
            });
        }
        if (!settingsEnabled) return;
        if (!string.IsNullOrEmpty(code))
            ScheduleSaveSettings(prefs with { LastAudioLanguage = code });
    }

    private void SelectLanguages()
    {
        if (!loaded || Duration <= 0 || (!chooseAudio && !chooseSubs && ticks % 5 != 0)) return;
        using var media = player.Media;
        if (media == null) return;
        var tracks = media.Tracks ?? [];
        subtitleChoices = MapSubtitles((player.SpuDescription ?? []).Select(t => (t.Id, (string?)t.Name)),
            tracks.Where(t => t.TrackType == TrackType.Text).Select(t => (t.Id, (string?)t.Language)));
        if (chooseAudio && player.AudioTrackCount > 0)
        {
            var seriesAudioApplied = false;
            if (activeSeriesTrackPref is { } spAudio)
            {
                if (!string.IsNullOrWhiteSpace(spAudio.AudioLabel))
                {
                    if (string.Equals(spAudio.AudioLabel, "Off", StringComparison.OrdinalIgnoreCase))
                    {
                        player.SetAudioTrack(-1);
                        seriesAudioApplied = true;
                    }
                    else
                    {
                        foreach (var candidate in player.AudioTrackDescription ?? [])
                        {
                            if (candidate.Id >= 0 && string.Equals(TrackKey(candidate.Id, candidate.Name), spAudio.AudioLabel, StringComparison.OrdinalIgnoreCase))
                            {
                                player.SetAudioTrack(candidate.Id);
                                seriesAudioApplied = true;
                                break;
                            }
                        }
                    }
                }
                if (!seriesAudioApplied && !string.IsNullOrWhiteSpace(spAudio.AudioLanguage))
                {
                    if (spAudio.AudioLanguage == "off")
                    {
                        player.SetAudioTrack(-1);
                        seriesAudioApplied = true;
                    }
                    else
                    {
                        var byLang = tracks.Where(t => t.TrackType == TrackType.Audio &&
                            Sidecar.LanguageCode(t.Language ?? "") == spAudio.AudioLanguage).Select(t => (int?)t.Id).FirstOrDefault();
                        if (byLang is int audioId)
                        {
                            player.SetAudioTrack(audioId);
                            seriesAudioApplied = true;
                        }
                    }
                }
            }
            if (!seriesAudioApplied)
            {
                var audioOrder = languages.Audio.Length > 0
                    ? languages.Audio
                    : (settingsEnabled && prefs.LastAudioLanguage.Length > 0 ? new[] { prefs.LastAudioLanguage } : []);
                foreach (var lang in audioOrder)
                {
                    var audio = tracks.Where(t => t.TrackType == TrackType.Audio &&
                        Sidecar.LanguageCode(t.Language ?? "") == lang).Select(t => (int?)t.Id).FirstOrDefault();
                    if (lang == "off") audio = -1;
                    if (audio == null) continue;
                    player.SetAudioTrack(audio.Value);
                    break;
                }
            }
            chooseAudio = false;
        }
        if (chooseSubs && (player.State == VLCState.Paused || player.IsPlaying))
        {
            if (activeSeriesTrackPref is { } spSub)
            {
                if (spSub.SubtitlesOff)
                {
                    chooseSubs = !player.SetSpu(-1) && ticks < 10;
                    return;
                }
                if (!string.IsNullOrWhiteSpace(spSub.SubtitleLabel))
                {
                    var byLabel = subtitleChoices.FirstOrDefault(c =>
                        c.Key >= 0 && string.Equals(c.Value.Label, spSub.SubtitleLabel, StringComparison.OrdinalIgnoreCase));
                    if (byLabel.Value != null)
                    {
                        chooseSubs = !player.SetSpu(byLabel.Key) && ticks < 10;
                        return;
                    }
                }
                if (!string.IsNullOrWhiteSpace(spSub.SubtitleLanguage) &&
                    PreferredSubtitle(subtitleChoices, [spSub.SubtitleLanguage]) is int spSubId)
                {
                    chooseSubs = !player.SetSpu(spSubId) && ticks < 10;
                    return;
                }
            }
            if (settingsEnabled && !prefs.SubtitlesEnabled)
            {
                chooseSubs = !player.SetSpu(-1) && ticks < 10;
                return;
            }
            var subOrder = languages.Subtitles.Length > 0
                ? languages.Subtitles
                : (settingsEnabled && prefs.LastSubtitleLanguage.Length > 0 ? new[] { prefs.LastSubtitleLanguage } : []);
            if (PreferredSubtitle(subtitleChoices, subOrder) is int sub)
                chooseSubs = !player.SetSpu(sub) && ticks < 10;
            else if (ticks >= 10 || subOrder.Length == 0) chooseSubs = false;
        }
    }
}
