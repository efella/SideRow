using Avalonia.Controls;
using static SideRow.Desktop.TimelineSync;

namespace SideRow.Desktop;

public partial class MainWindow
{
    private bool IsSeries=>loaded && currentIndex>=0 && currentIndex<queue.Length && Episode.Parse(MediaName).Number!=null;
    private string remotePackage="",remoteAvailable="";
    private int remoteCurrent=-1,remotePercent;
    private QueueItem[]? scopes;
    private int scopeIndex=-1;
    private bool choosing;
    private long[] episodeSizes = [];
    private string[] episodeLabels = [];
    private CheckBox[] choices = [];
    private EpisodeSelection selection = new([], 0);
    private const int CustomScope = 1, WholeScope = 2;
    private long indexAt;
    private string Availability()=>queueId!="" ? string.Concat(queue.Select(x=>x.Available?'1':'0')) :
        string.Join(",",queue.Where(x=>x.Available && x.Hash.Length==64).Take(120).Select(x=>x.Hash));

    private void SetupSeries()
    {
        SetupDrawer();
        Scope.SelectionChanged+=(_,_)=>{
            if(choosing) return;
            RangePicker.IsVisible=false;
            if (Scope.SelectedIndex == CustomScope && choices.Length == 0) BuildChoices();
            ScopeLabel();
        };
        NextFour.Click += (_, _) => SelectCount(4);
        FewerEpisodes.Click += (_, _) => SelectCount(selection.Indices.Length - 1);
        MoreEpisodes.Click += (_, _) => SelectCount(selection.Indices.Length + 1);
        ClearEpisodes.Click += (_, _) => SelectCount(0);
        RangeButton.Click+=(_,_)=>{RangePicker.IsVisible=!RangePicker.IsVisible;ScopeLabel();};
        FirstEpisode.SelectionChanged+=(_,_)=>ScopeLabel();
        LastEpisode.SelectionChanged+=(_,_)=>ScopeLabel();
        OfferButton.Click+=async (_,_)=>{
            if (!OfferButton.IsEnabled || (Group && !host)) return;
            if (IsSeries && ScopePanel.IsVisible && Scope.SelectedIndex == CustomScope)
            {
                if (!selection.CanSend || selection.Indices.Any(i => queue[i].Files == null)) return;
                var paths = selection.Indices.Select(i => queue[i].Files![0]).ToArray();
                if (currentIndex != selection.Indices[0]) SwitchHere(selection.Indices[0], false);
                pendingSeason = new(paths, 0, prefs.PreferredOnly);
                await OfferSeason();
            }
            else if(IsSeries && ScopePanel.IsVisible && Scope.SelectedIndex==WholeScope)
            {
                var (a,b)=SelectedRange();
                if(a<0 || b<a || b>=queue.Length || queue[a..(b+1)].Any(item=>item.Files==null)) return;
                int start=currentIndex>=a && currentIndex<=b?currentIndex:a;
                var range=new Selection(queue[a..(b+1)].Select(item=>item.Files![0]).ToArray(),start-a,prefs.PreferredOnly);
                if(start!=currentIndex) SwitchHere(start,false);
                pendingSeason=range;
                await OfferSeason();
            }
            else OfferMovie();
        };
    }

    private void BuildChoices()
    {
        choices = new CheckBox[queue.Length];
        for (int i = 0; i < choices.Length; i++)
        {
            var box = choices[i] = new CheckBox { IsEnabled = queue[i].Files != null && episodeSizes[i] > 0 };
            ToolTip.SetTip(box, queue[i].Name);
            box.Content = EpisodeChoiceLabel(i);
            box.IsCheckedChanged += (_, _) => { if (!choosing) RefreshSelection(); };
            EpisodeChoices.Children.Add(box);
        }
        SelectCount(4);
    }

    private string EpisodeChoiceLabel(int i) =>
        $"{episodeLabels[i]}   ·   {Bytes(episodeSizes[i])}" +
        (PartnerHas(i) ? $"   ✓ {T("room.ready")}" : choices[i].IsEnabled ? "" : $"   {T("playlist.unavailable")}");

