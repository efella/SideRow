using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using LibVLCSharp.Shared;

namespace SideRow.Desktop;

/// <summary>
/// Lets run.py drive a real window through stdin and stdout, on this computer or over SSH. Only
/// builds made with -p:RemoteTest=true contain it. Each line in is a command, each line out is the
/// window's state after it.
/// </summary>
public partial class MainWindow
{
    private readonly List<string> actions = [], pills = [], seenRoutes = [];
    private long playedAt, longestStop;

    partial void ConfigureSmoke()
    {
        // Keeps the real preferences, history and Library out of the test.
        useHistory = false;
        Opened += (_, _) =>
        {
            var folder = Environment.GetEnvironmentVariable("SIDEROW_TEST_DATA")!;
            testStorage = Directory.CreateDirectory(folder).FullName;
            useHistory = true;
            Volume.Value = 0;
            ActionText.PropertyChanged += (_, e) => { if (e.Property == TextBlock.TextProperty) actions.Add(ActionText.Text ?? ""); };
            var watch = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(20) };
            watch.Tick += (_, _) => WatchPlayback();
            watch.Start();
            _ = Task.Run(ReadCommands);
        };
    }

    /// <summary>Records what polling from outside would miss: short stops and every state the connection button showed.</summary>
    private void WatchPlayback()
    {
        var now = TimelineSync.Now;
        if (player.IsPlaying || playedAt == 0) playedAt = now;
        longestStop = Math.Max(longestStop, now - playedAt);
        // The number after the dot is the ping, which changes all the time.
        Remember(pills, PillText.Text?.Split(" · ")[0]);
        Remember(seenRoutes, route);

        static void Remember(List<string> list, string? value)
        {
            if (!string.IsNullOrEmpty(value) && (list.Count == 0 || list[^1] != value)) list.Add(value);
        }
    }

    private async Task ReadCommands()
    {
        var output = Console.Out;
        while (await Console.In.ReadLineAsync() is { } line)
        {
            var reply = await Dispatcher.UIThread.InvokeAsync(async () =>
            {
                try
                {
                    await Run(JsonNode.Parse(line)!.AsObject());
                    return State();
                }
                catch (Exception ex) { return new JsonObject { ["error"] = ex.ToString() }; }
            });
            await output.WriteLineAsync(reply.ToJsonString());
            await output.FlushAsync();
        }
        // The driver is gone, so nobody else will close this window.
        Dispatcher.UIThread.Post(Close);
    }

    private async Task Run(JsonObject command)
    {
        string Text(string name) => command[name]?.GetValue<string>() ?? "";
        long Number(string name) => command[name]?.GetValue<long>() ?? 0;
        void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        switch (Text("do"))
        {
            case "state": break;
            case "name":
                SetDisplayName(Text("name"));
                prefs = prefs with { Relay = Text("relay") };
                break;
            // The same route as Open File, not a shortcut into the player.
            case "open":
                OpenFiles([await StorageProvider.TryGetFileFromPathAsync(Text("path")) ?? throw new FileNotFoundException(Text("path"))]);
                break;
            case "history":
                PlaybackHistory.SavePlayback(HistoryRoot, Text("path"),
                    new PlaybackMemory(Number("position"), -1, -1, 0, 0, false, 1, Number("duration")));
                break;
            case "host": StartRoom(true, local: command["local"]?.GetValue<bool>() ?? false); break;
            case "join":
                InviteBox.Text = Text("code");
                StartRoom(false, local: command["local"]?.GetValue<bool>() ?? false);
                break;
            case "leave": LeaveRoom(""); break;
            case "toggle": Toggle(); break;
            case "seek": Seek(Number("position")); break;
            case "resume": Click(ResumeForEveryone); break;
            case "restart": Click(StartFromBeginning); break;
            case "rotate": Click(RotateCodeButton); break;
            case "kick": Click(MemberRows.Children.OfType<DockPanel>().SelectMany(row => row.Children.OfType<Button>()).First()); break;
            case "outage": peer!.Send(new { op = Text("kind") == "cut" ? "testBlock" : "testStall", ms = Number("ms") }); break;
            case "offer": OfferMovie(); break;
            case "save":
                IncludeSubs.IsChecked = false;
                EarlyStart.IsChecked = command["early"]?.GetValue<bool>() ?? false;
                SaveMovie(Text("folder"));
                break;
            case "relay": Click(RelayButton); break;
            case "cap":
                prefs = prefs with { UploadLimitMbps = (int)Number("mbps") };
                peer?.SetUploadLimitMbps(prefs.UploadLimitMbps);
                break;
            case "language": Localization.Loc.Instance.SetLanguage(Text("code")); break;
            case "inspector":
                if (command["open"]?.GetValue<bool>() == false) { if (Inspector.IsVisible) ToggleInspector(); break; }
                ShowInspector((int)Number("page"));
                UpdateLayout();
                if (Pages.SelectedContent is ScrollViewer scroll) scroll.Offset = new(0, Number("scroll"));
                break;
            case "size": (Width, Height) = (Number("width"), Number("height")); break;
            case "click": Click(this.FindControl<Button>(Text("button"))!); break;
            case "rename": SetDisplayName(Text("name")); break;
            case "react": SendReaction(RoomReactions.AllowedEmojis[(int)Number("index")]); break;
            case "library": CloseToLibrary(); break;
            case "preferences": _ = Settings(); break;
            case "closeprefs": OwnedWindows.OfType<PlayerPreferences>().Single().Close(); break;
            case "section":
                OwnedWindows.OfType<PlayerPreferences>().Single().Sections.SelectedIndex = (int)Number("index");
                OwnedWindows.OfType<PlayerPreferences>().Single().UpdateLayout();
                break;
            case "picture": TakePicture(Text("path")); break;
            case "reset": actions.Clear(); pills.Clear(); seenRoutes.Clear(); playedAt = longestStop = 0; break;
            case "quit": Dispatcher.UIThread.Post(Close); break;
            default: throw new ArgumentException(command.ToJsonString());
        }
    }

    /// <summary>Without the video, which the operating system draws.</summary>
    private void TakePicture(string path)
    {
        foreach (var (window, name) in new (Avalonia.Visual?, string)[]
            { (this, "window"), (GetTopLevel(ResumeCard), "overlay"), (OwnedWindows.OfType<PlayerPreferences>().FirstOrDefault(), "preferences") })
        {
            if (window == null) continue;
            var size = window.Bounds.Size;
            using var picture = new RenderTargetBitmap(new((int)size.Width * 2, (int)size.Height * 2), new(192, 192));
            picture.Render(window);
            picture.Save($"{path}-{name}.png");
        }
    }

    private JsonObject State()
    {
        RefreshStudio();
        // So the lists never lag behind the rest of the answer.
        WatchPlayback();
        return new JsonObject
        {
            ["now"] = TimelineSync.Now, ["pid"] = Environment.ProcessId,
            ["movie"] = movie, ["loaded"] = loaded, ["duration"] = Duration,
            ["time"] = player.Time, ["playing"] = player.IsPlaying, ["paused"] = player.State == VLCState.Paused,
            ["longestStop"] = longestStop, ["actions"] = JsonSerializer.SerializeToNode(actions),
            ["pills"] = JsonSerializer.SerializeToNode(pills), ["routes"] = JsonSerializer.SerializeToNode(seenRoutes),
            ["peer"] = peer != null, ["host"] = host, ["epoch"] = epoch, ["ready"] = ready, ["everyoneReady"] = ready && BothReady, ["running"] = running,
            ["revision"] = revision, ["drift"] = driftMs, ["rtt"] = clock.Ping, ["match"] = MatchKind,
            ["reconnecting"] = Reconnecting, ["route"] = route, ["pill"] = PillText.Text,
            ["pillTip"] = ToolTip.GetTip(RoomButton)?.ToString() ?? "",
            ["status"] = RoomStatus.IsVisible ? RoomStatus.Text : "", ["banner"] = StatusText.Text, ["help"] = RoomHelp.Text,
            ["members"] = members.Length, ["guests"] = guests.Count,
            ["code"] = activeShortCode, ["invite"] = directInviteCode, ["dht"] = dhtStatus,
            ["offer"] = ResumeCard.IsVisible, ["offerText"] = ResumeForEveryone.Content?.ToString() ?? "",
            ["transfer"] = transfer.State, ["percent"] = transfer.Total > 0 ? 100.0 * transfer.Done / transfer.Total : 0,
            ["transferRoute"] = transfer.Route, ["canRelay"] = transfer.CanRelay, ["files"] = JsonSerializer.SerializeToNode(transfer.Files),
            ["early"] = preview != null && !previewComplete
        };
    }
}
