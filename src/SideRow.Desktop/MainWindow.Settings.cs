using SideRow.Desktop.Localization;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using System.Text.Json;
using LibVLCSharp.Shared;
using static SideRow.Desktop.TimelineSync;

namespace SideRow.Desktop;

public partial class MainWindow
{
    private AppPreferences prefs=new();
    private bool applyingOptions,settingsOpen,settingsEnabled,unsupportedVersion;
    private string SettingsFile=>Path.Combine(testStorage??ToolPlatform.ConfigRoot,"preferences.json");
    private long reloadAt;
    private bool pendingSettingsSave;
    private long settingsSaveDue;
    private readonly MediaOperationCoordinator operations=new();
    private void InitSettings()
    {
        settingsEnabled=useHistory;
        if(settingsEnabled)
        {
            var result=PreferencesStore.Load(SettingsFile);
            prefs=result.Preferences;
            unsupportedVersion=result.UnsupportedFutureVersion;
            if(result.RecoveredFromCorruption)
                Notice(Localization.Loc.Instance["errors.prefsCorrupted"]);
            else if(result.Migrated || (!File.Exists(SettingsFile) && !unsupportedVersion))
                SaveSettings(prefs);
        }
        Localization.Loc.Instance.SetLanguage(prefs.UiLanguage);
        style=prefs.Style;
        nightMode=prefs.Night;
        muted=prefs.Muted;
        lastVolume=Math.Clamp(prefs.Volume>0?prefs.Volume:100,1,200);
        audioSync.SetDesired((int)lastVolume,prefs.Muted);
        Filters.NightMode.IsChecked=nightMode;
        ApplyOptions();
        IncludeSubs.IsCheckedChanged+=(_,_)=>SaveOptions();
        EarlyStart.IsCheckedChanged+=(_,_)=>SaveOptions();
        PreferredSubs.IsCheckedChanged+=(_,_)=>SaveOptions();
        UploadLimit.ValueChanged+=(_,_)=>SaveOptions();
        EarlyPercent.ValueChanged+=(_,_)=>SaveOptions();
        UploadCapPreset.SelectionChanged+=(_,_)=>OnUploadCapPresetChanged();
        UploadCapCustom.ValueChanged+=(_,_)=>OnUploadCapCustomChanged();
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

    private void PopulateUploadCapCombo()
    {
        var prev = applyingOptions;
        applyingOptions = true;
        var L = Localization.Loc.Instance;
        UploadCapPreset.ItemsSource = new[]
        {
            L["transfer.capUnlimited"],
            L["transfer.capVoiceSafe"],
            L["transfer.capMedium"],
            L["transfer.capLow"],
            L["transfer.capCustom"],
        };
        var capMbps = UploadCapPresets.ClampMbps(prefs.UploadLimitMbps);
        var idx = UploadCapPresets.PresetIndex(capMbps);
        UploadCapPreset.SelectedIndex = idx;
        UploadCapCustomRow.IsVisible = idx == 4;
        UploadCapCustom.Value = capMbps > 0 ? capMbps : UploadCapPresets.VoiceSafe;
        applyingOptions = prev;
    }

    private void OnUploadCapPresetChanged()
    {
        if (applyingOptions || UploadCapPreset.SelectedIndex < 0) return;
        var idx = UploadCapPreset.SelectedIndex;
        UploadCapCustomRow.IsVisible = idx == 4;
        var mbps = UploadCapPresets.ValueForPresetIndex(idx, (int)Math.Round(UploadCapCustom.Value ?? UploadCapPresets.VoiceSafe));
        ApplyUploadLimitMbps(mbps);
    }

    private void OnUploadCapCustomChanged()
    {
        if (applyingOptions || UploadCapPreset.SelectedIndex != 4 || UploadCapCustom.Value == null) return;
        var mbps = UploadCapPresets.ClampMbps((int)Math.Round(UploadCapCustom.Value.Value));
        ApplyUploadLimitMbps(mbps);
    }

    private void ApplyUploadLimitMbps(int mbps)
    {
        var clean = UploadCapPresets.ClampMbps(mbps);
        SaveSettings(prefs with { UploadLimitMbps = clean });
        peer?.SetUploadLimitMbps(clean);
        OptionsLabel();
        if (TelemetryHud.IsVisible) RefreshTelemetryHud();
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
        PopulateUploadCapCombo();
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
        var cap = prefs.UploadLimitMbps > 0
            ? $"{prefs.UploadLimitMbps} Mbps"
            : prefs.Limit == 0 ? T("transfer.capUnlimited") : $"{prefs.Limit:0.##} MiB/s";
        OptionsSummary.Text=Loc.Instance.Mark($"{T("mediaInfo.subtitles")}: {T(prefs.IncludeSubs?"app.on":"app.off")} · {cap} · {T("transfer.earlyStart")}: {(prefs.Early?prefs.Threshold+"%":T("app.off"))}");
        UploadCapBadge.IsVisible = prefs.UploadLimitMbps > 0 && InRoom;
        UploadCapBadgeText.Text = prefs.UploadLimitMbps > 0 ? $"{prefs.UploadLimitMbps} Mbps" : "";
    }

    private void ScheduleSaveSettings(AppPreferences value,int delayMs=350)
    {
        if(prefs.AutoAllowRelayTransfers!=value.AutoAllowRelayTransfers)
            peer?.Send(new {op="transfer",action="policy",value.AutoAllowRelayTransfers});
        prefs=value;
        if(!settingsEnabled || unsupportedVersion) return;
        pendingSettingsSave=true;
        settingsSaveDue=Now+delayMs;
    }

    private void FlushSettingsSave(bool force=false)
    {
        if((!pendingSettingsSave && !force) || !settingsEnabled || unsupportedVersion) return;
        pendingSettingsSave=false;
        try { PreferencesStore.SaveAtomic(SettingsFile,prefs); }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) {Notice(T("errors.savePrefsFailed"));}
    }

