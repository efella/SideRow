using System.Text.Json;
using System.Text.RegularExpressions;
using LibVLCSharp.Shared;

namespace WatchTogether.Desktop;

public partial class MainWindow
{
    private sealed record Languages(string[] Audio,string[] Subtitles,int Encoding);
    private Languages languages=new([],[],0);
    private readonly SubtitleCache subtitles=new();
    private readonly Dictionary<int,Sidecar> externalTracks=[];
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

    private string TrackLabel(bool sub,int id,string? fallback)
    {
        if(id<0) return "Off";
        if(sub && externalTracks.TryGetValue(id,out var file)) return file.Label+" · "+Path.GetExtension(file.Path).TrimStart('.').ToUpperInvariant();
        return fallback??$"Track {id}";
    }

    private void SelectLanguages()
    {
        if(!loaded || Duration<=0 || (!chooseAudio && !chooseSubs && externalTracks.Count==sidecars.Count && ticks>10)) return;
        var entries=player.SpuDescription?.Where(t=>t.Id>=0).ToArray()??[];
        // VLC enumerates slave tracks after the container's own subtitle streams.
        if(sidecars.Count>0 && entries.Length>=sidecars.Count)
        {
            externalTracks.Clear();
            for(int i=0;i<sidecars.Count;i++)
                externalTracks[entries[entries.Length-sidecars.Count+i].Id]=Sidecar.Describe(sidecars[i]);
        }
        if(!chooseAudio && !chooseSubs) return;
        using var media=player.Media;
        if(media==null) return;
        var tracks=media.Tracks??[];
        int? PickTrack(bool sub,string[] order)
        {
            var type=sub?TrackType.Text:TrackType.Audio;
            foreach(string lang in order)
            {
                if(lang=="off") return -1;
                if(sub)
                {
                    var found=externalTracks.OrderBy(x=>x.Value.Forced).ThenBy(x=>x.Value.Sdh)
                        .FirstOrDefault(x=>x.Value.Language==lang);
                    if(found.Value!=null) return found.Key;
                }
                foreach(var t in tracks)
                    if(t.TrackType==type && Sidecar.LanguageCode(t.Language??"")==lang) return t.Id;
            }
            return null;
        }
        if(chooseAudio && player.AudioTrackCount>0)
        {
            if(PickTrack(false,languages.Audio) is int audio) player.SetAudioTrack(audio);
            chooseAudio=false;
        }
        if(chooseSubs && (entries.Length>=sidecars.Count || ticks>=10))
        {
            if(PickTrack(true,languages.Subtitles) is int sub) player.SetSpu(sub);
            chooseSubs=false;
        }
    }
}
