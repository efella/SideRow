using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using SideRow.Desktop.Localization;

namespace SideRow.Desktop;

internal sealed record OpenSubtitlesConfig(
    string ApiKey,
    string Username = "",
    string Password = "",
    string Languages = "",
    bool IncludeAi = true);

internal sealed record OpenSubtitlesFeatureDetails(
    int? ImdbId,
    int? TmdbId,
    string Title,
    string FeatureType,
    int? Year,
    int? SeasonNumber,
    int? EpisodeNumber);

internal sealed record OpenSubtitlesResult(
    int FileId,
    string FileName,
    string Language,
    string Release,
    int DownloadCount,
    bool MoviehashMatch,
    bool AiTranslated,
    bool MachineTranslated,
    bool HearingImpaired,
    bool FromDifferentReleaseFallback,
    OpenSubtitlesFeatureDetails? FeatureDetails);

internal sealed record OpenSubtitlesSearchResponse(
    IReadOnlyList<OpenSubtitlesResult> Results,
    bool UsedFallbackCascade,
    string? FallbackLanguage);

internal sealed record OpenSubtitlesDownloadResult(
    string LocalPath,
    int RemainingDownloads,
    int? RequestsUsed,
    string? ResetTimeUtc);

internal sealed class OpenSubtitlesException : Exception
{
    public int? StatusCode { get; }
    public string? ErrorKey { get; }

    public OpenSubtitlesException(string message, int? statusCode = null, string? errorKey = null, Exception? inner = null)
        : base(message, inner)
    {
        StatusCode = statusCode;
        ErrorKey = errorKey;
    }
}

internal sealed class OpenSubtitlesClient : IDisposable
{
    public const string DefaultBaseUrl = "https://api.opensubtitles.com/api/v1";
    public const string ConsumersUrl = "https://www.opensubtitles.com/en/consumers";
    public static readonly string UserAgentValue = "SideRow v" + UpdateChecker.CurrentVersion;
    public const int HashChunkBytes = 65536;
    public const long MinHashFileBytes = 131072;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly HttpClient _http;
    private readonly bool _ownsClient;
    private readonly string _baseUrl;
    private string? _cachedToken;
    private string? _cachedAuthFingerprint;