    private void SelectCount(int count)
    {
        choosing = true;
        var indices = EpisodeSelection.Next(episodeSizes, currentIndex, count).Indices.ToHashSet();
        for (int i = 0; i < choices.Length; i++)
            choices[i].IsChecked = choices[i].IsEnabled && indices.Contains(i);
        choosing = false;
        RefreshSelection();
    }

    private void RefreshSelection()
    {
        selection = EpisodeSelection.From(episodeSizes,
            Enumerable.Range(0, choices.Length).Where(i => choices[i].IsChecked == true));
        var indices = selection.Indices;
        int count = indices.Length;
        EpisodeCount.Text = count.ToString();
        FewerEpisodes.IsEnabled = count > 0;
        MoreEpisodes.IsEnabled = count < Math.Min(128, queue.Length - currentIndex);
        var span = selection.Contiguous && count > 1
            ? $"{episodeLabels[indices[0]]}–{episodeLabels[indices[^1]]} · " : "";
        SelectionSummary.Text = count == 0 ? T("transfer.chooseAtLeastOne") :
            !selection.CanSend ? T("transfer.limitSelection") :
            T("transfer.selectedCount", ("count", count), ("details", span + Bytes(selection.Bytes)));
        ScopeLabel();
    }

    private (int,int) SelectedRange()=>RangePicker.IsVisible?(FirstEpisode.SelectedIndex,LastEpisode.SelectedIndex):(0,queue.Length-1);
    private void ScopeLabel()
    {
        if(choosing) return;
        bool whole=ScopePanel.IsVisible && Scope.SelectedIndex==WholeScope;
        EpisodePicker.IsVisible = ScopePanel.IsVisible && Scope.SelectedIndex == CustomScope;
        RangeButton.IsVisible=whole;
        if (EpisodePicker.IsVisible)
        {
            int count = selection.Indices.Length;
            OfferButton.Content = count == 1 ? T("transfer.sendOneSelected", ("size", Bytes(selection.Bytes))) : T("transfer.sendSelectedCount", ("count", count), ("size", Bytes(selection.Bytes)));
            OfferButton.IsEnabled = loaded && movie != "" && selection.CanSend;
            return;
        }
        var (a,b)=SelectedRange();
        OfferButton.Content=whole?T("transfer.sendSeasonCount", ("count", Math.Max(0,b-a+1))):IsSeries?T("transfer.sendEpisode"):T("transfer.sendMovie");
        OfferButton.IsEnabled=loaded && movie!="" && (!IsSeries || whole || Flow(currentIndex).CanSend) && (!whole || a>=0 && b>=a && b<queue.Length && b-a<128 && queue[a..(b+1)].All(i=>i.Files!=null));
    }

