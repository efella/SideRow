using System.Text.Json;
using LibVLCSharp.Shared;
using static SideRow.Desktop.TimelineSync;

namespace SideRow.Desktop;

public partial class MainWindow
{
    private sealed record Selection(string[] Paths,int Start,bool Preferred);
    private sealed class QueueItem(string name,string hash,string[]? files)
    {
        public string Id { get; set; } = RoomPlaylistManager.NewItemId();
        public string Name { get; set; }=name;
        public string Hash { get; set; }=hash;
        public string[]? Files { get; set; }=files;
        public long DurationMs { get; set; }
        public long Size { get; set; }
        public string Url { get; set; } = "";
        /// <summary>Someone else in a room added this web address.</summary>
        public bool FromOthers { get; set; }
        public bool IsMixedMedia { get; set; }
        public PreviewInfo? Early;
        public string AdditionId = "", AdditionManifest = "";
        public bool Checking;
        public bool Available => Files is {Length:>0} || Early!=null || !string.IsNullOrEmpty(Url);
    }
    private sealed record Plan(string Id,int Start,QueueItem[] Episodes,string? UpNext=null);
    private sealed record Delivery(string Id,int Index,string[] Files,ReceivedStorage.Created[] Created);
    private Selection? pendingSeason;
    private readonly ReceivedStorage storage=new();
    private QueueItem[] queue=[];
    private SeasonGroup[] detectedSeasons=[];
    private int activeSeasonIndex=-1;
    private string queueId="",remoteNext="",startAfter="";
    private int currentIndex=-1;
    private bool cancelledNext,atEnd;
    private long countdown;
    private QueueItem? Following => currentIndex>=0 && currentIndex+1<queue.Length ? queue[currentIndex+1] : null;
    private string NextKey => Following is {Available:true} item ? item.Hash : "";
    private bool CanAdvance => Following is {Available:true} && !cancelledNext &&
        (peer==null || ready && BothReady && NextKey.Length==64 && (host?guests.Values.All(g=>StaysOut(g) || g.Media?.NextKey==NextKey):remoteNext==NextKey) && !holding && !holdRequested);

    private void SetupSeason()
    {
        SendCurrent.Click += (_, _) => SendWaiting(false);
        ChooseWaiting.Click += (_, _) => SendWaiting(true);
        DismissWaiting.Click += (_, _) => { waitingVideo = ""; WaitingCard.IsVisible = false; RestoreFocus(); };
        SendNext.Click += async (_, _) => await SendFollowing();
        NextRelay.Click += (_, _) =>
        {
            if (Following is {} next && NeedsNextRelay(next))
                peer?.Send(new { op="transfer", action="relay", id=transfer.Id });
            RestoreFocus();
        };
        NextNow.Click+=(_,_)=>RequestAdvance();
        NextCancel.Click+=(_,_)=>{
            if(!CanControl) return;
            cancelledNext=true;
            NextCard.IsVisible=false;
            Send(new("cancelnext",Hash:identity));
        };
        PendingSeasonButton.Click+=async (_,_)=>{ if(IsSeries) await OfferSeason(); };
        SetupSeries();
    }

    private Task<string> Cleanup(Avalonia.Controls.Window owner,bool all)
    {
        bool Protected(string p)=> transfer.State is not ("idle" or "sent" or "received") ||
            string.Equals(p,movie,StringComparison.OrdinalIgnoreCase) || sidecars.Contains(p,StringComparer.OrdinalIgnoreCase)
            || queue.Skip(currentIndex+1).Any(e=>e.Files?.Contains(p,StringComparer.OrdinalIgnoreCase)==true);
        return storage.RemoveWatchedAsync(owner,p=>all || ProgressOf(p).Watched,Protected,all);
    }

    private static string[] ShareNames(string[] paths) => TransferCompanions.BuildShareNames(paths);

