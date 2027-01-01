using LibVLCSharp.Shared;
using static SideRow.Desktop.TimelineSync;

namespace SideRow.Desktop;

public partial class MainWindow
{
    private sealed record PreviewInfo(string Id,string Url,string Hash,long Size,long Prefix,long[][] Ranges,
        bool Blocked,string[] Subs,int Index=-1);
    private PreviewInfo? preview, pendingPreview;
    private bool previewComplete, holding, holdRequested;
    private long heldPosition, previewOpened, requestedAt, blockedSince;
    private int requestedThreshold;
    private double bufferSeconds;

    private void PreviewChanged(PreviewInfo data, bool opening = false)
    {
        if (data.Id != transfer.Id || transfer.Sender || requestedThreshold is <=0 or >=100 ||
            data.Hash.Length!=64 || data.Size<=0 || data.Prefix*100<data.Size*requestedThreshold ||
            !Uri.TryCreate(data.Url,UriKind.Absolute,out var uri) || uri.Scheme!="http" ||
            uri.Host!="127.0.0.1" || uri.IsDefaultPort) return;
        if(data.Index>=0)
        {
            var entry = Addition(data.Id, data.Index) ??
                (data.Id == queueId && data.Index < queue.Length ? queue[data.Index] : null);
            if (entry == null || entry.Files != null) return;
            if (entry.Early == null) nextBeat = 0;
            entry.Early = data;
            if (!opening && preview?.Index != data.Index) return;
        }
        if (preview?.Id == data.Id && preview.Index==data.Index)
        {
            preview=data;
            if (!data.Blocked) blockedSince=0;
            else if (blockedSince==0) blockedSince=Now;
            return;
        }
        if (!opening)
        {
            if (data.Index < 0) pendingPreview = data;
            return;
        }
        pendingPreview = null;
        // Tiny files may cross the threshold on the very last chunk.
        if (data.Prefix==data.Size) return;
        ReleasePreview();
        if(data.Index<0)
        {
            ResetNext();
            pendingSeason=null;
            PendingSeasonButton.IsVisible=false;
            queue=[];
            queueId="";
            currentIndex=-1;
        }
        preview=data;
        previewOpened=Now;
        try
        {
            LoadVideo(data.Url,data.Subs,data);
            UpdateEarlyNotice();
        }
        catch (Exception) { EndPreview(); }
    }

    private void ReleasePreview()
    {
        if(preview!=null) peer?.Send(new {op="transfer",action="release",id=preview.Id,index=preview.Index});
        preview=null;
        previewComplete=holdRequested=false;
        blockedSince=0;
    }

    private void EndPreview()
    {
        operations.ChangeMedia();
        browser.Cancel();
        PauseRoom();
        ReleasePreview();
        identity="";
        Send(new("media"));
        SetLoaded(false);
        StopVideo();
        Video.IsVisible=false;
        EmptyState.IsVisible=true;
        Title="SideRow";
        requestedThreshold=0;
        OpenTransferSection();
        Banner(T("player.earlyEnded"));
        discordLastKnownDuration=0;
        NotifyDiscordPresence();
    }

    private void Hint(long position)
    {
        if (preview==null || previewComplete || Duration<=0) return;
        peer?.Send(new {op="transfer",action="seek",id=preview.Id,index=preview.Index,fraction=(double)position/Duration});
    }

    private sealed record GuestRanges(string PeerId,string Hash="",long Size=0,long[][]? Ranges=null);

    /// <summary>A guest's engine said what it has downloaded. Without ranges, the download is over.</summary>
    private void ShowGuestRanges(GuestRanges data)
    {
        if (!host || !guests.TryGetValue(data.PeerId,out var guest)) return;
        if (data.Ranges==null) guest.Has.Clear();
        else if (new SafeSeek.Have(data.Size,data.Ranges) is {IsValid:true} has) guest.Has[data.Hash]=has;
    }

    /// <summary>For the host's timeline. Null when nobody is downloading, or when someone is and can't say how far.</summary>
    private (double Start,double End)[]? EveryoneHas()
    {
        if (!host || epoch=="" || Duration<=0) return null;
        var people=new List<SafeSeek.Have>();
        if (preview!=null && !previewComplete) people.Add(new(preview.Size,preview.Ranges));
        var hash=Manifest;
        foreach (var (id,guest) in guests)
        {
            if (guest.Gone || StaysOut(guest)) continue;
            if (hash!="" && guest.Has.TryGetValue(hash,out var has)) people.Add(has);
            // SideRow 1.1 doesn't send this. A mark that leaves someone out would be wrong.
            else if (Matched(guest) && members.Any(m=>m.PeerId==id && m.TransferProgress is >0 and <100)) return null;
        }
        if (people.All(p=>p.Ranges is [[0,var end]] && end==p.Size)) return null;
        return SafeSeek.Everyone(people,Duration);
    }

    private void CheckBuffer(long now)
    {
        if (preview==null || epoch=="" || closed) return;
        if (player.State==VLCState.Error || (Duration==0 && now-previewOpened>20000 && !ready))
        {
            EndPreview();
            return;
        }
        if(!ready || Duration<=0) return;
        // Byte/time conversion is an estimate. A blocked demuxer read overrides the estimate.
        var position=holding ? heldPosition : scheduled?.Position ?? mediaPosition;
        long offset=(long)((double)position/Duration*preview.Size);
        var range=preview.Ranges.FirstOrDefault(r=>r[0]<=offset && r[1]>offset);
        bool toEnd=previewComplete || range?[1]==preview.Size;
        bufferSeconds=toEnd ? (Duration-position)/(1000*baseRate) :
            range==null ? 0 : (range[1]-offset)/(double)preview.Size*Duration/(1000*baseRate);
        bool blocked=!previewComplete && preview.Blocked && blockedSince>0 && now-blockedSince>500
            && !holding && scheduled==null && now>settle && now-lastProgress>1200;
        // HTTP prefetch often reaches a hole while VLC still has many seconds queued.
        // Only a stalled clock or a low playable range is a reason to interrupt both players.
        bool low=blocked || (!toEnd && bufferSeconds<10);
        bool filled=toEnd || (!preview.Blocked && bufferSeconds>=Math.Max(12,Math.Min(30,Duration/1000d*requestedThreshold/100)));
        if (holding && filled && (!holdRequested || now-requestedAt>500))
        {
            holdRequested=true;
            requestedAt=now;
            Intent("refill");
        }
        else if (running && !holding && low && (!holdRequested || now-requestedAt>500))
        {
            holdRequested=true;
            requestedAt=now;
            player.SetPause(true);
            Hint(position);
            Intent("hold",position);
        }
    }
}
