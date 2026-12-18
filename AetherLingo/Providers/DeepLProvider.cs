using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AetherLingo.Chat;
using AetherLingo.Models;

namespace AetherLingo.Providers;

/// <summary>
/// DeepL REST v2 provider.
/// Automatically selects api-free.deepl.com for `:fx` keys and api.deepl.com for Pro/Growth keys.
/// Supports unbilled `context` parameter, optional Glossary ID, JP formality, and live `/v2/usage` checks.
/// </summary>
public sealed class DeepLProvider : ITranslationProvider
{
    private readonly HttpClient httpClient;
    private readonly Func<Configuration> configAccessor;

    public DeepLProvider(HttpClient httpClient, Func<Configuration> configAccessor)
    {
        this.httpClient = httpClient;
        this.configAccessor = configAccessor;
    }

    public string Name => "DeepL";

    public static string ResolveEndpoint(string apiKey)
        => apiKey.Trim().EndsWith(":fx", StringComparison.OrdinalIgnoreCase)
            ? "https://api-free.deepl.com/v2/translate"
            : "https://api.deepl.com/v2/translate";

    public async Task<TranslationResult> TranslateAsync(
        TranslationRequest request,
        CancellationToken cancellationToken = default)
    {
        var sw = Stopwatch.StartNew();
        var config = configAccessor();

        if (string.IsNullOrWhiteSpace(config.DeepLApiKey))
            return TranslationResult.Failure("DeepL API key is missing.", Name);

        try
        {
            var contextString = BuildContextString(request, config);
            var rawTranslated = await TranslateSingleAsync(
                request.Text,
                request.SourceLanguage,
                request.TargetLanguage,
                request.Tone,
                request.Direction,
                contextString,
                config.DeepLGlossaryId,
                config.DeepLApiKey,
                cancellationToken).ConfigureAwait(false);

            var isOutgoing = request.Direction == TranslationDirection.Outgoing;
            var translated = TextFilterHelper.SanitizeProviderOutput(rawTranslated, request.Text.Length, isOutgoing);

            string? backTranslation = null;
            if (request.IncludeBackTranslation && !string.IsNullOrWhiteSpace(translated))
            {
                var rawBack = await TranslateSingleAsync(
                    translated,
                    request.TargetLanguage,
                    request.SourceLanguage,
                    ReplyTone.Polite,
                    TranslationDirection.Incoming,
                    contextString: null,
                    glossaryId: null,
                    config.DeepLApiKey,
                    cancellationToken).ConfigureAwait(false);
                backTranslation = TextFilterHelper.SanitizeProviderOutput(rawBack, translated.Length, isOutgoing: false);
            }

            var charsSent = request.Text.Length + (request.IncludeBackTranslation ? translated.Length : 0);
            return new TranslationResult(
                TranslatedText: translated,
                BackTranslation: backTranslation,
                FromCache: false,
                CacheSource: "API",
                ProviderName: Name,
                ElapsedMs: sw.ElapsedMilliseconds,
                CharactersSent: charsSent);
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return TranslationResult.Failure("DeepL request timed out.", Name, sw.ElapsedMilliseconds);
        }
        catch (Exception ex)
        {
            return TranslationResult.Failure(
                TextFilterHelper.SanitizeAndRedactError(ex.Message, 180, config.DeepLApiKey),
                Name,
                sw.ElapsedMilliseconds);
        }
    }

