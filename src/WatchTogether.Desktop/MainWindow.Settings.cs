using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using System.Text.Json;
using LibVLCSharp.Shared;
using static WatchTogether.Desktop.TimelineSync;

namespace WatchTogether.Desktop;

public partial class MainWindow
{
    private AppPreferences prefs=new();
    private bool applyingOptions,settingsOpen,settingsEnabled,unsupportedVersion;
    private string SettingsFile=>Path.Combine(testStorage??Path.GetDirectoryName(PreferencesFile)!,"preferences.json");
    private long reloadAt;
    private readonly MediaOperationCoordinator operations=new();
    private void InitSettings()
    {
        settingsEnabled=useHistory;
        if(settingsEnabled) try
        {
            if(File.Exists(SettingsFile))
            {
                using var document=JsonDocument.Parse(File.ReadAllText(SettingsFile));
                var value=document.Deserialize<AppPreferences>();
                if(value!=null && !document.RootElement.TryGetProperty(nameof(AppPreferences.AutoAllowRelayTransfers),out _) &&
                    document.RootElement.TryGetProperty("AskRelay",out var legacy) && legacy.ValueKind==JsonValueKind.False)
                    value=value with { AutoAllowRelayTransfers=true };
                if(value is { Version:1, Style:not null, Audio:not null, Subtitles:not null, Folder:not null, Relay:not null })
                    prefs=value with { Style=value.Style with {Percent=Math.Clamp(value.Style.Percent,50,200)},
                        Capacity=Math.Clamp(value.Capacity,2,16),UploadStreams=Math.Clamp(value.UploadStreams,1,15),
                        DisplayName=string.IsNullOrWhiteSpace(value.DisplayName)?prefs.DisplayName:value.DisplayName,
                        Limit=Math.Clamp(value.Limit,0,1024),Threshold=Math.Clamp(value.Threshold,1,100),
                        LibraryFolders=value.LibraryFolders??[],
                        DownloadRoots=value.DownloadRoots??[],
                        HostUdpPort=NetworkConfig.IsValidHostPort(value.HostUdpPort)?value.HostUdpPort:0};
                else unsupportedVersion=true;
            }
            else
            {
                if(File.Exists(PreferencesFile) && JsonSerializer.Deserialize<SubtitleStyle>(File.ReadAllText(PreferencesFile)) is {} old)
                    prefs=prefs with {Style=old with {Percent=Math.Clamp((int)Math.Round(320d/Math.Max(1,old.RelativeSize))*5,50,200),RelativeSize=16}};
                if(File.Exists(LanguagePath) && JsonSerializer.Deserialize<Languages>(File.ReadAllText(LanguagePath)) is {Audio:not null,Subtitles:not null} prior)
                    prefs=prefs with {Audio=prior.Audio,Subtitles=prior.Subtitles,Encoding=prior.Encoding};
                SaveSettings(prefs);
            }
        }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or JsonException)
        { Notice("Preferences could not be read. Using session defaults."); unsupportedVersion=true; }
        style=prefs.Style;
        nightMode=prefs.Night;
        Filters.NightMode.IsChecked=nightMode;
        ApplyOptions();
        IncludeSubs.IsCheckedChanged+=(_,_)=>SaveOptions();
        EarlyStart.IsCheckedChanged+=(_,_)=>SaveOptions();
        PreferredSubs.IsCheckedChanged+=(_,_)=>SaveOptions();
        UploadLimit.ValueChanged+=(_,_)=>SaveOptions();
        EarlyPercent.ValueChanged+=(_,_)=>SaveOptions();
        Gear.Click+=async (_,_)=>await Settings();
        PreferencesMenu.Click+=async (_,_)=>await Settings();
        StyleMenu.Click+=async (_,_)=>await Settings();
        void Wheel(object? sender,PointerWheelEventArgs e)
        {
            if(!loaded || !e.KeyModifiers.HasFlag(DesktopKeys.Primary) || e.Delta.Y==0 || e.Handled) return;
            AdjustScale(Math.Sign(e.Delta.Y)*5);
            e.Handled=true;
        }
        AddHandler(PointerWheelChangedEvent,Wheel,RoutingStrategies.Tunnel);
        Overlay.AddHandler(PointerWheelChangedEvent,Wheel,RoutingStrategies.Tunnel);
    }

    private void ApplyOptions()
    {
        applyingOptions=true;
        IncludeSubs.IsChecked=prefs.IncludeSubs;
        PreferredSubs.IsChecked=prefs.PreferredOnly;
        EarlyStart.IsChecked=prefs.Early;
        EarlyPercent.Value=prefs.Threshold;
        UploadLimit.Value=prefs.Limit;
        applyingOptions=false;
        OptionsLabel();
    }

    private void SaveOptions()
    {
        if(applyingOptions || UploadLimit.Value==null || EarlyPercent.Value==null) return;
        SaveSettings(prefs with {IncludeSubs=IncludeSubs.IsChecked==true,PreferredOnly=PreferredSubs.IsChecked==true,
            Early=EarlyStart.IsChecked==true,Threshold=(int)EarlyPercent.Value.Value,Limit=UploadLimit.Value.Value});
        OptionsLabel();
    }

    private void OptionsLabel()
    {
        browser.DefaultPreferredOnly=prefs.PreferredOnly;
        PreferredSubs.IsEnabled=prefs.IncludeSubs;
        var cap=prefs.Limit==0?"Unlimited":$"{prefs.Limit:0.##} MiB/s";
        OptionsSummary.Text=$"Subs {(prefs.IncludeSubs?"on":"off")} · {cap} · Early {(prefs.Early?prefs.Threshold+"%":"off")}";
    }

    private void SaveSettings(AppPreferences value)
    {
        if(prefs.AutoAllowRelayTransfers!=value.AutoAllowRelayTransfers)
            peer?.Send(new {op="transfer",action="policy",value.AutoAllowRelayTransfers});
        prefs=value;
        if(!settingsEnabled || unsupportedVersion) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(SettingsFile)!);
            var temp=SettingsFile+"."+Environment.ProcessId+".tmp";
            File.WriteAllText(temp,JsonSerializer.Serialize(prefs,new JsonSerializerOptions{WriteIndented=true}));
            File.Move(temp,SettingsFile,true);
        }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) {Notice("Unable to save preferences.");}
    }

    private async Task Settings(bool tools=false)
    {
        if(settingsOpen) return;
        settingsOpen=true;
        try
        {
            var dialog=new PlayerPreferences(prefs,storage.Summary,Cleanup,IsSeries);
            dialog.ConfigureTools(toolDiscovery,tools);
            if(await dialog.ShowDialog<AppPreferences?>(this) is not {} updated || closed) return;
            var changed=style!=updated.Style || nightMode!=updated.Night || prefs.Encoding!=updated.Encoding;
            if(nightMode!=updated.Night) filtersDirty=!filtersDirty;
            nightMode=updated.Night;
            Filters.NightMode.IsChecked=nightMode;
            style=updated.Style;
            toolDiscovery=DependencyManager.Discover(updated.ToolFolder);
            var folderChanged = !string.Equals(prefs.Folder, updated.Folder, StringComparison.Ordinal);
            SaveSettings(updated with { LastUpdateCheckUtc = prefs.LastUpdateCheckUtc,
                DismissedUpdateVersion = prefs.DismissedUpdateVersion });
            RefreshUpdateBanner();
            ApplyOptions();
            SetupLanguages();
            if (folderChanged && useHistory) RefreshLibrary();
            chooseSubs=chooseAudio=true;
            if(!prefs.Remember) {pending=null;memoryFile=null;}
            else if(loaded && movie!="" && memoryFile==null && File.Exists(movie)) memoryFile=HistoryPath(movie);
            if(loaded && changed) reloadAt=Now+200;
            Notice(unsupportedVersion?"Session only · Unsupported preferences file":"Preferences saved");
        }
        finally {settingsOpen=false;}
    }

    private void AdjustScale(int delta)
    {
        var percent=Math.Clamp(delta==0?100:style.Percent+delta,50,200);
        style=style with {Percent=percent,RelativeSize=16};
        SaveSettings(prefs with {Style=style});
        if(loaded) reloadAt=Now+350;
        Notice($"Subtitle size · {percent}%");
        if(loaded) noticeMotion.Show(2400);
    }

    private async Task ReloadStyle()
    {
        reloadAt=0;
        if(!loaded || closed || player.State==VLCState.Ended) return;
        var position=Math.Max(0,player.Time);
        var wasRunning=peer==null?player.IsPlaying:running;
        var before=Now;
        var audio=player.AudioTrack;
        var sub=player.Spu;
        var audioDelay=player.AudioDelay;
        var subDelay=player.SpuDelay;
        var oldMovie=movie;
        var oldMemory=memoryFile;
        var oldPreview=preview;
        var oldWatched=watched;
        var oldReady=ready;
        var session=peer;
        var savedSidecars=sidecars.ToArray();
        var savedAudios=audioSidecars.ToArray();
        var generation=operations.BeginReload();
        try
        {
            // Only replace the local decoder. No room command or transfer restart.
            LoadVideo(oldPreview?.Url??oldMovie,savedSidecars,oldPreview,true,savedAudios);
            movie=oldMovie;
            memoryFile=oldMemory;
            watched=oldWatched;
            pending=null;
            chooseAudio=chooseSubs=false;
            var instance=player;
            for(var i=0;i<55 && !closed && player==instance && generation==operations.Generation && player.State!=VLCState.Paused;i++)
                await Task.Delay(40);
            if(closed || generation!=operations.Generation || player!=instance || !loaded) return;
            if(player.State!=VLCState.Paused) throw new IOException("Decoder not ready.");
            player.SetRate((float)baseRate);
            correction=false;
            if(audio>=-1) player.SetAudioTrack(audio);
            if(sub>=-1) player.SetSpu(sub);
            player.SetAudioDelay(audioDelay);
            player.SetSpuDelay(subDelay);
            if(session!=peer || peer!=null && (!ready || !oldReady || !running)) wasRunning=false;
            SeekLocal(position+(wasRunning && peer!=null?(long)((Now-before)*baseRate):0));
            if(wasRunning && scheduled==null && !holding && !holdRequested) player.SetPause(false);
            settle=Now+800;
        }
        catch(Exception) { if(peer!=null) PauseRoom(); Notice("Could not reload subtitle style. Reopen this file."); }
        finally { FinishReload(generation); }
    }

    private void FinishReload(long generation)
    {
        foreach(var frame in operations.Finish(generation))
        {
            if(closed || generation!=operations.Generation) break;
            if(peer!=null && epoch==frame.Epoch) DispatchFrame(frame);
        }
    }
}
