using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using static SideRow.Desktop.TimelineSync;

namespace SideRow.Desktop;

public partial class MainWindow
{
    private string singleManifest="",matchingFile="",lastLocated="",remoteTitle="",remoteToken="",remoteQuick="",remoteManifest="";
    private double remoteFps;
    private bool localOverride,remoteOverride,remoteBinge=true,manualOffsetExpanded;
    private int offsetMs;
    private long offsetDue;
    private readonly CancellationTokenSource indexCancel=new();
    private static string IndexPath=>Path.Combine(Path.GetDirectoryName(PreferencesFile)!,"library-index.json");
    private string? lastAvailability;
    private string Manifest
    {
        get
        {
            if (preview != null) return preview.Hash;
            if ((uint)currentIndex >= queue.Length) return singleManifest;
            var item = queue[currentIndex];
            if (item.Files?.FirstOrDefault() != movie) return singleManifest;
            if (item.AdditionManifest != "") return item.AdditionManifest;
            return queueId != "" ? item.Hash : singleManifest;
        }
    }
    private string Quick=>preview==null?identity:"";
    private bool EpisodeMatch(string? token) => string.IsNullOrEmpty(token) ||
        Episode.Parse(MediaName).Token is "" || Episode.Parse(MediaName).Token == token;
    private string MatchKind=>!EpisodeMatch(remoteToken) ? "Mismatch" : MediaIdentity.Match(Quick,remoteQuick,Manifest,remoteManifest,Duration,remoteDuration,fps,remoteFps);
    private string MediaName => (uint)currentIndex < queue.Length &&
        (preview != null || IsUrlPlayback && queue[currentIndex].Url == activeUrl || queueId != "" && queue[currentIndex].Files?.FirstOrDefault() == movie)
        ? queue[currentIndex].Name :
        IsUrlPlayback ? (activeUrlTitle.Length > 0 ? activeUrlTitle : activeUrl) :
        movie!=""?Path.GetFileName(movie):preview==null?"":transfer.Title;
    private static string Display(string name)
    {
        if(string.IsNullOrEmpty(name)) return "";
        var ep=Episode.Parse(name);
        return ep.Token=="" ? (ep.Title==""?name:ep.Title) : ep.Series==""?ep.Token:ep.Series+" — "+ep.Token;
    }
    private void SetupMatching()
    {
        if(settingsEnabled) MediaIdentity.Restore(IndexPath);
        LocateButton.Click+=async (_,_)=>{
            if(matchingFile!="") await LoadLocated(matchingFile);
            else await Pick(false);
        };
        RequestMedia.Click+=(_,_)=>{Send(new("request",Hash:identity,Target:remoteHash));Notice(T("room.requestedViaP2p"));};
        OverrideMatch.Click+=(_,_)=>{
            localOverride=!localOverride;
            if(!localOverride) PauseRoom();
            nextBeat=0;
        };
        OffsetDisclosure.Click+=(_,_)=>{manualOffsetExpanded=true;RestoreFocus();};
        OffsetMinus.Click+=(_,_)=>{SetOffset(offsetMs-100);RestoreFocus();};
        OffsetPlus.Click+=(_,_)=>{SetOffset(offsetMs+100);RestoreFocus();};
        SyncOffset.Scrub+=n=>SetOffset(offsetMs+n*100);
        SyncOffset.ResetRequested+=()=>SetOffset(0);
        ResetOffset.Click+=(_,_)=>{SetOffset(0);RestoreFocus();};
        CompareButton.Click+=async (_,_)=>await ShareFrame();
    }

    private async Task AssociateManifest(string source,string hash)
    {
        if(movie=="" || preview!=null) return;
        var active=movie;
        var session=epoch;
        try
        {
            var key=await MediaIdentity.ComputeAsync(source,indexCancel.Token);
            var current=await MediaIdentity.ComputeAsync(active,indexCancel.Token);
            if(!closed && session==epoch && active==movie && key==current)
            {
                singleManifest=hash;
                nextBeat=0;
            }
        }
        catch(Exception ex) when(ex is IOException or OperationCanceledException or UnauthorizedAccessException) {}
    }