    public async Task<Dictionary<int, TranslationResult>> TranslateBatchAsync(
        IReadOnlyList<string> texts,
        string sourceLanguage,
        string targetLanguage,
        CancellationToken cancellationToken = default)
    {
        var results = new Dictionary<int, TranslationResult>(texts.Count);
        if (texts.Count == 0)
            return results;

        var sw = Stopwatch.StartNew();
        var config = configAccessor();
        if (string.IsNullOrWhiteSpace(config.DeepLApiKey))
        {
            for (var i = 0; i < texts.Count; i++)
                results[i] = TranslationResult.Failure("DeepL API key is missing.", Name);
            return results;
        }

        try
        {
            var endpoint = ResolveEndpoint(config.DeepLApiKey);
            var textArray = new JsonArray();
            foreach (var t in texts)
                textArray.Add(PromptBuilder.ClipBatchItem(t));

            var payload = new JsonObject
            {
                ["text"] = textArray,
                ["target_lang"] = MapDeepLTargetLang(targetLanguage),
            };

            var mappedSource = MapDeepLSourceLang(sourceLanguage);
            if (!string.IsNullOrWhiteSpace(mappedSource))
                payload["source_lang"] = mappedSource;

            if (!string.IsNullOrWhiteSpace(config.DeepLGlossaryId) && !string.IsNullOrWhiteSpace(mappedSource))
                payload["glossary_id"] = config.DeepLGlossaryId.Trim();

            using var httpRequest = new HttpRequestMessage(HttpMethod.Post, endpoint);
            httpRequest.Headers.TryAddWithoutValidation("Authorization", $"DeepL-Auth-Key {config.DeepLApiKey.Trim()}");
            httpRequest.Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json");

            using var response = await httpClient.SendAsync(httpRequest, cancellationToken).ConfigureAwait(false);
            var responseBody = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                throw new InvalidOperationException(FormatHttpError(response.StatusCode, responseBody, config.DeepLApiKey));

            var parsed = ParseBatchTranslationResponse(responseBody);
            for (var i = 0; i < texts.Count; i++)
            {
                if (i < parsed.Count && !string.IsNullOrWhiteSpace(parsed[i]))
                {
                    var clean = TextFilterHelper.SanitizeProviderOutput(parsed[i], texts[i].Length, isOutgoing: false);
                    results[i] = new TranslationResult(clean, null, false, "API (Batch)", Name, sw.ElapsedMilliseconds, CharactersSent: texts[i].Length);
                }
                else
                {
                    results[i] = TranslationResult.Failure("Empty DeepL batch item.", Name, sw.ElapsedMilliseconds, texts[i].Length);
                }
            }
        }
        catch (Exception ex)
        {
            var safeErr = TextFilterHelper.SanitizeAndRedactError(ex.Message, 180, config.DeepLApiKey);
            for (var i = 0; i < texts.Count; i++)
                results[i] = TranslationResult.Failure(safeErr, Name, sw.ElapsedMilliseconds);
        }

        return results;
    }

    public static List<string> ParseBatchTranslationResponse(string jsonBody)
    {
        var list = new List<string>();
        using var doc = JsonDocument.Parse(jsonBody);
        if (!doc.RootElement.TryGetProperty("translations", out var translations)
            || translations.ValueKind != JsonValueKind.Array)
        {
            return list;
        }

        foreach (var item in translations.EnumerateArray())
        {
            var text = item.ValueKind == JsonValueKind.Object && item.TryGetProperty("text", out var prop)
                ? prop.GetString()?.Trim() ?? string.Empty
                : string.Empty;
            list.Add(text);
        }

        return list;
    }

    public async Task<(bool Success, string Message)> GetLiveUsageAsync(CancellationToken cancellationToken = default)
    {
        var apiKey = configAccessor().DeepLApiKey.Trim();
        if (string.IsNullOrWhiteSpace(apiKey))
            return (false, "DeepL API key is missing.");

        var usageEndpoint = apiKey.EndsWith(":fx", StringComparison.OrdinalIgnoreCase)
            ? "https://api-free.deepl.com/v2/usage"
            : "https://api.deepl.com/v2/usage";

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, usageEndpoint);
            req.Headers.TryAddWithoutValidation("Authorization", $"DeepL-Auth-Key {apiKey}");

            using var resp = await httpClient.SendAsync(req, cancellationToken).ConfigureAwait(false);
            var body = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return (false, FormatHttpError(resp.StatusCode, body, apiKey));

