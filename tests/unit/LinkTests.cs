using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace SideRow.Desktop.Tests;

public class LinkTests
{
    private static string Format(string id, string video, string audio, int height = 0, string extra = "", string url = "") =>
        $$"""{"format_id":"{{id}}","url":"{{(url.Length > 0 ? url : $"https://cdn.test/{id}")}}","vcodec":"{{video}}","acodec":"{{audio}}","height":{{height}}{{extra}}}""";

    private static UrlFormats.Choice? Select(int limit, params string[] formats) => UrlFormats.Select(JsonDocument.Parse($"[{string.Join(',', formats)}]").RootElement, limit);
    private static (string?, string?) Ids(UrlFormats.Choice? choice) => (choice is { } c ? UrlFormats.Text(c.Video, "format_id") : null, choice?.Audio is { } a ? UrlFormats.Text(a, "format_id") : null);

    private const string Chunks = ""","downloader_options":{"http_chunk_size":10485760}""";
    private static readonly string[] YouTube =
    [
        Format("18", "avc1.42001E", "mp4a.40.2", 360),
        Format("139", "none", "mp4a.40.5", extra: ""","ext":"m4a","abr":48,"language_preference":-1"""),
        Format("140", "none", "mp4a.40.2", extra: ""","ext":"m4a","abr":129,"language_preference":10""" + Chunks),
        Format("140-drc", "none", "mp4a.40.2", extra: ""","ext":"m4a","abr":130,"language_preference":10"""),
        Format("140-1", "none", "mp4a.40.2", extra: ""","ext":"m4a","abr":200,"language_preference":-1"""),
        Format("251", "none", "opus", extra: ""","ext":"webm","abr":140,"language_preference":10"""),
        Format("136", "avc1.4d401f", "none", 720, Chunks), Format("137", "avc1.640028", "none", 1080, Chunks),
        Format("248", "vp9", "none", 1080), Format("399", "av01.0.08M.08", "none", 1080), Format("313", "vp9", "none", 2160),
        Format("sb0", "none", "none", 45, ",\"protocol\":\"mhtml\"")
    ];

    [Theory]
    [InlineData(1080, "137", "140", 1080, true)]
    [InlineData(720, "136", "140", 720, true)]
    [InlineData(2160, "313", "140", 2160, false)]
    [InlineData(1440, "137", "140", 1080, true)]
    [InlineData(360, "18", null, 360, false)]
    public void Youtube_plays_picture_and_sound_apart_above_360p(int limit, string video, string? audio, int height, bool pieces)
    {
        var choice = Select(limit, YouTube);
        Assert.Equal((video, audio), Ids(choice));
        Assert.Equal((height, pieces), (choice!.Height, choice.InPieces));
    }

    [Fact]
    public void Formats_that_cannot_play_are_passed_over()
    {
        Assert.Equal(("ok", null), Ids(Select(1080, Format("locked", "avc1", "mp4a", 1080, ""","has_drm":true"""), Format("file", "avc1", "mp4a", 1080, url: "file:///c:/a.mp4"), Format("ok", "avc1", "mp4a", 480))));
        // A silent picture is wrong when the site does have sound.
        Assert.Equal(("both", null), Ids(Select(1080, Format("silent", "avc1", "none", 1080), Format("both", "avc1", "mp4a", 480))));
        Assert.Equal(("silent", null), Ids(Select(1080, Format("silent", "avc1", "none", 1080))));
        Assert.Null(Select(1080));
        Assert.Null(Select(1080, Format("sound", "none", "mp4a")));
    }

    [Fact]
    public void Two_playlists_are_the_last_resort()
    {
        const string playlist = ",\"protocol\":\"m3u8_native\"";
        Assert.Equal(("one", null), Ids(Select(1080, Format("picture", "avc1", "none", 1080, playlist), Format("sound", "none", "mp4a", 0, playlist), Format("one", "avc1", "mp4a", 480, playlist))));
        Assert.Equal(("picture", "sound"), Ids(Select(1080, Format("picture", "avc1", "none", 1080, playlist), Format("sound", "none", "mp4a", 0, playlist))));
    }

    [Fact]
    public void The_result_holds_what_the_player_needs()
    {
        var json = $$"""{"title":"Talk","webpage_url":"https://www.youtube.com/watch?v=abc","duration":60,"formats":[{{string.Join(',', YouTube)}}]}""";
        var media = YtDlpManager.ParseMetadataJson(json, "https://youtu.be/abc", 1080);
        Assert.Equal(("https://www.youtube.com/watch?v=abc", "https://cdn.test/137", "https://cdn.test/140", 60000L, 1080, true),
            (media.CanonicalUrl, media.StreamUrl, media.AudioStreamUrl, media.DurationMs, media.Height, media.InPieces));
    }