    private void UpdateSeriesUi()
    {
        bool series=IsSeries;
        bool idle=transfer.State is "idle" or "sent";
        foreach(var bar in new[]{Bar,Hud})
        {
            bar.EpisodesButton.IsVisible=series;
            bar.NextEpisodeButton.IsVisible=series && Following!=null;
            if(series && Following!=null)
            {
                var ep=Episode.Parse(Following.Name);
                var status=EpisodeStatus(currentIndex+1);
                ToolTip.SetTip(bar.NextEpisodeButton,$"{T("player.nextEpisode")} · {ep.Token} · {ep.Series}  {status}");
            }
        }
        if(EpisodeDrawer.IsVisible) RefreshDrawer();
        RefreshTransferContext();
        if(!HasPlaylist) NextCard.IsVisible=false;
        if(!IsSeries) PendingSeasonButton.IsVisible=false;
        ScopePanel.IsVisible=idle && series && queue.Length>1;
        if(scopes!=queue || scopeIndex!=currentIndex)
        {
            scopes=queue;
            scopeIndex=currentIndex;
            choices = [];
            EpisodeChoices.Children.Clear();
            selection = new([], 0);
            choosing=true;
            RangePicker.IsVisible=false;
            if(series)
            {
                var labels=queue.Select(x=>Episode.Parse(x.Name).Token).ToArray();
                var sizes=queue.Select(x=>{
                    try {return x.Files==null?x.Early?.Size??0:new FileInfo(x.Files[0]).Length;}
                    catch(IOException){return 0L;}
                    catch(UnauthorizedAccessException){return 0L;}
                }).ToArray();
                episodeSizes = sizes;
                episodeLabels = labels;
                Scope.ItemsSource=new[]{T("transfer.scopeEpisode", ("details", $"{labels[currentIndex]} · {Bytes(sizes[currentIndex])}")),
                    T("playlist.chooseEpisodes"),
                    T("transfer.scopeSeason", ("count", queue.Length), ("size", sizes.Contains(0)?"…":Bytes(sizes.Sum())))};
                Scope.SelectedIndex=0;
                FirstEpisode.ItemsSource=LastEpisode.ItemsSource=labels;
                FirstEpisode.SelectedIndex=0;
                LastEpisode.SelectedIndex=queue.Length-1;
            }
            choosing=false;
        }
        if(idle) {ScopeLabel(); OfferButton.IsVisible=!Group || host;}
        if (EpisodePicker.IsVisible && Inspector.IsVisible)
        {
            for (int i = 0; i < choices.Length; i++)
            {
                string text = EpisodeChoiceLabel(i);
                if (choices[i].Content as string != text) choices[i].Content = text;
            }
        }
        if(series && peer!=null && queueId=="" && Now>=indexAt)
        {
            indexAt=Now+250;
            var item=queue.FirstOrDefault(e=>e is {Checking:false,Files:not null,Hash:""});
            if(item!=null) _=CheckNext(item);
        }
    }

    private bool PartnerHas(int i)
    {
        if((uint)i>=queue.Length || epoch=="") return false;
        if(Group) return members.Where(m=>m.PeerId!=selfId).All(m=>HasEpisode(m,i));
        if(i==currentIndex && ready && MatchKind=="Exact Match") return true;
        if(i==currentIndex+1 && queue[i].Hash.Length==64 && remoteNext==queue[i].Hash) return true;
        if(queueId!="" && remotePackage==queueId) return i<remoteAvailable.Length && remoteAvailable[i]=='1';
        return queue[i].Hash.Length==64 && remoteAvailable.Split(',').Contains(queue[i].Hash);
    }

