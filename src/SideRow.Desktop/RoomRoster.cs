using SideRow.Desktop.Localization;
using Avalonia.Controls;
using Avalonia.Media;
using System.Text.Json;
using static SideRow.Desktop.TimelineSync;

namespace SideRow.Desktop;

public partial class MainWindow
{
    sealed record Member(string PeerId,string Name,string Role,bool Ready,string MatchTier,long RttMs,int OffsetMs,int TransferProgress,string Available="");
    // Each authenticated guest owns an independent sequence space and clock.
    sealed class Guest
    {
        public TimelineSync Clock=new();
        public Frame? Media;
        public long Sequence, Heard=Now, ClockFrom;
        public readonly ReconnectGrace Link=new();
        // Gone: the connection closed, but the guest may still come back.
        public bool Gone, Kicked;
        // A late joiner participates in playback gating only after matching.
        public bool Admitted, Buffering;
        // The video this guest chose not to open.
        public string Declined="";
        public int Offset;
        // What this guest has of each video it is still downloading, by the video's hash.
        public readonly Dictionary<string,SafeSeek.Have> Has=[];
    }
    readonly Dictionary<string,Guest> guests=[];
    Member[] members=[];
    string selfId="",approvalId="",approvalName="";
    bool hostOnly;
    bool Group=>members.Length>2;
    bool CanControl=>host || !hostOnly;
    /// <summary>Everyone who watches. Someone who stays without the video isn't missing.</summary>
    Member[] Watching=>members.Where(x=>x.MatchTier!=StayOut.Tier).ToArray();
    string ReadySummary=>T("room.readySummary",("ready",Watching.Count(x=>x.Ready)),("total",Watching.Length))+(Watching.All(x=>x.Ready)?" ✓":"");
    void Decide(string op)
    {
        if(approvalId=="") return;
        peer?.Send(new {op,peerId=approvalId});
        approvalId="";
        AcceptButton.IsVisible=DeclineButton.IsVisible=false;
        SyncRoomPromptActions();
    }
    void ShowMembers(JsonElement value)
    {
        var list=value.GetProperty("members").Deserialize<Member[]>(JsonSerializerOptions.Web);
        if(list is not {Length:>0 and <=16} || list.Any(m=>m?.PeerId is not {Length:64} || m.Name is not {Length:<=64} || m.Available==null)) return;
        // During a short interruption the list stays as it was, so names and Kick remain in place.
        if(!host && link.Waiting && list.Length<members.Length) return;
        if(host) list=[..list,..members.Where(m=>guests.TryGetValue(m.PeerId,out var g) && g.Gone && list.All(x=>x.PeerId!=m.PeerId))];
        hostOnly=value.GetProperty("hostOnly").GetBoolean();
        if (value.TryGetProperty("timelineOnly", out var toEl))
            timelineOnly = toEl.GetBoolean();
        if (value.TryGetProperty("roomLocked", out var rlEl))
            roomLocked = rlEl.GetBoolean();
        Permissions.IsVisible=host;
        Permissions.IsChecked=!hostOnly;
        ShowPermissions();
        SyncRoomOptionsUi();
        RefreshSecurityControlsUi();
        Participants.IsVisible=list.Length>1;
        if(list.SequenceEqual(members)) return;
        members=list;
        OnDiscordMembersChanged();
        RenderMembers();
        UpdateReadyCheckUi();
        UpdateShareSubtitleUi();
        RefreshPlaylistUi();
    }
    void ShowPermissions()=>PermissionsText.Text=T(host || !hostOnly?"room.everyoneCanControl":"room.hostOnlyNotice");
    static string TierName(string tier)=>T(tier switch {"Exact Match"=>"room.exactMatch","Compatible"=>"room.compatible","Mismatch"=>"room.mismatch",StayOut.Tier=>"room.withoutVideo",_=>"room.waiting"});
    static IBrush TierBrush(string tier)=>tier switch {"Exact Match"=>Brushes.MediumSeaGreen,"Compatible"=>Brushes.Goldenrod,"Mismatch"=>Brushes.IndianRed,_=>Brushes.Gray};
    readonly Dictionary<string,MemberRow> memberRows=[];
    void RenderMembers()
    {
        var everyone=members.Length>0 && Watching.All(x=>x.Ready);
        ReadyPillText.Text=ReadySummary;
        ReadyPillText.Foreground=everyone?Brush.Parse("#8FDCB0"):Brush.Parse("#C6CAD1");
        ReadyPill.Background=Brush.Parse(everyone?"#1F3A2B":"#2C2C32");
        ShowPermissions();
        foreach(var id in memberRows.Keys.Except(members.Select(m=>m.PeerId)).ToArray())
        {
            MemberRows.Children.Remove(memberRows[id]);
            memberRows.Remove(id);
        }
        for(var i=0;i<members.Length;i++)
        {
            var m=members[i];
            if(!memberRows.TryGetValue(m.PeerId,out var row))
            {
                Action? remove=host && m.Role=="guest"?()=>Kick(m.PeerId):null;
                memberRows[m.PeerId]=row=new MemberRow(m.Role=="host",remove,m.PeerId==selfId?EditName:null);
            }
            if(i>=MemberRows.Children.Count || MemberRows.Children[i]!=row)
            {
                MemberRows.Children.Remove(row);
                MemberRows.Children.Insert(Math.Min(i,MemberRows.Children.Count),row);
            }
            row.Show(Describe(m));
        }
    }
    MemberView Describe(Member m)
    {
        var self=m.PeerId==selfId;
        var away=guests.TryGetValue(m.PeerId,out var guest) && guest.Gone || !host && m.Role=="host" && link.Waiting;
        var tag=string.Join(" · ",new[]{m.Role=="host"?T("room.host"):"",self?T("room.you"):""}.Where(x=>x!=""));
        // Everyone's file is compared with the host's.
        var (status,color)=away?(T("room.reconnecting"),Brushes.Goldenrod):
            m.Role=="host"?(T(m.Ready?"room.videoOpen":"room.noVideo"),m.Ready?Brushes.MediumSeaGreen:Brushes.Gray):
            timelineOnly?(T(m.Ready?"room.videoOpen":"room.noVideo"),m.Ready?Brushes.MediumSeaGreen:Brushes.Gray):
            (TierName(m.MatchTier),TierBrush(m.MatchTier));
        var details=new List<string>();
        if(!self && !away)
        {
            // The host's own row has no ping. For a guest it is the connection to the host.
            var path=!host && m.Role=="host"?route:routes.GetValueOrDefault(m.PeerId,"");
            var ping=!host && m.Role=="host"?clock.Ping:m.RttMs;
            if(path!="") details.Add(RouteName(path));
            if(ping>0) details.Add($"{ping} ms");
        }
        if(m.OffsetMs!=0) details.Add(T("room.memberOffset",("ms",$"{m.OffsetMs:+0;-0;0}")));
        if(m.TransferProgress is >0 and <100) details.Add(T("playlist.receivingPercent",("percent",m.TransferProgress)));
        var answer=ReadyReply(m.PeerId);
        return new(m.Name,tag,status,color,Loc.Instance.Mark(string.Join(" · ",details)),
            answer switch {null=>"",ReadyReplyState.Ready=>T("room.ready"),ReadyReplyState.NotYet=>T("room.notYet"),_=>T("room.waiting")},
            answer switch {ReadyReplyState.Ready=>Brushes.MediumSeaGreen,ReadyReplyState.NotYet=>Brushes.IndianRed,_=>Brushes.Goldenrod});
    }
    void EditName(Button anchor)
    {
        var box=new TextBox{Text=prefs.DisplayName,MaxLength=32,Width=190,FontFamily=FontFamily.Default};
        var save=new Button{Content=T("app.save"),Classes={"primary"}};
        var flyout=new Flyout{Content=new StackPanel{Spacing=8,Children={
            new TextBlock{Text=T("room.yourName"),FontWeight=FontWeight.SemiBold},
            new StackPanel{Orientation=Avalonia.Layout.Orientation.Horizontal,Spacing=6,Children={box,save}}}}};
        void Save() { flyout.Hide(); SetDisplayName(box.Text); }
        save.Click+=(_,_)=>Save();
        box.KeyDown+=(_,e)=>{ if(e.Key==Avalonia.Input.Key.Enter) { e.Handled=true; Save(); } };
        flyout.Opened+=(_,_)=>{ box.Focus(); box.SelectAll(); };
        flyout.ShowAt(anchor);
    }
    string Tier(Guest g)
    {
        if (g.Media is not Frame m) return "Waiting";
        if (!EpisodeMatch(m.EpisodeToken)) return "Mismatch";
        return MediaIdentity.Match(Quick,m.QuickFingerprint,Manifest,m.ManifestId,Duration,m.Duration,fps,m.Fps);
    }
    bool Matched(Guest g)=> timelineOnly
        ? Duration > 0 && g.Media is { Duration: > 0 }
        : identity.Length==64 && Duration>0 && g.Media is {Hash.Length:64,Duration:>0} m &&
          (Tier(g) is "Exact Match" or "Compatible" || localOverride && m.Override && m.Target==identity);
    bool StaysOut(Guest g)=>g.Declined!="" && g.Declined==identity && !Matched(g);
    /// <summary>Kept while the guest loads the video after all, so the others go on watching until it matches.</summary>
    void NoteDeclined(string id,Guest g,string hash)
    {
        var before=StaysOut(g);
        if(hash!="") g.Declined=hash;
        else if(g.Declined!=identity || Matched(g)) g.Declined="";
        if(before || !StaysOut(g)) return;
        nextBeat=0;
        Notice(T("room.memberWithoutVideo",("name",members.FirstOrDefault(m=>m.PeerId==id)?.Name??T("room.guest"))));
    }
    bool HasEpisode(Guest guest,int i)
    {
        if(guest.Media is not Frame m) return false;
        if(i==currentIndex && Matched(guest) && Tier(guest)=="Exact Match") return true;
        if(i==currentIndex+1 && queue[i].Hash.Length==64 && m.NextKey==queue[i].Hash) return true;
        if(queueId!="" && m.Package==queueId) return i<m.Available.Length && m.Available[i]=='1';
        return queue[i].Hash.Length==64 && m.Available.Split(',').Contains(queue[i].Hash);
    }
    bool HasEpisode(Member m,int i)=>host && guests.TryGetValue(m.PeerId,out var g)?HasEpisode(g,i):
        i<m.Available.Length && m.Available[i]=='1';
    void PublishStats()
    {
        if(!host || selfId=="") return;
        var stats=new Dictionary<string,object>();
        stats[selfId]=new {ready=identity.Length==64 && Duration>0,matchTier="Host",available=string.Concat(queue.Take(128).Select(x=>x.Available?'1':'0'))};
        foreach(var (id,g) in guests)
        {
            if(g.Gone) continue;
            var matched=Matched(g);
            if(matched) g.Admitted=true;
            stats[id]=new {ready=matched,matchTier=StaysOut(g)?StayOut.Tier:Tier(g),rttMs=g.Clock.Ping,offsetMs=g.Offset,
                available=string.Concat(Enumerable.Range(0,Math.Min(128,queue.Length)).Select(i=>HasEpisode(g,i)?'1':'0'))};
        }
        peer?.Send(new {op="stats",stats});
    }
    void SendSnapshot(string id)
    {
        lastAvailability=null;
        Send(MediaFrame(),id);
        if(ready) Send(Snapshot("state") with {Action="snapshot",Holding=holding,At=scheduled?.At??Now,Position=scheduled?.Position??mediaPosition},id);
    }
    void Depart(string id)
    {
        Ack(id);
        chatRateLimiter.Remove(id);
        reactionRateLimiter.Remove(id);
        bool primary=guests.Keys.FirstOrDefault()==id;
        if(!guests.Remove(id,out var g)) return;
        if(members.Any(m=>m.PeerId==id)) { members=members.Where(m=>m.PeerId!=id).ToArray(); RenderMembers(); }
        OnGuestDepartedReadyCheck(id);
        UpdateReadyCheckUi();
        UpdateShareSubtitleUi();
        sentVideos.Clear();
        if(primary && guests.Count>0)
        {
            clock=guests.First().Value.Clock;
            if(guests.First().Value.Media is Frame m) ReceiveMedia(m,true);
        }
        if(guests.Count==1) offsetMs=guests.First().Value.Offset;
        if(g.Buffering && holding && !guests.Values.Any(x=>x.Buffering) && !holdRequested && guests.Count>0) Commit("refill",Role);
        nextBeat=0;
    }
    bool AcceptMedia(Frame f)
    {
        if(!guests.TryGetValue(f.FromId,out var g)) return false;
        if(f.Available=="-") f=f with {Available=g.Media?.Available??""};
        if(f.Hash!=g.Media?.Hash) g.Offset=0;
        g.Media=f;
        NoteDeclined(f.FromId,g,StayOut.Hash(f.Action));
        if(Matched(g)) g.Admitted=true;
        return guests.Keys.First()==f.FromId;
    }
}