    private async Task OfferSeason()
    {
        if(pendingSeason is not {} selection) return;
        PendingSeasonButton.IsVisible=IsSeries;
        PendingSeasonButton.Content=$"{T("transfer.sendSelectedSeason")} ({selection.Paths.Length})";
        if(epoch=="" || transfer.State is not ("idle" or "sent"))
        {
            Notice(T("transfer.finishFirst"));
            return;
        }
        PendingSeasonButton.IsEnabled=false;
        try
        {
            OpenTransferSection();
            await StartUpload(selection.Paths,selection.Start,true,selection.Preferred);
            pendingSeason=null;
            PendingSeasonButton.IsVisible=false;
        }
        catch(Exception) { Notice(T("errors.prepareFailed")); }
        finally { PendingSeasonButton.IsEnabled=true; }
    }

    private void ResetNext(bool preserveDismissal=false)
    {
        requestedEpisode = default;
        waitingVideo = "";
        WaitingCard.IsVisible = false;
        startAfter=remoteNext="";
        if(!preserveDismissal) cancelledNext=false;
        atEnd=NextCard.IsVisible=false;
        countdown=nextBeat=0;
    }

    private void SetLocalQueue(string[] paths,string selected)
    {
        ResetNext();
        singleManifest="";
        queueId="";
        queue=[];
        currentIndex=-1;
        customPlaylist=false;
        prefetchedNextHash="";
        pendingSeason=null;
        PendingSeasonButton.IsVisible=false;
        var info=Episode.Parse(selected);
        if(info.Number==null) {UpdateSeriesUi(); RefreshPlaylistUi(); return;}
        static string Group(string file) => Path.GetDirectoryName(file)!;
        if(paths.Length==0) paths=Directory.EnumerateFiles(Path.GetDirectoryName(selected)!,"*",new EnumerationOptions
            {AttributesToSkip=FileAttributes.ReparsePoint,IgnoreInaccessible=true}).Where(IsMovie).ToArray();
        queue=paths.Where(p=>{
            var ep=Episode.Parse(p);
            return ep.Number!=null && ep.Season==info.Season && string.Equals(ep.Series,info.Series,StringComparison.OrdinalIgnoreCase)
                && Group(p)==Group(selected);
        }).Order(Comparer<string>.Create(Episode.Compare)).Select(p=>new QueueItem(Path.GetFileName(p),"",[p])).ToArray();
        currentIndex=Array.FindIndex(queue,e=>e.Files![0]==selected);
        var seasonPool=paths.Length>0?paths:libraryKnownPaths.Length>0?libraryKnownPaths:librarySnapshot.AllEntries.Select(e=>e.Path).ToArray();
        detectedSeasons=SeasonScanner.DiscoverSeasons(selected,seasonPool.Length>0?seasonPool:null);
        activeSeasonIndex=Array.FindIndex(detectedSeasons,s=>s.VideoPaths.Contains(Path.GetFullPath(selected),
            OperatingSystem.IsWindows()?StringComparer.OrdinalIgnoreCase:StringComparer.Ordinal));
        if(activeSeasonIndex<0 && info.Season is int sn)
            activeSeasonIndex=Array.FindIndex(detectedSeasons,s=>s.SeasonNumber==sn);
        UpdateSeriesUi();
        NotifyDiscordPresence();
    }

    private void SetSeason(Plan plan)
    {
        if (plan.UpNext is { Length: 64 } key && plan.Episodes.Length == 1)
        {
            AttachFollowing(plan, key);
            return;
        }
        if(plan.Id==queueId || plan.Start<0 || plan.Start>=plan.Episodes.Length) return;
        // A manifest may arrive after a local advance. Keep the decoder's
        // actual slot and any waiting prompt when the new plan contains it.
        var active = Array.FindIndex(plan.Episodes, e => e.Files?.FirstOrDefault() == movie);
        if (active < 0) ResetNext();
        queueId=plan.Id;
        queue=plan.Episodes;
        // A receiver may still be watching an unrelated episode. Do not
        // assign it a position in the new batch until its host target opens.
        currentIndex = active >= 0 || !host && loaded ? active : plan.Start;
        nextBeat = 0;
        if(currentIndex >= 0 && queue[currentIndex].Files is {Length:>0} paths && paths[0]!=movie)
            _=AssociateManifest(paths[0],queue[currentIndex].Hash);
        UpdateSeriesUi();
        NotifyDiscordPresence();
    }

