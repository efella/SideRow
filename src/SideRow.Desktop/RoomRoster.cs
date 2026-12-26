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
        public int Offset;
    }
    readonly Dictionary<string,Guest> guests=[];
    Member[] members=[];
    string selfId="",approvalId="",approvalName="";
    bool hostOnly;
    bool Group=>members.Length>2;
    bool CanControl=>host || !hostOnly;
    string ReadySummary=>$"{members.Count(x=>x.Ready)}/{members.Length} Ready"+(members.All(x=>x.Ready)?" ✓":"");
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
        Permissions.IsEnabled=host;
        Permissions.IsChecked=hostOnly;
        SyncRoomOptionsUi();
        RefreshSecurityControlsUi();
        Participants.IsVisible=list.Length>1;
        if(list.SequenceEqual(members)) return;
        members=list;
        OnDiscordMembersChanged();
        Participants.Header=ReadySummary+"  ·  Participants";
        RenderMembers();
        UpdateReadyCheckUi();
        UpdateShareSubtitleUi();
        RefreshPlaylistUi();
    }
    void RenderMembers()
    {
        MemberRows.Children.Clear();
        foreach(var m in members)
        {
            var row=new DockPanel();
            if(host && m.Role=="guest")
            {
                var kick=new Button{Content="Kick",Focusable=false};
                kick.Click+=(_,_)=>Kick(m.PeerId);
                DockPanel.SetDock(kick,Dock.Right);
                row.Children.Add(kick);
            }
            var readyBadge = ReadyBadgeForMember(m.PeerId);
            var away = guests.TryGetValue(m.PeerId,out var guest) && guest.Gone;
            var link = away ? Localization.Loc.Instance["room.reconnecting"] : $"{(routes.TryGetValue(m.PeerId,out var state)?RouteName(state)+" · ":"")}{m.RttMs} ms RTT · {m.OffsetMs:+0;-0;0} ms";
            row.Children.Add(new TextBlock{Text=$"{m.Name} · {(m.Role=="host"?"Host":m.MatchTier)}{(m.Ready?" ✓":"")}{readyBadge}\n{link}"+(m.TransferProgress>0?$" · {m.TransferProgress}%":""),
                TextTrimming=TextTrimming.CharacterEllipsis,FontSize=12});
            MemberRows.Children.Add(row);
        }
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
            stats[id]=new {ready=matched,matchTier=Tier(g),rttMs=g.Clock.Ping,offsetMs=g.Offset,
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
        if(Matched(g)) g.Admitted=true;
        return guests.Keys.First()==f.FromId;
    }
}