    private async void IndexLibrary(string[] paths)
    {
        var token=indexCancel.Token;
        try
        {
            await Task.Run(async ()=>{
                foreach(var file in paths)
                {
                    token.ThrowIfCancellationRequested();
                    try { await MediaIdentity.ComputeAsync(file,token); }
                    catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) {}
                }
                if(settingsEnabled) MediaIdentity.Save(IndexPath);
            },token);
            if(!closed) Locate();
        }
        catch(OperationCanceledException) {}
    }

    private bool ActiveSeasonTransfer => queueId != "" && transfer.Id == queueId &&
        transfer.State is not ("idle" or "sent" or "received");

    private int QueueIndexForFile(string file)
    {
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var full = Path.GetFullPath(file);
        return Array.FindIndex(queue, entry => entry.Files is { Length: > 0 } files &&
            comparer.Equals(Path.GetFullPath(files[0]), full));
    }

    private async Task LoadLocated(string file, bool automatic = false)
    {
        var key=remoteQuick;
        var generation=operations.Generation;
        var session=epoch;
        try
        {
            var item=await StorageProvider.TryGetFileFromPathAsync(file);
            var queued = QueueIndexForFile(file);
            if (automatic && (host || running || scheduled != null || finishingEpisode || player.IsPlaying ||
                operations.Busy || browser.IsVisible || !IsNearby(file) && remoteToken != Episode.Parse(file).Token ||
                !CanAutoOpen(file))) return;
            if (!closed && generation == operations.Generation && session == epoch && item != null &&
                (!automatic || closedInRoom != remoteHash) && key == remoteQuick && (IsNearby(file) || episodeLookup.Matches(file, key)) && MatchKind != "Exact Match")
            {
                if (queued >= 0) SwitchHere(queued, false);
                else OpenFiles([item]);
            }
        }
        catch(Exception) { Notice(T("errors.matchingFileUnavailable")); }
    }

    private readonly LibraryEpisodeLookup episodeLookup = new();
    private long nextLookup;
    private void TryOpenTarget()
    {
        if (TimelineOnlySyncPolicy.ShouldSuppressAutoTransfersAndMatchPrompts(timelineOnly)) return;
        if (host || closed || epoch == "" || remoteHash.Length != 64 || closedInRoom == remoteHash || operations.Busy ||
            browser.IsVisible || replacing || hashing != null || finishingEpisode ||
            loaded && MatchKind == "Exact Match") return;
        var active = loaded && (player.IsPlaying || running || scheduled != null);

        // A transport index is relative to the offered selection, not the
        // receiver's playback queue. Resolve against the latest host frame.
        bool Matches(string name, string hash, string target, bool playable) =>
            EpisodeFlow.CanOpen(active, playable, hash, target, Episode.Parse(name).Token, remoteToken);
        var index = Array.FindIndex(queue, item => EpisodeFlow.CanOpenQueued(
            active, item.Available,
            item.AdditionManifest != "" ? item.AdditionManifest : item.Hash, remoteManifest,
            queueId != "" || item.AdditionManifest != "",
            queueId == "" ? item.Hash : item.Files is { Length: > 0 } files ? MediaIdentity.Cached(files[0]) : "",
            remoteQuick, queueId == "" || item.Files is { Length: > 0 },
            Episode.Parse(item.Name).Token, remoteToken));
        if (index >= 0)
        {
            var entry = queue[index];
            if ((index == currentIndex && entry.Files?.FirstOrDefault() == movie && movie != "") ||
                (entry.Early != null && entry.Early == preview)) return;
            if (entry.Early is {} early && early.Prefix == early.Size) return;
            SwitchHere(index, false);
            return;
        }
        if (pendingPreview is {} pending && pending.Id == transfer.Id && pending.Prefix < pending.Size &&
            Matches(transfer.Title, pending.Hash, remoteManifest, true))
        {
            PreviewChanged(pending, opening: true);
            return;
        }
        if (Now < nextLookup) return;
        nextLookup = Now + 500;
        if (remoteToken == "")
        {
            // Auto-open matching movies from Library/Downloads only when nothing is loaded,
            // so compatible local copies already open for comparison are never hijacked.
            if (!loaded && matchingFile != "" && episodeLookup.Matches(matchingFile, remoteQuick) &&
                Matches(matchingFile, remoteQuick, remoteQuick, true))
                _ = LoadLocated(matchingFile, automatic: true);
            return;
        }
        if (transfer is { State: "received", Count: 0, Files.Length: > 0 } &&
            Matches(transfer.Title, transfer.VideoHash, remoteManifest, true))
        {
            var paths = transfer.Files;
            if (paths[0] == movie) return;
            try
            {
                ReleasePreview();
                var subs = paths.Skip(1).Where(p => SubtitleExtensions.Contains(Path.GetExtension(p), StringComparer.OrdinalIgnoreCase)).ToArray();
                var audios = paths.Skip(1).Where(p => Sidecar.IsAudio(p)).ToArray();
                LoadVideo(paths[0], subs, audios: audios);
                SetLocalQueue([], paths[0]);
                singleManifest = transfer.VideoHash;
                OpenTransferButton.IsVisible = false;
            }
            catch (Exception) { Notice(T("errors.episodeUnavailable")); }
            return;
        }
        if (matchingFile != "" && (prefs.AutoFollow || !loaded || !ready || player.State == LibVLCSharp.Shared.VLCState.Ended)
            && CanAutoOpen(matchingFile)
            && (IsNearby(matchingFile) ? !active && CanOpenNearby() : episodeLookup.Matches(matchingFile, remoteQuick)
            && Matches(matchingFile, remoteQuick, remoteQuick, true)))
            _ = LoadLocated(matchingFile, automatic: true);
    }

    // A file next to one this viewer opened in the room: its host title, and the last search and result.
    private string matchedFile="",matchedTitle="",nearbyKey="";
    private NearbyEpisode? nearby;

    private bool IsNearby(string file) => nearby?.Path == file;
    // Without identical content the name decides, so never replace the same episode the viewer opened.
    private bool CanOpenNearby() => nearby!.Identical || !loaded || Episode.Parse(MediaName).Token != remoteToken;

    // Opening one file queues its whole folder, so a nearby episode is often in the queue already.
    // LoadLocated then switches to it there and keeps the queue.
    private bool CanAutoOpen(string file) =>
        EpisodeFlow.CanAutoOpenLocated(ActiveSeasonTransfer, !IsNearby(file) && QueueIndexForFile(file) >= 0);

    private void RememberMatchedFile()
    {
        if (movie != "") (matchedFile, matchedTitle) = (movie, remoteTitle);
    }

    private void ForgetNearby()
    {
        matchedFile = matchedTitle = nearbyKey = "";
        nearby = null;
    }

    /// <summary>Returns the finished search for this episode, or starts it. Folders can be on a slow
    /// or sleeping drive, so the disk is never touched on the UI thread.</summary>
    private string? FindNearby(LocalEpisodeQuery query)
    {
        var opened = movie != "" ? movie : matchedFile;
        if (host || opened == "" || query.EpisodeToken == "") return null;
        var key = $"{query.Fingerprint}|{query.EpisodeToken}|{opened}";
        if (key == nearbyKey) return nearby != null && CanOpenNearby() ? nearby.Path : null;
        nearbyKey = key;
        nearby = null;
        _ = Search(opened == matchedFile ? matchedTitle : "");
        return null;

        async Task Search(string title)
        {
            NearbyEpisode? found = null;
            try { found = await Task.Run(() => NearbyEpisodes.FindAsync(query, opened, title, indexCancel.Token)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException) { }
            if (closed || key != nearbyKey || found == null) return;
            nearby = found;
            Locate();
        }
    }

    private void Locate()
    {
        matchingFile="";
        if (timelineOnly || IsUrlPlayback || remoteQuick.Length != 64 || MatchKind == "Exact Match") return;
        var query = new LocalEpisodeQuery(remoteQuick, remoteToken, remoteTitle);
        var found = episodeLookup.Find(query) ?? FindNearby(query);
        if(found==null || found==movie) return;
        matchingFile=found;
        if(lastLocated==remoteQuick) return;
        lastLocated=remoteQuick;
        if (waitingVideo == "" && !finishingEpisode && (host || remoteToken == "" ||
            Episode.Parse(found).Token != remoteToken)) ShowInspector(0);
    }

    private void ClearComparison()
    {
        remoteOverride=localOverride=false;
        manualOffsetExpanded=false;
        offsetMs=0;offsetDue=0;
        matchingFile=lastLocated="";
        ClearStills();
    }
    private void ResetMatch()
    {
        lastAvailability=null;
        singleManifest="";
        ClearComparison();
    }
    private void ForgetRemote()
    {
        remoteHash=remoteTitle=remoteToken=remoteQuick=remoteManifest=remoteNext=remotePackage=remoteAvailable="";
        lastAvailability=null;
        remoteDuration=0;remoteFps=0;
        ClearComparison();
    }
    private Frame MediaFrame()
    {
        var name=Display(MediaName);
        var availability=Availability();
        var changed=queueId!="" || availability!=lastAvailability;
        lastAvailability=availability;
        return new("media",Hash:identity,NextKey:NextKey,Duration:Duration,Drift:host?null:driftMs,
            QuickFingerprint:Quick,ManifestId:Manifest,Fps:fps,DisplayTitle:name[..Math.Min(120,name.Length)],
            EpisodeToken:Episode.Parse(MediaName).Token,Target:remoteHash,Override:localOverride,
            Offset:offsetMs,Package:queueId,Available:changed?availability:"-",Current:transfer.Current,
            Percent:transfer.EpisodePercent,Binge:prefs.UpNext && !cancelledNext,
            Action:!host && StaysOutOfSite ? StayOut.Action(remoteHash) : "");
    }

    private void ReceiveMedia(Frame f,bool promote=false)
    {
        if(f.Hash.Length is not (0 or 64) || f.QuickFingerprint is not {Length:0 or 64} ||
            f.ManifestId is not {Length:0 or 64} || f.Fps is <0 or >1000 || f.DisplayTitle is not {Length:<=120}
            || f.EpisodeToken is not {Length:<=32} || f.Available is not {Length:<=8192} || f.Package is not {Length:<=64}) return;
        // The room already plays without this guest, so their video can open without a stop.
        var without=host && guests.TryGetValue(f.FromId,out var guest) && StaysOut(guest);
        if(host && !promote && !AcceptMedia(f)) return;
        bool changed=remoteHash!=f.Hash || remoteToken!=f.EpisodeToken;
        if(changed)
        {
            if (ready && !promote && !without && (!host || guests.Count <= 1))
                PauseRoom(finishCurrent: EpisodeFlow.ShouldFinishCurrent(host, Episode.Parse(MediaName).Number != null, player.IsPlaying));
            ClearComparison();
        }
        remoteHash=f.Hash;
        remoteQuick=f.QuickFingerprint;
        remoteManifest=f.ManifestId;
        remoteFps=f.Fps;
        remoteDuration=f.Duration;
        remoteTitle=new string(f.DisplayTitle.Where(c=>!char.IsControl(c)).ToArray());
        remoteToken=f.EpisodeToken;
        var requested=f.Override && f.Target==identity && !remoteOverride;
        remoteOverride=f.Override && f.Target==identity;
        remoteNext=f.NextKey??"";
        remotePackage=f.Package;
        if(f.Available!="-") remoteAvailable=f.Available;
        remoteCurrent=f.Current;
        remotePercent=Math.Clamp(f.Percent,0,100);
        remoteBinge=f.Binge;
        if(!host && f.Target==identity && offsetDue==0 && f.Offset is >=-30000 and <=30000) offsetMs=f.Offset;
        if((!host || !Group) && (changed || lastLocated!=remoteQuick)) Locate();
        if(!timelineOnly && !finishingEpisode && waitingVideo=="" && (changed || requested) && MatchKind=="Mismatch" && remoteDuration>0 && Duration>0) ShowInspector(0);
    }

    private void SetOffset(int ms)
    {
        offsetMs=TimelineSync.ClampManualOffsetMs(ms);
        offsetDue=Now+120;
        SyncOffset.Text=$"{offsetMs/1000d:+0.0;-0.0;0.0} s";
    }

    private bool HandleTools(Frame f)
    {
        if(f.Type is not ("request" or "offset" or "still")) return false;
        if(!loaded || f.Target!=identity || f.Hash!=remoteHash || identity=="") return true;
        if(f.Type=="request")
        {
            ShowInspector(0);
            var requester = members.FirstOrDefault(m => m.PeerId == f.FromId)?.Name;
            Notice(string.IsNullOrEmpty(requester) ? T("room.viewerRequestedFile") : T("room.namedViewerRequestedFile",("name",requester)));
            OpenTransferSection();
        }
        else if(f.Type=="still" && ready) ReceiveStill(f);
        else if(f.Type=="offset" && host && ready && f.Offset is >=-30000 and <=30000)
        {
            offsetMs=f.Offset;
            Send(MediaFrame());
            Intent("sync");
        }
        return true;
    }

    private void UpdateMatchUi(string ping,string drift)
    {
        if(offsetDue!=0 && Now>=offsetDue)
        {
            offsetDue=0;
            if(host) { Send(MediaFrame());Intent("sync"); }
            else Send(new("offset",Hash:identity,Target:remoteHash,Offset:offsetMs));
        }
        var state=host ? guests.Values.FirstOrDefault() is {} first && StaysOut(first) ? StayOut.Tier : MatchKind : StaysOutOfSite ? StayOut.Tier : MatchKind;
        var connected=InRoom;
        ConnectionRow.IsVisible=connected;
        PeerMetrics.Text=T("room.metrics",("ping",ping),("drift",drift));
        PeerMetrics.Foreground=correction?Brushes.Goldenrod:Brushes.LightGray;
        HashStatus.Text=TierName(state);
        ToolTip.SetTip(HashStatus,state switch {
            "Exact Match"=>T("room.exactMatchTip"),
            "Compatible"=>T("room.compatibleTip"),
            "Mismatch"=>T("room.mismatchTip"),
            StayOut.Tier=>T("room.withoutVideoTip"),
            _=>T("room.waitingVideosTip")
        });
        HashStatus.Foreground=state switch {"Exact Match"=>Brushes.MediumSeaGreen,"Compatible"=>Brushes.Goldenrod,
            "Mismatch"=>Brushes.IndianRed,_=>Brushes.Gray};
        MatchTools.IsVisible=connected && remoteHash!="";
        Comparison.Text=$"{remoteTitle}  ·  {Clock(remoteDuration,true)}  ·  {remoteFps:0.###} fps";
        Comparison.IsVisible=state is not ("Exact Match" or StayOut.Tier) && !timelineOnly;
        var suppressMatch = TimelineOnlySyncPolicy.ShouldSuppressAutoTransfersAndMatchPrompts(timelineOnly);
        LocateButton.IsVisible=!suppressMatch && !IsUrlPlayback && waitingSite==null && (matchingFile!="" || state=="Mismatch" || !loaded);
        LocateButton.Content=T(matchingFile!=""?"room.loadMatchingFile":"room.switchMatchingLocal");
        MismatchActions.IsVisible=!suppressMatch && !IsUrlPlayback && waitingSite==null && (state=="Mismatch" || !loaded);
        OverrideMatch.IsVisible=!suppressMatch && state=="Mismatch";
        OverrideMatch.Content=T(!localOverride?"room.playAnyway":ready?"room.stopOverride":remoteOverride?"room.playAnyway":"room.waitingCancel");
        if(remoteOverride && !localOverride && state=="Mismatch") OverrideMatch.Content=T("room.acceptPlayAnyway");
        OffsetDisclosure.IsVisible=TimelineSync.ShouldShowOffsetDisclosure(host && Group,Group,state,offsetMs,manualOffsetExpanded);
        OffsetRow.IsVisible=TimelineSync.ShouldShowOffsetControls(host && Group,Group,state,offsetMs,manualOffsetExpanded);
        ResetOffset.IsEnabled=offsetMs!=0;
        SyncOffset.Text=$"{offsetMs/1000d:+0.0;-0.0;0.0} s";
        CompareButton.IsVisible=ready && state is not ("Exact Match" or StayOut.Tier);
        if(!ready && Stills.IsVisible) ClearStills();
    }

    private bool capturing;
    private void ClearStills()
    {
        foreach(var image in new[]{LocalStill,RemoteStill})
        {
            var old=image.Source as Bitmap;
            image.Source=null;
            old?.Dispose();
        }
        CompareButton.Content=T("room.compareFrame");
        Stills.IsVisible=false;
    }

    private void ReceiveStill(Frame f)
    {
        if(f.Jpeg is not {Length:>0 and <=14000}) return;
        try
        {
            var data=Convert.FromBase64String(f.Jpeg);
            using var codec=SkiaSharp.SKCodec.Create(new MemoryStream(data));
            if(codec==null || codec.EncodedFormat!=SkiaSharp.SKEncodedImageFormat.Jpeg ||
                codec.Info.Width is <1 or >160 || codec.Info.Height is <1 or >320) return;
            var bitmap=new Bitmap(new MemoryStream(data));
            (RemoteStill.Source as Bitmap)?.Dispose();
            RemoteStill.Source=bitmap;
            Stills.IsVisible=true;
            ShowInspector(0);
            CompareButton.Content=T(LocalStill.Source==null?"room.shareMyFrame":"room.compareAgain");
        }
        catch(Exception) { Notice(T("errors.frameUnavailable")); }
    }

    private async Task ShareFrame()
    {
        if(!ready || capturing || player.VoutCount==0) {Notice(T("errors.playFrameFirst"));return;}
        capturing=true;
        var local=identity;
        var remote=remoteHash;
        var room=epoch;
        var file=Path.Combine(Path.GetTempPath(),Guid.NewGuid()+".png");
        try
        {
            if(!player.TakeSnapshot(0,file,160,0)) throw new IOException();
            for(int i=0;i<50 && !File.Exists(file);i++) await Task.Delay(40);
            if(closed || epoch!=room || local!=identity || remote!=remoteHash || !ready) return;
            using var source=SkiaSharp.SKBitmap.Decode(file)??throw new IOException();
            using var frame=SkiaSharp.SKImage.FromBitmap(source);
            for(int q=85;q>=25;q-=15)
            {
                using var jpeg=frame.Encode(SkiaSharp.SKEncodedImageFormat.Jpeg,q);
                if(jpeg.Size>10240) continue;
                var data=jpeg.ToArray();
                (LocalStill.Source as Bitmap)?.Dispose();
                LocalStill.Source=new Bitmap(new MemoryStream(data));
                Stills.IsVisible=true;
                Send(new("still",Hash:local,Target:remote,Jpeg:Convert.ToBase64String(data)));
                return;
            }
            Notice(T("errors.frameUnavailable"));
        }
        catch(Exception) { Notice(T("errors.snapshotUnavailable")); }
        finally { capturing=false;try {File.Delete(file);} catch(IOException) {} }
    }
}
