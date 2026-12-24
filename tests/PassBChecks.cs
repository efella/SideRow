using System.Buffers.Binary;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace SideRow.Desktop;

internal static class PassBChecks
{
    private static void Require(bool condition, string name)
    {
        if (!condition) throw new Exception("PassBChecks failed: " + name);
    }

    internal static async Task Run()
    {
        CheckDualSubtitles();
        await CheckOpenSubtitlesAsync();
        await CheckSubtitleTranslatorAsync();
        await CheckProxyTranscoderAsync();
    }

    private static void CheckDualSubtitles()
    {
        // SRT parsing, HTML tag stripping, overlapping cues, binary search, offset
        var srt = """
            1
            00:00:01,000 --> 00:00:05,000
            <i>Hello</i> &amp; welcome

            2
            00:00:03,000 --> 00:00:06,000
            <font color="#ffff00">Second</font> line

            malformed block without timestamp

            3
            00:00:08,000 --> 00:00:09,500
            مرحبا بالعالم
            """;
        var srtTrack = SubtitleParser.Parse(srt, ".srt");
        Require(srtTrack.Count == 3, $"SRT expected 3 cues, got {srtTrack.Count}");
        Require(srtTrack.GetActiveText(1500) == "Hello & welcome", "SRT cue 1 stripped HTML & entity");
        Require(srtTrack.GetActiveText(3500) == "Hello & welcome\nSecond line", "SRT overlapping cues returned in order");
        Require(srtTrack.GetActiveText(2500, offsetMs: 1000) == "Hello & welcome\nSecond line", "secondary +offsetMs lookup");
        Require(srtTrack.GetActiveText(7000) == "", "gap returns empty string");
        Require(SubtitleParser.IsRtlText(srtTrack.GetActiveText(8500)), "Arabic cue detected as RTL");
        Require(!SubtitleParser.IsRtlText("Hello world"), "English cue detected as LTR");

        // VTT parsing (skips WEBVTT, NOTE, STYLE; supports MM:SS.mmm)
        var vtt = """
            WEBVTT

            NOTE ignore this comment

            STYLE
            ::cue { color: yellow; }

            00:02.000 --> 00:05.500 align:center
            <v Alice>Testing <b>VTT</b></v>
            """;
        var vttTrack = SubtitleParser.Parse(vtt, ".vtt");
        Require(vttTrack.Count == 1, "VTT cue count");
        Require(vttTrack.GetActiveText(2500) == "Testing VTT", "VTT tag stripping and MM:SS timestamp");

        // ASS parsing with override tags, \N, commas in text, drawing mode
        var ass = """
            [Script Info]
            Title: Test

            [Events]
            Format: Layer, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text
            Dialogue: 0,0:00:01.00,0:00:04.25,Default,,0,0,0,,{\i1\pos(100,200)}First, line\NSecond line
            Dialogue: 0,0:00:05.00,0:00:06.00,Default,,0,0,0,,{\p1}m 0 0 l 100 100{\p0}Clean
            """;
        var assTrack = SubtitleParser.Parse(ass, ".ass");
        Require(assTrack.Count == 2, "ASS cue count");
        Require(assTrack.GetActiveText(2000) == "First, line\nSecond line", "ASS commas, overrides, and \\N");
        Require(assTrack.GetActiveText(5200) == "Clean", "ASS drawing mode stripped");

        // UTF-16 BOM file & CP1254 Turkish file decoding + Preferences persistence
        var dir = Directory.CreateTempSubdirectory("sr-passb-sub-");
        try
        {
            var utf16Path = Path.Combine(dir.FullName, "utf16.srt");
            File.WriteAllText(utf16Path, "1\n00:00:01,000 --> 00:00:02,000\nUTF-16 test\n", Encoding.Unicode);
            Require(SubtitleParser.ParseFile(utf16Path).GetActiveText(1500) == "UTF-16 test", "UTF-16 BOM decode");

            var cp1254 = CodePagesEncodingProvider.Instance.GetEncoding(1254)!;
            var trPath = Path.Combine(dir.FullName, "sample.tr.srt");
            File.WriteAllBytes(trPath, cp1254.GetBytes("1\n00:00:01,000 --> 00:00:02,000\nŞeker gibi gün\n"));
            Require(SubtitleParser.ParseFile(trPath, 1254, "tr").GetActiveText(1500) == "Şeker gibi gün", "CP1254 Turkish decode");

            var prefsPath = Path.Combine(dir.FullName, "prefs.json");
            var prefs = new AppPreferences
            {
                DualSubPosition = "AbovePrimary",
                DualSubFontScale = 135,
                DualSubOpacity = 210,
                OpenSubtitlesIncludeAi = false,
                SubtitleTranslationProvider = "DeepL",
                OpenAiBaseUrl = "http://localhost:11434/v1/",
                OpenAiModel = "qwen2.5"
            };
            PreferencesStore.SaveAtomic(prefsPath, prefs);
            var loaded = PreferencesStore.Load(prefsPath).Preferences;
            Require(loaded.DualSubPosition == "AbovePrimary" && loaded.DualSubFontScale == 135 && loaded.DualSubOpacity == 210, "dual sub prefs round-trip");
            Require(!loaded.OpenSubtitlesIncludeAi && loaded.SubtitleTranslationProvider == "DeepL" && loaded.OpenAiBaseUrl == "http://localhost:11434/v1", "Pass B prefs sanitize and round-trip");
        }
        finally
        {
            dir.Delete(true);
        }
    }

