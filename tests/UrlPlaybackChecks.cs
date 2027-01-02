using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace SideRow.Desktop;

internal static class UrlPlaybackChecks
{
    private sealed class LoopbackRewriteHandler(int port) : DelegatingHandler(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseProxy = false
    })
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var uri = request.RequestUri ?? throw new InvalidOperationException("Missing URI");
            if (string.Equals(uri.Host, "api.github.com", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(uri.Host, "objects.githubusercontent.com", StringComparison.OrdinalIgnoreCase))
            {
                request.RequestUri = new UriBuilder(uri)
                {
                    Scheme = Uri.UriSchemeHttp,
                    Host = "127.0.0.1",
                    Port = port
                }.Uri;
                return base.SendAsync(request, token);
            }
            throw new InvalidOperationException($"Unexpected outbound host in UrlPlaybackChecks: {uri}");
        }
    }

    private static void Require(bool condition, string name)
    {
        if (!condition) throw new Exception("UrlPlaybackChecks failed: " + name);
    }

    internal static async Task Run()
    {
        CheckUrlValidation();
        CheckYtDlpArgumentsAndErrors();
        CheckMetadataParsing();
        CheckRoomUrlAndPlaylistSanitization();
        CheckDeepLinks();
        await CheckYtDlpDownloadAndVerify();
    }

    private static void CheckUrlValidation()
    {
        Require(UrlPlayback.TryNormalizeUrl("  https://example.com/video.mp4  ", out var uri, out var norm, out var err) &&
                uri != null && norm == "https://example.com/video.mp4" && err == "" &&
                UrlPlayback.IsDirectMediaUrl(uri), "direct https mp4");

        Require(UrlPlayback.TryNormalizeUrl("http://example.com/stream/playlist.m3u8?token=abc", out uri, out _, out _) &&
                uri != null && UrlPlayback.IsDirectMediaUrl(uri), "direct hls m3u8");

        Require(UrlPlayback.TryNormalizeUrl("https://www.youtube.com/watch?v=dQw4w9WgXcQ", out uri, out _, out _) &&
                uri != null && !UrlPlayback.IsDirectMediaUrl(uri), "non-direct page url");

        // Reject unsafe schemes, credentials, argument injection, control chars, oversized URLs
        foreach (var bad in new[]
        {
            "", "   ", "file:///etc/passwd", "javascript:alert(1)", "ftp://example.com/a.mp4",
            "https://user:pass@example.com/a.mp4", "--exec=calc", "https://example.com/a\r\n.mp4",
            "https://example.com/" + new string('a', 2100)
        })
        {
            Require(!UrlPlayback.TryNormalizeUrl(bad, out _, out _, out var badErr) && badErr == "url.errorInvalid",
                $"rejected invalid url '{bad[..Math.Min(32, bad.Length)]}'");
        }

        var id1 = UrlPlayback.ComputeUrlIdentity("https://example.com/a");
        var id2 = UrlPlayback.ComputeUrlIdentity("https://example.com/a");
        var id3 = UrlPlayback.ComputeUrlIdentity("https://example.com/b");
        Require(id1.Length == 64 && id1 == id2 && id1 != id3, "deterministic url identity hash");
    }

    private static void CheckYtDlpArgumentsAndErrors()
    {
        var args = YtDlpManager.BuildResolveArguments("https://example.com/watch?v=1");
        var sepIndex = Array.IndexOf(args, "--");
        Require(sepIndex > 0 && sepIndex == args.Length - 2 && args[^1] == "https://example.com/watch?v=1",
            "yt-dlp always passes -- terminator before URL");
        Require(args.Contains("--dump-single-json") && args.Contains("--no-playlist"), "yt-dlp metadata flags");

        Require(YtDlpManager.ReleaseAssetName(OSPlatform.Windows) == "yt-dlp.exe", "win asset name");
        Require(YtDlpManager.ReleaseAssetName(OSPlatform.OSX) == "yt-dlp_macos", "mac asset name");
        Require(YtDlpManager.ReleaseAssetName(OSPlatform.Linux) == "yt-dlp_linux", "linux asset name");

        Require(YtDlpManager.LocalBinaryName(OSPlatform.Windows) == "yt-dlp.exe", "win local name");
        Require(YtDlpManager.LocalBinaryName(OSPlatform.OSX) == "yt-dlp", "mac local name");
        Require(YtDlpManager.LocalBinaryName(OSPlatform.Linux) == "yt-dlp", "linux local name");

        Require(YtDlpManager.ClassifyError("ERROR: This video is DRM protected", 1) == "url.errorDrm", "drm error");
        Require(YtDlpManager.ClassifyError("ERROR: Private video. Sign in if you've been granted access", 1) == "url.errorUnavailable", "private error");
        Require(YtDlpManager.ClassifyError("ERROR: Unsupported URL: https://example.com", 1) == "url.errorUnsupported", "unsupported error");
        Require(YtDlpManager.ClassifyError("ERROR: something unexpected", 1) == "url.errorResolveFailed", "fallback error");

        var found = YtDlpManager.FindExecutable(
            toolsRoot: "/tools",
            searchPaths: ["/usr/bin"],
            os: OSPlatform.Linux,
            fileExists: p => p.Replace('\\', '/') == "/tools/yt-dlp");
        Require(found != null && found.Replace('\\', '/') == "/tools/yt-dlp", "finds yt-dlp in tools root first");
    }

    private static void CheckMetadataParsing()
    {
        const string sampleJson = """
        {
          "title": "Sample\u202E Talk",
          "webpage_url": "https://example.com/watch?v=canonical",
          "duration": 125.5,
          "is_live": false,
          "formats": [
            { "url": "https://cdn.example.com/video-only.mp4", "ext": "mp4", "vcodec": "avc1", "acodec": "none", "height": 1080, "tbr": 3000 },
            { "url": "https://cdn.example.com/hls.m3u8", "ext": "mp4", "protocol": "m3u8_native", "vcodec": "avc1", "acodec": "mp4a", "height": 1080, "tbr": 2500, "http_headers": { "User-Agent": "TestAgent/1.0" } },
            { "url": "https://cdn.example.com/muxed-720.mp4", "ext": "mp4", "protocol": "https", "vcodec": "avc1", "acodec": "mp4a", "height": 720, "tbr": 1500, "http_headers": { "User-Agent": "TestAgent/1.0" } }
          ]
        }
        """;
        var parsed = YtDlpManager.ParseMetadataJson(sampleJson, "https://example.com/short");
        Require(parsed.CanonicalUrl == "https://example.com/watch?v=canonical", "canonical webpage_url");
        Require(parsed.StreamUrl == "https://cdn.example.com/hls.m3u8" && parsed.AudioStreamUrl == null, "highest video that has sound");
        var smaller = YtDlpManager.ParseMetadataJson(sampleJson, "https://example.com/short", 720);
        Require(smaller.StreamUrl == "https://cdn.example.com/muxed-720.mp4", "highest quality setting is kept");
        Require(parsed.Title == "Sample Talk", "sanitized title");
        Require(parsed.DurationMs == 125500, "duration converted to ms");
        Require(parsed.UserAgent == "TestAgent/1.0", "extracts user-agent");

        // DRM flag rejected
        var drmThrown = false;
        try { YtDlpManager.ParseMetadataJson("""{"title":"Locked","drm":true,"url":"https://cdn.example.com/a.mp4"}""", "https://example.com/locked"); }
        catch (UrlPlaybackException ex) when (ex.MessageKey == "url.errorDrm") { drmThrown = true; }
        Require(drmThrown, "drm metadata rejected");

        // Unsafe stream scheme rejected
        var unsafeThrown = false;
        try { YtDlpManager.ParseMetadataJson("""{"title":"Bad","url":"file:///etc/passwd"}""", "https://example.com/bad"); }
        catch (UrlPlaybackException ex) when (ex.MessageKey == "url.errorUnsupported") { unsafeThrown = true; }
        Require(unsafeThrown, "unsafe stream URL rejected");
    }

    private static void CheckRoomUrlAndPlaylistSanitization()
    {
        var clean = UrlPlayback.SanitizeRoomUrl(new RoomUrlState("https://example.com/watch?v=1", "Bad\u202ETitle", -10, -2));
        Require(clean != null && clean.Url == "https://example.com/watch?v=1" && clean.Title == "BadTitle" && clean.DurationMs == 0 && clean.Revision == 0,
            "sanitize room url");
        Require(UrlPlayback.SanitizeRoomUrl(new RoomUrlState("javascript:alert(1)", "Bad", 0, 1)) == null,
            "reject unsafe room url");

        var item = RoomPlaylistManager.SanitizeItem(new PlaylistItemMeta("u1", "Stream Item", 60000, "", 0, "https://example.com/v.mp4"));
        Require(item.Url == "https://example.com/v.mp4", "playlist preserves valid url");
        var badItem = RoomPlaylistManager.SanitizeItem(new PlaylistItemMeta("u2", "Bad Item", 0, "", 0, "file:///tmp/x.mp4"));
        Require(badItem.Url == "", "playlist strips invalid url");
    }

    private static void CheckDeepLinks()
    {
        var encodedMovie = Uri.EscapeDataString("https://dl.example.com/movies/Inception.2010.1080p.mkv?sig=a&b=2");
        var encodedTitle = Uri.EscapeDataString("تلقین (2010)");
        Require(DeepLink.TryParse($"siderow://play?url={encodedMovie}&title={encodedTitle}&room=ABCD-EFGH-JKLM", out var req) &&
                req != null &&
                req.Kind == DeepLinkKind.Play &&
                req.Url == "https://dl.example.com/movies/Inception.2010.1080p.mkv?sig=a&b=2" &&
                req.Title == "تلقین (2010)" &&
                req.RoomCode == "ABCD-EFGH-JKLM",
            "valid siderow://play with encoded url, title, and room code");

        Require(DeepLink.TryParse("siderow://join?code=SR1-abc123", out var joinReq) &&
                joinReq != null &&
                joinReq.Kind == DeepLinkKind.Join &&
                joinReq.RoomCode == "SR1-abc123",
            "valid siderow://join with SR1 code");

        Require(DeepLink.TryParse("https://dl.example.com/film.mp4", out var directReq) &&
                directReq != null &&
                directReq.Kind == DeepLinkKind.Play &&
                directReq.Url == "https://dl.example.com/film.mp4",
            "direct https URL argument");

        var cliReq = DeepLink.FromCommandLine(["--some-flag", $"siderow://play?url={encodedMovie}"]);
        Require(cliReq != null && cliReq.Kind == DeepLinkKind.Play &&
                cliReq.Url == "https://dl.example.com/movies/Inception.2010.1080p.mkv?sig=a&b=2",
            "extracts deep link from CLI args");

        foreach (var bad in new[]
        {
            "", "   ", "siderow://unknown?url=https://example.com/a.mp4",
            "siderow://play?url=" + Uri.EscapeDataString("file:///etc/passwd"),
            "siderow://play?url=" + Uri.EscapeDataString("javascript:alert(1)"),
            "siderow://play?url=" + Uri.EscapeDataString("https://user:pass@example.com/a.mp4"),
            "siderow://play", "siderow://join",
            "siderow://play?url=https://example.com/a.mp4\r\n",
            "siderow://play?url=https://example.com/" + new string('x', 4200)
        })
        {
            Require(!DeepLink.TryParse(bad, out _),
                $"rejected invalid deep link '{bad[..Math.Min(40, bad.Length)]}'");
        }
    }

    private static async Task CheckYtDlpDownloadAndVerify()
    {
        var fakeBinary = Encoding.UTF8.GetBytes("fake-yt-dlp-binary-payload-v1");
        var validHash = Convert.ToHexStringLower(SHA256.HashData(fakeBinary));
        var wrongHash = new string('f', 64);
        var assetName = YtDlpManager.ReleaseAssetName(OSPlatform.Windows);
        var useBadHash = false;

        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var serverCts = new CancellationTokenSource();

        var serverTask = Task.Run(async () =>
        {
            while (!serverCts.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await listener.AcceptTcpClientAsync(serverCts.Token); }
                catch { break; }

                _ = Task.Run(async () =>
                {
                    using (client)
                    await using (var stream = client.GetStream())
                    {
                        var buf = new byte[4096];
                        var n = await stream.ReadAsync(buf, serverCts.Token);
                        if (n <= 0) return;
                        var firstLine = Encoding.ASCII.GetString(buf, 0, n).Split("\r\n")[0];
                        var parts = firstLine.Split(' ');
                        if (parts.Length < 2) return;
                        var reqPath = parts[1];

                        async Task Send(string status, string contentType, byte[] body)
                        {
                            var header = $"HTTP/1.1 {status}\r\nContent-Type: {contentType}\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n";
                            await stream.WriteAsync(Encoding.ASCII.GetBytes(header), serverCts.Token);
                            await stream.WriteAsync(body, serverCts.Token);
                        }

                        if (reqPath == "/repos/yt-dlp/yt-dlp/releases/latest")
                        {
                            var json = $$"""
                            {
                              "assets": [
                                { "name": "SHA2-256SUMS", "browser_download_url": "https://github.com/yt-dlp/yt-dlp/releases/download/latest/SHA2-256SUMS", "size": 128 },
                                { "name": "{{assetName}}", "browser_download_url": "https://objects.githubusercontent.com/yt-dlp/{{assetName}}", "size": {{fakeBinary.Length}} }
                              ]
                            }
                            """;
                            await Send("200 OK", "application/json", Encoding.UTF8.GetBytes(json));
                        }
                        else if (reqPath.EndsWith("/SHA2-256SUMS", StringComparison.Ordinal))
                        {
                            var hash = useBadHash ? wrongHash : validHash;
                            var sums = $"{hash}  {assetName}\n";
                            await Send("200 OK", "text/plain", Encoding.UTF8.GetBytes(sums));
                        }
                        else if (reqPath.EndsWith("/" + assetName, StringComparison.Ordinal))
                        {
                            await Send("200 OK", "application/octet-stream", fakeBinary);
                        }
                        else
                        {
                            await Send("404 Not Found", "text/plain", []);
                        }
                    }
                });
            }
        });

        var toolsDir = Directory.CreateTempSubdirectory("sr-ytdlp-test-");
        try
        {
            using var http = new HttpClient(new LoopbackRewriteHandler(port));

            // Valid download & SHA-256 verification
            var savedPath = await YtDlpManager.DownloadAndVerifyAsync(
                progress: null,
                token: CancellationToken.None,
                httpClient: http,
                toolsRoot: toolsDir.FullName,
                os: OSPlatform.Windows);
            Require(File.Exists(savedPath) && (await File.ReadAllBytesAsync(savedPath)).AsSpan().SequenceEqual(fakeBinary),
                "yt-dlp download verified and stored in toolsRoot");

            // Bad SHA-256 rejects and cleans up .part
            useBadHash = true;
            var badToolsDir = Path.Combine(toolsDir.FullName, "bad");
            var checksumFailed = false;
            try
            {
                await YtDlpManager.DownloadAndVerifyAsync(
                    progress: null,
                    token: CancellationToken.None,
                    httpClient: http,
                    toolsRoot: badToolsDir,
                    os: OSPlatform.Windows);
            }
            catch (UpdateChecksumException) { checksumFailed = true; }
            Require(checksumFailed, "bad yt-dlp checksum throws UpdateChecksumException");
            Require(!Directory.Exists(badToolsDir) || Directory.GetFiles(badToolsDir).Length == 0,
                "bad yt-dlp download cleans up .part");
        }
        finally
        {
            serverCts.Cancel();
            listener.Stop();
            try { await serverTask; } catch { }
            toolsDir.Delete(recursive: true);
        }
    }
}