    public OpenSubtitlesClient(HttpClient? httpClient = null, string? baseUrl = null)
    {
        _ownsClient = httpClient == null;
        _http = httpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(25) };
        _baseUrl = (string.IsNullOrWhiteSpace(baseUrl) ? DefaultBaseUrl : baseUrl).Trim().TrimEnd('/');
    }

    public void Dispose()
    {
        if (_ownsClient)
            _http.Dispose();
    }

    public static string? ComputeMovieHash(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            return null;
        using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        return ComputeMovieHash(stream);
    }

    public static string? ComputeMovieHash(Stream stream)
    {
        if (!stream.CanSeek || stream.Length < MinHashFileBytes)
            return null;

        ulong hash = (ulong)stream.Length;
        byte[] buffer = new byte[HashChunkBytes];

        stream.Position = 0;
        stream.ReadExactly(buffer, 0, HashChunkBytes);
        hash = AddChunkUInt64LE(hash, buffer);

        stream.Position = stream.Length - HashChunkBytes;
        stream.ReadExactly(buffer, 0, HashChunkBytes);
        hash = AddChunkUInt64LE(hash, buffer);

        return hash.ToString("x16", CultureInfo.InvariantCulture);
    }

    private static ulong AddChunkUInt64LE(ulong initial, ReadOnlySpan<byte> chunk)
    {
        ulong sum = initial;
        unchecked
        {
            for (var i = 0; i <= chunk.Length - 8; i += 8)
                sum += BinaryPrimitives.ReadUInt64LittleEndian(chunk.Slice(i, 8));
        }
        return sum;
    }

    public static string NormalizeLanguageCode(string? raw)
    {
        var code = (raw ?? "").Trim().ToLowerInvariant();
        if (code.Length == 0) return "";
        return code switch
        {
            "zh-hans" or "zh" or "zho" or "chi" => "zh-cn",
            "zh-hant" => "zh-tw",
            "fil" or "tgl" => "tl",
            "pt-br" or "por" => "pt-br",
            "pt-pt" => "pt-pt",
            "pt" => "pt-pt",
            "tur" => "tr",
            "eng" => "en",
            "deu" or "ger" => "de",
            "fra" or "fre" => "fr",
            "spa" => "es",
            "rus" => "ru",
            "jpn" => "ja",
            "kor" => "ko",
            "ara" => "ar",
            "urd" => "ur",
            "hin" => "hi",
            "ben" => "bn",
            "mar" => "mr",
            "tel" => "te",
            "vie" => "vi",
            "ind" => "id",
            "swa" => "sw",
            _ => code
        };
    }

    public static string[] ResolvePreferredLanguages(string? configured, string? uiLanguage)
    {
        var list = new List<string>();
        if (!string.IsNullOrWhiteSpace(configured))
        {
            foreach (var part in configured.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries))
            {
                var norm = NormalizeLanguageCode(part);
                if (norm.Length > 0 && !list.Contains(norm, StringComparer.OrdinalIgnoreCase))
                    list.Add(norm);
            }
        }
        if (list.Count == 0)
        {
            var resolvedUi = uiLanguage is null or "" or Loc.SystemCode
                ? Loc.ResolveSystemLanguage()
                : uiLanguage;
            var uiCode = NormalizeLanguageCode(resolvedUi);
            if (uiCode.Length > 0) list.Add(uiCode);
            if (!list.Contains("en", StringComparer.OrdinalIgnoreCase))
                list.Add("en");
        }
        return list.ToArray();
    }

    public static Uri BuildSearchUri(
        string baseUrl,
        string? movieHash,
        string? query,
        IReadOnlyList<string> languages,
        bool includeAi,
        int? imdbId = null,
        int? tmdbId = null,
        int? season = null,
        int? episode = null)
    {
        var root = baseUrl.Trim().TrimEnd('/');
        var parts = new List<string>();

        if (!string.IsNullOrWhiteSpace(movieHash))
            parts.Add($"moviehash={Uri.EscapeDataString(movieHash.Trim().ToLowerInvariant())}");
        if (imdbId is > 0)
            parts.Add($"imdb_id={imdbId.Value.ToString(CultureInfo.InvariantCulture)}");
        if (tmdbId is > 0)
            parts.Add($"tmdb_id={tmdbId.Value.ToString(CultureInfo.InvariantCulture)}");
        if (!string.IsNullOrWhiteSpace(query))
            parts.Add($"query={Uri.EscapeDataString(query.Trim())}");
        if (season is > 0)
            parts.Add($"season_number={season.Value.ToString(CultureInfo.InvariantCulture)}");
        if (episode is > 0)
            parts.Add($"episode_number={episode.Value.ToString(CultureInfo.InvariantCulture)}");

        var normLangs = languages
            .Select(NormalizeLanguageCode)
            .Where(l => l.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (normLangs.Length > 0)
            parts.Add($"languages={string.Join(",", normLangs.Select(Uri.EscapeDataString))}");

        var aiFlag = includeAi ? "include" : "exclude";
        parts.Add($"ai_translated={aiFlag}");
        parts.Add($"machine_translated={aiFlag}");
        parts.Add("order_by=download_count");
        parts.Add("order_direction=desc");

        return new Uri($"{root}/subtitles?{string.Join("&", parts)}");
    }

    internal HttpRequestMessage CreateApiRequest(HttpMethod method, Uri uri, OpenSubtitlesConfig config, string? bearerToken = null, HttpContent? content = null)
    {
        var req = new HttpRequestMessage(method, uri);
        req.Headers.TryAddWithoutValidation("Api-Key", config.ApiKey.Trim());
        req.Headers.TryAddWithoutValidation("User-Agent", UserAgentValue);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (!string.IsNullOrWhiteSpace(bearerToken))
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
        if (content != null)
            req.Content = content;
        return req;
    }

    public async Task<string?> EnsureTokenAsync(OpenSubtitlesConfig config, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(config.Username) || string.IsNullOrWhiteSpace(config.Password))
            return null;

        var fingerprint = $"{config.ApiKey.Trim()}\0{config.Username.Trim()}\0{config.Password}";
        if (_cachedToken != null && string.Equals(_cachedAuthFingerprint, fingerprint, StringComparison.Ordinal))
            return _cachedToken;

        var token = await LoginAsync(config, ct).ConfigureAwait(false);
        _cachedToken = token;
        _cachedAuthFingerprint = fingerprint;
        return token;
    }

    public async Task<string> LoginAsync(OpenSubtitlesConfig config, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(config.ApiKey))
            throw new OpenSubtitlesException("OpenSubtitles API key is required.", errorKey: "openSub.missingApiKey");

        var uri = new Uri($"{_baseUrl}/login");
        var payload = JsonSerializer.Serialize(new
        {
            username = config.Username.Trim(),
            password = config.Password
        });
        using var content = new StringContent(payload, Encoding.UTF8, "application/json");
        using var req = CreateApiRequest(HttpMethod.Post, uri, config, content: content);
        using var res = await SendSafeAsync(req, ct).ConfigureAwait(false);
        var body = await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        EnsureSuccess(res, body);

        using var doc = JsonDocument.Parse(body);
        if (!doc.RootElement.TryGetProperty("token", out var tokenEl) || string.IsNullOrWhiteSpace(tokenEl.GetString()))
            throw new OpenSubtitlesException("OpenSubtitles login did not return a token.", errorKey: "openSub.errorLoginFailed");
        return tokenEl.GetString()!;
    }

    public async Task<OpenSubtitlesSearchResponse> SearchWithFallbackAsync(
        OpenSubtitlesConfig config,
        string? movieHash,
        string? query,
        IReadOnlyList<string> preferredLanguages,
        int? season = null,
        int? episode = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(config.ApiKey))
            throw new OpenSubtitlesException("OpenSubtitles API key is required.", errorKey: "openSub.missingApiKey");

        var langs = preferredLanguages
            .Select(NormalizeLanguageCode)
            .Where(l => l.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (langs.Length == 0)
            langs = ["en"];

        var token = await EnsureTokenAsync(config, ct).ConfigureAwait(false);
        var primaryUri = BuildSearchUri(_baseUrl, movieHash, query, langs, config.IncludeAi, season: season, episode: episode);
        var primaryResults = await FetchSearchResultsAsync(primaryUri, config, token, fromFallback: false, ct).ConfigureAwait(false);

        var primaryLang = langs[0];
        var usedFallback = false;
        string? fallbackLang = null;
        var merged = new List<OpenSubtitlesResult>(primaryResults);

        var hasPrimaryHashHit = primaryResults.Any(r =>
            r.MoviehashMatch && string.Equals(NormalizeLanguageCode(r.Language), primaryLang, StringComparison.OrdinalIgnoreCase));

        if (!string.IsNullOrWhiteSpace(movieHash) && !hasPrimaryHashHit)
        {
            var anchor = primaryResults.FirstOrDefault(r => r.MoviehashMatch && r.FeatureDetails != null &&
                (r.FeatureDetails.ImdbId is > 0 || r.FeatureDetails.TmdbId is > 0 || !string.IsNullOrWhiteSpace(r.FeatureDetails.Title)));

            if (anchor?.FeatureDetails is { } fd)
            {
                Uri? fallbackUri = null;
                if (fd.ImdbId is > 0)
                    fallbackUri = BuildSearchUri(_baseUrl, movieHash: null, query: null, [primaryLang], config.IncludeAi, imdbId: fd.ImdbId);
                else if (fd.TmdbId is > 0)
                    fallbackUri = BuildSearchUri(_baseUrl, movieHash: null, query: null, [primaryLang], config.IncludeAi, tmdbId: fd.TmdbId);
                else if (!string.IsNullOrWhiteSpace(fd.Title))
                    fallbackUri = BuildSearchUri(_baseUrl, movieHash: null, query: fd.Title, [primaryLang], config.IncludeAi, season: fd.SeasonNumber ?? season, episode: fd.EpisodeNumber ?? episode);

                if (fallbackUri != null)
                {
                    var fallbackHits = await FetchSearchResultsAsync(fallbackUri, config, token, fromFallback: true, ct).ConfigureAwait(false);
                    var seenIds = new HashSet<int>(merged.Select(r => r.FileId));
                    var added = 0;
                    foreach (var hit in fallbackHits)
                    {
                        if (seenIds.Add(hit.FileId))
                        {
                            merged.Add(hit);
                            added++;
                        }
                    }
                    if (added > 0)
                    {
                        usedFallback = true;
                        fallbackLang = primaryLang;
                    }
                }
            }
        }

        // Rank: primary exact hash -> primary fallback -> other exact hash -> remaining (by lang rank, downloads desc)
        var langRank = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < langs.Length; i++)
            langRank[langs[i]] = i;

        var sorted = merged
            .OrderBy(r =>
            {
                var rLang = NormalizeLanguageCode(r.Language);
                var isPrimary = string.Equals(rLang, primaryLang, StringComparison.OrdinalIgnoreCase);
                if (isPrimary && r.MoviehashMatch) return 0;
                if (isPrimary && r.FromDifferentReleaseFallback) return 1;
                if (r.MoviehashMatch) return 2;
                if (isPrimary) return 3;
                return 4;
            })
            .ThenBy(r => langRank.TryGetValue(NormalizeLanguageCode(r.Language), out var rank) ? rank : int.MaxValue)
            .ThenByDescending(r => r.DownloadCount)
            .ToArray();

        return new OpenSubtitlesSearchResponse(sorted, usedFallback, fallbackLang);
    }

    private async Task<List<OpenSubtitlesResult>> FetchSearchResultsAsync(
        Uri uri,
        OpenSubtitlesConfig config,
        string? bearerToken,
        bool fromFallback,
        CancellationToken ct)
    {
        using var req = CreateApiRequest(HttpMethod.Get, uri, config, bearerToken);
        using var res = await SendSafeAsync(req, ct).ConfigureAwait(false);
        var body = await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        EnsureSuccess(res, body);

        var envelope = JsonSerializer.Deserialize<SearchEnvelope>(body, JsonOptions);
        var list = new List<OpenSubtitlesResult>();
        if (envelope?.Data == null) return list;

        foreach (var entry in envelope.Data)
        {
            var attrs = entry.Attributes;
            if (attrs?.Files == null || attrs.Files.Count == 0) continue;
            var file = attrs.Files[0];
            if (file.FileId <= 0) continue;

            OpenSubtitlesFeatureDetails? fd = null;
            if (attrs.FeatureDetails != null)
            {
                fd = new OpenSubtitlesFeatureDetails(
                    attrs.FeatureDetails.ImdbId,
                    attrs.FeatureDetails.TmdbId,
                    attrs.FeatureDetails.Title ?? "",
                    attrs.FeatureDetails.FeatureType ?? "",
                    attrs.FeatureDetails.Year,
                    attrs.FeatureDetails.SeasonNumber,
                    attrs.FeatureDetails.EpisodeNumber);
            }

            list.Add(new OpenSubtitlesResult(
                FileId: file.FileId,
                FileName: string.IsNullOrWhiteSpace(file.FileName) ? $"{file.FileId}.srt" : file.FileName.Trim(),
                Language: attrs.Language ?? "",
                Release: attrs.Release ?? "",
                DownloadCount: attrs.DownloadCount,
                MoviehashMatch: attrs.MoviehashMatch,
                AiTranslated: attrs.AiTranslated,
                MachineTranslated: attrs.MachineTranslated,
                HearingImpaired: attrs.HearingImpaired,
                FromDifferentReleaseFallback: fromFallback,
                FeatureDetails: fd));
        }
        return list;
    }

    public async Task<OpenSubtitlesDownloadResult> DownloadSubtitleAsync(
        OpenSubtitlesConfig config,
        OpenSubtitlesResult item,
        string destinationDir,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(config.ApiKey))
            throw new OpenSubtitlesException("OpenSubtitles API key is required.", errorKey: "openSub.missingApiKey");

        var token = await EnsureTokenAsync(config, ct).ConfigureAwait(false);
        var downloadUri = new Uri($"{_baseUrl}/download");
        var payload = JsonSerializer.Serialize(new { file_id = item.FileId });
        using var content = new StringContent(payload, Encoding.UTF8, "application/json");
        using var req = CreateApiRequest(HttpMethod.Post, downloadUri, config, token, content);
        using var res = await SendSafeAsync(req, ct).ConfigureAwait(false);
        var body = await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        EnsureSuccess(res, body);

        var dl = JsonSerializer.Deserialize<DownloadEnvelope>(body, JsonOptions);
        if (dl == null || string.IsNullOrWhiteSpace(dl.Link) || !Uri.TryCreate(dl.Link, UriKind.Absolute, out var fileUri))
            throw new OpenSubtitlesException("Download link missing from OpenSubtitles response.", errorKey: "openSub.errorDownloadFailed");

        var isLoopback = fileUri.IsLoopback;
        var baseIsLoopback = Uri.TryCreate(_baseUrl, UriKind.Absolute, out var bUri) && bUri.IsLoopback;
        if (fileUri.Scheme != Uri.UriSchemeHttps && !(baseIsLoopback && isLoopback && fileUri.Scheme == Uri.UriSchemeHttp))
            throw new OpenSubtitlesException("OpenSubtitles download link must use HTTPS.", errorKey: "openSub.errorDownloadFailed");

        // Fetch subtitle bytes without leaking Api-Key or Authorization bearer token to CDN.
        using var fileReq = new HttpRequestMessage(HttpMethod.Get, fileUri);
        fileReq.Headers.TryAddWithoutValidation("User-Agent", UserAgentValue);
        using var fileRes = await SendSafeAsync(fileReq, ct).ConfigureAwait(false);
        if (!fileRes.IsSuccessStatusCode)
            throw new OpenSubtitlesException($"Download failed ({(int)fileRes.StatusCode}).", (int)fileRes.StatusCode, "openSub.errorDownloadFailed");

        var bytes = await fileRes.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        if (bytes.Length == 0 || bytes.Length > SubtitleShare.MaxSubtitleBytes)
            throw new OpenSubtitlesException("Downloaded subtitle size is invalid.", errorKey: "openSub.errorDownloadFailed");

        Directory.CreateDirectory(destinationDir);
        var candidateName = string.IsNullOrWhiteSpace(dl.FileName) ? item.FileName : dl.FileName.Trim();
        if (!SubtitleShare.IsAllowedExtension(candidateName))
            candidateName += ".srt";
        if (!SubtitleShare.TrySanitizeFileName(candidateName, out var safeName))
            safeName = $"os_{item.FileId}.{NormalizeLanguageCode(item.Language)}.srt";

        var finalPath = Path.Combine(destinationDir, safeName);
        var tempPath = $"{finalPath}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
        try
        {
            await File.WriteAllBytesAsync(tempPath, bytes, ct).ConfigureAwait(false);
            File.Move(tempPath, finalPath, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); }
            catch (IOException) { }
        }

        return new OpenSubtitlesDownloadResult(finalPath, dl.Remaining, dl.Requests, dl.ResetTimeUtc);
    }

    private async Task<HttpResponseMessage> SendSafeAsync(HttpRequestMessage request, CancellationToken ct)
    {
        try
        {
            return await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            throw new OpenSubtitlesException("Could not reach OpenSubtitles.", errorKey: "openSub.errorNetwork", inner: ex);
        }
    }

    private static void EnsureSuccess(HttpResponseMessage response, string body)
    {
        if (response.IsSuccessStatusCode) return;
        var code = (int)response.StatusCode;
        var key = response.StatusCode switch
        {
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => "openSub.errorAuth",
            HttpStatusCode.NotAcceptable => "openSub.errorQuota",
            HttpStatusCode.TooManyRequests => "openSub.errorRateLimit",
            _ => "openSub.errorRequestFailed"
        };
        var msg = $"OpenSubtitles error ({code})";
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(m.GetString()))
                msg = m.GetString()!;
        }
        catch (JsonException) { }
        throw new OpenSubtitlesException(msg, code, key);
    }

    private sealed class SearchEnvelope
    {
        [JsonPropertyName("data")] public List<SearchItem>? Data { get; set; }
    }

    private sealed class SearchItem
    {
        [JsonPropertyName("attributes")] public SearchAttributes? Attributes { get; set; }
    }

    private sealed class SearchAttributes
    {
        [JsonPropertyName("language")] public string? Language { get; set; }
        [JsonPropertyName("download_count")] public int DownloadCount { get; set; }
        [JsonPropertyName("hearing_impaired")] public bool HearingImpaired { get; set; }
        [JsonPropertyName("ai_translated")] public bool AiTranslated { get; set; }
        [JsonPropertyName("machine_translated")] public bool MachineTranslated { get; set; }
        [JsonPropertyName("moviehash_match")] public bool MoviehashMatch { get; set; }
        [JsonPropertyName("release")] public string? Release { get; set; }
        [JsonPropertyName("feature_details")] public FeatureDetailsDto? FeatureDetails { get; set; }
        [JsonPropertyName("files")] public List<FileEntryDto>? Files { get; set; }
    }

    private sealed class FeatureDetailsDto
    {
        [JsonPropertyName("imdb_id")] public int? ImdbId { get; set; }
        [JsonPropertyName("tmdb_id")] public int? TmdbId { get; set; }
        [JsonPropertyName("title")] public string? Title { get; set; }
        [JsonPropertyName("feature_type")] public string? FeatureType { get; set; }
        [JsonPropertyName("year")] public int? Year { get; set; }
        [JsonPropertyName("season_number")] public int? SeasonNumber { get; set; }
        [JsonPropertyName("episode_number")] public int? EpisodeNumber { get; set; }
    }

    private sealed class FileEntryDto
    {
        [JsonPropertyName("file_id")] public int FileId { get; set; }
        [JsonPropertyName("file_name")] public string? FileName { get; set; }
    }

    private sealed class DownloadEnvelope
    {
        [JsonPropertyName("link")] public string? Link { get; set; }
        [JsonPropertyName("file_name")] public string? FileName { get; set; }
        [JsonPropertyName("requests")] public int? Requests { get; set; }
        [JsonPropertyName("remaining")] public int Remaining { get; set; }
        [JsonPropertyName("reset_time_utc")] public string? ResetTimeUtc { get; set; }
    }
}