    private void Delivered(Delivery item)
    {
        if(useHistory && item.Created.Length>0)
        {
            try { storage.Register(item.Files[0],item.Created); }
            catch(Exception) { Notice(T("errors.cleanupRegister")); }
        }
        var addition = Addition(item.Id, item.Index);
        if(addition == null && (item.Id!=queueId || (uint)item.Index>=queue.Length))
        {
            peer?.Send(new {op="transfer",action="release",id=item.Id,index=item.Index});
            return;
        }
        var entry=addition ?? queue[item.Index];
        entry.Files=item.Files;
        scopes=null;
        IndexLibrary([item.Files[0]]);
        if(useHistory) RefreshLibrary();
        entry.Early=null;
        nextBeat=0;
        if(preview?.Id==item.Id && preview.Index==item.Index)
        {
            previewComplete=true;
            movie=item.Files[0];
            OfferButton.IsEnabled=true;
            if(useHistory && prefs.Remember)
            {
                try { memoryFile=HistoryPath(movie); }
                catch(Exception e) when(e is IOException or UnauthorizedAccessException) { memoryFile=null; }
            }
            return;
        }
        peer?.Send(new {op="transfer",action="release",id=item.Id,index=item.Index});
        TryOpenTarget();
    }

    private async Task CheckNext(QueueItem item)
    {
        item.Checking=true;
        try { var files=item.Files!; var hash=await MediaIdentity.ComputeAsync(files[0],CancellationToken.None); if(item.Files==files && item.Hash=="") item.Hash=hash; nextBeat=0; }
        catch(Exception) { item.Files=null; }
    }

