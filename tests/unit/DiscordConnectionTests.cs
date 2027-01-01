using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text;
using System.Text.Json.Nodes;

namespace SideRow.Desktop.Tests;

public class DiscordConnectionTests
{
    private static string Invite(int minutes = 30)
    {
        var json = new JsonObject
        {
            ["room"] = new string('a', 64), ["key"] = new string('b', 64),
            ["expires"] = DateTimeOffset.UtcNow.AddMinutes(minutes).ToUnixTimeMilliseconds(), ["addrs"] = new JsonArray()
        };
        var full = "SR1-" + Convert.ToBase64String(Encoding.UTF8.GetBytes(json.ToJsonString())).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        return DiscordInviteCodec.TryCompact(full, local: false).CompactCode!;
    }

    [Fact]
    public async Task No_discord_event_reaches_the_join_code_without_a_click()
    {
        var joined = new List<string>();
        var notices = new List<string>();
        var inRoom = false;
        var busy = false;
        var questions = new Confirmations();
        var join = new DiscordJoin(questions, () => inRoom, () => busy, notices.Add, joined.Add);

        // Through the real connection code, with a stand-in for Discord.
        using var toApp = new AnonymousPipeServerStream(PipeDirection.Out);
        using var fromApp = new AnonymousPipeServerStream(PipeDirection.In);
        var received = new SemaphoreSlim(0);
        await using var client = new DiscordIpcClient("1", Once(new TwoWay(
            new AnonymousPipeClientStream(PipeDirection.In, toApp.GetClientHandleAsString()),
            new AnonymousPipeClientStream(PipeDirection.Out, fromApp.GetClientHandleAsString()))));
        client.ActivityJoinReceived += secret => { join.Received(secret); received.Release(); };
        client.Start();
        Task Tell(string json) => DiscordIpcFrame.WriteAsync(toApp, DiscordIpcOpcode.Frame, Encoding.UTF8.GetBytes(json), CancellationToken.None).AsTask();
        await Tell("""{"cmd":"DISPATCH","evt":"READY","data":{}}""");
        async Task Event(string secret)
        {
            await Tell(new JsonObject { ["cmd"] = "DISPATCH", ["evt"] = "ACTIVITY_JOIN", ["data"] = new JsonObject { ["secret"] = secret } }.ToJsonString());
            Assert.True(await received.WaitAsync(TimeSpan.FromSeconds(10)));
        }

        var invite = Invite();
        foreach (var room in new[] { false, true })
        {
            inRoom = room;
            await Event(invite);
            await Event(invite);
            Assert.Empty(joined);
            var text = questions.Current!.Text();
            Assert.Equal(T("confirm.discordInvite"), text.Code);
            Assert.Contains(T("confirm.joinBody"), text.Body);
            Assert.Equal(room, text.Body.Contains(T("confirm.joinLeaves")));
            Assert.DoesNotContain(invite, text.Title + text.Body + text.Code + text.Confirm);
            questions.Answer(questions.Current, false);
            Assert.Empty(joined);
        }

        await Event("SR1-broken");
        Assert.Null(questions.Current);
        busy = true;
        await Event(invite);
        Assert.Null(questions.Current);
        Assert.Equal([T("errors.discordInviteExpired"), T("errors.discordBusy")], notices);

        // The app can become busy while the question is open.
        busy = false;
        await Event(invite);
        busy = true;
        questions.Answer(questions.Current!, true);
        Assert.Empty(joined);

        busy = false;
        await Event(invite);
        questions.Answer(questions.Current!, true);
        Assert.Equal([invite], joined);
    }

    [Theory]
    [InlineData("JoinFromDiscord(", 1, "MainWindow.Discord.cs")]
    [InlineData("new DiscordJoin(|discordJoin ??= new(", 1, "MainWindow.Discord.cs")]
    [InlineData(".ActivityJoinReceived +=", 1, "MainWindow.Discord.cs")]
    [InlineData("overrideCode: secret", 1, "MainWindow.Discord.cs")]
    public void The_join_code_has_no_other_caller(string calls, int count, params string[] files) => ConfirmationTests.OnlyCalledFrom(calls, count, files);

    [Fact]
    public void Discord_has_no_room_after_leaving()
    {
        var limiter = new DiscordPresenceRateLimiter();
        DiscordActivityPayload Status(bool room) => DiscordMediaFormatter.BuildActivity(new(DiscordPresenceMode.ActivityOnly, true, "Show.S03E09.mkv", false, true,
            false, false, 0, 1000, 1, room, true, new string('a', 64), 2, 8, true, Invite(), long.MaxValue, 0))!;
        var before = Status(true);
        Assert.NotNull(before.PartyId);
        Assert.NotNull(before.JoinSecret);
        Assert.Equal(0, limiter.Submit(before, 0, immediate: true));
        // An update from just before leaving is still waiting for its turn.
        Assert.NotEqual(0, limiter.Submit(before with { State = "other" }, 100));

        var after = Status(false);
        Assert.Equal(0, limiter.Submit(after, 200, immediate: true));
        Assert.Equal((null, null, null, null), (after.PartyId, after.PartyCurrent, after.PartyMax, after.JoinSecret));
        Assert.False(after.ToJsonObject().ContainsKey("party") || after.ToJsonObject().ContainsKey("secrets"));
        Assert.False(limiter.TryTakeDue(60_000, out _));
    }