    private sealed class FakeOpenSubtitlesHandler : HttpMessageHandler
    {
        public readonly List<HttpRequestMessage> Requests = [];
        public bool CdnSawApiKey;
        public bool CdnSawAuth;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(request);
            var uri = request.RequestUri!;

            if (uri.Host == "cdn.example.test")
            {
                CdnSawApiKey = request.Headers.Contains("Api-Key");
                CdnSawAuth = request.Headers.Authorization != null;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("1\n00:00:01,000 --> 00:00:02,000\nMerhaba\n", Encoding.UTF8)
                });
            }

            if (uri.AbsolutePath.EndsWith("/login", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"token":"jwt-test-token"}""", Encoding.UTF8, "application/json")
                });
            }

            if (uri.AbsolutePath.EndsWith("/subtitles", StringComparison.Ordinal))
            {
                var q = uri.Query;
                if (q.Contains("moviehash=", StringComparison.Ordinal))
                {
                    // Return only an English exact hash hit with imdb_id=123456 (0 Turkish hits)
                    var json = """
                        {
                          "data": [
                            {
                              "attributes": {
                                "language": "en",
                                "download_count": 500,
                                "hearing_impaired": false,
                                "ai_translated": false,
                                "machine_translated": false,
                                "moviehash_match": true,
                                "release": "Movie.2026.1080p.WEB-DL",
                                "feature_details": { "imdb_id": 123456, "title": "Test Movie", "year": 2026 },
                                "files": [{ "file_id": 101, "file_name": "movie.en.srt" }]
                              }
                            }
                          ]
                        }
                        """;
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(json, Encoding.UTF8, "application/json")
                    });
                }

                if (q.Contains("imdb_id=123456", StringComparison.Ordinal) && q.Contains("languages=tr", StringComparison.Ordinal))
                {
                    var json = """
                        {
                          "data": [
                            {
                              "attributes": {
                                "language": "tr",
                                "download_count": 120,
                                "hearing_impaired": true,
                                "ai_translated": true,
                                "machine_translated": false,
                                "moviehash_match": false,
                                "release": "Movie.2026.BluRay",
                                "feature_details": { "imdb_id": 123456, "title": "Test Movie", "year": 2026 },
                                "files": [{ "file_id": 202, "file_name": "movie.tr.srt" }]
                              }
                            }
                          ]
                        }
                        """;
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(json, Encoding.UTF8, "application/json")
                    });
                }
            }

            if (uri.AbsolutePath.EndsWith("/download", StringComparison.Ordinal))
            {
                var json = """
                    {
                      "link": "https://cdn.example.test/files/movie.tr.srt",
                      "file_name": "movie.tr.srt",
                      "requests": 1,
                      "remaining": 19,
                      "reset_time_utc": "2026-12-25T00:00:00Z"
                    }
                    """;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(json, Encoding.UTF8, "application/json")
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    private static async Task CheckOpenSubtitlesAsync()
    {
        // Deterministic moviehash check on 256 KiB synthetic buffer
        var data = new byte[256 * 1024];
        for (var i = 0; i < data.Length; i++)
            data[i] = (byte)(i % 251);
        ulong expected = (ulong)data.Length;
        unchecked
        {
            for (var i = 0; i < 65536; i += 8)
                expected += BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(i, 8));
            for (var i = data.Length - 65536; i < data.Length; i += 8)
                expected += BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(i, 8));
        }
        using (var ms = new MemoryStream(data))
        {
            var actual = OpenSubtitlesClient.ComputeMovieHash(ms);
            Require(actual == expected.ToString("x16"), $"moviehash mismatch: expected {expected:x16}, got {actual}");
        }
        using (var small = new MemoryStream(new byte[1024]))
            Require(OpenSubtitlesClient.ComputeMovieHash(small) == null, "< 128 KiB returns null hash");

        // Header + multi-language query + hash-to-IMDb fallback cascade + download isolation
        var handler = new FakeOpenSubtitlesHandler();
        using var http = new HttpClient(handler);
        using var client = new OpenSubtitlesClient(http, "https://mock.opensubtitles.test/api/v1");
        var cfg = new OpenSubtitlesConfig("test-key-123", Username: "alice", Password: "pw", Languages: "tr, en", IncludeAi: true);

        var resp = await client.SearchWithFallbackAsync(cfg, "0123456789abcdef", "Test Movie", ["tr", "en"]);
        Require(resp.UsedFallbackCascade && resp.FallbackLanguage == "tr", "hash-to-IMDb fallback cascade triggered");
        Require(resp.Results.Count == 2, $"expected 2 merged results, got {resp.Results.Count}");
        var trHit = resp.Results.First(r => r.Language == "tr");
        Require(trHit.FromDifferentReleaseFallback && trHit.AiTranslated && trHit.HearingImpaired, "fallback hit badges preserved");

        var searchReq = handler.Requests.First(r => r.RequestUri!.AbsolutePath.EndsWith("/subtitles") && r.RequestUri.Query.Contains("moviehash="));
        Require(searchReq.RequestUri!.Query.Contains("languages=tr,en"), "multi-language query formatted");
        Require(searchReq.Headers.GetValues("Api-Key").Single() == "test-key-123", "Api-Key header sent");
        Require(searchReq.Headers.UserAgent.ToString() == OpenSubtitlesClient.UserAgentValue, "User-Agent header sent");
        Require(searchReq.Headers.Authorization?.Parameter == "jwt-test-token", "JWT bearer token sent");

        var dir = Directory.CreateTempSubdirectory("sr-passb-dl-");
        try
        {
            var dl = await client.DownloadSubtitleAsync(cfg, trHit, dir.FullName);
            Require(dl.RemainingDownloads == 19 && File.Exists(dl.LocalPath), "download saved & quota parsed");
            Require(!handler.CdnSawApiKey && !handler.CdnSawAuth, "API key and bearer token not leaked to CDN");
        }
        finally
        {
            dir.Delete(true);
        }
    }

    private sealed class FakeOpenAiHandler : HttpMessageHandler
    {
        public int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            string replyContent;
            if (Calls == 1)
            {
                // Intentionally omit key "2" to test retry recovery
                replyContent = "```json\n{\"0\": \"Merhaba\", \"1\": \"Dünya\"}\n```";
            }
            else
            {
                replyContent = """{"0": "Merhaba", "1": "Dünya", "2": "Hoş geldin"}""";
            }
            var envelope = JsonSerializer.Serialize(new
            {
                choices = new[] { new { message = new { content = replyContent } } }
            });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(envelope, Encoding.UTF8, "application/json")
            });
        }
    }

    private static async Task CheckSubtitleTranslatorAsync()
    {
        // DeepL Free (:fx) vs Pro endpoint selection
        Require(SubtitleTranslator.ResolveDeepLEndpoint("abc123:fx") == SubtitleTranslator.DeepLFreeEndpoint, "DeepL :fx selects Free endpoint");
        Require(SubtitleTranslator.ResolveDeepLEndpoint("pro-key-999") == SubtitleTranslator.DeepLProEndpoint, "DeepL Pro selects Pro endpoint");

        // Batching (>35 cues splits into 2 batches)
        var many = Enumerable.Range(0, 40).Select(i => new SubtitleCue(i * 1000L, i * 1000L + 800, $"Line {i}")).ToArray();
        var batches = SubtitleTranslator.CreateBatches(many, 35);
        Require(batches.Count == 2 && batches[0].Count == 35 && batches[1].Count == 5, "35-cue batch splitting");

        // OpenAI fenced JSON + mismatch retry recovery + exact timestamp preservation
        var dir = Directory.CreateTempSubdirectory("sr-passb-tr-");
        try
        {
            var src = Path.Combine(dir.FullName, "movie.en.srt");
            var srt = """
                1
                00:00:01,250 --> 00:00:03,500
                Hello

                2
                00:00:04,000 --> 00:00:06,750
                World

                3
                00:00:07,100 --> 00:00:09,000
                Welcome
                """;
            File.WriteAllText(src, srt, new UTF8Encoding(false));

            var handler = new FakeOpenAiHandler();
            using var http = new HttpClient(handler);
            var cfg = new SubtitleTranslationConfig(TranslationProvider.OpenAiCompatible, OpenAiBaseUrl: "http://localhost:11434/v1", OpenAiModel: "llama3.1");
            var res = await SubtitleTranslator.TranslateFileAsync(src, "tr", cfg, dir.FullName, httpClient: http);
            Require(handler.Calls == 2, "retried once on cue count mismatch");
            Require(res.FallbackCueCount == 0, "retry recovered all cues");
            Require(Path.GetFileName(res.OutputPath) == "movie.en.tr.srt", "translated filename format");

            var outTrack = SubtitleParser.ParseFile(res.OutputPath);
            Require(outTrack.Count == 3, "translated cue count preserved");
            Require(outTrack.Cues[0].StartMs == 1250 && outTrack.Cues[0].EndMs == 3500 && outTrack.Cues[0].Text == "Merhaba", "cue 1 exact timestamp & text");
            Require(outTrack.Cues[2].StartMs == 7100 && outTrack.Cues[2].EndMs == 9000 && outTrack.Cues[2].Text == "Hoş geldin", "cue 3 exact timestamp & text");
        }
        finally
        {
            dir.Delete(true);
        }
    }

    private static async Task CheckProxyTranscoderAsync()
    {
        // Argument checks across all 3 presets
        foreach (var preset in ProxyPreset.All)
        {
            var args = ProxyTranscoder.BuildEncodeArguments("in.mkv", "out.part.mp4", preset, "libx264");
            Require(args.Contains("-movflags") && args.Contains("+faststart"), $"{preset.Id} faststart");
            Require(args.Contains("-pix_fmt") && args.Contains("yuv420p"), $"{preset.Id} yuv420p");
            Require(args.Contains("-ac") && args.Contains("2") && args.Contains("-b:a") && args.Contains("160k"), $"{preset.Id} stereo AAC 160k");
            Require(args.Contains("-sn"), $"{preset.Id} safe -sn");
            Require(args.Any(a => a.Contains($"min(ih\\,{preset.MaxHeight})")), $"{preset.Id} scale filter");
        }

        // Progress parser check
        var parser = new ProxyProgressParser(durationMs: 100000, estimatedTotalBytes: 20_000_000, "libx264", false);
        Require(parser.FeedLine("out_time_us=50000000") == null, "progress buffers fields");
        parser.FeedLine("total_size=10000000");
        parser.FeedLine("speed=3.42x");
        var prog = parser.FeedLine("progress=continue");
        Require(prog != null && Math.Abs(prog.Percent - 50.0) < 0.1 && prog.SpeedText == "3.42x" && prog.CurrentBytes == 10000000, "progress line parsed");

        // Hardware-to-libx264 fallback & isolated proxy cache directory
        var cacheDir = Directory.CreateTempSubdirectory("sr-passb-cache-");
        var srcDir = Directory.CreateTempSubdirectory("sr-passb-src-");
        try
        {
            var inputFile = Path.Combine(srcDir.FullName, "movie.mkv");
            File.WriteAllText(inputFile, "fake");
            var attempts = new List<string>();
            ProxyTranscoder.ProcessRunner fakeRunner = (ff, args, onLine, ct) =>
            {
                var isProbe = args.Contains("null");
                var cIdx = args.ToList().IndexOf("-c:v");
                var enc = cIdx >= 0 ? args[cIdx + 1] : "";
                if (isProbe)
                    return Task.FromResult(enc == "h264_nvenc" ? 0 : 1);

                attempts.Add(enc);
                var outPath = args[^1];
                if (enc == "h264_nvenc")
                {
                    File.WriteAllText(outPath, "partial");
                    return Task.FromResult(1); // simulate runtime NVENC failure
                }
                File.WriteAllText(outPath, "complete-proxy-bytes");
                onLine?.Invoke("out_time_us=10000000");
                onLine?.Invoke("progress=end");
                return Task.FromResult(0);
            };

            var res = await ProxyTranscoder.TranscodeAsync(
                "ffmpeg", inputFile, 10000, ProxyPreset.Light720p,
                progress: null, ct: default,
                cacheRoot: cacheDir.FullName,
                osOverride: OSPlatform.Windows,
                runner: fakeRunner);

            Require(res.UsedSoftwareFallback && res.Encoder == "libx264", "fell back cleanly to libx264");
            Require(attempts.SequenceEqual(["h264_nvenc", "libx264"]), "tried hw encoder then software fallback");
            Require(res.OutputPath.StartsWith(ProxyTranscoder.GetProxyCacheDirectory(cacheDir.FullName), StringComparison.OrdinalIgnoreCase), "output isolated in CacheRoot/proxies/");
            Require(File.Exists(res.OutputPath) && !File.Exists(res.OutputPath + ".part.mp4"), "atomic rename removed .part.mp4");
            Require(Directory.GetFiles(srcDir.FullName).Length == 1, "source directory untouched");
            Require(ProxyTranscoder.GetCacheStats(cacheDir.FullName).FileCount == 1, "cache stats counted proxy file");
            Require(ProxyTranscoder.ClearCache(cacheDir.FullName) == 1 && ProxyTranscoder.GetCacheStats(cacheDir.FullName).FileCount == 0, "cache cleared cleanly");
        }
        finally
        {
            cacheDir.Delete(true);
            srcDir.Delete(true);
        }
    }
}