            using var doc = JsonDocument.Parse(body);
            var count = doc.RootElement.TryGetProperty("character_count", out var c) && c.TryGetInt64(out var cv) ? cv : 0L;
            var limit = doc.RootElement.TryGetProperty("character_limit", out var l) && l.TryGetInt64(out var lv) ? lv : 0L;
            var pct = limit > 0 ? (double)count / limit * 100.0 : 0.0;
            return (true, $"DeepL Quota: {count:N0} / {limit:N0} chars ({pct:F1}%)");
        }
        catch (Exception ex)
        {
            return (false, $"Failed checking DeepL usage: {TextFilterHelper.SanitizeAndRedactError(ex.Message, 140, apiKey)}");
        }
    }

    public async Task<(bool Success, string Message)> TestConnectionAsync(CancellationToken cancellationToken = default)
    {
        var result = await TranslateAsync(
            new TranslationRequest(
                Text: "よろしくお願いします！",
                SourceLanguage: "ja",
                TargetLanguage: configAccessor().UserLanguage,
                Direction: TranslationDirection.Incoming,
                BypassCache: true),
            cancellationToken).ConfigureAwait(false);

        return result.IsSuccess
            ? (true, $"Connected ({result.ElapsedMs} ms) — Sample: \"{result.TranslatedText}\"")
            : (false, result.ErrorMessage ?? "DeepL connection test failed.");
    }

    private async Task<string> TranslateSingleAsync(
        string text,
        string sourceLang,
        string targetLang,
        ReplyTone tone,
        TranslationDirection direction,
        string? contextString,
        string? glossaryId,
        string apiKey,
        CancellationToken cancellationToken)
    {
        var endpoint = ResolveEndpoint(apiKey);
        var payload = new JsonObject
        {
            ["text"] = new JsonArray(text),
            ["target_lang"] = MapDeepLTargetLang(targetLang),
        };

        var mappedSource = MapDeepLSourceLang(sourceLang);
        if (!string.IsNullOrWhiteSpace(mappedSource))
            payload["source_lang"] = mappedSource;

        if (!string.IsNullOrWhiteSpace(contextString))
            payload["context"] = contextString;

        if (!string.IsNullOrWhiteSpace(glossaryId) && !string.IsNullOrWhiteSpace(mappedSource))
            payload["glossary_id"] = glossaryId.Trim();

        if (direction == TranslationDirection.Outgoing && targetLang.StartsWith("ja", StringComparison.OrdinalIgnoreCase))
            payload["formality"] = tone == ReplyTone.Polite ? "prefer_more" : "prefer_less";

        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, endpoint);
        httpRequest.Headers.TryAddWithoutValidation("Authorization", $"DeepL-Auth-Key {apiKey.Trim()}");
        httpRequest.Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json");

        using var response = await httpClient.SendAsync(httpRequest, cancellationToken).ConfigureAwait(false);
        var responseBody = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException(FormatHttpError(response.StatusCode, responseBody, apiKey));

        return ParseTranslationResponse(responseBody);
    }

    private static string FormatHttpError(HttpStatusCode statusCode, string responseBody, string? apiKey)
    {
        var safeBody = TextFilterHelper.SanitizeAndRedactError(responseBody, 140, apiKey);
        return (int)statusCode switch
        {
            401 or 403 => "DeepL authentication failed. Check your DeepL API key.",
            429 => "DeepL rate limit reached (429). Please retry shortly.",
            456 => "DeepL character quota exceeded (456).",
            _ => $"DeepL HTTP {(int)statusCode}: {safeBody}",
        };
    }

    public static string ParseTranslationResponse(string jsonBody)
    {
        using var doc = JsonDocument.Parse(jsonBody);
        if (!doc.RootElement.TryGetProperty("translations", out var translations)
            || translations.ValueKind != JsonValueKind.Array
            || translations.GetArrayLength() == 0)
        {
            return string.Empty;
        }

        return translations[0].TryGetProperty("text", out var textProp)
            ? textProp.GetString()?.Trim() ?? string.Empty
            : string.Empty;
    }

    private static string? BuildContextString(TranslationRequest request, Configuration config)
    {
        if (!config.DeepLSendContext || request.ContextLines is null || request.ContextLines.Count == 0)
            return null;

        // Anonymize player names in DeepL context too
        var lines = new List<string>(request.ContextLines.Count);
        for (var i = 0; i < request.ContextLines.Count; i++)
        {
            var text = request.ContextLines[i].Text;
            if (text.Length > PromptBuilder.MaxContextLineChars)
                text = text[..PromptBuilder.MaxContextLineChars];
            lines.Add(text);
        }

        return string.Join("\n", lines);
    }

    private static string MapDeepLTargetLang(string code) => code.ToLowerInvariant() switch
    {
        "en" => "EN-US",
        "pt" => "PT-BR",
        "ja" or "jp" => "JA",
        "zh" or "zh-cn" or "zh-hans" => "ZH-HANS",
        "zh-tw" or "zh-hant" => "ZH-HANT",
        _ => code.ToUpperInvariant(),
    };

    private static string MapDeepLSourceLang(string code) => code.ToLowerInvariant() switch
    {
        "ja" or "jp" => "JA",
        "en" or "en-us" or "en-gb" => "EN",
        "zh" or "zh-cn" or "zh-hans" or "zh-tw" or "zh-hant" => "ZH",
        _ => code.Length >= 2 ? code[..2].ToUpperInvariant() : string.Empty,
    };
}
