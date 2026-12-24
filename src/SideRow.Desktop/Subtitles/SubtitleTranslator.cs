using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SideRow.Desktop;

internal enum TranslationProvider
{
    None = 0,
    DeepL = 1,
    OpenAiCompatible = 2
}

internal sealed record SubtitleTranslationConfig(
    TranslationProvider Provider,
    string DeepLApiKey = "",
    string OpenAiBaseUrl = "http://localhost:11434/v1",
    string OpenAiApiKey = "",
    string OpenAiModel = "llama3.1")
{
    public static SubtitleTranslationConfig FromPreferences(AppPreferences prefs)
    {
        var provider = prefs.SubtitleTranslationProvider?.Trim().ToLowerInvariant() switch
        {
            "deepl" => TranslationProvider.DeepL,
            "openai" => TranslationProvider.OpenAiCompatible,
            _ => TranslationProvider.None
        };
        return new SubtitleTranslationConfig(
            provider,
            prefs.DeepLApiKey?.Trim() ?? "",
            string.IsNullOrWhiteSpace(prefs.OpenAiBaseUrl) ? "http://localhost:11434/v1" : prefs.OpenAiBaseUrl.Trim().TrimEnd('/'),
            prefs.OpenAiApiKey?.Trim() ?? "",
            string.IsNullOrWhiteSpace(prefs.OpenAiModel) ? "llama3.1" : prefs.OpenAiModel.Trim());
    }
}

internal sealed record SubtitleTranslationProgress(
    int BatchIndex,
    int TotalBatches,
    int TranslatedCues,
    int TotalCues);

internal sealed record SubtitleTranslationResult(
    string OutputPath,
    int TotalCues,
    int FallbackCueCount);

internal sealed class SubtitleTranslationException : Exception
{
    public string? ErrorKey { get; }

    public SubtitleTranslationException(string message, string? errorKey = null, Exception? inner = null)
        : base(message, inner)
    {
        ErrorKey = errorKey;
    }
}

internal static class SubtitleTranslator
{
    public const string DeepLFreeEndpoint = "https://api-free.deepl.com/v2/translate";
    public const string DeepLProEndpoint = "https://api.deepl.com/v2/translate";
    public const int DefaultMaxCuesPerBatch = 35;
    public const int DefaultMaxCharsPerBatch = 6000;

