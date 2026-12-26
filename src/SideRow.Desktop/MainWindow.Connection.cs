using System.Text.Json;
using Avalonia.Media;
using SideRow.Desktop.Localization;
using static SideRow.Desktop.TimelineSync;

namespace SideRow.Desktop;

/// <summary>What happens when a room connection drops, and how the connection is shown.</summary>
public partial class MainWindow
{
    // The guest's link to the host. The host keeps one per guest instead, in Guest.Link.
    private readonly ReconnectGrace link = new();
    // Replies to pings sent before this were held up by an outage and would skew the clock.
    private long clockFrom;
    // The next host state is compared with what this player is already doing.
    private bool resync;
    private string route = "";
    private Dictionary<string, string> routes = [];

    /// <summary>Nobody else can be heard right now, but it has not been long enough to stop playback.</summary>
    private bool Reconnecting => host ? guests.Count > 0 && guests.Values.All(g => g.Link.Waiting) : link.Waiting;
    /// <summary>In a room, including during a short interruption.</summary>
    private bool InRoom => epoch != "" || Reconnecting;

    private void SetupHelpLinks()
    {
        RoomsHelpButton.Click += (_, _) => _ = OpenDocs(DocsLinks.RoomsAndCodes);
        RelayHelpButton.Click += (_, _) => _ = OpenDocs(DocsLinks.DirectVsRelay);
    }

    private async Task OpenDocs(string topic)
    {
        var url = DocsLinks.Url(topic, Loc.Instance.CurrentLanguage);
        bool opened;
        try { opened = await Launcher.LaunchUriAsync(url); }
        catch (Exception) { opened = false; }
        if (!opened && !closed) Notice(Loc.Instance.Format("help.openFailed", ("url", url)));
    }

    private void WatchLinks(long now)
    {
        if (!host)
        {
            if (epoch != "") link.Check(now, lastHeard);
            if (link.Expire(now)) LoseRoom();
            return;
        }
        foreach (var (id, guest) in guests.ToArray())
        {
            if (!guest.Gone) guest.Link.Check(now, guest.Heard);
            if (!guest.Link.Expire(now)) continue;
            if (guests.Count == 1) { LoseRoom(); return; }
            // The others keep watching.
            if (!guest.Gone) peer!.Send(new { op = "drop", peerId = id });
            var name = members.FirstOrDefault(m => m.PeerId == id)?.Name ?? Loc.Instance["room.guest"];
            Depart(id);
            Notice(Loc.Instance.Format("room.guestLostConnection", ("name", name)));
        }
    }

    /// <summary>The interruption was too long to hide.</summary>
    private void LoseRoom()
    {
        if (epoch != "") peer?.Send(new { op = "drop" });
        startAfter = remoteNext = "";
        if (loaded) ShowAction("lost");
        PauseRoom();
        epoch = "";
        foreach (var id in guests.Keys.ToArray()) Depart(id);
        CloseChatInput(restoreFocus: false);
        RefreshChatOverlay();
        UpdateShareSubtitleUi();
        UpdateReadyCheckUi();
        RoomStatus.IsVisible = true;
        RoomStatus.Text = Loc.Instance["room.reconnecting"];
        Banner(Loc.Instance["room.pausedReconnecting"]);
        NotifyDiscordPresence();
    }

    /// <summary>The last connection closed. Playback continues while someone may still come back.</summary>
    private void ConnectionClosed()
    {
        resumeReplacement = "";
        pauseAck?.TrySetResult(false);
        if (epoch == "") return;
        epoch = "";
        subtitleTransferActive = false;
        ResetReadyCheckState(broadcastCancel: false);
        if (!host) link.Drop(lastHeard);
        if (!Reconnecting) { RoomEmptied(); return; }
        RoomStatus.IsVisible = true;
        RoomStatus.Text = Loc.Instance["room.reconnecting"];
        UpdateShareSubtitleUi();
    }

