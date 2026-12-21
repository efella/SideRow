using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using LibVLCSharp.Shared;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using static WatchTogether.Desktop.TimelineSync;

namespace WatchTogether.Desktop;

public partial class MainWindow
{
    private long? heard,seen,loopA,loopB;
    private long loopGate;
    private string? memoryFile;
    private sealed record PlaybackMemory(long Position,int Audio,int Subtitle,long AudioUs,long SubtitleUs,bool Watched=false,long Updated=0,long Duration=0);
    private bool watched;
    private string HistoryPath(string source)
    {
        var info=new FileInfo(source);
        var key=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{info.FullName}|{info.Length}|{info.LastWriteTimeUtc.Ticks}")));
        return Path.Combine(testStorage??Path.GetDirectoryName(PreferencesFile)!,"playback",key+".json");
    }

    private (long Position,bool Watched,long Updated) ProgressOf(string path)
    {
        var details=ProgressDetailsOf(path);
        return (details.Position,details.Watched,details.Updated);
    }

    private (long Position,long Duration,bool Watched,long Updated) ProgressDetailsOf(string path)
    {
        try
        {
            var file=HistoryPath(path);
            if(useHistory && prefs.Remember && File.Exists(file) && JsonSerializer.Deserialize<PlaybackMemory>(File.ReadAllText(file)) is {} item)
                return (item.Position,item.Duration,item.Watched,item.Updated);
        }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or JsonException) {}
        return default;
    }
    private PlaybackMemory? pending;
    private bool resumePosition;
    private bool skipNextResume;
    private long resumeAttempt;
    private long saveAt;
    private bool useHistory=true;
    private string? testStorage=null;

    private void ResetPrecision(string source,bool early)
    {
        heard=seen=loopA=loopB=null;
        playOnLoad=false;
        fps=0;
        rateDue=0;
        videoDetails="";
        Bar.Timeline.Chapters=Hud.Timeline.Chapters=[];
        pending=null;
        watched=false;
        resumeAttempt=0;
        memoryFile=null;
        saveAt=Now+15000;
        if(early || !useHistory || !prefs.Remember) return;
        try
        {
            memoryFile=HistoryPath(source);
            if(skipNextResume)
            {
                skipNextResume=false;
                pending=null;
                resumePosition=false;
                return;
            }
            if(File.Exists(memoryFile)) pending=JsonSerializer.Deserialize<PlaybackMemory>(File.ReadAllText(memoryFile));
            watched=pending?.Watched==true;
            resumePosition=pending!=null && peer==null;
        }
        catch(Exception e) when(e is IOException or UnauthorizedAccessException or JsonException) { pending=null; }
    }

    private void ClearResumeProgress(string path)
    {
        if(!useHistory) return;
        try
        {
            var file=HistoryPath(path);
            if(File.Exists(file)) File.Delete(file);
        }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) { }
        RefreshLibrary();
    }

    private void SavePlayback()
    {
        if(!loaded || memoryFile==null || pending!=null || Duration<=0 || player.State==VLCState.Error) return;
        var time=player.Time;
        watched|=player.State==VLCState.Ended || time>=Duration*.95;
        var data=new PlaybackMemory(time>3000 && Duration-time>5000?time:0,player.AudioTrack,player.Spu,player.AudioDelay,player.SpuDelay,watched,DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),Duration);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(memoryFile)!);
            var tmp=memoryFile+"."+Environment.ProcessId+".tmp";
            File.WriteAllText(tmp,JsonSerializer.Serialize(data));
            File.Move(tmp,memoryFile,true);
        }
        catch(Exception e) when(e is IOException or UnauthorizedAccessException) { memoryFile=null; Notice("Could not save playback history."); }
    }

    private void RememberTick()
    {
        if(pending is {} saved && Duration>0 &&
            (player.State==VLCState.Paused || player.IsPlaying && (!resumePosition || peer!=null)))
        {
            if(resumeAttempt==0)
            {
                if(player.AudioTrack!=saved.Audio && player.AudioTrackDescription?.Any(t=>t.Id==saved.Audio)==true)
                    player.SetAudioTrack(saved.Audio);
                if(player.Spu!=saved.Subtitle && player.SpuDescription?.Any(t=>t.Id==saved.Subtitle)==true)
                    player.SetSpu(saved.Subtitle);
                resumeAttempt=Now;
            }
            if(resumePosition && peer==null && saved.Position>0 && saved.Position<Duration && player.State==VLCState.Paused)
            {
                // A seek during initial stream selection may be discarded by VLC.
                // Confirm the paused clock before restoring stream preferences.
                if(Math.Abs(player.Time-saved.Position)>150)
                {
                    if(Now-resumeAttempt<1600)
                    {
                        SeekLocal(saved.Position);
                        return;
                    }
                    Notice("Saved position unavailable for this file.");
                }
                else Notice("Resumed at "+Clock(player.Time,true));
            }
            resumePosition=false;
            player.SetAudioDelay(saved.AudioUs);
            player.SetSpuDelay(saved.SubtitleUs);
            pending=null;
        }
        if(Now>=saveAt) { SavePlayback();saveAt=Now+15000; }
        if (loopA is long a && loopB is long b && player.IsPlaying && player.Time>=b && Now>=loopGate)
        {
            loopGate=Now+Math.Max(600,clock.Ping*2+300);
            Seek(a);
        }
    }

    private bool StudioShortcut(KeyEventArgs e)
    {
        bool Handle(Action action) {e.Handled=true;action();return true;}
        if(e.KeyModifiers==DesktopKeys.Primary && e.Key==Key.OemComma) return Handle(()=>_ = Settings());
        if(e.Key==Key.Escape && EpisodeDrawer.IsVisible) return Handle(HideDrawer);
        if(e.KeyModifiers==DesktopKeys.Primary && e.Key is Key.Add or Key.OemPlus or Key.Subtract or Key.OemMinus)
            return Handle(()=>AdjustScale(e.Key is Key.Add or Key.OemPlus ? 5:-5));
        if(e.KeyModifiers==DesktopKeys.Primary && e.Key==Key.K) return Handle(()=>_ = Palette());
        if(e.KeyModifiers==DesktopKeys.Primary && e.Key==Key.F && browser.IsVisible) return Handle(browser.FocusSearch);
        if(browser.IsVisible) return false;
        if(e.KeyModifiers==(DesktopKeys.Primary|KeyModifiers.Shift) && e.Key==Key.O) return Handle(()=>_ = PickFolder());
        if(e.Key==Key.Escape && Inspector.IsVisible) return Handle(ToggleInspector);
        if(e.KeyModifiers==KeyModifiers.None && e.Key==Key.T) return Handle(Pin);
        if(!loaded) return false;
        if(e.Key is Key.Left or Key.Right && (e.KeyModifiers == KeyModifiers.Shift || e.KeyModifiers == DesktopKeys.Primary))
            return Handle(()=>Seek(player.Time+(e.Key==Key.Left?-1:1)*(e.KeyModifiers==KeyModifiers.Shift?3000:60000)));
        if(e.KeyModifiers==KeyModifiers.Shift)
        {
            if(e.Key is Key.H or Key.J or Key.K) return Handle(()=>Align(e.Key));
            if(e.Key==Key.S) return Handle(Snapshot);
            if(IsSeries && e.Key==Key.E) return Handle(ToggleDrawer);
            if(IsSeries && e.Key is Key.N or Key.P) return Handle(()=>SelectEpisode(currentIndex+(e.Key==Key.N?1:-1)));
        }
        if(e.KeyModifiers!=KeyModifiers.None) return false;
        return e.Key switch
        {
            Key.I or Key.Tab=>Handle(ToggleStats),
            Key.A=>Handle(()=>CycleAspect(false)),
            Key.C=>Handle(()=>CycleAspect(true)),
            Key.L=>Handle(Loop),
            Key.E=>Handle(Step),
            _=>false
        };
    }

    private void Align(Key key)
    {
        if(key==Key.H) {heard=player.Time;Notice(DesktopKeys.Label("Sound marked · Shift+J marks the subtitle"));return;}
        if(key==Key.J) {seen=player.Time;Notice(DesktopKeys.Label("Subtitle marked · Shift+K applies the offset"));return;}
        if(heard==null || seen==null) { Notice(DesktopKeys.Label("Mark sound with Shift+H and subtitle with Shift+J first."));return; }
        var ms=Math.Clamp(player.SpuDelay/1000+heard.Value-seen.Value,-600000,600000);
        Notice(player.SetSpuDelay(ms*1000)?$"Subtitle delay {ms:+0;-0;0} ms":"Subtitle timing unavailable");
        heard=seen=null;
    }

    private void Step()
    {
        if(!loaded || holding || holdRequested) return;
        if(peer==null) {player.SetPause(true);player.NextFrame();}
        else
        {
            if(!ready) return;
            if(fps<=0) ReadMedia();
            if(fps<=0) {Notice("Frame rate unavailable for a shared step.");return;}
            Intent("step",Math.Max(0,player.Time)+(long)Math.Round(1000/fps));
        }
        Notice("Frame step");
    }

    private void ToggleStats()
    {
        if (loaded) StatsBox.IsVisible=!StatsBox.IsVisible;
    }

    private void Loop()
    {
        if(loopA==null) {loopA=Math.Max(0,player.Time);Notice("Loop A · "+Clock(loopA.Value,true));}
        else if(loopB==null && player.Time>loopA+250) {loopB=player.Time;Notice("A–B loop active · L clears");}
        else {loopA=loopB=null;Notice("Loop cleared");}
    }

    private void Pin()
    {
        Topmost=!Topmost;
        TopMenu.Header=Topmost?"Disable always on top":"Always on top";
        Notice(Topmost?"Always on top":"Window unpinned");
    }

    private void Snapshot()
    {
        if(!loaded || player.VoutCount==0) {Notice("Play a frame before taking a snapshot.");return;}
        try
        {
            var dir=Path.Combine(testStorage??Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),"Watch Together");
            Directory.CreateDirectory(dir);
            var file=Path.Combine(dir,$"Frame-{DateTime.Now:yyyyMMdd-HHmmss-fff}.png");
            Notice(player.TakeSnapshot(0,file,0,0)?"PNG snapshot · Pictures / Watch Together":"Snapshot unavailable");
        }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) {Notice("Cannot save to Pictures.");}
    }

    private async Task Palette()
    {
        var commands=new List<(string Name,string Key,Action Run)> {
            ("Open file","Ctrl+O",()=>_ = Pick(false)),("Open folder","Ctrl+Shift+O",()=>_ = PickFolder()),
            ("Room and transfer","",()=>ShowInspector(0)),("Sync and filters","",()=>ShowInspector(1)),
            ("Media info","",()=>ShowInspector(2)),("Toggle inspector","",ToggleInspector),
            ("Always on top","T",Pin),("Night Mode","",ToggleNight),
            ("Subtitle appearance","",()=>StyleButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)))};
        if(browser.IsVisible) commands.Add(("Search library","Ctrl+F",browser.FocusSearch));
        if(loaded) commands.AddRange([
            ("Play / pause","Space",Toggle),("Toggle fullscreen","F",Fullscreen),("Frame step","E",Step),
            ("A–B loop","L",Loop),("Save PNG snapshot","Shift+S",Snapshot),("Stats for nerds","I / Tab",ToggleStats),
            ("Cycle aspect ratio","A",()=>CycleAspect(false)),("Cycle crop","C",()=>CycleAspect(true)),
            ("Add subtitle file","Ctrl+L",()=>_ = Pick(true)),("Mark sound","Shift+H",()=>Align(Key.H)),
            ("Mark subtitle","Shift+J",()=>Align(Key.J)),("Align subtitle","Shift+K",()=>Align(Key.K)),
            ("Reset subtitle timing","",()=>Delay(true,0)),("Reset audio timing","",()=>Delay(false,0)),
            ("Mute / unmute","M",ToggleMute),("Reset speed","",()=>SelectRate(1))]);
        if(ready) commands.Add(("Sync now","",()=>Intent("sync")));
        var choice=await new CommandPalette(commands.Select(c=>(c.Name,c.Key)).ToArray()).ShowDialog<string?>(this);
        if(!closed && choice!=null) commands.First(c=>c.Name==choice).Run();
    }
}