    private static readonly Regex MarkdownFence = new(@"^```(?:json)?\s*|\s*```$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public static string ResolveDeepLEndpoint(string apiKey) =>
        (apiKey ?? "").Trim().EndsWith(":fx", StringComparison.OrdinalIgnoreCase)
            ? DeepLFreeEndpoint
            : DeepLProEndpoint;

    public static string MapDeepLTargetLanguage(string code) =>
        (code ?? "en").Trim().ToLowerInvariant() switch
        {
            "en" => "EN-US",
            "pt" => "PT-BR",
            "zh-hans" or "zh" => "ZH-HANS",
            "zh-hant" => "ZH-HANT",
            "tr" => "TR",
            "de" => "DE",
            "fr" => "FR",
            "es" => "ES",
            "ru" => "RU",
            "ja" => "JA",
            "ko" => "KO",
            "ar" => "AR",
            "id" => "ID",
            "vi" => "VI",
            var other => other.ToUpperInvariant()
        };

    public static List<List<SubtitleCue>> CreateBatches(
        IReadOnlyList<SubtitleCue> cues,
        int maxCuesPerBatch = DefaultMaxCuesPerBatch,
        int maxCharsPerBatch = DefaultMaxCharsPerBatch)
    {
        var batches = new List<List<SubtitleCue>>();
        if (cues.Count == 0) return batches;

        var current = new List<SubtitleCue>();
        var currentChars = 0;
        var cueCap = Math.Max(1, maxCuesPerBatch);
        var charCap = Math.Max(200, maxCharsPerBatch);

        foreach (var cue in cues)
        {
            var len = cue.Text.Length + 16;
            if (current.Count > 0 && (current.Count >= cueCap || currentChars + len > charCap))
            {
                batches.Add(current);
                current = [];
                currentChars = 0;
            }
            current.Add(cue);
            currentChars += len;
        }
        if (current.Count > 0)
            batches.Add(current);
        return batches;
    }

    public static bool ParseOpenAiBatchJson(
        string content,
        int expectedCount,
        out Dictionary<int, string> parsed,
        out bool exactMatch)
    {
        parsed = new Dictionary<int, string>();
        exactMatch = false;
        if (string.IsNullOrWhiteSpace(content)) return false;

        var cleaned = content.Trim();
        if (cleaned.StartsWith("```", StringComparison.Ordinal))
            cleaned = MarkdownFence.Replace(cleaned, "").Trim();

        // Attempt to extract JSON object or array if wrapped in prose.
        if (!cleaned.StartsWith('{') && !cleaned.StartsWith('['))
        {
            var firstBrace = cleaned.IndexOf('{');
            var lastBrace = cleaned.LastIndexOf('}');
            if (firstBrace >= 0 && lastBrace > firstBrace)
                cleaned = cleaned.Substring(firstBrace, lastBrace - firstBrace + 1);
            else
            {
                var firstBracket = cleaned.IndexOf('[');
                var lastBracket = cleaned.LastIndexOf(']');
                if (firstBracket >= 0 && lastBracket > firstBracket)
                    cleaned = cleaned.Substring(firstBracket, lastBracket - firstBracket + 1);
            }
        }

        try
        {
            using var doc = JsonDocument.Parse(cleaned);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in doc.RootElement.EnumerateObject())
                {
                    if (int.TryParse(prop.Name, out var idx) && idx >= 0 && idx < expectedCount &&
                        prop.Value.ValueKind == JsonValueKind.String)
                    {
                        parsed[idx] = prop.Value.GetString() ?? "";
                    }
                }
                exactMatch = parsed.Count == expectedCount && doc.RootElement.EnumerateObject().Count() == expectedCount;
                return parsed.Count > 0;
            }
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
            {
                var arr = doc.RootElement.EnumerateArray().ToArray();
                var limit = Math.Min(arr.Length, expectedCount);
                for (var i = 0; i < limit; i++)
                {
                    if (arr[i].ValueKind == JsonValueKind.String)
                        parsed[i] = arr[i].GetString() ?? "";
                }
                exactMatch = arr.Length == expectedCount && parsed.Count == expectedCount;
                return parsed.Count > 0;
            }
            return false;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    public static async Task<SubtitleTranslationResult> TranslateFileAsync(
        string sourcePath,
        string targetLanguage,
        SubtitleTranslationConfig config,
        string outputDirectory,
        IProgress<SubtitleTranslationProgress>? progress = null,
        CancellationToken ct = default,
        HttpClient? httpClient = null,
        int fallbackCodePage = 0)
    {
        if (config.Provider == TranslationProvider.None)
            throw new SubtitleTranslationException("No translation provider configured.", "translate.errorNotConfigured");

        if (config.Provider == TranslationProvider.DeepL && string.IsNullOrWhiteSpace(config.DeepLApiKey))
            throw new SubtitleTranslationException("DeepL API key is missing.", "translate.errorInvalidKey");

        if (config.Provider == TranslationProvider.OpenAiCompatible && string.IsNullOrWhiteSpace(config.OpenAiBaseUrl))
            throw new SubtitleTranslationException("OpenAI-compatible endpoint URL is missing.", "translate.errorUnreachable");

        var track = SubtitleParser.ParseFile(sourcePath, fallbackCodePage);
        if (track.Count == 0)
            throw new SubtitleTranslationException("No subtitle cues found in source file.", "dualSub.noCues");

        var cleanTarget = string.IsNullOrWhiteSpace(targetLanguage) ? "en" : targetLanguage.Trim().ToLowerInvariant();
        var batches = CreateBatches(track.Cues);
        var translatedCues = new List<SubtitleCue>(track.Count);
        var fallbackCount = 0;

        var ownsClient = httpClient == null;
        var client = httpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(120) };
        try
        {
            for (var b = 0; b < batches.Count; b++)
            {
                ct.ThrowIfCancellationRequested();
                var batch = batches[b];
                progress?.Report(new SubtitleTranslationProgress(b + 1, batches.Count, translatedCues.Count, track.Count));

                string[] translatedTexts;
                if (config.Provider == TranslationProvider.DeepL)
                {
                    translatedTexts = await TranslateBatchDeepLAsync(client, batch, cleanTarget, config, ct).ConfigureAwait(false);
                }
                else
                {
                    var (texts, batchFallbacks) = await TranslateBatchOpenAiAsync(client, batch, cleanTarget, config, ct).ConfigureAwait(false);
                    translatedTexts = texts;
                    fallbackCount += batchFallbacks;
                }

                for (var i = 0; i < batch.Count; i++)
                {
                    var src = batch[i];
                    var newText = i < translatedTexts.Length && !string.IsNullOrWhiteSpace(translatedTexts[i])
                        ? translatedTexts[i].Trim()
                        : src.Text;
                    translatedCues.Add(new SubtitleCue(src.StartMs, src.EndMs, newText));
                }
            }
        }
        finally
        {
            if (ownsClient) client.Dispose();
        }

        Directory.CreateDirectory(outputDirectory);
        var stem = Path.GetFileNameWithoutExtension(sourcePath);
        var candidateName = $"{stem}.{cleanTarget}.srt";
        if (!SubtitleShare.TrySanitizeFileName(candidateName, out var safeName))
            safeName = $"translated.{cleanTarget}.srt";

        var finalPath = Path.Combine(outputDirectory, safeName);
        var tempPath = $"{finalPath}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
        var srtContent = SubtitleParser.WriteSrt(translatedCues);
        try
        {
            await File.WriteAllTextAsync(tempPath, srtContent, new UTF8Encoding(false), ct).ConfigureAwait(false);
            File.Move(tempPath, finalPath, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); }
            catch (IOException) { }
        }