    [Fact]
    public async Task Discord_problems_are_reported_once_and_without_invites()
    {
        var problems = new ConcurrentQueue<string>();
        using var toApp = new AnonymousPipeServerStream(PipeDirection.Out);
        using var fromApp = new AnonymousPipeServerStream(PipeDirection.In);
        await using (var client = new DiscordIpcClient("1", Once(new TwoWay(
            new AnonymousPipeClientStream(PipeDirection.In, toApp.GetClientHandleAsString()),
            new AnonymousPipeClientStream(PipeDirection.Out, fromApp.GetClientHandleAsString()))), problems.Enqueue))
        {
            client.Start();
            Task Tell(DiscordIpcOpcode kind, string json) => DiscordIpcFrame.WriteAsync(toApp, kind, Encoding.UTF8.GetBytes(json), CancellationToken.None).AsTask();
            await Tell(DiscordIpcOpcode.Frame, """{"cmd":"DISPATCH","evt":"READY","data":{}}""");
            for (var i = 0; i < 2; i++) await Tell(DiscordIpcOpcode.Frame, """{"cmd":"SET_ACTIVITY","evt":"ERROR","data":{"code":4000,"message":"Bad secret"}}""");
            await Tell(DiscordIpcOpcode.Frame, "not json");
            await Tell(DiscordIpcOpcode.Close, """{"code":4004,"message":"Rate limited"}""");
            for (var i = 0; i < 100 && problems.Count < 3; i++) await Task.Delay(50);
        }
        var all = problems.ToArray();
        Assert.Equal("Discord refused a request. 4000 Bad secret", all[0]);
        Assert.StartsWith("Discord sent a message that could not be read.", all[1]);
        Assert.Equal("Discord closed the connection. 4004 Rate limited", all[2]);
    }

    [Fact]
    public async Task A_failed_connection_is_reported_and_a_closed_discord_is_not()
    {
        var problems = new ConcurrentQueue<string>();
        await using (var client = new DiscordIpcClient("1", _ => throw new IOException("Pipe broken"), problems.Enqueue))
        {
            client.Start();
            for (var i = 0; i < 100 && problems.IsEmpty; i++) await Task.Delay(50);
        }
        Assert.Equal(["The connection failed. IOException: Pipe broken"], problems);

        problems.Clear();
        await using (var client = new DiscordIpcClient("1", _ => Task.FromResult<Stream?>(null), problems.Enqueue))
        {
            client.Start();
            await Task.Delay(200);
        }
        Assert.Empty(problems);
    }

    [Fact]
    public void The_log_stays_small_and_has_no_invites()
    {
        using var folder = new TemporaryFolder();
        var logs = Path.Combine(folder.Path, "logs");
        var file = Path.Combine(logs, "siderow.log");
        AppLog.Write(logs, "discord", "Line one\r\nline two " + Invite());
        var line = Assert.Single(File.ReadAllLines(file));
        Assert.Matches(@"^\d{4}-\d\d-\d\d \d\d:\d\d:\d\dZ discord: Line one  line two SR1-\[redacted\]$", line);

        for (var i = 0; i < 1500; i++) AppLog.Write(logs, "discord", new string('x', 480));
        Assert.Equal(["siderow.log", "siderow.old.log"], Directory.GetFiles(logs).Select(Path.GetFileName).Order());
        Assert.All(Directory.GetFiles(logs), f => Assert.InRange(new FileInfo(f).Length, 1, 257 * 1024));
    }

    private static Func<CancellationToken, Task<Stream?>> Once(Stream stream)
    {
        var used = 0;
        return _ => Task.FromResult(Interlocked.Exchange(ref used, 1) == 0 ? stream : null);
    }

    private sealed class TwoWay(Stream read, Stream write) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => write.Flush();
        public override int Read(byte[] buffer, int offset, int count) => read.Read(buffer, offset, count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default) => read.ReadAsync(buffer, token);
        public override void Write(byte[] buffer, int offset, int count) => write.Write(buffer, offset, count);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken token = default) => write.WriteAsync(buffer, token);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        protected override void Dispose(bool disposing)
        {
            if (disposing) { read.Dispose(); write.Dispose(); }
            base.Dispose(disposing);
        }
    }
}