    private void SaveSettings(AppPreferences value)
    {
        if(prefs.AutoAllowRelayTransfers!=value.AutoAllowRelayTransfers)
            peer?.Send(new {op="transfer",action="policy",value.AutoAllowRelayTransfers});
        prefs=value;
        pendingSettingsSave=false;
        if(!settingsEnabled || unsupportedVersion) return;
        try { PreferencesStore.SaveAtomic(SettingsFile,prefs); }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) {Notice(T("errors.savePrefsFailed"));}
    }

    private async Task Settings(string page="")
    {
        if(settingsOpen) return;
        settingsOpen=true;
        try
        {
            var dialog=new PlayerPreferences(prefs,storage.Summary,Cleanup,IsSeries,OnManualUpdateFound,StartUpdateFromPreferences);
            dialog.ConfigurePartials(EffectiveDownloadRoots());
            dialog.ConfigureTools(toolDiscovery,page=="tools");
            dialog.ConfigureLibrary(Ratings,page=="library");
            if(page=="subtitles") dialog.SelectSubtitlesTab();
            if(await dialog.ShowDialog<AppPreferences?>(this) is not {} updated || closed) return;
            var changed=style!=updated.Style || nightMode!=updated.Night || prefs.Encoding!=updated.Encoding;
            var autoCropTurnedOn = !prefs.AutoCropBlackBars && updated.AutoCropBlackBars;
            var autoCropTurnedOff = prefs.AutoCropBlackBars && !updated.AutoCropBlackBars;
            nightMode=updated.Night;
            Filters.NightMode.IsChecked=nightMode;
            style=updated.Style;
            toolDiscovery=DependencyManager.Discover(updated.ToolFolder);
            var folderChanged = !string.Equals(prefs.Folder, updated.Folder, StringComparison.Ordinal);
            var subsListChanged = !prefs.Subtitles.SequenceEqual(updated.Subtitles, StringComparer.OrdinalIgnoreCase);
            var subsEnabled = subsListChanged
                ? !(updated.Subtitles.Length > 0 && updated.Subtitles[0] == "off")
                : prefs.SubtitlesEnabled;
            var nameChanged = prefs.DisplayName != updated.DisplayName;
            var capChanged = prefs.UploadLimitMbps != updated.UploadLimitMbps;
            var knockChanged = prefs.DefaultKnockToJoin != updated.DefaultKnockToJoin;
            var timelineChanged = prefs.DefaultTimelineOnly != updated.DefaultTimelineOnly;
            SaveSettings(updated with
            {
                LastUpdateCheckUtc = prefs.LastUpdateCheckUtc,
                DismissedUpdateVersion = prefs.DismissedUpdateVersion,
                DialogueBoostEnabled = prefs.DialogueBoostEnabled,
                EqualizerPreset = prefs.EqualizerPreset,
                CustomEqualizerBands = prefs.CustomEqualizerBands,
                Volume = prefs.Volume,
                LibrarySort = prefs.LibrarySort,
                Muted = prefs.Muted,
                SubtitlesEnabled = subsEnabled,
                LastAudioLanguage = prefs.LastAudioLanguage,
                LastSubtitleLanguage = prefs.LastSubtitleLanguage,
                WindowWidth = prefs.WindowWidth,
                WindowHeight = prefs.WindowHeight,
                WindowX = prefs.WindowX,
                WindowY = prefs.WindowY,
                WindowMaximized = prefs.WindowMaximized,
            });
            if (capChanged) peer?.SetUploadLimitMbps(prefs.UploadLimitMbps);
            if (host && peer != null && knockChanged) peer.SetSecurity(knockToJoin: prefs.DefaultKnockToJoin);
            if (host && peer != null && timelineChanged)
            {
                timelineOnly = prefs.DefaultTimelineOnly;
                peer.SetTimelineOnly(timelineOnly);
            }
            if (nameChanged) AnnounceDisplayName();
            RoomNameBox.Text = prefs.DisplayName;
            SyncRoomOptionsUi();
            Localization.Loc.Instance.SetLanguage(updated.UiLanguage);
            RefreshUpdateBanner();
            ApplyDiscordPreferences();
            RefreshChatOverlay();
            ApplyOptions();
            ApplyDualSubtitleStyle();
            SyncDualSubtitleControlsUi();
            SetupLanguages();
            if (folderChanged && useHistory) RefreshLibrary();
            chooseSubs=chooseAudio=true;
            if(!prefs.Remember) {pending=null;memoryFile=null;}
            else if(loaded && movie!="" && memoryFile==null && File.Exists(movie)) memoryFile=HistoryPath(movie);
            if(loaded && changed) reloadAt=Now+200;
            if (autoCropTurnedOn)
            {
                autoCropRanForMovie = false;
                if (loaded && !manualCropActive) _ = RunAutoCropAsync(manual: false);
            }
            else if (autoCropTurnedOff)
            {
                autoCropRanForMovie = false;
                CancelAutoCrop();
                if (loaded && !manualCropActive && cropLabel == "Auto")
                {
                    crop = null;
                    cropLabel = null;
                    ApplyFraming();
                    SyncCropMenuSelection();
                    RefreshFraming();
                }
            }
            Notice(unsupportedVersion ? Localization.Loc.Instance["prefs.sessionOnly"] : Localization.Loc.Instance["prefs.saved"]);
        }
        finally {settingsOpen=false;}
    }

    private void AdjustScale(int delta)
    {
        var percent=Math.Clamp(delta==0?100:style.Percent+delta,50,200);
        style=style with {Percent=percent,RelativeSize=16};
        ScheduleSaveSettings(prefs with {Style=style});
        if(loaded) reloadAt=Now+350;
        Notice(T("player.subtitleSizeValue", ("percent", percent)));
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
        var oldUrl=activeResolvedUrl;
        var oldWatched=watched;
        var oldReady=ready;
        var session=peer;
        var savedSidecars=sidecars.ToArray();
        var savedAudios=audioSidecars.ToArray();
        var generation=operations.BeginReload();
        try
        {
            // Only replace the local decoder. No room command or transfer restart.
            LoadVideo(oldUrl?.StreamUrl??oldPreview?.Url??oldMovie,savedSidecars,oldPreview,true,savedAudios,oldUrl);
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
            ApplyFraming();
            ApplyPicture();
            ApplyFilterEqualizer();
            if(session!=peer || peer!=null && (!ready || !oldReady || !running)) wasRunning=false;
            SeekLocal(position+(wasRunning && peer!=null?(long)((Now-before)*baseRate):0));
            if(wasRunning && scheduled==null && !holding && !holdRequested) player.SetPause(false);
            settle=Now+800;
        }
        catch(Exception) { if(peer!=null) PauseRoom(); Notice(T("errors.styleReload")); }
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