        progress?.Report(new SubtitleTranslationProgress(batches.Count, batches.Count, translatedCues.Count, track.Count));
        return new SubtitleTranslationResult(finalPath, translatedCues.Count, fallbackCount);
    }

    private static async Task<string[]> TranslateBatchDeepLAsync(
        HttpClient client,
        IReadOnlyList<SubtitleCue> batch,
        string targetLang,
        SubtitleTranslationConfig config,
        CancellationToken ct)
    {
        var endpoint = ResolveDeepLEndpoint(config.DeepLApiKey);
        var payload = JsonSerializer.Serialize(new
        {
            text = batch.Select(c => c.Text).ToArray(),
            target_lang = MapDeepLTargetLanguage(targetLang)
        });

        using var req = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json")
        };
        req.Headers.TryAddWithoutValidation("Authorization", "DeepL-Auth-Key " + config.DeepLApiKey.Trim());

        HttpResponseMessage res;
        try
        {
            res = await client.SendAsync(req, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            throw new SubtitleTranslationException("Could not reach DeepL API.", "translate.errorUnreachable", ex);
        }

        using (res)
        {
            if (res.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                throw new SubtitleTranslationException("DeepL API key was rejected.", "translate.errorInvalidKey");
            if ((int)res.StatusCode == 456)
                throw new SubtitleTranslationException("DeepL translation quota exceeded.", "translate.errorQuota");
            if (res.StatusCode == HttpStatusCode.TooManyRequests)
                throw new SubtitleTranslationException("DeepL rate limit reached.", "translate.errorRateLimit");
            if (!res.IsSuccessStatusCode)
                throw new SubtitleTranslationException($"DeepL error ({(int)res.StatusCode}).", "translate.errorFailed");

            var body = await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("translations", out var translations) || translations.ValueKind != JsonValueKind.Array)
                throw new SubtitleTranslationException("Invalid DeepL response.", "translate.errorFailed");

            var output = new string[batch.Count];
            var arr = translations.EnumerateArray().ToArray();
            for (var i = 0; i < batch.Count; i++)
            {
                output[i] = i < arr.Length && arr[i].TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String
                    ? t.GetString() ?? batch[i].Text
                    : batch[i].Text;
            }
            return output;
        }
    }

    private static async Task<(string[] Texts, int Fallbacks)> TranslateBatchOpenAiAsync(
        HttpClient client,
        IReadOnlyList<SubtitleCue> batch,
        string targetLang,
        SubtitleTranslationConfig config,
        CancellationToken ct)
    {
        var inputObj = new Dictionary<string, string>(batch.Count);
        for (var i = 0; i < batch.Count; i++)
            inputObj[i.ToString()] = batch[i].Text;
        var inputJson = JsonSerializer.Serialize(inputObj);

        var merged = new Dictionary<int, string>();
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var reminder = attempt == 0
                ? ""
                : $" IMPORTANT: Your previous reply did not contain all exact integer keys 0..{batch.Count - 1}. Return ONLY a valid JSON object with exactly {batch.Count} keys.";

            var content = await CallOpenAiChatAsync(client, config, targetLang, inputJson, reminder, ct).ConfigureAwait(false);
            if (ParseOpenAiBatchJson(content, batch.Count, out var parsed, out var exact))
            {
                foreach (var (k, v) in parsed)
                    if (!string.IsNullOrWhiteSpace(v))
                        merged[k] = v;
                if (exact || merged.Count == batch.Count)
                    break;
            }
        }

        var result = new string[batch.Count];
        var fallbacks = 0;
        for (var i = 0; i < batch.Count; i++)
        {
            if (merged.TryGetValue(i, out var tr) && !string.IsNullOrWhiteSpace(tr))
                result[i] = tr;
            else
            {
                result[i] = batch[i].Text;
                fallbacks++;
            }
        }
        return (result, fallbacks);
    }

    private static async Task<string> CallOpenAiChatAsync(
        HttpClient client,
        SubtitleTranslationConfig config,
        string targetLang,
        string inputJson,
        string reminder,
        CancellationToken ct)
    {
        var url = config.OpenAiBaseUrl.TrimEnd('/') + "/chat/completions";
        var systemPrompt =
            $"You translate movie/TV subtitles into language code '{targetLang}'. " +
            "Use natural spoken dialogue and preserve line breaks. " +
            "Input is a JSON object mapping cue indices (\"0\", \"1\", ...) to text. " +
            "Return ONLY a JSON object with the exact same keys mapping each index to its translated text. Do not merge or drop cues." +
            reminder;

        var payload = JsonSerializer.Serialize(new
        {
            model = config.OpenAiModel,
            temperature = 0.2,
            messages = new object[]
            {
                new { role = "system", content = systemPrompt },
                new { role = "user", content = inputJson }
            }
        });

        using var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json")
        };
        if (!string.IsNullOrWhiteSpace(config.OpenAiApiKey))
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", config.OpenAiApiKey.Trim());

        HttpResponseMessage res;
        try
        {
            res = await client.SendAsync(req, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            throw new SubtitleTranslationException("Could not reach the translation endpoint (is Ollama running?).", "translate.errorUnreachable", ex);
        }

        using (res)
        {
            if (res.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                throw new SubtitleTranslationException("Translation API key was rejected.", "translate.errorInvalidKey");
            if (res.StatusCode == HttpStatusCode.TooManyRequests)
                throw new SubtitleTranslationException("Translation quota or rate limit reached.", "translate.errorQuota");
            if (!res.IsSuccessStatusCode)
                throw new SubtitleTranslationException($"Translation error ({(int)res.StatusCode}).", "translate.errorFailed");

            var body = await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("choices", out var choices) || choices.GetArrayLength() == 0)
                throw new SubtitleTranslationException("Empty response from translation endpoint.", "translate.errorFailed");
            var message = choices[0].GetProperty("message");
            return message.GetProperty("content").GetString() ?? "";
        }
    }
}