    [Theory]
    [InlineData("ERROR: [youtube] abc: Sign in to confirm you’re not a bot.", true, "url.errorBlocked")]
    [InlineData("ERROR: [youtube] abc: Sign in to confirm your age", true, "url.errorUnavailable")]
    [InlineData("ERROR: unable to download webpage: [Errno 11001] getaddrinfo failed", true, "url.errorNetwork")]
    [InlineData("WARNING: No supported JavaScript runtime could be found.\nERROR: [youtube] abc: Requested format is not available", false, "url.errorNeedsRuntime")]
    [InlineData("WARNING: No supported JavaScript runtime could be found.\nERROR: [youtube] abc: Requested format is not available", true, "url.errorNeedsUpdate")]
    [InlineData("WARNING: DRM is mentioned here\nERROR: [youtube] abc: Unable to extract player", true, "url.errorNeedsUpdate")]
    [InlineData("WARNING: No supported JavaScript runtime could be found.\nERROR: [youtube] abc: Private video", false, "url.errorUnavailable")]
    [InlineData("yt-dlp: error: no such option: --js-runtimes", true, "url.errorNeedsUpdate")]
    [InlineData("ERROR: something else", false, "url.errorResolveFailed")]
    public void Problems_name_what_helps(string output, bool runtime, string key) => Assert.Equal(key, YtDlpManager.ClassifyError(output, 1, runtime));

    [Theory]
    [InlineData("https://youtu.be/abc", true), InlineData("https://m.youtube.com/watch?v=abc", true), InlineData("https://WWW.YouTube.com/shorts/abc", true)]
    [InlineData("https://youtube.com.example.org/", false), InlineData("https://notyoutube.com/", false), InlineData("https://vimeo.com/1", false), InlineData("", false)]
    public void Youtube_addresses(string url, bool expected) => Assert.Equal(expected, UrlPlayback.IsYouTube(url));

    [Fact]
    public void The_runtime_is_passed_on_and_the_link_stays_last()
    {
        var arguments = YtDlpManager.BuildResolveArguments("https://youtu.be/abc", new("quickjs", "/tools/qjs"));
        Assert.Equal("quickjs:/tools/qjs", arguments[Array.IndexOf(arguments, "--js-runtimes") + 1]);
        Assert.Equal(["--", "https://youtu.be/abc"], arguments[^2..]);
        Assert.Contains("--ignore-config", arguments);
        Assert.DoesNotContain("--js-runtimes", YtDlpManager.BuildResolveArguments("https://youtu.be/abc"));
    }

    [Fact]
    public void Deno_comes_first_and_the_downloaded_quickjs_is_used_without_it()
    {
        using var folder = new TemporaryFolder();
        var end = OperatingSystem.IsWindows() ? ".exe" : "";
        Assert.Null(JsRuntime.Find(folder.Path, [folder.Path + "/bin"]));
        folder.File("qjs" + end);
        Assert.Equal("quickjs", JsRuntime.Find(folder.Path, [folder.Path + "/bin"])?.Kind);
        folder.File("bin/deno" + end);
        Assert.Equal("deno", JsRuntime.Find(folder.Path, [folder.Path + "/bin"])?.Kind);
    }

    [Theory]
    [InlineData("github.com", 64, true), InlineData("github.com", 63, false), InlineData("example.com", 64, null)]
    public void A_tool_needs_a_checksum_and_a_github_address(string host, int length, bool? digest)
    {
        var release = JsonDocument.Parse($$"""{"assets":[{"name":"other"},{"name":"qjs","browser_download_url":"https://{{host}}/a/qjs","size":5,"digest":"sha256:{{new string('a', length)}}"}]}""").RootElement;
        var asset = YtDlpManager.Asset(release, "qjs", out var hash);
        Assert.Equal(digest != null, asset != null);
        Assert.Equal(digest == true, hash != null);
        Assert.Null(YtDlpManager.Asset(release, "missing", out _));
    }

    // ---- What a room shares ----

