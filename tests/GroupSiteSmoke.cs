using Avalonia.Controls;
using Avalonia.Interactivity;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace SideRow.Desktop;

public partial class MainWindow
{
    /// <summary>
    /// Four people in one room, and the host opens web addresses. Derya says no to one site. The two sites are this
    /// test's own servers on this computer.
    /// </summary>
    private async Task CheckGroupSites(string me, Func<string, string> file, Action<string> log, Func<Func<bool>, string, Task> wait)
    {
        static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        void Check(bool ok, string what) { if (!ok) throw new Exception(what); log(what + " OK"); }
        async Task Meet(string stage, int people = 4)
        {
            File.WriteAllText(file("meet-" + stage + "-" + me), "");
            await wait(() => Directory.GetFiles(file(""), "meet-" + stage + "-*").Length >= people, stage);
        }
        async Task Answer(bool yes)
        {
            await wait(() => confirmWindow is { ConfirmButton.IsEnabled: true }, "asked");
            if (!confirmWindow!.Body.Text!.Contains(T("player.tabRoomTransfer"))) throw new Exception("the question doesn't say what Cancel does");
            Click(yes ? confirmWindow!.ConfirmButton : confirmWindow!.CancelButton);
        }
        string Id(string name) => members.Single(m => m.Name == name).PeerId;
        bool Has(string name) => guests.TryGetValue(Id(name), out var guest) && Matched(guest);
        bool Out() => guests.TryGetValue(Id("Derya"), out var guest) && StaysOut(guest);
        bool Here(string url) => activeUrl == url && Duration > 20000 && identity.Length == 64;
        Task Show(string url) => OpenUrlFromSourceAsync(url, "Film", broadcastRoom: true);
        async Task Play(string what)
        {
            await wait(() => ready && BothReady && !operations.Busy && TimelineSync.Now > settle, what + " ready");
            if (!running) Toggle();
            await wait(() => running && player.IsPlaying && player.Time > 300, what);
        }

        using var stop = new CancellationTokenSource();
        string[] sites;
        if (me == "Host")
        {
            sites = [ServeFilms(file(""), stop.Token), ServeFilms(file(""), stop.Token)];
            File.WriteAllLines(file("sites.tmp"), sites);
            File.Move(file("sites.tmp"), file("sites"));
        }
        else
        {
            await wait(() => File.Exists(file("sites")), "sites");
            sites = File.ReadAllLines(file("sites"));
        }
        string first = sites[0] + "first.mp4", other = sites[1] + "other.mp4", again = sites[0] + "again.mp4";
        await Meet("start");

        // One person says no. The others watch.
        if (me == "Host") await Show(first);
        else await Answer(me != "Derya");
        if (me == "Derya") Check(OpenRoomSite.IsVisible && activeUrl == "" && StaysOutOfSite, "no leaves the address closed");
        else await wait(() => Here(first), "first open");
        if (me == "Host")
        {
            await wait(() => Out() && Has("Alex") && Has("Kai"), "host knows the no");
            await Play("plays after a no");
            await wait(() => members.Single(m => m.Name == "Derya").MatchTier == StayOut.Tier && members.Length == 4, "list knows the no");
            Check(Describe(members.Single(m => m.Name == "Derya")).Status == T("room.withoutVideo") && ReadySummary == T("room.readySummary", ("ready", 3), ("total", 3)) + " ✓" &&
                StatusText.Text != T("player.pausedWaiting"), "host sees who stays without the video");
        }
        else if (me == "Derya") await wait(() => members.Any(m => m.PeerId == selfId && m.MatchTier == StayOut.Tier), "own row knows the no");
        else await wait(() => running && player.IsPlaying, "plays with the host");
        await Meet("first");
        Check(peer != null && members.Length == 4, "everyone is still in the room");

        // Another site is another question, and the room waits for the answer.
        if (me == "Host") { await Show(other); await wait(() => Here(other), "other open"); }
        else if (me != "Derya") { await Answer(true); await wait(() => Here(other), "other open"); }
        else await wait(() => confirmWindow is { ConfirmButton.IsEnabled: true }, "asked about the other site");
        if (me == "Host")
        {
            await wait(() => Has("Alex") && Has("Kai"), "others have the other site");
            await Task.Delay(2500);
            Check(!Out() && !BothReady && !running, "waits while the question is open");
        }
        await Meet("waited");
        if (me == "Derya") { await Answer(true); await wait(() => Here(other), "other open"); }
        if (me == "Host") { await Play("plays with everyone"); Check(Has("Derya") && !Out(), "the no ended with the first video"); }
        await Meet("other");

        // Back on the site with the no. Nobody is asked, and nobody waits.
        if (me == "Host") await Show(again);
        if (me == "Derya")
        {
            await wait(() => waitingSite is { } waiting && waiting.Site.Address == again, "again closed");
            Check(confirmWindow == null && StaysOutOfSite, "not asked twice");
        }
        else await wait(() => Here(again), "again open");
        if (me == "Host") { await wait(() => Out(), "host knows the second no"); await Play("plays the next video of that site"); }
        await Meet("again");

        // A change of mind. The others don't stop for it.
        var before = revision;
        if (me == "Derya")
        {
            Click(OpenRoomSite);
            await Answer(true);
            await wait(() => Here(again) && ready && running && player.IsPlaying, "joins the running video");
        }
        if (me == "Host") { await wait(() => Has("Derya"), "host sees the change"); Check(running && player.IsPlaying && revision == before, "no stop for the change"); }
        await Meet("joined");

        // Two people. The host watches alone after a no.
        if (me == "Host") { Kick(Id("Alex")); Kick(Id("Kai")); }
        if (me is "Alex" or "Kai") { await wait(() => peer == null, "left"); return; }
        await wait(() => members.Length == 2, "two people");
        roomSites.Forget();
        await Meet("two", 2);
        var last = sites[1] + "last.mp4";
        if (me == "Host") await Show(last);
        else await Answer(false);
        if (me == "Host")
        {
            await wait(() => Here(last) && Out(), "the only guest said no");
            await Play("host plays alone");
            await wait(() => StatusText.Text != T("player.pausedWaiting") && HashStatus.Text == T("room.withoutVideo"), "host panel is right");
        }
        await Meet("alone", 2);
        if (me == "Derya")
        {
            Click(OpenRoomSite);
            await Answer(true);
            await wait(() => Here(last) && ready && running && player.IsPlaying, "joins the host");
        }
        if (me == "Host") { await wait(() => Has("Derya"), "host sees the guest"); await wait(() => running && player.IsPlaying && ready, "still plays"); }
        await Meet("end", 2);
        stop.Cancel();
    }

