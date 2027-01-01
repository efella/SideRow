using SideRow.Desktop.Localization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using LibVLCSharp.Shared;
using static SideRow.Desktop.TimelineSync;

namespace SideRow.Desktop;

public partial class MainWindow
{
    private VolumeWedge Volume => Bar.Volume;
    private SeekTrack? activeDrag;
    private long dragSeekOrigin = -1;
    private string? libraryRoot;
    private long? driftMs;
    private bool remaining,playOnLoad;
    private long rateDue;
    private int rateIndex;
    private double fps;
    private string videoDetails="";

    private void SetupStudio()
    {
        DragArea.PointerPressed+=(_,e)=>{
            if (WindowState == WindowState.FullScreen || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
            if(e.ClickCount==2) Maximize(); else BeginMoveDrag(e);
        };
        void Maximize()
        {
            if (WindowState == WindowState.FullScreen) Fullscreen();
            else WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
        }
        MinWindow.Click+=(_,_)=>WindowState=WindowState.Minimized;
        MaxWindow.Click+=(_,_)=>Maximize();
        CloseWindow.Click+=(_,_)=>Close();
        InspectorToggle.Click+=(_,_)=>ToggleInspector();
        LibraryButton.Click+=async (_,_)=>await PickFolder();
        browser.RefreshRequested+=async ()=>await OpenFolder(libraryRoot);
        CommandMenu.Click+=async (_,_)=>await Palette();
        FrameMenu.Click+=(_,_)=>Step();
        SnapshotMenu.Click+=(_,_)=>Snapshot();
        LoopMenu.Click+=(_,_)=>Loop();
        TopMenu.Click+=(_,_)=>Pin();
        StatsMenu.Click+=(_,_)=>ToggleStats();
        StyleButton.Click+=(_,_)=>StyleMenu.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        AudioMinus.Click+=(_,_)=>Delay(false,-50);
        AudioPlus.Click+=(_,_)=>Delay(false,50);
        AudioReset.Click+=(_,_)=>Delay(false,0);
        SubtitleMinus.Click+=(_,_)=>Delay(true,-50);
        SubtitlePlus.Click+=(_,_)=>Delay(true,50);
        SubtitleReset.Click+=(_,_)=>Delay(true,0);
        SkipIntroButton.Click+=(_,_)=>{ if(introChapter is {} intro) { Seek(intro.EndMs); RestoreFocus(); } };
        SetupBar(Bar);
        SetupBar(Hud);
        updating = true;
        Volume.Value = muted ? 0 : Math.Clamp(prefs.Volume, 0, 200);
        SyncVolume(persist: false);
        updating = false;
    }

    private void ToggleInspector()
    {
        Inspector.IsVisible=!Inspector.IsVisible;
        UpdateRoomPill();
        if(!Inspector.IsVisible) RestoreFocus();
        if (WindowState==WindowState.FullScreen)
        {
            UpdateControlsVisibility();
            FloatingBar.IsVisible=!Inspector.IsVisible;
            controlsUntil=Now+3000;
        }
    }

    private void ShowInspector(int page)
    {
        if(!Inspector.IsVisible) ToggleInspector();
        Pages.SelectedIndex=page;
        if(page==0 && InRoom) ShowTransfer(transfer);
    }

    private void SetupBar(TransportBar bar)
    {
        bar.PlayButton.Click+=(_,_)=>Toggle();
        bar.BackButton.Click+=(_,_)=>Seek(player.Time-10000);
        bar.ForwardButton.Click+=(_,_)=>Seek(player.Time+10000);
        bar.NextEpisodeButton.Click+=(_,_)=>RequestAdvance();
        bar.EpisodesButton.Click+=(_,_)=>ToggleDrawer();
        bar.StepButton.Click+=(_,_)=>Step();
        bar.ClockButton.Click+=(_,_)=>remaining=!remaining;
        bar.InspectorButton.Click+=(_,_)=>ToggleInspector();
        bar.FullButton.Click+=(_,_)=>Fullscreen();
        bar.MuteButton.Click+=(_,_)=>ToggleMute();
        bar.AudioButton.Click+=(_,_)=>TrackPopup(bar.AudioButton,false);
        bar.SubtitlesButton.Click+=(_,_)=>TrackPopup(bar.SubtitlesButton,true);
        bar.VolumePercent.Scrub+=delta=>Volume.Value=Math.Clamp(Volume.Value+delta,0,200);
        bar.VolumePercent.ResetRequested+=()=>Volume.Value=100;
        bar.Volume.ValueChanged+=(_,_)=>{
            if (updating) return;
            if (bar==Hud) Volume.Value=Hud.Volume.Value;
            else SyncVolume(persist: true);
        };
        bar.RateText.Scrub+=delta=>{
            if (rateDue==0) rateIndex=Array.IndexOf(rates,(float)baseRate);
            rateIndex=Math.Clamp(rateIndex+delta,0,rates.Length-1);
            rateDue=Now+130;
            Bar.RateText.Text=Hud.RateText.Text=$"{rates[rateIndex]:0.00}×";
        };
        bar.RateText.ResetRequested+=()=>{rateDue=0;SelectRate(1);};
        var slider=bar.Timeline;
        slider.AddHandler(PointerPressedEvent,(_,e)=>{
            if(e.GetCurrentPoint(slider).Properties.IsLeftButtonPressed)
            {
                activeDrag=slider;
                dragSeekOrigin=Math.Max(0,player.Time);
            }
        },RoutingStrategies.Tunnel);
        void Finish()
        {
            if(activeDrag!=slider) return;
            activeDrag=null;
            var origin=dragSeekOrigin;
            dragSeekOrigin=-1;
            if(!closed && loaded)
            {
                var target=(long)(slider.Value*Duration/1000);
                if(origin>=0 && Math.Abs(target-origin)>=500 && (peer==null || (ready && BothReady && CanControl)))
                    seekHistory.Push(origin);
                Seek(target, recordHistory: false);
            }
        }
        slider.PointerCaptureLost+=(_,_)=>Finish();
        slider.AddHandler(PointerReleasedEvent,(_,_)=>Finish(),RoutingStrategies.Bubble,true);
    }

    private bool muted;

    private void SyncVolume(bool persist = false)
    {
        var v = Math.Clamp((int)Math.Round(Volume.Value), 0, 200);
        if (v >= 1)
        {
            muted = false;
            lastVolume = v;
        }
        else
        {
            muted = true;
        }
        var targetVol = v >= 1 ? v : Math.Clamp((int)Math.Round(lastVolume), 1, 200);
        audioSync.SetDesired(targetVol, muted);
        ApplyDesiredAudio(player);
        if (loaded && !updating) ShowAction("volume", position: v);
        Hud.Volume.Value = v;
        MiniVolume.Value = v;
        Bar.VolumePercent.Text = Hud.VolumePercent.Text = $"{v}%";
        Bar.VolumePercent.Foreground = Hud.VolumePercent.Foreground = v > 100 ? Brush.Parse("#E59A38") : Brushes.LightGray;
        Bar.VolumeGlyph.Data = Hud.VolumeGlyph.Data = MiniVolumeGlyph.Data = PlayerIcon(v == 0 ? "MutedIcon" : "VolumeIcon");
        MuteMenu.Header = v == 0 ? T("menu.unmute") : T("menu.mute");
        if (persist && settingsEnabled)
            ScheduleSaveSettings(prefs with { Volume = targetVol, Muted = muted });
    }

    private void TrackPopup(Button button,bool subtitles)
    {
        var list=new List<MenuItem>();
        var tracks=subtitles?player.SpuDescription:player.AudioTrackDescription;
        foreach(var track in tracks??[])
        {
            var id=track.Id;
            var item=new MenuItem {Header=TrackLabel(id,track.Name),ToggleType=MenuItemToggleType.Radio,
                IsChecked=id==(subtitles?player.Spu:player.AudioTrack)};
            item.Click+=(_,_)=>{if(subtitles) SelectSubtitleTrack(id); else SelectAudioTrack(id);};
            list.Add(item);
        }
        if(subtitles)
        {
            var readout=new ScrubReadout {Text=T("player.subtitleSizeValue",("percent",style.Percent)),MinWidth=165};
            readout.Scrub+=n=>{AdjustScale(n*5);readout.Text=T("player.subtitleSizeValue",("percent",style.Percent));};
            readout.ResetRequested+=()=>{AdjustScale(0);readout.Text=T("player.subtitleSizeValue",("percent",100));};
            list.Add(new MenuItem {Header=readout,StaysOpenOnClick=true});
            var add=new MenuItem {Header=T("menu.addSubtitleFile")};
            add.Click+=async (_,_)=>await Pick(true);
            list.Add(add);
            var secondary=new MenuItem {Header=Localization.Loc.Instance["dualSub.loadAction"]};
            secondary.Click+=async (_,_)=>await PickSecondarySubtitleAsync();
            list.Add(secondary);
            var search=new MenuItem {Header=Localization.Loc.Instance["menu.searchSubtitles"]};
            search.Click+=async (_,_)=>await OpenSubtitleSearchAsync();
            list.Add(search);
            var translate=new MenuItem {Header=Localization.Loc.Instance["menu.translateSubtitle"]};
            translate.Click+=async (_,_)=>await OpenSubtitleTranslateAsync(null);
            list.Add(translate);
        }
        var timing=new MenuItem {Header=T("player.timingAndFilters")};
        timing.Click+=(_,_)=>ShowInspector(1);
        list.Add(timing);
        var popup=new MenuFlyout {ItemsSource=list,Placement=PlacementMode.Top};
        popup.Closed+=(_,_)=>{trackPopup=false;RestoreFocus();};
        trackPopup=true;
        WakePointer();
        popup.ShowAt(button);
    }

    private string TimeLabel(long time,long length)
    {
        bool hours=length>=3600000;
        return Clock(time,hours)+" / "+(remaining?"−"+Clock(length-time,hours):Clock(length,hours));
    }

    private void UpdateBar(TransportBar bar)
    {
        bool enabled=loaded && (peer==null || ready);
        bar.PlayButton.IsEnabled=bar.StepButton.IsEnabled=bar.BackButton.IsEnabled=
            bar.ForwardButton.IsEnabled=bar.Timeline.IsEnabled=bar.RateText.IsEnabled=enabled;
        bar.AudioButton.IsEnabled=bar.SubtitlesButton.IsEnabled=bar.FullButton.IsEnabled=loaded;
        bar.PlayGlyph.Data=PlayerIcon((peer==null?player.IsPlaying:running)?"PauseIcon":"PlayIcon");
        bar.Timeline.DurationMs=Duration;
        bar.Timeline.DownloadFraction=DownloadProgress;
        bar.Timeline.SafeRanges=EveryoneHas();
        if(rateDue==0) bar.RateText.Text=$"{baseRate:0.00}×";
        var time=activeDrag==bar.Timeline?(long)(bar.Timeline.Value*Duration/1000):Math.Max(0,player.Time);
        if (activeDrag!=bar.Timeline) bar.Timeline.Value=Duration>0?time*1000d/Duration:0;
        bar.ClockText.Text=TimeLabel(time,Duration);
    }

    private double DownloadProgress=>transfer.Total>0 && transfer.State is "moving" or "paused" or "checking"
        ? (double)transfer.Done/transfer.Total : 0;

    private void RefreshStudio()
    {
        UpdateRoomPill();
        RefreshTimingCard();
        if(rateDue>0 && Now>=rateDue) { rateDue=0; if(loaded) SelectRate(rates[rateIndex]); }
        UpdateBar(Bar);
        if(FloatingBar.IsVisible) UpdateBar(Hud);
        if(miniPlayer) UpdateMiniBarControls();
        WindowCaption.Text=loaded ? Display(MediaName) : "";
        bool connected=InRoom;
        PillText.Text=PillLabel();
        LinkDot.Fill=LinkBrush();
        ToolTip.SetTip(RoomButton,RouteTip is {Length:>0} tip?tip:null);
        string drift=driftMs is long d?$"{d:+0;-0;0} ms":"—";
        string ping=connected?$"{clock.Ping} ms":"—";
        UpdateMatchUi(ping,drift);
        UpdateSeriesUi();
        RefreshTransferSection();
        RefreshReactionStripVisibility();
        if(!loaded) {MediaInfo.Show(null); StatsBox.IsVisible=false; HideTelemetryHud(); SkipIntroButton.IsVisible=false; return;}
        RememberTick();
        if(introChapter is {} intro && player.Time >= intro.StartMs && player.Time < intro.EndMs - 1000 &&
           !NextCard.IsVisible && !EpisodeDrawer.IsVisible && !miniPlayer && (peer == null || (ready && CanControl)))
        {
            var bottomMargin = FloatingBar.IsVisible ? FloatingBar.Bounds.Height + 34 : 24;
            SkipIntroButton.Margin = new Thickness(0, 0, 18, bottomMargin);
            SkipIntroButton.IsVisible = true;
        }
        else if (SkipIntroButton.IsVisible)
        {
            SkipIntroButton.IsVisible = false;
        }
        if (parsedChapters.Length > 0 && !MainMenu.IsOpen && ticks % 5 == 0)
        {
            var curTime = Math.Max(0, player.Time);
            var activeIdx = -1;
            for (var ci = 0; ci < parsedChapters.Length; ci++)
            {
                if (parsedChapters[ci].StartMs <= curTime) activeIdx = ci;
                else break;
            }
            var chItems = ChaptersMenu.Items.OfType<MenuItem>().ToArray();
            for (var ci = 0; ci < chItems.Length; ci++)
                chItems[ci].IsChecked = ci == activeIdx;
        }
        if(playOnLoad && pending==null && player.State==VLCState.Paused)
        {
            playOnLoad=false;
            if(peer==null) Toggle();
        }
        if(ticks%5==0 && Duration>0) ReadMedia();
        AudioOffset.Text=Loc.Instance.Mark($"{T("player.audioLabel")} · {player.AudioDelay/1000:+0;-0;0} ms");
        SubtitleOffset.Text=Loc.Instance.Mark($"{T("player.subtitleLabel")} · {player.SpuDelay/1000:+0;-0;0} ms");
        var progress=DownloadProgress;
        var buffer=preview!=null && !previewComplete && Duration>0
            ? $"{Math.Clamp(bufferSeconds*1000*baseRate/Math.Max(1,Duration-player.Time),0,1):P1} · {bufferSeconds:0}s ahead"
            : "100% local";
        if(StatsBox.IsVisible) StatsText.Text=$"{videoDetails}\nRate     {player.Rate:0.00}×\nPeer RTT {ping}\nDrift    {drift}\nBuffer   {buffer}"+
            (progress>0?$"\nTransfer {progress:P1}":"")+$"\n{AudioOffset.Text}\n{SubtitleOffset.Text}";
    }

    private void ReadMedia()
    {
        using var media=player.Media;
        if(media==null) return;
        var english=Localization.Loc.Instance.CurrentLanguage=="en";
        var video=new List<MediaRow>();
        var audio=new List<MediaTrackRow>();
        var subtitles=new List<MediaTrackRow>();
        foreach(var t in media.Tracks??[])
        {
            string codec=MovieChooser.CodecName(t.Codec);
            if(t.TrackType==TrackType.Video)
            {
                var v=t.Data.Video;
                videoWidth=(int)v.Width;
                videoHeight=(int)v.Height;
                videoCodec=codec;
                fps=v.FrameRateDen>0?(double)v.FrameRateNum/v.FrameRateDen:0;
                videoDetails=$"{v.Width}×{v.Height} · {fps:0.###} fps";
                if(video.Count==0)
                {
                    video.Add(new(T("mediaInfo.resolution"),MediaDetails.Join(MediaDetails.Resolution(videoWidth,videoHeight),$"{v.Width}×{v.Height}")));
                    video.Add(new(T("mediaInfo.format"),MediaDetails.Codec(codec,media.CodecDescription(t.TrackType,t.Codec))));
                    video.Add(new(T("mediaInfo.frameRate"),MediaDetails.FrameRate(fps)));
                    video.Add(new(T("mediaInfo.bitrate"),MediaDetails.Bitrate(t.Bitrate)));
                }
            }
            else if(t.TrackType==TrackType.Audio && string.IsNullOrEmpty(audioCodec))
            {
                audioCodec=codec;
            }
            if(t.TrackType is TrackType.Audio or TrackType.Text)
            {
                var text=t.TrackType==TrackType.Text;
                var list=text ? subtitles : audio;
                var language=MediaDetails.Language(t.Language,english);
                var name=MediaDetails.Join(language==""?T("mediaInfo.unknownLanguage"):language,t.Description?.Trim()??"");
                var format=MediaDetails.Codec(codec,media.CodecDescription(t.TrackType,t.Codec));
                list.Add(new(name,text
                    ? MediaDetails.Join(format,MediaDetails.Bitmap(codec)?T("mediaInfo.pictureSubtitles"):"")
                    : MediaDetails.Join(format,MediaDetails.Channels(t.Data.Audio.Channels,key=>T(key)),MediaDetails.SampleRate(t.Data.Audio.Rate),MediaDetails.Bitrate(t.Bitrate))));
            }
        }
        if(player.ChapterCount>0 && Bar.Timeline.Chapters.Length==0)
        {
            var chapters=player.FullChapterDescriptions(-1);
            if(chapters!=null)
            {
                var mapped=chapters.Select((c,i)=>(c.TimeOffset,string.IsNullOrWhiteSpace(c.Name)?T("player.chapterNumber",("number",i+1)):c.Name.Trim())).ToArray();
                Bar.Timeline.Chapters=Hud.Timeline.Chapters=MiniTimeline.Chapters=mapped;
                parsedChapters=ChapterNavigation.Build(mapped,Duration);
                introChapter=ChapterNavigation.FindIntroChapter(parsedChapters,Duration);
                PopulateChaptersMenu();
            }
        }
        if(prefs.AutoCropBlackBars && !manualCropActive && !autoCropRanForMovie &&
           Duration>0 && videoWidth>0 && videoHeight>0 && !string.IsNullOrEmpty(movie) && File.Exists(movie))
        {
            _ = RunAutoCropAsync(manual: false);
        }
        var local=movie!="" && File.Exists(movie);
        long size=0;
        if(local) try { size=new FileInfo(movie).Length; } catch(IOException) {}
        MediaInfo.Show(new(MediaName,local?movie:"",
        [
            new(T("library.colDuration"),Clock(Duration,true)),
            new(T("library.colFileSize"),size>0?Bytes(size):""),
            new(T("mediaInfo.container"),local?Path.GetExtension(movie).TrimStart('.').ToUpperInvariant():""),
            new(T("menu.chapters"),Bar.Timeline.Chapters.Length>0?Bar.Timeline.Chapters.Length.ToString():"")
        ],[..video],[..audio],[..subtitles],IsUrlPlayback?"":Quick!=""?Quick:local?MediaIdentity.Cached(movie):""));
        var dur = Duration;
        if (discordLastKnownDuration == 0 && dur > 0)
        {
            discordLastKnownDuration = dur;
            NotifyDiscordPresence();
        }
    }

    private void PopulateChaptersMenu()
    {
        ChaptersMenu.Items.Clear();
        ChaptersMenu.IsEnabled = parsedChapters.Length > 0;
        for (var i = 0; i < parsedChapters.Length; i++)
        {
            var ch = parsedChapters[i];
            var item = new MenuItem
            {
                Header = $"{Clock(ch.StartMs, Duration >= 3600000)}  {ch.Name}",
                ToggleType = MenuItemToggleType.Radio,
                GroupName = "ChaptersMenu"
            };
            item.Click += (_, _) => Seek(ch.StartMs);
            ChaptersMenu.Items.Add(item);
        }
        if (trackMenus.TryGetValue(ChaptersMenu, out var native))
        {
            native.Items.Clear();
            CopyMenu(ChaptersMenu, native);
        }
    }
}