    [Fact]
    public void A_room_shares_the_page_and_everyone_gets_the_same_identity()
    {
        var sent = JsonSerializer.SerializeToElement(new RoomUrlState("https://www.youtube.com/watch?v=abc", "Talk", 60000, 3), new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var read = UrlPlayback.FromRoomJsonElement(sent);
        Assert.Equal(new("https://www.youtube.com/watch?v=abc", "Talk", 60000, 3), read);
        Assert.Equal(UrlPlayback.ComputeUrlIdentity("https://www.youtube.com/watch?v=abc"), UrlPlayback.ComputeUrlIdentity(read!.Url));
        Assert.DoesNotContain("googlevideo", sent.GetRawText());
        Assert.Null(UrlPlayback.FromRoomJsonElement(JsonDocument.Parse("""{"url":"file:///etc/passwd","title":"x"}""").RootElement));
        Assert.Null(UrlPlayback.FromRoomJsonElement(JsonDocument.Parse("""{"url":5}""").RootElement));
        Assert.Null(UrlPlayback.FromRoomJsonElement(JsonDocument.Parse("[]").RootElement));
    }

    // ---- Reading in pieces ----

    private sealed class Site(byte[] file) : HttpMessageHandler
    {
        public ConcurrentQueue<(long From, long To)> Asked { get; } = [];
        public int FailFirst;
        public HttpStatusCode? Refuse;
        public bool WholeOnly;
        public string? Agent;
        /// <summary>Addresses that contain this only work up to the given byte, or not at all.</summary>
        public string RefusedAddress = "-";
        public long RefusedFrom;
        public int NoNetwork;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
        {
            var range = request.Headers.Range!.Ranges.Single();
            var (from, to) = (range.From!.Value, Math.Min(range.To!.Value, file.Length - 1));
            Asked.Enqueue((from, range.To.Value));
            Agent = request.Headers.UserAgent.ToString();
            if (Interlocked.Decrement(ref NoNetwork) >= 0) throw new HttpRequestException("No network");
            if (request.RequestUri!.AbsolutePath.Contains(RefusedAddress) && range.To > RefusedFrom) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden));
            if (Refuse is { } status) return Task.FromResult(new HttpResponseMessage(status));
            if (WholeOnly) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(file) });
            if (from >= file.Length)
            {
                var past = new HttpResponseMessage(HttpStatusCode.RequestedRangeNotSatisfiable) { Content = new ByteArrayContent([]) };
                past.Content.Headers.ContentRange = new(file.Length);
                return Task.FromResult(past);
            }
            var part = file[(int)from..(int)(to + 1)];
            // Breaks off half way, as a bad connection does.
            if (Interlocked.Decrement(ref FailFirst) >= 0) part = part[..(part.Length / 2)];
            var response = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new StreamContent(new MemoryStream(part)) };
            response.Content.Headers.ContentRange = new ContentRangeHeaderValue(from, to, file.Length);
            response.Content.Headers.ContentType = new("video/mp4");
            return Task.FromResult(response);
        }
    }

    private static readonly byte[] File = MakeFile();
    private static byte[] MakeFile() { var bytes = new byte[LinkStream.PieceSize * 2 + 12345]; new Random(5).NextBytes(bytes); return bytes; }

    private static async Task<HttpResponseMessage> Ask(string address, long? from = null, long? to = null, string method = "GET")
    {
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        var request = new HttpRequestMessage(new(method), address);
        if (from != null) request.Headers.Range = new(from, to);
        return await client.SendAsync(request);
    }

    [Fact]
    public async Task A_file_arrives_whole_although_it_is_read_in_pieces()
    {
        var site = new Site(File) { FailFirst = 2 };
        using var stream = new LinkStream(["https://cdn.test/video"], "Agent/1", null, new HttpClient(site));
        using var answer = await Ask(stream.Address(0));
        Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
        Assert.Equal("video/mp4", answer.Content.Headers.ContentType?.MediaType);
        var received = await answer.Content.ReadAsByteArrayAsync();
        Assert.True(received.AsSpan().SequenceEqual(File));
        Assert.All(site.Asked, r => Assert.True(r.To - r.From < LinkStream.PieceSize));
        // Three pieces, and two that went on where they had broken off.
        Assert.Equal(5, site.Asked.Count);
        Assert.Equal("Agent/1", site.Agent);
        Assert.False(stream.Waiting);
    }

    [Theory]
    [InlineData(0L, 9L), InlineData(LinkStream.PieceSize - 5L, LinkStream.PieceSize + 5L), InlineData(LinkStream.PieceSize * 2L + 12000, null)]
    public async Task A_part_of_the_file(long from, long? to)
    {
        using var stream = new LinkStream(["https://cdn.test/video"], null, null, new HttpClient(new Site(File)));
        using var answer = await Ask(stream.Address(0), from, to);
        var end = to ?? File.Length - 1;
        Assert.Equal(HttpStatusCode.PartialContent, answer.StatusCode);
        Assert.Equal((from, end, (long)File.Length), (answer.Content.Headers.ContentRange!.From, answer.Content.Headers.ContentRange.To, answer.Content.Headers.ContentRange.Length));
        var received = await answer.Content.ReadAsByteArrayAsync();
        Assert.True(received.AsSpan().SequenceEqual(File.AsSpan((int)from..(int)(end + 1))));
    }

    [Fact]
    public async Task Only_the_player_that_knows_the_address_gets_an_answer()
    {
        var site = new Site(File);
        using var stream = new LinkStream(["https://cdn.test/video", "https://cdn.test/sound"], null, null, new HttpClient(site));
        var address = new Uri(stream.Address(1));
        Assert.Equal("127.0.0.1", address.Host);
        foreach (var path in new[] { "/", "/0", "/wrong/0", address.AbsolutePath[..^1] + "2", address.AbsolutePath[..^1] + "-1" })
        {
            using var answer = await Ask($"http://127.0.0.1:{address.Port}{path}");
            Assert.Equal(HttpStatusCode.NotFound, answer.StatusCode);
        }
        using (var post = await Ask(stream.Address(0), method: "POST")) Assert.Equal(HttpStatusCode.NotFound, post.StatusCode);
        Assert.Empty(site.Asked);
        using var head = await Ask(stream.Address(1), method: "HEAD");
        Assert.Equal(File.Length, head.Content.Headers.ContentLength);
    }

    [Fact]
    public async Task Asking_past_the_end_is_refused()
    {
        using var stream = new LinkStream(["https://cdn.test/video"], null, null, new HttpClient(new Site(File)));
        using var answer = await Ask(stream.Address(0), File.Length + 10L * LinkStream.PieceSize);
        Assert.Equal(HttpStatusCode.RequestedRangeNotSatisfiable, answer.StatusCode);
    }

    [Theory]
    [InlineData(true), InlineData(false)]
    public async Task A_site_that_does_not_help_ends_the_request(bool whole)
    {
        var site = new Site(File) { WholeOnly = whole, Refuse = whole ? null : HttpStatusCode.Forbidden };
        using var stream = new LinkStream(["https://cdn.test/video"], null, null, new HttpClient(site));
        await Assert.ThrowsAnyAsync<HttpRequestException>(() => Ask(stream.Address(0)));
        Assert.False(stream.Waiting);
    }

    [Theory]
    [InlineData(0L), InlineData(LinkStream.PieceSize + 9L)]
    public async Task An_address_that_the_site_refuses_is_replaced(long refusedFrom)
    {
        var site = new Site(File) { RefusedAddress = "bad", RefusedFrom = refusedFrom };
        var asked = 0;
        using var stream = new LinkStream(["https://cdn.test/bad/video", "https://cdn.test/bad/sound"], null, null, new HttpClient(site),
            _ => Task.FromResult<string[]?>(Interlocked.Increment(ref asked) == 1 ? ["https://cdn.test/bad/2", "https://cdn.test/bad/2"] : ["https://cdn.test/good", "https://cdn.test/good"]));
        var failed = false;
        stream.Failed += _ => failed = true;
        using var video = await Ask(stream.Address(0));
        using var sound = await Ask(stream.Address(1));
        Assert.True((await video.Content.ReadAsByteArrayAsync()).AsSpan().SequenceEqual(File));
        Assert.True((await sound.Content.ReadAsByteArrayAsync()).AsSpan().SequenceEqual(File));
        // Once for both files together.
        Assert.Equal(2, asked);
        Assert.False(failed);
    }

    [Fact]
    public async Task A_site_that_keeps_refusing_is_not_asked_forever()
    {
        var asked = 0;
        var failed = new TaskCompletionSource<bool>();
        using var stream = new LinkStream(["https://cdn.test/bad"], null, null, new HttpClient(new Site(File) { RefusedAddress = "bad", RefusedFrom = -1 }),
            _ => Task.FromResult<string[]?>([$"https://cdn.test/bad/{Interlocked.Increment(ref asked)}"]));
        stream.Failed += refused => failed.TrySetResult(refused);
        await Assert.ThrowsAnyAsync<HttpRequestException>(() => Ask(stream.Address(0)));
        Assert.True(await failed.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(4, asked);
    }

    [Fact]
    public async Task The_video_goes_on_after_the_network_was_gone()
    {
        using var stream = new LinkStream(["https://cdn.test/video"], null, null, new HttpClient(new Site(File) { NoNetwork = 5 }));
        using var answer = await Ask(stream.Address(0), 0, 9);
        Assert.True((await answer.Content.ReadAsByteArrayAsync()).AsSpan().SequenceEqual(File.AsSpan(0, 10)));
    }

    [Fact]
    public async Task Nothing_answers_after_the_video_is_closed()
    {
        var stream = new LinkStream(["https://cdn.test/video"], null, null, new HttpClient(new Site(File)));
        var port = new Uri(stream.Address(0)).Port;
        stream.Dispose();
        using var client = new TcpClient();
        await Assert.ThrowsAnyAsync<SocketException>(() => client.ConnectAsync(IPAddress.Loopback, port));
    }
}