    /// <summary>A site with the videos of one folder. Each port counts as a site of its own.</summary>
    private static string ServeFilms(string folder, CancellationToken token)
    {
        var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        token.Register(server.Stop);
        _ = Task.Run(async () =>
        {
            try { while (true) _ = Reply(await server.AcceptTcpClientAsync(token)); }
            catch (Exception) when (token.IsCancellationRequested) { }
        });
        return $"http://127.0.0.1:{((IPEndPoint)server.LocalEndpoint).Port}/";

        async Task Reply(TcpClient client)
        {
            using var closing = client;
            try
            {
                var stream = client.GetStream();
                using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
                while (await reader.ReadLineAsync(token) is { Length: > 0 } request)
                {
                    var film = File.ReadAllBytes(Path.Combine(folder, Path.GetFileName(request.Split(' ')[1])));
                    int from = 0, to = film.Length - 1;
                    var part = false;
                    while (await reader.ReadLineAsync(token) is { Length: > 0 } header)
                    {
                        if (!header.StartsWith("Range: bytes=", StringComparison.OrdinalIgnoreCase)) continue;
                        var range = header[13..].Split('-');
                        part = int.TryParse(range[0], out from);
                        if (int.TryParse(range[1], out var end)) to = Math.Min(end, to);
                    }
                    await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {(part ? "206 Partial Content" : "200 OK")}\r\nContent-Type: video/mp4\r\nAccept-Ranges: bytes\r\n" +
                        (part ? $"Content-Range: bytes {from}-{to}/{film.Length}\r\n" : "") + $"Content-Length: {to - from + 1}\r\n\r\n"), token);
                    if (!request.StartsWith("HEAD ", StringComparison.Ordinal)) await stream.WriteAsync(film.AsMemory(from, to - from + 1), token);
                }
            }
            // The player closes a connection when it has enough.
            catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException) { }
        }
    }
}