    private void NextTick()
    {
        RefreshWaiting();
        if(startAfter!="" && ready && BothReady && (MatchKind=="Exact Match" || guests.Values.Any(StaysOut)) && (identity==startAfter || Manifest==startAfter) && host)
        {
            startAfter="";
            Intent("play");
        }
        if(WaitingCard.IsVisible || !HasPlaylist || !prefs.UpNext || cancelledNext || Following is not {} next) { NextCard.IsVisible=false; countdown=0; return; }
        if(peer!=null && queueId=="" && next is {Hash:"",Checking:false,Files:not null}) _=CheckNext(next);
        if(!timelineOnly && prefs.PrefetchNextQueueItem && peer!=null && host && epoch!="" && ready && BothReady && running && !holding && scheduled==null && player.IsPlaying && player.Time>=5000 &&
           next.Files is {Length:>0} && next.Hash.Length==64 && !PartnerHas(currentIndex+1) &&
           prefetchedNextHash!=next.Hash && transfer.State is "idle" or "sent" or "received" && CanSendFollowing(next))
        {
            prefetchedNextHash=next.Hash;
            _ = SendFollowing();
        }
        if(player.State==VLCState.Ended && !atEnd) { atEnd=true; SavePlayback(); }
        if(player.IsPlaying && Duration-player.Time>1500) atEnd=false;
        var remainingMs=Duration-player.Time;
        var threshold=(Duration>1200000?prefs.LongSeconds:prefs.ShortSeconds)*1000L;
        var chapter=Bar.Timeline.Chapters.LastOrDefault(c=>c.Time<=player.Time);
        var credits=chapter.Time>=Duration*.85 && chapter.Name!=null &&
            System.Text.RegularExpressions.Regex.IsMatch(chapter.Name,@"\b(credits|outro|ending)\b",System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        var show=atEnd || Duration>0 && (credits || remainingMs<=threshold) && (player.IsPlaying || NextCard.IsVisible);
        NextCard.IsVisible=show;
        var auto=CanAdvance && (peer==null || (host?guests.Values.All(g=>StaysOut(g) || g.Media?.Binge==true):remoteBinge)) && (atEnd || player.IsPlaying && (credits || Duration>threshold));
        if(!show || !auto) countdown=0;
        if(!show) return;
        var info=Episode.Parse(next.Name);
        var nextLabel = info.Token!="" ? info.Token+(info.Series==""?"":" — "+info.Series) : Display(next.Name);
        NextTitle.Text=T("playlist.upNext",("title",nextLabel));
        NextNow.IsEnabled=CanControl && EpisodeFlow.MayAdvance(next.Available,host,CanAdvance); NextCancel.IsEnabled=CanControl;
        var status=EpisodeStatus(currentIndex+1);
        SendNext.IsVisible = CanSendFollowing(next);
        NextRelay.IsVisible = NeedsNextRelay(next);
        NextStatus.Text = FollowingStatus(next, status);
        NextProgress.IsVisible=auto;
        if(!auto) return;
        if(countdown==0) countdown=Now+10000;
        NextProgress.Value=Math.Clamp((countdown-Now)/100d,0,100);
        NextStatus.Text+=$" · {Math.Max(0,(countdown-Now+999)/1000)} s";
        if(Now>=countdown && (peer==null || host)) RequestAdvance();
    }

    // A guest's own Next/Select click may be acknowledged during playback.
    // Unsolicited advances wait for the host's new media frame and local EOF.
    private (string Key, long Until) requestedEpisode;
    private bool AcceptEpisodeChange(string key) =>
        EpisodeFlow.CanAcceptSwitch(player.IsPlaying, scheduled != null,
            requestedEpisode.Key == key && Now <= requestedEpisode.Until);

    private void RequestAdvance()
    {
        if (!CanControl || !HasPlaylist || operations.Busy || Following is not { Available: true }) return;
        if (!CanAdvance)
        {
            if (peer == null) Advance();
            else if (host) LoadWaiting(currentIndex + 1);
            else Notice(EpisodeStatus(currentIndex + 1));
            return;
        }
        if (!host && peer != null) requestedEpisode = (NextKey, Now + 5000);
        if(peer!=null) Send(new(host?"advance":"nextrequest",Hash:identity,NextKey:NextKey));
        if(peer==null || host) Advance();
    }

    private void Advance()
    {
        var item=Following!;
        currentIndex++;
        ResetNext();
        BroadcastPlaylistIfHost();
        OpenQueued(item,true);
        RefreshPlaylistUi();
    }

    private void OpenQueued(QueueItem item,bool play)
    {
        if (!string.IsNullOrEmpty(item.Url))
        {
            if (!host && peer != null)
            {
                ReleasePreview();
                ForgetRemote();
            }
            if (!item.FromOthers && WebSite.From(item.Url) is { } own) roomSites.Remember(own, true);
            WithSite(item.Url, () =>
            {
                ReleasePreview();
                if (play && peer == null) playOnLoad = true;
                else if (play && host) startAfter = item.Hash;
                _ = OpenUrlFromSourceAsync(item.Url, item.Name, item.DurationMs, broadcastRoom: peer != null && host);
            });
            return;
        }
        try
        {
            ReleasePreview();
            if (!host && peer != null) ForgetRemote();
            if(item.Files is {} files)
            {
                var isLocal=queueId=="" && item.AdditionId=="";
                var subs=isLocal
                    ? Sidecar.Find(files[0]).Select(s=>s.Path).ToArray()
                    : files.Skip(1).Where(p=>SubtitleExtensions.Contains(Path.GetExtension(p),StringComparer.OrdinalIgnoreCase)).ToArray();
                var audios=isLocal
                    ? Sidecar.FindAudio(files[0]).Select(a=>a.Path).ToArray()
                    : files.Skip(1).Where(Sidecar.IsAudio).ToArray();
                LoadVideo(files[0],subs,audios:audios);
            }
            else if(item.Early is {} data) PreviewChanged(data, opening: true);
            if(play && peer==null) playOnLoad=true;
            else if(play && host) startAfter=item.AdditionManifest != "" ? item.AdditionManifest : item.Hash;
        }
        catch(Exception) { PauseRoom(); Notice(T("errors.episodeUnavailable")); }
    }
}
