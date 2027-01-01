using System.Text.Json;

namespace SideRow.Desktop;

public partial class MainWindow
{
    private const string SiteQuestion = "site:";

    private readonly RoomSites roomSites = new();

    /// <summary>The address that the room plays and this person hasn't agreed to, with what opens it.</summary>
    private (WebSite Site, Action Open)? waitingSite;

    /// <summary>
    /// This person said no, or another question took the place of this one. Nobody waits for them then. While the
    /// question is open, the room does wait.
    /// </summary>
    private bool StaysOutOfSite => waitingSite is { } waiting &&
        (roomSites.Declined(waiting.Site) || confirmations.Current?.Key.StartsWith(SiteQuestion, StringComparison.Ordinal) != true);

    private void SetupRoomSites() => OpenRoomSite.Click += (_, _) => { AskAboutSite(); RestoreFocus(); };

    /// <summary>
    /// Every address that someone else chose goes through here. It opens at once only when this person agreed to the
    /// site since they joined the room, or has it open already.
    /// </summary>
    private void WithSite(string address, Action open)
    {
        ForgetWaitingSite();
        // An address that isn't valid never connects anywhere, and opening it shows why.
        if (WebSite.From(address) is not { } site) { open(); return; }
        if (WebSite.From(activeUrl)?.Key == site.Key) roomSites.Remember(site, true);
        if (roomSites.Allowed(site)) { open(); return; }

        waitingSite = (site, open);
        if (roomSites.Declined(site)) { Notice(T("room.siteNotOpen", ("site", site.Name))); RefreshWaitingSite(); }
        else AskAboutSite();
    }

    private void AskAboutSite()
    {
        if (waitingSite is not { } waiting) return;
        var (site, open) = waiting;
        confirmations.Ask(new(SiteQuestion + site.Address,
            () => new(T("confirm.openTitle", ("site", site.Name)), T("confirm.openBody") + (peer != null ? "\n\n" + T("confirm.openCancel", ("cancel", T("app.cancel")), ("panel", T("player.tabRoomTransfer"))) : ""), T("confirm.play"), Site: site),
            () =>
            {
                roomSites.Remember(site, true);
                ForgetWaitingSite();
                open();
            },
            () =>
            {
                roomSites.Remember(site, false);
                RefreshWaitingSite();
            }));
        RefreshWaitingSite();
    }

    private void ForgetWaitingSite()
    {
        waitingSite = null;
        confirmations.Withdraw(SiteQuestion);
        RefreshWaitingSite();
    }

    private void ForgetRoomSites()
    {
        roomSites.Forget();
        ForgetWaitingSite();
    }

    private void RefreshWaitingSite()
    {
        // The host hears about a change at once.
        nextBeat = 0;
        OpenRoomSite.IsVisible = waitingSite != null;
        OpenRoomSite.Content = waitingSite is { } waiting ? T("room.openFromSite", ("site", waiting.Site.Name)) : "";
    }

    private void ReceiveRoomUrl(JsonElement value)
    {
        if (host || TimelineOnlySyncPolicy.ShouldIgnoreRemoteUrl(timelineOnly)) return;
        if (value.ValueKind == JsonValueKind.Null) ForgetWaitingSite();
        if (UrlPlayback.FromRoomJsonElement(value) is not { } remote) { ApplyRemoteRoomUrl(value); return; }
        // The value is only valid until this method returns.
        var kept = value.Clone();
        WithSite(remote.Url, () => ApplyRemoteRoomUrl(kept));
    }

    /// <summary>A guest with control opened an address. The host's computer would connect to it too.</summary>
    private void ReceiveUrlLoad(Frame f)
    {
        if (!host || TimelineOnlySyncPolicy.ShouldIgnoreRemoteUrl(timelineOnly) || (hostOnly && f.Origin == "guest")) return;
        WithSite(f.Url, () => HandleUrlLoadFrame(f));
    }
}