    /// <summary>The host removed the only guest, so there is nobody to wait for.</summary>
    private void RoomEmptied()
    {
        startAfter = remoteNext = "";
        PauseRoom();
        CloseChatInput(restoreFocus: false);
        RefreshChatOverlay();
        UpdateShareSubtitleUi();
        RoomStatus.IsVisible = true;
        RoomStatus.Text = Loc.Instance["room.waitingForGuests"];
        Banner("");
        NotifyDiscordPresence();
    }

    /// <summary>Everyone kept playing through the gap, so nothing is reset except the new session's counters.</summary>
    private void ResumeSession(string session)
    {
        epoch = session;
        inSeq = outSeq = nextBeat = nextPing = 0;
        lastHeard = clockFrom = Now;
        lastAvailability = null;
        if (host) return;
        link.Recover();
        // The host kept its own count. Its next state, whatever the number, is the current one.
        revision = 0;
        resync = true;
        UpdateShareSubtitleUi();
    }

    private void GuestDropped(string id)
    {
        if (!host || !guests.TryGetValue(id, out var guest) || guest.Kicked) { Depart(id); return; }
        Ack(id);
        guest.Gone = true;
        guest.Link.Drop(guest.Heard);
        if (!guest.Buffering) return;
        guest.Buffering = false;
        if (ready && holding && !holdRequested && !guests.Values.Any(g => g.Buffering)) Commit("refill", Role);
    }

    private void GuestJoined(string id)
    {
        if (guests.TryGetValue(id, out var guest))
        {
            guest.Gone = guest.Buffering = false;
            guest.Sequence = 0;
            guest.Heard = guest.ClockFrom = Now;
            guest.Link.Recover();
        }
        else guests[id] = new Guest { Clock = guests.Count == 0 ? clock : new(), Admitted = !ready };
        SendSnapshot(id);
        nextBeat = nextPing = 0;
    }

    private void Kick(string id)
    {
        peer?.Send(new { op = "kick", peerId = id });
        if (!guests.TryGetValue(id, out var guest)) return;
        guest.Kicked = true;
        // Nothing more will arrive about a guest whose connection is already gone.
        if (!guest.Gone) return;
        Depart(id);
        if (guests.Count == 0) RoomEmptied();
    }

    private void Heard(Guest? sender)
    {
        lastHeard = Now;
        if (sender != null)
        {
            sender.Heard = lastHeard;
            if (sender.Link.Waiting) sender.ClockFrom = lastHeard;
            sender.Link.Recover();
        }
        else if (link.Waiting)
        {
            clockFrom = lastHeard;
            nextPing = 0;
            link.Recover();
        }
    }

    private void ShowRoute(JsonElement value)
    {
        route = value.GetProperty("state").GetString() ?? "";
        routes = value.GetProperty("peers").Deserialize<Dictionary<string, string>>() ?? [];
        if (host) RenderMembers();
    }

    private static string RouteName(string state) => state switch
    {
        "Direct" => Loc.Instance["room.pathDirect"],
        "Relay" => Loc.Instance["room.pathRelay"],
        // The second is what a transfer calls it.
        "Mixed" or "Direct + Relay" => Loc.Instance["room.pathMixed"],
        _ => Loc.Instance["room.connecting"]
    };

    private string RouteTip => Reconnecting ? Loc.Instance["room.reconnectingTip"] : epoch == "" ? "" : route switch
    {
        "Direct" => Loc.Instance["room.pathDirectTip"],
        "Relay" => Loc.Instance["room.pathRelayTip"],
        "Mixed" => Loc.Instance["room.pathMixedTip"],
        _ => ""
    };

    private string PillLabel()
    {
        if (peer == null) return Loc.Instance["room.watchTogether"];
        if (Reconnecting) return Loc.Instance["room.reconnecting"];
        if (epoch == "") return Loc.Instance["room.connecting"];
        if (Group) return ReadySummary;
        return Inspector.IsVisible && Pages.SelectedIndex == 0 || route is not ("Direct" or "Relay" or "Mixed")
            ? RouteName(route) : $"{RouteName(route)} · {clock.Ping} ms";
    }

    private IBrush LinkBrush() => peer == null ? Brushes.Gray :
        epoch == "" || Reconnecting || holding || !ready ? Brushes.Goldenrod : Brushes.MediumSeaGreen;
}
