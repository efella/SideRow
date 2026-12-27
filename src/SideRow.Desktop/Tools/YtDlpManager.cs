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
    internal const int DefaultMaxHeight = 1080;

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

        var dirs = searchPaths ?? SearchFolders(platform);

        var comparer = platform == OSPlatform.Windows ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        foreach (var dir in dirs.Where(d => !string.IsNullOrWhiteSpace(d)).Distinct(comparer))
        {
            var candidate = Path.Combine(dir, localName);
            if (exists(candidate)) return candidate;
        }
        return null;
    }

    /// <summary>Apps on macOS start without the PATH of the terminal, so the usual folders are added.</summary>
    internal static IEnumerable<string> SearchFolders(OSPlatform? os = null)
    {
        var folders = ToolPlatform.SearchPath.ToList();
        if ((os ?? CurrentPlatform) == OSPlatform.Windows) return folders;
        folders.AddRange(["/opt/homebrew/bin", "/usr/local/bin", "/usr/bin"]);
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(home)) folders.AddRange([Path.Combine(home, ".local", "bin"), Path.Combine(home, ".deno", "bin")]);
        return folders;
    }

    internal static string[] BuildResolveArguments(string normalizedUrl, JsRuntime? runtime = null) =>
    [
        "--dump-single-json",
        "--no-playlist",
        "--no-color",
        // The person's own yt-dlp settings can save files or change the output.
        "--ignore-config",
        .. runtime == null ? Array.Empty<string>() : ["--js-runtimes", $"{runtime.Kind}:{runtime.Path}"],
        // UrlFormats picks from the whole list. This only has to match something.
        "-f",
        "b/bv*+ba/b*/ba",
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

        using (var release = await ReadRelease(releaseApiUrl ?? LatestReleaseApiUrl, token, client).ConfigureAwait(false))
        {
            var binaryAsset = Asset(release.RootElement, assetName, out _);
            var checksumsAsset = Asset(release.RootElement, ChecksumsAssetName, out _);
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
                        throw new UpdateChecksumException(Localization.Loc.Instance["url.errorToolChecksum"]);
                    ms.Write(smallBuffer, 0, read);
                }
                sumsContent = Encoding.UTF8.GetString(ms.ToArray());
            }

            if (!UpdateInstaller.TryParseSha256Sums(sumsContent, assetName, out var expectedHash, out _))
                throw new UpdateChecksumException(Localization.Loc.Instance["url.errorToolChecksum"]);

            return await DownloadTool(binaryAsset, expectedHash, Path.Combine(root, localName), MaxBinaryBytes, progress, token, client, onVerifying).ConfigureAwait(false);
        }
    }

    internal static async Task<JsonDocument> ReadRelease(string url, CancellationToken token, HttpClient? client = null)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(url));
        request.Headers.UserAgent.ParseAdd("SideRow/" + UpdateChecker.CurrentVersion);
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        using var response = await (client ?? DownloadClient).SendAsync(request, timeout.Token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        return JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(timeout.Token).ConfigureAwait(false));
    }

    /// <summary>A file of a GitHub release. The digest is the SHA-256 that GitHub computed, when it has one.</summary>
    internal static UpdateAsset? Asset(JsonElement release, string name, out byte[]? digest)
    {
        digest = null;
        if (!release.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array) return null;
        foreach (var asset in assets.EnumerateArray())
        {
            if (asset.ValueKind != JsonValueKind.Object || GetString(asset, "name") != name) continue;
            if (!Uri.TryCreate(GetString(asset, "browser_download_url"), UriKind.Absolute, out var url) || !UpdateChecker.IsTrustedDownloadUrl(url)) continue;
            var size = asset.TryGetProperty("size", out var bytes) && bytes.ValueKind == JsonValueKind.Number && bytes.TryGetInt64(out var parsed) ? Math.Max(0, parsed) : 0;
            if (GetString(asset, "digest") is { Length: 71 } hash && hash.StartsWith("sha256:", StringComparison.Ordinal) && hash[7..].All(char.IsAsciiHexDigit)) digest = Convert.FromHexString(hash[7..]);
            return new(name, url, size);
        }
        return null;
    }

    /// <summary>Downloads one program, checks it, and only then puts it in place of an older one.</summary>
    internal static async Task<string> DownloadTool(UpdateAsset asset, byte[] expectedHash, string finalPath, long maxBytes,
        IProgress<UpdateDownloadProgress>? progress, CancellationToken token, HttpClient? client = null, Action? onVerifying = null)
    {
        var partPath = finalPath + ".part";
        Directory.CreateDirectory(Path.GetDirectoryName(finalPath)!);
        try
        {
            using (var response = await SendWithValidatedRedirectsAsync(client ?? DownloadClient, asset.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false))
            {
                response.EnsureSuccessStatusCode();
                var total = response.Content.Headers.ContentLength is > 0 and var length ? length : asset.Size > 0 ? asset.Size : (long?)null;
                progress?.Report(new(0, total));
                await using var input = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
                await using var output = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.None, 131072, useAsync: true);
                var buffer = new byte[131072];
                long received = 0, reported = 0;
                var watch = Stopwatch.StartNew();
                while (true)
                {
                    using var idle = CancellationTokenSource.CreateLinkedTokenSource(token);
                    idle.CancelAfter(TimeSpan.FromSeconds(60));
                    var count = await input.ReadAsync(buffer, idle.Token).ConfigureAwait(false);
                    if (count == 0) break;
                    if ((received += count) > maxBytes) throw new InvalidDataException($"{asset.Name} is larger than expected.");
                    await output.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
                    if (watch.ElapsedMilliseconds - reported < 120) continue;
                    reported = watch.ElapsedMilliseconds;
                    progress?.Report(new(received, total));
                }
                progress?.Report(new(received, total));
            }
            onVerifying?.Invoke();
            if (!await UpdateInstaller.VerifyFileSha256Async(partPath, expectedHash, token).ConfigureAwait(false))
                throw new UpdateChecksumException(Localization.Loc.Instance["url.errorToolChecksum"]);
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(partPath,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                    UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                    UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
            File.Move(partPath, finalPath, overwrite: true);
            return finalPath;
        }
        finally
        {
            try { File.Delete(partPath); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>The version of an installed yt-dlp, or empty when it does not start.</summary>
    internal static async Task<string> Version(string path, CancellationToken token)
    {
        try
        {
            var start = ToolPlatform.Start(path);
            start.ArgumentList.Add("--ignore-config");
            start.ArgumentList.Add("--version");
            using var process = ToolPlatform.Run(start);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(20));
            try { return (await process.StandardOutput.ReadToEndAsync(timeout.Token).ConfigureAwait(false)).Trim(); }
            catch (OperationCanceledException) { process.Kill(entireProcessTree: true); token.ThrowIfCancellationRequested(); return ""; }
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { return ""; }
    }

    /// <summary>
    /// Downloads the newest yt-dlp into SideRow's own folder. Returns null when the installed one is already the newest.
    /// A copy that came from elsewhere, such as a package manager, is left alone. SideRow's own copy is used before it.
    /// </summary>
    internal static async Task<string?> Update(IProgress<UpdateDownloadProgress>? progress, CancellationToken token, Action? onVerifying = null)
    {
        string latest;
        using (var release = await ReadRelease(LatestReleaseApiUrl, token).ConfigureAwait(false)) latest = GetString(release.RootElement, "tag_name");
        if (FindExecutable() is { } installed && latest.Length > 0 && await Version(installed, token).ConfigureAwait(false) == latest) return null;
        return await DownloadAndVerifyAsync(progress, token, onVerifying: onVerifying).ConfigureAwait(false);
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
        CancellationToken token,
        int maxHeight = DefaultMaxHeight)
    {
        if (!UrlPlayback.TryNormalizeUrl(normalizedUrl, out _, out var safeUrl, out var errorKey))
            throw new UrlPlaybackException(errorKey);

        var runtime = await Task.Run(() => JsRuntime.Find(), token).ConfigureAwait(false);
        var startInfo = ToolPlatform.Start(executablePath);
        foreach (var arg in BuildResolveArguments(safeUrl, runtime))
            startInfo.ArgumentList.Add(arg);

        using var process = ToolPlatform.Run(startInfo);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        // QuickJS can need half a minute for a YouTube page on a slow computer.
        timeout.CancelAfter(TimeSpan.FromSeconds(90));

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
            throw new UrlPlaybackException(ClassifyError(stderr, process.ExitCode, runtime != null), stderr.Trim());

        try { return ParseMetadataJson(stdout, safeUrl, maxHeight) with { MissingRuntime = runtime == null && UrlPlayback.IsYouTube(safeUrl) }; }
        // The page opened but no video came with it. The warnings say why.
        catch (UrlPlaybackException ex) when (ex.MessageKey == "url.errorUnsupported" && ClassifyError(stderr, 1, runtime != null) is "url.errorNeedsUpdate" or "url.errorNeedsRuntime")
        {
            throw new UrlPlaybackException(ClassifyError(stderr, 1, runtime != null), stderr.Trim());
        }
    }

    internal static string ClassifyError(string? stderr, int exitCode, bool hasRuntime = true)
    {
        // yt-dlp marks what stopped it with ERROR. Warnings can mention anything.
        var text = stderr ?? "";
        var error = string.Join('\n', text.Split('\n').SkipWhile(line => !line.StartsWith("ERROR", StringComparison.Ordinal)));
        if (error.Length == 0) error = text;
        if (ContainsAny(error, "DRM", "Widevine", "FairPlay", "PlayReady"))
            return "url.errorDrm";
        if (ContainsAny(error, "not a bot", "HTTP Error 429", "Too Many Requests"))
            return "url.errorBlocked";
        if (ContainsAny(error,
            "Private video",
            "Video unavailable",
            "This video is private",
            "This video is not available",
            "Sign in to confirm",
            "members-only",
            "HTTP Error 404",
            "HTTP Error 410",
            "in your country",
            "geo restriction",
            "has been removed",
            "login required",
            "account credentials",
            "Use --cookies",
            "Premieres in",
            "live event will begin"))
            return "url.errorUnavailable";
        if (ContainsAny(error, "Unsupported URL", "is not a valid URL"))
            return "url.errorUnsupported";
        if (ContainsAny(error, "getaddrinfo", "Name or service not known", "Failed to resolve", "Temporary failure in name", "timed out", "Connection refused", "Connection reset", "Network is unreachable", "CERTIFICATE_VERIFY_FAILED"))
            return "url.errorNetwork";
        if (!hasRuntime && ContainsAny(text, "JavaScript runtime"))
            return "url.errorNeedsRuntime";
        if (ContainsAny(text, "no such option", "Only images are available", "Requested format is not available", "challenge solving failed", "Unable to extract", "No video formats found", "HTTP Error 403", "Failed to extract any player response", "Confirm you are on the latest version"))
            return "url.errorNeedsUpdate";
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

    internal static ResolvedUrlMedia ParseMetadataJson(string json, string inputUrl, int maxHeight = DefaultMaxHeight)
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

            var height = 0;
            var inPieces = false;

            if (root.TryGetProperty("formats", out var formatsEl) && formatsEl.ValueKind == JsonValueKind.Array && UrlFormats.Select(formatsEl, maxHeight) is { } choice)
            {
                TryGetValidStreamUrl(choice.Video, out streamUrl);
                if (choice.Audio is { } sound) { TryGetValidStreamUrl(sound, out var soundUrl); audioStreamUrl = soundUrl; }
                ExtractHeaders(choice.Video, out userAgent, out referrer);
                (height, inPieces) = (choice.Height, choice.InPieces);
            }
            // Sites that yt-dlp has no details for give a single address.
            else if (TryGetValidStreamUrl(root, out var topUrl))
            {
                streamUrl = topUrl;
                ExtractHeaders(root, out userAgent, out referrer);
            }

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

            return new ResolvedUrlMedia(canonicalUrl, streamUrl, title, durationMs, isLive, audioStreamUrl, userAgent, referrer, height, InPieces: inPieces);
        }
    }

    private static bool TryGetValidStreamUrl(JsonElement el, out string url)
    {
        url = "";
        if (!el.TryGetProperty("url", out var urlEl) || urlEl.ValueKind != JsonValueKind.String)
            return false;
        return UrlPlayback.TryNormalizeUrl(urlEl.GetString(), out _, out url, out _);
    }

    private static string GetString(JsonElement el, string prop) => UrlFormats.Text(el, prop);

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
