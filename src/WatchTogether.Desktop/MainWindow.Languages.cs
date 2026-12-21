using LibVLCSharp.Shared;

namespace WatchTogether.Desktop;

public partial class MainWindow
{
    private sealed record Languages(string[] Audio,string[] Subtitles,int Encoding);
    private Languages languages=new([],[],0);
    private readonly SubtitleCache subtitles=new();
    private Dictionary<int, SubtitleChoice> subtitleChoices = [];
    private bool chooseAudio,chooseSubs;
    private static string LanguagePath => Path.Combine(Path.GetDirectoryName(PreferencesFile)!,"languages.json");

    private void SetupLanguages()
    {
        languages=new(prefs.Audio,prefs.Subtitles,prefs.Encoding);
        subtitles.CodePage=prefs.Encoding;
        browser.PreferredLanguages=prefs.Subtitles;
        browser.Progress=ProgressOf;
    }

    private string PlaybackPath(string path)=>subtitles.ForPlayback(path,Sidecar.Describe(path).Language,style.Percent);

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
            var label = TrackLabel(id, name);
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

    private static string TrackLabel(int id, string? name) =>
        id < 0 ? "Off" : string.IsNullOrWhiteSpace(name) ? $"Track {id}" : name;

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
            foreach (var lang in languages.Audio)
            {
                var audio = tracks.Where(t => t.TrackType == TrackType.Audio &&
                    Sidecar.LanguageCode(t.Language ?? "") == lang).Select(t => (int?)t.Id).FirstOrDefault();
                if (lang == "off") audio = -1;
                if (audio == null) continue;
                player.SetAudioTrack(audio.Value);
                break;
            }
            chooseAudio = false;
        }
        if (chooseSubs && (player.State == VLCState.Paused || player.IsPlaying))
        {
            if (PreferredSubtitle(subtitleChoices, languages.Subtitles) is int sub)
                chooseSubs = !player.SetSpu(sub) && ticks < 10;
            else if (ticks >= 10 || languages.Subtitles.Length == 0) chooseSubs = false;
        }
    }
}
