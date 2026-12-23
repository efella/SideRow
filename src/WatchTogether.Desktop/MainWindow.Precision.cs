using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using LibVLCSharp.Shared;
using System.Text.Json;
using static WatchTogether.Desktop.TimelineSync;

namespace WatchTogether.Desktop;

public partial class MainWindow
{
    private long? heard,seen,loopA,loopB;
    private long loopGate;
    private readonly SeekHistory seekHistory = new(10);
    private ChapterInfo[] parsedChapters = [];
    private ChapterInfo? introChapter;
    private string? memoryFile;
    private string HistoryRoot => testStorage ?? Path.GetDirectoryName(PreferencesFile)!;
    private string HistoryPath(string source) => PlaybackHistory.HistoryFilePath(HistoryRoot, source);

    private (long Position,bool Watched,long Updated) ProgressOf(string path)
    {
        var details=ProgressDetailsOf(path);
        return (details.Position,details.Watched,details.Updated);
    }

    private (long Position,long Duration,bool Watched,long Updated) ProgressDetailsOf(string path)
    {
        if(!useHistory) return default;
        var p=PlaybackHistory.ReadProgress(HistoryRoot,path);
        return (prefs.Remember?p.Position:0,p.Duration,p.Watched,p.Updated);
    }
    private PlaybackMemory? pending;
    private bool resumePosition;
    private bool skipNextResume;
    private long resumeAttempt;
    private long lastResumeSeek;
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
        Bar.Timeline.Chapters=Hud.Timeline.Chapters=MiniTimeline.Chapters=[];
        parsedChapters=[];
        introChapter=null;
        SkipIntroButton.IsVisible=false;
        ChaptersMenu.Items.Clear();
        ChaptersMenu.IsEnabled=false;
        if (trackMenus.TryGetValue(ChaptersMenu, out var macChapters))
            macChapters.Items.Clear();
        pending=null;
        watched=false;
        resumeAttempt=0;
        lastResumeSeek=0;
        memoryFile=null;
        saveAt=Now+15000;
        if(early || !useHistory) return;
        try
        {
            var priorProgress=PlaybackHistory.ReadProgress(HistoryRoot,source);
            watched=priorProgress.Watched;
            if(!prefs.Remember)
            {
                skipNextResume=false;
                resumePosition=false;
                return;
            }
            memoryFile=HistoryPath(source);
            var existing=PlaybackHistory.ReadMemory(HistoryRoot,source);
            if(skipNextResume)
            {
                skipNextResume=false;
                resumePosition=false;
                if(existing!=null) pending=existing with { Position=0 };
                return;
            }
            if(existing!=null)
            {
                pending=PlaybackHistory.IsNearEnd(existing.Position,existing.Duration)
                    ? existing with { Position=0 }
                    : existing;
                watched|=existing.Watched;
            }
            resumePosition=pending!=null && pending.Position>0 && peer==null;
        }
        catch(Exception e) when(e is IOException or UnauthorizedAccessException or JsonException) { pending=null; }
    }

    private void ClearResumeProgress(string path)
    {
        if(!useHistory) return;
        PlaybackHistory.ClearResumePosition(HistoryRoot,path);
        RefreshLibrary();
    }

    private void SetWatchedStatus(IEnumerable<string> paths,bool isWatched)
    {
        var targets=paths.Where(p=>!string.IsNullOrWhiteSpace(p))
            .Distinct(OperatingSystem.IsWindows()?StringComparer.OrdinalIgnoreCase:StringComparer.Ordinal)
            .ToArray();
        if(targets.Length==0) return;
        if(useHistory) PlaybackHistory.SetWatchedBatch(HistoryRoot,targets,isWatched);
        if(loaded && !string.IsNullOrEmpty(movie))
        {
            var comparer=OperatingSystem.IsWindows()?StringComparer.OrdinalIgnoreCase:StringComparer.Ordinal;
            var fullMovie=Path.GetFullPath(movie);
            if(targets.Any(p=>comparer.Equals(Path.GetFullPath(p),fullMovie)))
                watched=isWatched;
        }
        drawerHistoryAt=0;
        if(drawerOpen) RefreshDrawer();
        if(SeriesDetailView.IsVisible && activeSeriesCardId!=null)
            RefreshActiveSeriesDetailInPlace();
        if(useHistory) RefreshLibrary();
    }

    private void SavePlayback()
    {
        if(!loaded || string.IsNullOrEmpty(movie) || !useHistory || !prefs.Remember || memoryFile==null || pending!=null || Duration<=0 || player.State==VLCState.Error) return;
        var time=player.Time;
        var completedNow=PlaybackHistory.ShouldAutoMarkWatched(time,Duration,player.State==VLCState.Ended);
        var wasWatched=watched;
        watched|=completedNow;
        var savedPos=PlaybackHistory.ComputeSavedPosition(time,Duration,completedNow);
        var data=new PlaybackMemory(savedPos,player.AudioTrack,player.Spu,player.AudioDelay,player.SpuDelay,watched,DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),Duration);
        try
        {
            PlaybackHistory.SavePlayback(HistoryRoot,movie,data);
            if(!wasWatched && watched) drawerHistoryAt=0;
        }
        catch(Exception e) when(e is IOException or UnauthorizedAccessException) { memoryFile=null; Notice("Could not save playback history."); }
    }

    private bool watched;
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
                if(Math.Abs(player.Time-saved.Position)>1000)
                {
                    if(Now-resumeAttempt<3000)
                    {
                        if(lastResumeSeek==0 || Now-lastResumeSeek>=600)
                        {
                            SeekLocal(saved.Position);
                            lastResumeSeek=Now;
                        }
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
        if(pending==null && !watched && Duration>0 && PlaybackHistory.ShouldAutoMarkWatched(player.Time,Duration,player.State==VLCState.Ended))
        {
            SavePlayback();
            saveAt=Now+15000;
        }
        if(Now>=saveAt) { SavePlayback();saveAt=Now+15000; }
        if (loopA is long a && loopB is long b && player.IsPlaying && player.Time>=b && Now>=loopGate)
        {
            loopGate=Now+Math.Max(600,clock.Ping*2+300);
            Seek(a, recordHistory: false);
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
        if(e.KeyModifiers==DesktopKeys.Primary && e.Key==Key.F && !loaded && !browser.IsVisible && LibraryView.IsVisible) return Handle(FocusLibrarySearch);
        if(browser.IsVisible) return false;
        if(e.Key==Key.Escape && miniPlayer) return Handle(ExitMiniPlayer);
        if(e.KeyModifiers==(DesktopKeys.Primary|KeyModifiers.Shift) && e.Key==Key.O) return Handle(()=>_ = PickFolder());
        if(e.Key==Key.Escape && Inspector.IsVisible) return Handle(ToggleInspector);
        if(e.Key==Key.Escape && !loaded && !browser.IsVisible && SeriesDetailView.IsVisible) return Handle(()=>CloseSeriesDetail());
        if(e.KeyModifiers==KeyModifiers.None && e.Key==Key.T) return Handle(Pin);
        if(!loaded) return false;
        if(e.KeyModifiers==DesktopKeys.Primary && e.Key==Key.Z) return Handle(UndoSeek);
        if(e.Key is Key.Left or Key.Right && (e.KeyModifiers == KeyModifiers.Shift || e.KeyModifiers == DesktopKeys.Primary))
            return Handle(()=>Seek(player.Time+(e.Key==Key.Left?-1:1)*(e.KeyModifiers==KeyModifiers.Shift?3000:60000)));
        if(e.KeyModifiers==KeyModifiers.Shift)
        {
            if(e.Key is Key.H or Key.J or Key.K) return Handle(()=>Align(e.Key));
            if(e.Key==Key.S) return Handle(Snapshot);
            if(e.Key==Key.T) return Handle(ToggleMiniPlayer);
            if(IsSeries && e.Key==Key.E) return Handle(ToggleDrawer);
            if(IsSeries && e.Key is Key.N or Key.P) return Handle(()=>NavigateEpisode(e.Key==Key.N?1:-1));
        }
        if(e.KeyModifiers!=KeyModifiers.None) return false;
        return e.Key switch
        {
            Key.I or Key.Tab=>Handle(ToggleStats),
            Key.A=>Handle(()=>CycleAspect(false)),
            Key.C=>Handle(()=>CycleAspect(true)),
            Key.L=>Handle(Loop),
            Key.E=>Handle(Step),
            Key.OemOpenBrackets=>Handle(()=>JumpChapter(-1)),
            Key.OemCloseBrackets=>Handle(()=>JumpChapter(1)),
            _=>false
        };
    }

    private void UndoSeek()
    {
        if (!loaded || Duration <= 0) return;
        if (peer != null && (!ready || !BothReady || !CanControl))
        {
            Notice("Only the host can control playback.");
            return;
        }
        if (!seekHistory.TryPop(out var pos))
        {
            Notice("Nothing to undo");
            return;
        }
        Seek(pos, recordHistory: false);
        Notice($"Returned to {Clock(pos, Duration >= 3600000)}");
    }

    private void JumpChapter(int delta)
    {
        if (!loaded || parsedChapters.Length == 0) return;
        var current = Math.Max(0, player.Time);
        var target = delta < 0
            ? ChapterNavigation.FindPrevious(parsedChapters, current)
            : ChapterNavigation.FindNext(parsedChapters, current);
        if (target is { } chapter)
        {
            Seek(chapter.StartMs);
            Notice(chapter.Name);
        }
        else
        {
            Notice(delta < 0 ? "Already at first chapter" : "No next chapter");
        }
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
        if(peer==null) {player.SetPause(true);player.NextFrame();NotifyDiscordPresence();}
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
            ("Open file","Ctrl+O",()=>_ = Pick(false)),
            ("Open folder","Ctrl+Shift+O",()=>_ = PickFolder()),
            ("Preferences","Ctrl+,",()=>_ = Settings()),
            ("Track & Mux Editor","Ctrl+M",()=>_ = OpenTools(false)),
            ("Room and transfer","",()=>ShowInspector(0)),
            ("Sync and filters","",()=>ShowInspector(1)),
            ("Media info","",()=>ShowInspector(2)),
            ("Toggle inspector","",ToggleInspector),
            ("Always on top","T",Pin),
            ("Night Mode","",ToggleNight),
            ("Subtitle appearance","",()=>StyleButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)))};
        if(browser.IsVisible) commands.Add(("Search library","Ctrl+F",browser.FocusSearch));
        else if(!loaded && LibraryView.IsVisible) commands.Add(("Search library","Ctrl+F",FocusLibrarySearch));
        if(loaded) commands.AddRange([
            ("Play / pause","Space",Toggle),
            ("Toggle fullscreen","F",Fullscreen),
            ("Minimal interface","Ctrl+H",Minimal),
            ("Toggle mini-player","Shift+T",ToggleMiniPlayer),
            ("Undo last seek","Ctrl+Z",UndoSeek),
            ("Previous chapter","[",()=>JumpChapter(-1)),
            ("Next chapter","]",()=>JumpChapter(1)),
            ("Frame step","E",Step),
            ("A–B loop","L",Loop),
            ("Save PNG snapshot","Shift+S",Snapshot),
            ("Stats for nerds","I / Tab",ToggleStats),
            ("Cycle aspect ratio","A",()=>CycleAspect(false)),
            ("Cycle crop","C",()=>CycleAspect(true)),
            ("Auto-crop black bars","",()=>_ = RunAutoCropAsync(manual:true)),
            ("Add subtitle file","Ctrl+L",()=>_ = Pick(true)),
            ("Mark sound","Shift+H",()=>Align(Key.H)),
            ("Mark subtitle","Shift+J",()=>Align(Key.J)),
            ("Align subtitle","Shift+K",()=>Align(Key.K)),
            ("Reset subtitle timing","",()=>Delay(true,0)),
            ("Reset audio timing","",()=>Delay(false,0)),
            ("Mute / unmute","M",ToggleMute),
            ("Reset speed","",()=>SelectRate(1))]);
        if(IsSeries) commands.AddRange([
            ("Next episode","Shift+N",()=>NavigateEpisode(1)),
            ("Previous episode","Shift+P",()=>NavigateEpisode(-1)),
            ("Episode drawer","Shift+E",ToggleDrawer)]);
        if(loaded && peer == null) commands.Add(("Return to library","",ReturnToLibrary));
        commands.Add(("Toggle room chat overlay","",ToggleRoomChatOverlay));
        if(host && epoch != "" && guests.Count > 0)
            commands.Add((readyCheck.Active ? "Cancel ready check" : "Ready check","",()=> { if(readyCheck.Active) CancelReadyCheck(true); else StartReadyCheck(); }));
        if(CanShareSubtitle)
        {
            commands.Add(("Share subtitle to room","",()=>_ = ShareSubtitleAsync(pickFile: false)));
            commands.Add(("Share subtitle file…","",()=>_ = ShareSubtitleAsync(pickFile: true)));
        }
        if(ready) commands.Add(("Sync now","",()=>Intent("sync")));
        var choice=await new CommandPalette(commands.Select(c=>(c.Name,c.Key)).ToArray()).ShowDialog<string?>(this);
        if(!closed && choice!=null) commands.First(c=>c.Name==choice).Run();
    }
}
