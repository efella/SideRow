using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace SideRow.Desktop;

internal static class YtDlpManager
{
    internal const string LatestReleaseApiUrl = "https://api.github.com/repos/yt-dlp/yt-dlp/releases/latest";
    internal const string ChecksumsAssetName = "SHA2-256SUMS";
    private const long MaxChecksumsBytes = 1024L * 1024L;
    private const long MaxBinaryBytes = 150L * 1024L * 1024L;
    private const int MaxRedirects = 5;

    private static readonly HttpClient DownloadClient = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(2)
    })
    {
        Timeout = Timeout.InfiniteTimeSpan
    };

    private static OSPlatform CurrentPlatform =>
        OperatingSystem.IsWindows() ? OSPlatform.Windows :
        OperatingSystem.IsMacOS() ? OSPlatform.OSX : OSPlatform.Linux;

    internal static string ReleaseAssetName(OSPlatform? os = null)
    {
        var platform = os ?? CurrentPlatform;
        if (platform == OSPlatform.Windows) return "yt-dlp.exe";
        if (platform == OSPlatform.OSX) return "yt-dlp_macos";
        return "yt-dlp_linux";
    }

    internal static string LocalBinaryName(OSPlatform? os = null)
    {
        var platform = os ?? CurrentPlatform;
        return platform == OSPlatform.Windows ? "yt-dlp.exe" : "yt-dlp";
    }

    internal static string? FindExecutable(
        string? toolsRoot = null,
        IEnumerable<string>? searchPaths = null,
        OSPlatform? os = null,
        Func<string, bool>? fileExists = null)
    {
        var platform = os ?? CurrentPlatform;
        var exists = fileExists ?? File.Exists;
        var root = toolsRoot ?? ToolPlatform.ToolsRoot;
        var localName = LocalBinaryName(platform);
        var assetName = ReleaseAssetName(platform);

        if (!string.IsNullOrWhiteSpace(root))
        {
            var localPrimary = Path.Combine(root, localName);
            if (exists(localPrimary)) return localPrimary;
            if (!string.Equals(assetName, localName, StringComparison.Ordinal))
            {
                var localAsset = Path.Combine(root, assetName);
                if (exists(localAsset)) return localAsset;
            }
        }

        var dirs = new List<string>();
        if (searchPaths != null)
        {
            dirs.AddRange(searchPaths);
        }
        else
        {
            dirs.AddRange(ToolPlatform.SearchPath);
            if (platform != OSPlatform.Windows)
            {
                dirs.Add("/opt/homebrew/bin");
                dirs.Add("/usr/local/bin");
                dirs.Add("/usr/bin");
                var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                if (!string.IsNullOrWhiteSpace(home))
                    dirs.Add(Path.Combine(home, ".local", "bin"));
            }
        }

        var comparer = platform == OSPlatform.Windows ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        foreach (var dir in dirs.Where(d => !string.IsNullOrWhiteSpace(d)).Distinct(comparer))
        {
            var candidate = Path.Combine(dir, localName);
            if (exists(candidate)) return candidate;
        }
        return null;
    }

    internal static string[] BuildResolveArguments(string normalizedUrl) =>
    [
        "--dump-single-json",
        "--no-playlist",
        "--no-warnings",
        "--no-color",
        "-f",
        "best[ext=mp4][acodec!=none][vcodec!=none]/best[acodec!=none][vcodec!=none]/best",
        "--",
        normalizedUrl
    ];

    internal static async Task<string> DownloadAndVerifyAsync(
        IProgress<UpdateDownloadProgress>? progress,
        CancellationToken token,
        HttpClient? httpClient = null,
        string? toolsRoot = null,
        OSPlatform? os = null,
        Action? onVerifying = null,
        string? releaseApiUrl = null)
    {
        var platform = os ?? CurrentPlatform;
        var client = httpClient ?? DownloadClient;
        var root = toolsRoot ?? ToolPlatform.ToolsRoot;
        var assetName = ReleaseAssetName(platform);
        var localName = LocalBinaryName(platform);
        Directory.CreateDirectory(root);

        var partPath = Path.Combine(root, localName + ".part");
        var finalPath = Path.Combine(root, localName);
        if (File.Exists(partPath))
        {
            try { File.Delete(partPath); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        try
        {
            var apiUrl = new Uri(releaseApiUrl ?? LatestReleaseApiUrl);
            UpdateAsset? binaryAsset = null;
            UpdateAsset? checksumsAsset = null;

            using (var metaTimeout = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                metaTimeout.CancelAfter(TimeSpan.FromSeconds(30));
                using var metaRequest = new HttpRequestMessage(HttpMethod.Get, apiUrl);
                metaRequest.Headers.UserAgent.ParseAdd("SideRow/" + UpdateChecker.CurrentVersion);
                metaRequest.Headers.Accept.ParseAdd("application/vnd.github+json");
                using var metaResponse = await client.SendAsync(metaRequest, metaTimeout.Token).ConfigureAwait(false);
                metaResponse.EnsureSuccessStatusCode();
                using var json = JsonDocument.Parse(await metaResponse.Content.ReadAsByteArrayAsync(metaTimeout.Token).ConfigureAwait(false));
                if (json.RootElement.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
                {
                    foreach (var el in assets.EnumerateArray())
                    {
                        if (el.ValueKind != JsonValueKind.Object) continue;
                        var name = el.TryGetProperty("name", out var nEl) && nEl.ValueKind == JsonValueKind.String ? nEl.GetString() : null;
                        var rawUrl = el.TryGetProperty("browser_download_url", out var uEl) && uEl.ValueKind == JsonValueKind.String ? uEl.GetString() : null;
                        var size = el.TryGetProperty("size", out var sEl) && sEl.ValueKind == JsonValueKind.Number && sEl.TryGetInt64(out var parsedSize) && parsedSize >= 0
                            ? parsedSize
                            : 0L;
                        if (!UpdateChecker.IsSafeAssetFileName(name) || !Uri.TryCreate(rawUrl, UriKind.Absolute, out var uri) || !UpdateChecker.IsTrustedDownloadUrl(uri))
                            continue;
                        if (string.Equals(name, assetName, StringComparison.Ordinal))
                            binaryAsset = new UpdateAsset(name!, uri, size);
                        else if (string.Equals(name, ChecksumsAssetName, StringComparison.Ordinal))
                            checksumsAsset = new UpdateAsset(name!, uri, size);
                    }
                }
            }

            if (binaryAsset == null || checksumsAsset == null)
                throw new InvalidDataException($"Latest yt-dlp release is missing {assetName} or {ChecksumsAssetName}.");

            string sumsContent;
            using (var sumsTimeout = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                sumsTimeout.CancelAfter(TimeSpan.FromSeconds(30));
                using var sumsResponse = await SendWithValidatedRedirectsAsync(client, checksumsAsset.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, sumsTimeout.Token).ConfigureAwait(false);
                sumsResponse.EnsureSuccessStatusCode();
                await using var sumsStream = await sumsResponse.Content.ReadAsStreamAsync(sumsTimeout.Token).ConfigureAwait(false);
                using var ms = new MemoryStream();
                var smallBuffer = new byte[8192];
                while (true)
                {
                    var read = await sumsStream.ReadAsync(smallBuffer, sumsTimeout.Token).ConfigureAwait(false);
                    if (read == 0) break;
                    if (ms.Length + read > MaxChecksumsBytes)
                        throw new UpdateChecksumException(Localization.Loc.Instance["url.errorChecksum"]);
                    ms.Write(smallBuffer, 0, read);
                }
                sumsContent = Encoding.UTF8.GetString(ms.ToArray());
            }

            if (!UpdateInstaller.TryParseSha256Sums(sumsContent, assetName, out var expectedHash, out _))
                throw new UpdateChecksumException(Localization.Loc.Instance["url.errorChecksum"]);

            using (var response = await SendWithValidatedRedirectsAsync(client, binaryAsset.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false))
            {
                response.EnsureSuccessStatusCode();
                long? totalBytes = response.Content.Headers.ContentLength is > 0
                    ? response.Content.Headers.ContentLength
                    : (binaryAsset.Size > 0 ? binaryAsset.Size : null);

                progress?.Report(new UpdateDownloadProgress(0, totalBytes));
                await using (var input = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false))
                await using (var output = new FileStream(partPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 131072, useAsync: true))
                {
                    var buffer = new byte[131072];
                    long totalRead = 0;
                    long lastReportedMs = 0;
                    var watch = Stopwatch.StartNew();

                    while (true)
                    {
                        using var idle = CancellationTokenSource.CreateLinkedTokenSource(token);
                        idle.CancelAfter(TimeSpan.FromSeconds(60));
                        var count = await input.ReadAsync(buffer, idle.Token).ConfigureAwait(false);
                        if (count == 0) break;
                        totalRead += count;
                        if (totalRead > MaxBinaryBytes)
                            throw new InvalidDataException("Downloaded yt-dlp binary exceeded maximum allowed size.");
                        await output.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
                        if (watch.ElapsedMilliseconds - lastReportedMs >= 120)
                        {
                            lastReportedMs = watch.ElapsedMilliseconds;
                            progress?.Report(new UpdateDownloadProgress(totalRead, totalBytes));
                        }
                    }

                    progress?.Report(new UpdateDownloadProgress(totalRead, totalBytes));
                }
            }

            onVerifying?.Invoke();
            var verified = await UpdateInstaller.VerifyFileSha256Async(partPath, expectedHash, token).ConfigureAwait(false);
            if (!verified)
                throw new UpdateChecksumException(Localization.Loc.Instance["url.errorChecksum"]);

            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(partPath,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                    UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                    UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
            }

            File.Move(partPath, finalPath, overwrite: true);
            return finalPath;
        }
        catch
        {
            try { if (File.Exists(partPath)) File.Delete(partPath); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            throw;
        }
    }

    private static async Task<HttpResponseMessage> SendWithValidatedRedirectsAsync(
        HttpClient client,
        Uri initialUrl,
        HttpCompletionOption completionOption,
        CancellationToken token)
    {
        var current = initialUrl;
        for (var hop = 0; hop <= MaxRedirects; hop++)
        {
            if (!UpdateChecker.IsTrustedDownloadUrl(current))
                throw new InvalidDataException("Untrusted download redirect.");

            using var request = new HttpRequestMessage(HttpMethod.Get, current);
            request.Headers.UserAgent.ParseAdd("SideRow/" + UpdateChecker.CurrentVersion);
            var response = await client.SendAsync(request, completionOption, token).ConfigureAwait(false);

            if ((int)response.StatusCode is 301 or 302 or 303 or 307 or 308)
            {
                var location = response.Headers.Location;
                response.Dispose();
                if (location == null)
                    throw new InvalidDataException("Download redirect missing Location header.");
                if (hop == MaxRedirects)
                    throw new InvalidDataException("Too many download redirects.");
                current = new Uri(current, location);
                if (!UpdateChecker.IsTrustedDownloadUrl(current))
                    throw new InvalidDataException("Untrusted download redirect.");
                continue;
            }

            return response;
        }

        throw new InvalidDataException("Too many download redirects.");
    }

    internal static async Task<ResolvedUrlMedia> ResolveStreamAsync(
        string executablePath,
        string normalizedUrl,
        CancellationToken token)
    {
        if (!UrlPlayback.TryNormalizeUrl(normalizedUrl, out _, out var safeUrl, out var errorKey))
            throw new UrlPlaybackException(errorKey);

        var startInfo = ToolPlatform.Start(executablePath);
        foreach (var arg in BuildResolveArguments(safeUrl))
            startInfo.ArgumentList.Add(arg);

        using var process = Process.Start(startInfo)
            ?? throw new UrlPlaybackException("url.errorResolveFailed", "Failed to start yt-dlp.");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));

        var stdoutTask = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
        var stderrTask = process.StandardError.ReadToEndAsync(CancellationToken.None);

        try
        {
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try
            {
                if (!process.HasExited)
                    process.Kill(entireProcessTree: true);
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            if (token.IsCancellationRequested) throw;
            throw new UrlPlaybackException("url.errorResolveFailed", "Timed out resolving stream URL.");
        }

        var stdout = await stdoutTask.ConfigureAwait(false);
        var stderr = await stderrTask.ConfigureAwait(false);

        if (process.ExitCode != 0)
            throw new UrlPlaybackException(ClassifyError(stderr, process.ExitCode), stderr.Trim());

        return ParseMetadataJson(stdout, safeUrl);
    }

    internal static string ClassifyError(string? stderr, int exitCode)
    {
        var text = stderr ?? "";
        if (ContainsAny(text, "DRM", "Widevine", "FairPlay", "PlayReady", "drm protected"))
            return "url.errorDrm";
        if (ContainsAny(text,
            "Private video",
            "Video unavailable",
            "This video is private",
            "Sign in to confirm",
            "members-only",
            "HTTP Error 403",
            "HTTP Error 404",
            "not available in your country",
            "login required"))
            return "url.errorUnavailable";
        if (ContainsAny(text, "Unsupported URL", "No video formats found", "Unable to extract"))
            return "url.errorUnsupported";
        return exitCode == 0 ? "" : "url.errorResolveFailed";
    }

    private static bool ContainsAny(string haystack, params string[] needles)
    {
        foreach (var needle in needles)
        {
            if (haystack.Contains(needle, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    internal static ResolvedUrlMedia ParseMetadataJson(string json, string inputUrl)
    {
        if (string.IsNullOrWhiteSpace(json))
            throw new UrlPlaybackException("url.errorUnsupported", "Empty metadata output from yt-dlp.");

        JsonDocument doc;
        try { doc = JsonDocument.Parse(json); }
        catch (JsonException ex)
        {
            throw new UrlPlaybackException("url.errorResolveFailed", "Invalid JSON metadata from yt-dlp.", ex);
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new UrlPlaybackException("url.errorUnsupported");

            if (root.TryGetProperty("drm", out var drmEl) && drmEl.ValueKind == JsonValueKind.True)
                throw new UrlPlaybackException("url.errorDrm");

            var canonicalUrl = inputUrl;
            if (root.TryGetProperty("webpage_url", out var wpEl) && wpEl.ValueKind == JsonValueKind.String &&
                UrlPlayback.TryNormalizeUrl(wpEl.GetString(), out _, out var wpNorm, out _))
            {
                canonicalUrl = wpNorm;
            }

            var isLive = root.TryGetProperty("is_live", out var liveEl) && liveEl.ValueKind == JsonValueKind.True;
            long durationMs = 0;
            if (!isLive && root.TryGetProperty("duration", out var durEl) && durEl.ValueKind == JsonValueKind.Number &&
                durEl.TryGetDouble(out var durSec) && double.IsFinite(durSec) && durSec > 0)
            {
                durationMs = (long)Math.Round(durSec * 1000d);
            }

            var title = root.TryGetProperty("title", out var tEl) && tEl.ValueKind == JsonValueKind.String
                ? RoomPlaylistManager.SanitizeTitle(tEl.GetString())
                : "";
            if (title.Length == 0 && UrlPlayback.TryNormalizeUrl(canonicalUrl, out var cUri, out _, out _) && cUri != null)
                title = UrlPlayback.DefaultTitleFromUri(cUri);
            if (title.Length == 0) title = "Stream";

            string? streamUrl = null;
            string? audioStreamUrl = null;
            string? userAgent = null;
            string? referrer = null;

            // 1. Check top-level direct url if present.
            if (TryGetValidStreamUrl(root, out var topUrl))
            {
                streamUrl = topUrl;
                ExtractHeaders(root, out userAgent, out referrer);
            }

            // 2. Check formats array to prefer seekable muxed progressive MP4 or HLS.
            if (root.TryGetProperty("formats", out var formatsEl) && formatsEl.ValueKind == JsonValueKind.Array)
            {
                var best = SelectBestFormat(formatsEl);
                if (best != null)
                {
                    streamUrl = best.Value.Url;
                    userAgent = best.Value.UserAgent ?? userAgent;
                    referrer = best.Value.Referrer ?? referrer;
                }
            }

            // 3. Fallback to requested_formats (e.g. separate video + audio).
            if (streamUrl == null && root.TryGetProperty("requested_formats", out var reqEl) && reqEl.ValueKind == JsonValueKind.Array)
            {
                string? videoCandidate = null;
                string? audioCandidate = null;
                foreach (var fmt in reqEl.EnumerateArray())
                {
                    if (!TryGetValidStreamUrl(fmt, out var fmtUrl)) continue;
                    var vcodec = GetString(fmt, "vcodec");
                    var acodec = GetString(fmt, "acodec");
                    if (!string.Equals(vcodec, "none", StringComparison.OrdinalIgnoreCase) && videoCandidate == null)
                    {
                        videoCandidate = fmtUrl;
                        ExtractHeaders(fmt, out userAgent, out referrer);
                    }
                    else if (!string.Equals(acodec, "none", StringComparison.OrdinalIgnoreCase) && audioCandidate == null)
                    {
                        audioCandidate = fmtUrl;
                    }
                }
                if (videoCandidate != null)
                {
                    streamUrl = videoCandidate;
                    audioStreamUrl = audioCandidate;
                }
            }

            if (streamUrl == null)
                throw new UrlPlaybackException("url.errorUnsupported", "No LibVLC-compatible stream format found.");

            return new ResolvedUrlMedia(canonicalUrl, streamUrl, title, durationMs, isLive, audioStreamUrl, userAgent, referrer);
        }
    }

    private static (string Url, string? UserAgent, string? Referrer)? SelectBestFormat(JsonElement formatsEl)
    {
        (int Tier, int HeightScore, double Tbr, string Url, string? UserAgent, string? Referrer)? best = null;
        foreach (var fmt in formatsEl.EnumerateArray())
        {
            if (fmt.ValueKind != JsonValueKind.Object) continue;
            if (fmt.TryGetProperty("has_drm", out var hasDrm) && hasDrm.ValueKind == JsonValueKind.True) continue;
            if (!TryGetValidStreamUrl(fmt, out var url)) continue;

            var vcodec = GetString(fmt, "vcodec");
            var acodec = GetString(fmt, "acodec");
            var ext = GetString(fmt, "ext");
            var protocol = GetString(fmt, "protocol");

            var hasVideo = !string.IsNullOrEmpty(vcodec) && !string.Equals(vcodec, "none", StringComparison.OrdinalIgnoreCase);
            var hasAudio = !string.IsNullOrEmpty(acodec) && !string.Equals(acodec, "none", StringComparison.OrdinalIgnoreCase);
            var isHls = protocol.Contains("m3u8", StringComparison.OrdinalIgnoreCase) ||
                        url.Contains(".m3u8", StringComparison.OrdinalIgnoreCase);
            var isMp4 = string.Equals(ext, "mp4", StringComparison.OrdinalIgnoreCase);

            int tier;
            if (hasVideo && hasAudio && isMp4 && !isHls) tier = 3;
            else if (hasVideo && hasAudio && !isHls) tier = 2;
            else if (hasVideo && isHls) tier = 1;
            else continue;

            var height = fmt.TryGetProperty("height", out var hEl) && hEl.ValueKind == JsonValueKind.Number && hEl.TryGetInt32(out var h) ? h : 0;
            // Prefer highest resolution up to 1080p for smooth synchronized decoding; fallback higher if needed.
            var heightScore = height <= 1080 ? height * 2 : 2160 - (height - 1080) / 100;
            var tbr = fmt.TryGetProperty("tbr", out var tEl) && tEl.ValueKind == JsonValueKind.Number && tEl.TryGetDouble(out var t) ? t : 0;

            if (best == null ||
                tier > best.Value.Tier ||
                (tier == best.Value.Tier && heightScore > best.Value.HeightScore) ||
                (tier == best.Value.Tier && heightScore == best.Value.HeightScore && tbr > best.Value.Tbr))
            {
                ExtractHeaders(fmt, out var ua, out var refUrl);
                best = (tier, heightScore, tbr, url, ua, refUrl);
            }
        }
        return best == null ? null : (best.Value.Url, best.Value.UserAgent, best.Value.Referrer);
    }

    private static bool TryGetValidStreamUrl(JsonElement el, out string url)
    {
        url = "";
        if (!el.TryGetProperty("url", out var urlEl) || urlEl.ValueKind != JsonValueKind.String)
            return false;
        return UrlPlayback.TryNormalizeUrl(urlEl.GetString(), out _, out url, out _);
    }

    private static string GetString(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var val) && val.ValueKind == JsonValueKind.String ? val.GetString() ?? "" : "";

    private static void ExtractHeaders(JsonElement el, out string? userAgent, out string? referrer)
    {
        userAgent = null;
        referrer = null;
        if (!el.TryGetProperty("http_headers", out var hdr) || hdr.ValueKind != JsonValueKind.Object)
            return;

        if (hdr.TryGetProperty("User-Agent", out var uaEl) && uaEl.ValueKind == JsonValueKind.String)
            userAgent = SanitizeHeaderValue(uaEl.GetString());
        if (hdr.TryGetProperty("Referer", out var refEl) && refEl.ValueKind == JsonValueKind.String)
            referrer = SanitizeHeaderValue(refEl.GetString());
    }

    private static string? SanitizeHeaderValue(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var clean = raw.Trim();
        if (clean.Length > 512) clean = clean[..512];
        foreach (var ch in clean)
        {
            if (char.IsControl(ch)) return null;
        }
        return clean;
    }
}
