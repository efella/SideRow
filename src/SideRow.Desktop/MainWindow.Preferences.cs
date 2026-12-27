using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using LibVLCSharp.Shared;
using System.Text.Json;

namespace SideRow.Desktop;

public partial class MainWindow
{
    private SubtitleStyle style = new(), engineStyle = new();
    private static readonly string PreferencesFile = Path.Combine(
        ToolPlatform.DataRoot,"subtitles.json");
    private long noticeUntil;
    private string? aspect,crop,cropLabel;
    private float scale;
    private int equalizer = -1;
    private readonly PlaybackAudioSync audioSync = new();
    private static readonly (string Label, string? Geometry)[] CropPresets =
    [
        ("Default", null),
        ("16:9", "16:9"),
        ("2:1", "2:1"),
        ("2.21:1", "221:100"),
        ("2.35:1", "235:100"),
        ("2.39:1", "239:100"),
        ("4:3", "4:3"),
        ("16:10", "16:10")
    ];

    private void ApplyDesiredAudio(MediaPlayer instance)
    {
        var mute = audioSync.DesiredMuted || audioSync.DesiredVolume == 0;
        var volume = mute ? 0 : Math.Clamp(audioSync.DesiredVolume, 0, 200);
        instance.Mute = mute;
        instance.Volume = volume;
    }

    private void CreateEngine()
    {
        var args=new List<string> {
            "--mouse-hide-timeout=2700","--no-video-title-show","--no-sub-autodetect-file","--snapshot-format=png",$"--sub-text-scale={style.Percent}",
            $"--freetype-rel-fontsize={style.RelativeSize}",$"--freetype-color={style.Color}",
            $"--freetype-outline-thickness={style.Outline}",$"--freetype-background-opacity={style.BackgroundOpacity}",
            $"--sub-margin={style.Margin}",style.Bold?"--freetype-bold":"--no-freetype-bold"
        };
        if(!string.IsNullOrWhiteSpace(style.Font)) args.Add("--freetype-font="+style.Font);
        args.AddRange(NightOptions());
        var next=new LibVLC(args.ToArray());
        Video.MediaPlayer=null;
        player?.Dispose();
        engine?.Dispose();
        engineNightMode=nightMode;
        engine=next;
        engineStyle=style;
        CreatePlayer();
    }

    private void CreatePlayer()
    {
        var instance=new MediaPlayer(engine) {EnableHardwareDecoding=true, EnableKeyInput=false, EnableMouseInput=false};
        player=instance;
        ApplyDesiredAudio(instance);
        audioSync.ArmReapply();
        player.Opening+=(_,_)=>Dispatcher.UIThread.Post(()=>
        {
            if(closed || player!=instance) return;
            ApplyDesiredAudio(instance);
            audioSync.ArmReapply();
        });
        player.Buffering+=(_,e)=>{ if(player==instance) linkCache=e.Cache; };
        player.Playing+=(_,_)=>Dispatcher.UIThread.Post(()=>
        {
            if(closed || player!=instance) return;
            ApplyDesiredAudio(instance);
            audioSync.ArmReapply();
            ApplyRate();
            ApplyFraming();
            ApplyPicture();
            NotifyDiscordPresence();
        });
        ApplyFilterEqualizer();
    }

    private void ApplyFraming()
    {
        player.AspectRatio=aspect;
        player.CropGeometry=crop;
        player.Scale=scale;
    }

    private void ApplyEqualizer()
    {
        if(equalizer<0) { player.UnsetEqualizer(); return; }
        using var preset=new Equalizer((uint)equalizer);
        player.SetEqualizer(preset);
    }

    private void SetupPreferences()
    {
        InitSettings();
        TimingMenu(SubtitleTiming,true,"G","H");
        TimingMenu(AudioTiming,false,"J","U");
        string[] ratios=["Default","16:9","4:3","1:1","16:10","21:9","185:100","239:100"];
        Choices(AspectMenu,ratios,i=>{aspect=i==0?null:ratios[i];ApplyFraming();});
        Choices(CropMenu,CropPresets.Select(p=>p.Label).ToArray(),i=>SelectCropPreset(i,userInitiated:true));
        AutoCropMenu.Click+=(_,_)=>_ = RunAutoCropAsync(manual:true);
        Choices(ZoomMenu,[T("menu.fitWindow"),"50%","100%","150%","200%"],i=>{scale=i*.5f;ApplyFraming();});
        var presets=equalizerNames;
        presets.AddRange(["Off",DialogueBoostPresetName]);
        using var catalog=new Equalizer();
        for(uint i=0;i<catalog.PresetCount;i++) presets.Add(catalog.PresetName(i)??$"Preset {i+1}");
        Choices(Equalizers,presets,i=>{
            dialogueBoostEnabled = false;
            equalizer = i == 0 ? -1 : i == 1 ? DialogueBoostEqualizer : i - 2;
            ApplyFilterEqualizer();
            RefreshEqualizer();
            PersistEqualizerSelection();
        });
        RestoreEqualizerPreference();
        SyncDialogueBoostUi();
        LocalizeMenus();
    }

    /// <summary>For menu entries made in code. The other entries are plain numbers.</summary>
    private void LocalizeMenus()
    {
        foreach(var menu in new[]{AspectMenu,CropMenu}) ((MenuItem)menu.Items[0]!).Header=T("menu.default");
        ((MenuItem)ZoomMenu.Items[0]!).Header=T("menu.fitWindow");
        foreach(var menu in new[]{SubtitleTiming,AudioTiming})
            foreach(var (item,key) in menu.Items.OfType<MenuItem>().Zip(["menu.msEarlier","menu.msLater","menu.resetDelay"])) item.Header=T(key);
    }

    private static void Choices(MenuItem parent,IReadOnlyList<string> labels,Action<int> select)
    {
        for(int i=0;i<labels.Count;i++)
        {
            var index=i;
            var button=new MenuItem{Header=labels[i],ToggleType=MenuItemToggleType.Radio,
                GroupName=parent.Name,IsChecked=i==0};
            button.Click+=(_,_)=>select(index);
            parent.Items.Add(button);
        }
    }

    private void TimingMenu(MenuItem parent,bool subtitles,string earlier,string later)
    {
        foreach(var delta in new[]{-50,50,0})
        {
            var item=new MenuItem{Header=delta switch {-50=>T("menu.msEarlier"),50=>T("menu.msLater"),_=>T("menu.resetDelay")}};
            if(delta!=0) item.InputGesture=KeyGesture.Parse(delta<0?earlier:later);
            item.Click+=(_,_)=>Delay(subtitles,delta);
            parent.Items.Add(item);
        }
    }

    private void Delay(bool subtitles,int delta)
    {
        var current=(subtitles?player.SpuDelay:player.AudioDelay)/1000;
        var ms=delta==0?0:Math.Clamp(current+delta,-600000,600000);
        bool applied=subtitles?player.SetSpuDelay(ms*1000):player.SetAudioDelay(ms*1000);
        Notice(applied ? T(subtitles?"player.subtitleDelayValue":"player.audioDelayValue",("ms",$"{ms:+0;-0;0}")) : T("errors.delayUnavailable"));
    }

    private void Notice(string text)
    {
        Banner(text);
        OsdText.Text=text;
        if(loaded && (WindowState==WindowState.FullScreen || minimal || miniPlayer)) noticeMotion.Show(2400);
        noticeUntil=TimelineSync.Now+2400;
    }
}