    private readonly HashSet<string> sentVideos = new(OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    private EpisodeFlow Flow(int index)
    {
        var item = queue[index];
        var path = item.Files?.FirstOrDefault();
        var addition = transfer.Id != "" && item.AdditionId == transfer.Id;
        var batch = transfer.Id != "" && queueId == transfer.Id;
        var sending = path != null && pendingVideos.Contains(path, sentVideos.Comparer);
        var linked = addition || batch || sending;
        var slot = addition ? 0 : index;
        var single = linked && transfer.Count <= 1;
        var current = single || slot == transfer.Current;
        var remote = transfer.Sender && batch && remotePackage == queueId && remoteCurrent == slot;
        int? progress = null;
        if (linked && (current || remote) && transfer.State is "moving" or "paused" or "checking")
            progress = remote ? remotePercent : transfer.Count <= 1
                ? (int)(100d * transfer.Done / Math.Max(1, transfer.Total)) : transfer.EpisodePercent;
        var available = item.Available && PartnerHas(index);
        var verified = available && (progress == null || progress >= 100) && item.Early == null;
        var completed = path != null && !Group && sentVideos.Contains(path);
        return EpisodeFlow.Resolve(verified, completed, item.Early != null || available, linked, progress);
    }

    private string EpisodeStatus(int i)
    {
        if ((uint)i >= queue.Length) return "";
        if (peer == null) return queue[i].Available ? "" : T("playlist.unavailable");
        if (!InRoom) return T("room.waiting");
        var flow = Flow(i);
        return flow.Stage switch
        {
            EpisodeStage.Verified => Group ? T("playlist.everyoneReadyCheck") : T("playlist.readyInRoom"),
            EpisodeStage.Completed => T("playlist.sentWaiting"),
            EpisodeStage.EarlyStartReady => T("playlist.earlyStartReady"),
            EpisodeStage.Transferring => T(transfer.State=="paused"?"playlist.pausedPercent":transfer.Sender?"playlist.sendingPercent":"playlist.receivingPercent",("percent",flow.Percent)),
            EpisodeStage.Queued => T("playlist.queued"),
            _ when Group => T("playlist.peersReadyCount", ("ready", members.Count(m => m.PeerId != selfId && HasEpisode(m, i))), ("total", members.Length-1)),
            _ => T("playlist.notSent")
        };
    }

    /// <summary>The other person does not have this episode, and it can be sent from here.</summary>
    private bool OffersEpisode(int i) => (uint)i < queue.Length && InRoom && !Group && queue[i].Files != null &&
        Flow(i).Stage is not (EpisodeStage.Verified or EpisodeStage.Completed or EpisodeStage.EarlyStartReady or EpisodeStage.Transferring or EpisodeStage.Queued);

    private void NavigateEpisode(int delta)
    {
        if (!CanControl || operations.Busy || !IsSeries || delta == 0) return;
        var nextIndex = currentIndex + delta;
        if ((uint)nextIndex < queue.Length)
        {
            SelectEpisode(nextIndex);
            return;
        }
        if (peer == null && detectedSeasons.Length >= 2 && activeSeasonIndex >= 0)
        {
            var adjSeason = activeSeasonIndex + Math.Sign(delta);
            if ((uint)adjSeason < detectedSeasons.Length && detectedSeasons[adjSeason].VideoPaths.Length > 0)
            {
                var epIdx = delta > 0 ? 0 : detectedSeasons[adjSeason].VideoPaths.Length - 1;
                SwitchToSeasonEpisode(adjSeason, epIdx);
            }
        }
    }

    private async void SelectEpisode(int i)
    {
        if(!CanControl || operations.Busy || !HasPlaylist || (uint)i>=queue.Length) return;
        if(i==currentIndex)
        {
            HideDrawer();
            if(OffersEpisode(i)) {ShowInspector(0);OfferMovie();}
            return;
        }
        var item=queue[i];
        if(!item.Available) { Notice(EpisodeStatus(i));return; }
        if(peer==null) { SwitchHere(i,true); return; }
        if(host && !PartnerHas(i) && !Flow(i).CanSend)
        {
            LoadWaiting(i);
            return;
        }
        if(!PartnerHas(i))
        {
            if(!OffersEpisode(i) || item.Files==null || transfer.State is not ("idle" or "sent" or "received"))
            { Notice(EpisodeStatus(i));return; }
            if(transfer.State=="received") ShowTransfer(new());
            SwitchHere(i,false);
            ShowInspector(0);
            await Task.Yield();
            if((uint)i<queue.Length && queue[i]==item && currentIndex==i && movie==item.Files[0]) OfferMovie();
            return;
        }
        if(!ready || !BothReady || item.Hash.Length!=64) {Notice(T("room.waitingForEveryone"));return;}
        if (!host) requestedEpisode = (item.Hash, Now + 5000);
        Send(new(host?"switch":"select",Hash:identity,NextKey:item.Hash,Current:i));
        if(host) SwitchHere(i,true);
    }

    private void HandleSwitch(Frame f)
    {
        if(f.NextKey is not {Length:64} || !HasPlaylist) return;
        var i=f.Current;
        if((uint)i>=queue.Length || queue[i].Hash!=f.NextKey) i=Array.FindIndex(queue,x=>x.Hash==f.NextKey);
        if(i<0 || i==currentIndex || !queue[i].Available) return;
        if(host && f.Type=="select") SelectEpisode(i);
        else if(!host && f.Type=="switch" && AcceptEpisodeChange(f.NextKey)) SwitchHere(i,true);
    }

    private void SwitchHere(int i,bool play)
    {
        HideDrawer();
        currentIndex=i;
        ResetNext();
        BroadcastPlaylistIfHost();
        OpenQueued(queue[i],play);
        RefreshPlaylistUi();
    }
}
