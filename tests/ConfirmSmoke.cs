using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SideRow.Desktop;

public partial class MainWindow
{
    /// <summary>The real window with a stand-in for Discord. Runs while a local video is open.</summary>
    private async Task CheckConfirmation()
    {
        static void Check(bool ok, string what) { if (!ok) throw new Exception("Confirmation: " + what); }
        static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        static void Press(Control target, Key key)
        {
            target.RaiseEvent(new KeyEventArgs { RoutedEvent = KeyDownEvent, Key = key });
            target.RaiseEvent(new KeyEventArgs { RoutedEvent = KeyUpEvent, Key = key });
        }
        async Task<ConfirmWindow> Question()
        {
            await Until(() => confirmWindow is { IsVisible: true }, "question window");
            var window = confirmWindow!;
            Check(!window.ConfirmButton.Focusable && !window.CancelButton.Focusable && !window.ConfirmButton.IsFocused, "a button can take the keyboard");
            return window;
        }
        async Task Accept()
        {
            await Until(() => confirmWindow is { ConfirmButton.IsEnabled: true }, "question ready");
            Click(confirmWindow!.ConfirmButton);
        }

        // Discord problems go to a log, and a test must not write to the real one.
        var realRoot = ToolPlatform.TestRoot;
        ToolPlatform.TestRoot = Path.GetFullPath("artifacts/confirm-test");
        using var fromApp = new AnonymousPipeServerStream(PipeDirection.In);
        using var toApp = new AnonymousPipeServerStream(PipeDirection.Out);
        var pipe = new DiscordChecks.DuplexStream(
            new AnonymousPipeClientStream(PipeDirection.In, toApp.GetClientHandleAsString()),
            new AnonymousPipeClientStream(PipeDirection.Out, fromApp.GetClientHandleAsString()));
        var used = 0;
        discordTransport = _ => Task.FromResult<Stream?>(Interlocked.Exchange(ref used, 1) == 0 ? pipe : null);
        prefs = prefs with { DiscordPresence = DiscordPresenceMode.ActivityOnly, DiscordAllowInvites = true };
        Task Tell(string json) => DiscordIpcFrame.WriteAsync(toApp, DiscordIpcOpcode.Frame, Encoding.UTF8.GetBytes(json), CancellationToken.None).AsTask();

        var statuses = new ConcurrentQueue<JsonElement>();
        bool InRoomNow(JsonElement status) => status.ValueKind == JsonValueKind.Object && (status.TryGetProperty("party", out _) || status.TryGetProperty("secrets", out _));
        SetupDiscordPresence();
        _ = Task.Run(async () =>
        {
            while (await DiscordIpcFrame.ReadAsync(fromApp, CancellationToken.None) is { } frame)
            {
                if (frame.Opcode == DiscordIpcOpcode.Handshake) { await Tell("""{"cmd":"DISPATCH","evt":"READY","data":{}}"""); continue; }
                if (frame.Opcode != DiscordIpcOpcode.Frame) continue;
                using var json = JsonDocument.Parse(frame.Payload);
                if (json.RootElement.GetProperty("cmd").GetString() == "SET_ACTIVITY")
                    statuses.Enqueue(json.RootElement.GetProperty("args").GetProperty("activity").Clone());
            }
        });
        await Until(() => !statuses.IsEmpty, "first status");

        var full = DiscordChecks.EncodeFullInvite(new string('a', 64), new string('b', 64), DateTimeOffset.UtcNow.AddMinutes(30).ToUnixTimeMilliseconds());
        var secret = DiscordInviteCodec.TryCompact(full, local: false).CompactCode!;
        var invite = new JsonObject { ["cmd"] = "DISPATCH", ["evt"] = "ACTIVITY_JOIN", ["data"] = new JsonObject { ["secret"] = secret } }.ToJsonString();

        // No room is open, which used to join at once. The movie goes on behind the question.
        if (!player.IsPlaying) Toggle();
        await Until(() => player.IsPlaying, "playing before the invite");
        await Tell(invite);
        var question = await Question();
        Check(peer == null && player.IsPlaying, "an invite joined or stopped the movie before a click");
        Check(question.Detail.Text == T("confirm.discordInvite") && question.Body.Text == T("confirm.joinBody"), "invite text");
        Click(question.ConfirmButton);
        await Until(() => question.ConfirmButton.IsEnabled || peer != null || confirmWindow == null, "settle");
        Capture("confirm-discord", question.Content as Control);

        Press(question, Key.Space);
        await Until(() => !player.IsPlaying, "space pauses behind the question");
        Check(confirmWindow == question && peer == null, "space answered the question");
        Press(question, Key.Enter);
        Check(confirmWindow == question && peer == null, "enter answered the question");
        Press(question, Key.Escape);
        await Until(() => confirmWindow == null, "escape closes the question");
        Check(peer == null && confirmations.Current == null, "escape joined the room");

        await Tell(invite);
        question = await Question();
        Click(question.CancelButton);
        Check(peer == null && confirmWindow == null, "cancel joined the room");

        await Tell(invite);
        question = await Question();
        question.Close();
        Check(peer == null && confirmations.Current == null, "closing the window joined the room");

        await Tell(invite);
        await Question();
        Check(peer == null, "joined before the click");
        await Accept();
        Check(peer != null && !host, "the click did not join the room");
        await Until(() => statuses.Any(InRoomNow), "status with the room");

        // In a room, the question says that accepting leaves it.
        await Tell(invite);
        question = await Question();
        Check(question.Body.Text!.Contains(T("confirm.joinLeaves")) && (string?)question.ConfirmButton.Content == T("room.leaveAndJoin"), "leave warning");
        Click(question.CancelButton);
        Check(peer != null, "cancel left the room");

        while (statuses.TryDequeue(out _)) { }
        LeaveRoom("");
        await Until(() => !statuses.IsEmpty, "status after leaving");
        // Longer than the delay that updates during playback have.
        await Task.Delay(DiscordPresenceRateLimiter.MinIntervalMs + 500);
        Check(!statuses.Any(InRoomNow), "Discord still shows a room after leaving");

        // A web address that someone else opened. example names never lead anywhere.
        var opened = 0;
        const string address = "https://b\u00FCcher.example/film.mp4?part=1";
        WithSite(address, () => opened++);
        question = await Question();
        Check(opened == 0 && question.Question.Text!.Contains("b\u00FCcher.example") && question.SiteAscii.Text!.Contains("xn--bcher-kva.example") &&
            question.Detail.Text == "https://xn--bcher-kva.example/film.mp4?part=1", "site names");
        await Until(() => question.ConfirmButton.IsEnabled, "site question ready");
        Capture("confirm-site", question.Content as Control);
        await Tell(invite);
        await Until(() => confirmWindow?.Detail.Text == T("confirm.discordInvite"), "a newer question takes the place");
        Check(OwnedWindows.OfType<ConfirmWindow>().Count() == 1 && OpenRoomSite.IsVisible, "questions pile up or the site is lost");
        Click(confirmWindow!.CancelButton);
        Check(opened == 0, "another answer opened the site");

        Click(OpenRoomSite);
        Click((await Question()).CancelButton);
        WithSite(address, () => opened++);
        Check(opened == 0 && confirmWindow == null && OpenRoomSite.IsVisible, "asked again after no");
        Click(OpenRoomSite);
        await Question();
        await Accept();
        WithSite("https://xn--bcher-kva.example/other.mp4", () => opened++);
        Check(opened == 2 && confirmWindow == null && !OpenRoomSite.IsVisible, "yes was not remembered");
        ForgetRoomSites();
        WithSite(address, () => opened++);
        await Question();
        Check(opened == 2, "yes was remembered after leaving");
        ForgetRoomSites();
        Check(confirmWindow == null, "the question stays after leaving");

        // What a guest receives from the host and a host from a guest.
        using var room = JsonDocument.Parse("""{"url":"https://video.example.com/film.mp4","title":"Film","durationMs":1000,"revision":1}""");
        using var none = JsonDocument.Parse("null");
        host = false;
        ReceiveRoomUrl(room.RootElement);
        await Question();
        Check(activeUrl == "", "the guest's computer connected before the click");
        ReceiveRoomUrl(none.RootElement);
        Check(confirmWindow == null && waitingSite == null, "the question stays after the host moved on");
        host = true;
        ReceiveUrlLoad(new("url_load", Origin: "guest", Url: "https://video.example.com/film.mp4"));
        Click((await Question()).CancelButton);
        Check(activeUrl == "", "the host's computer connected before the click");
        host = false;
        ForgetRoomSites();

        prefs = prefs with { DiscordPresence = DiscordPresenceMode.Off };
        ApplyDiscordPreferences();
        discordEnabled = false;
        discordTransport = null;
        ToolPlatform.TestRoot = realRoot;
    }
}
