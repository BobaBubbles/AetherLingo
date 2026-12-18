using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AetherLingo.Chat;
using AetherLingo.Models;

namespace AetherLingo.Providers;

/// <summary>
/// Lightweight OpenAI-compatible Chat Completions client supporting:
/// Google Gemini AI Studio, Groq, OpenAI, OpenRouter, Ollama, LM Studio, and custom HTTPS endpoints.
/// Enforces HTTPS for remote hosts, prevents leaking cloud API keys to local loopback servers,
/// and sanitizes/redacts provider outputs and errors.
/// </summary>
public sealed class OpenAiCompatibleProvider : ITranslationProvider
{
    private readonly HttpClient httpClient;
    private readonly Func<Configuration> configAccessor;

    public OpenAiCompatibleProvider(HttpClient httpClient, Func<Configuration> configAccessor)
    {
        this.httpClient = httpClient;
        this.configAccessor = configAccessor;
    }

    public string Name => $"LLM ({configAccessor().LlmModel})";

    /// <summary>
    /// Validates that the configured Base URL uses HTTPS for remote hosts, or HTTP strictly for loopback addresses.
    /// </summary>
    public static bool ValidateEndpointUrl(string rawBaseUrl, out Uri? uri, out bool isLoopback, out string? errorMessage)
    {
        uri = null;
        isLoopback = false;
        errorMessage = null;

        var trimmed = rawBaseUrl.Trim().TrimEnd('/');
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            errorMessage = "LLM Base URL is not configured.";
            return false;
        }

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out uri))
        {
            errorMessage = "LLM Base URL is not a valid URL.";
            return false;
        }

        isLoopback = uri.IsLoopback;

        if (uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            return true;

        if (uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) && isLoopback)
            return true;

        errorMessage = uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
            ? "Insecure HTTP URL blocked for remote host. Use https:// (http:// is allowed only for local loopback servers like Ollama)."
            : $"Unsupported URL scheme '{uri.Scheme}'. Use https://.";
        return false;
    }

    public static bool ShouldAttachApiKey(Configuration config, bool isLoopback)
    {
        if (string.IsNullOrWhiteSpace(config.LlmApiKey))
            return false;

        // Prevent leaking a user's cloud API key to local loopback servers (Ollama / LM Studio)
        if (isLoopback || config.LlmPreset is LlmPreset.Ollama or LlmPreset.LmStudio)
            return false;

        return true;
    }

    public async Task<TranslationResult> TranslateAsync(
        TranslationRequest request,
        CancellationToken cancellationToken = default)
    {
        var sw = Stopwatch.StartNew();
        var config = configAccessor();

        if (!ValidateEndpointUrl(config.LlmBaseUrl, out var baseUri, out var isLoopback, out var urlError) || baseUri is null)
            return TranslationResult.Failure(urlError ?? "Invalid Base URL.", Name);

        if (string.IsNullOrWhiteSpace(config.LlmModel))
            return TranslationResult.Failure("LLM Model name is not configured.", Name);

        if (!isLoopback && string.IsNullOrWhiteSpace(config.LlmApiKey))
            return TranslationResult.Failure("API Key is missing. Add your key in AetherLingo Settings.", Name);

        var baseUrl = baseUri.AbsoluteUri.TrimEnd('/');
        var endpoint = baseUrl.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase)
            ? baseUrl
            : $"{baseUrl}/chat/completions";

        var systemPrompt = PromptBuilder.BuildSystemPrompt(request, config.GlossaryEntries);
        var userPrompt = PromptBuilder.BuildUserPrompt(request);

        var isGeminiEndpoint = baseUri.Host.Equals("generativelanguage.googleapis.com", StringComparison.OrdinalIgnoreCase);
        var tryDisableThinking = isGeminiEndpoint && config.DisableGeminiThinking;
        var apiKeyToSend = ShouldAttachApiKey(config, isLoopback) ? config.LlmApiKey : string.Empty;

        try
        {
            var (statusCode, responseBody) = await SendCompletionRequestAsync(
                endpoint,
                apiKeyToSend,
                config.LlmModel,
                systemPrompt,
                userPrompt,
                tryDisableThinking,
                request.IncludeBackTranslation,
                cancellationToken).ConfigureAwait(false);

            if (statusCode == HttpStatusCode.BadRequest && (tryDisableThinking || request.IncludeBackTranslation))
            {
                (statusCode, responseBody) = await SendCompletionRequestAsync(
                    endpoint,
                    apiKeyToSend,
                    config.LlmModel,
                    systemPrompt,
                    userPrompt,
                    disableThinking: false,
                    requestJsonFormat: false,
                    cancellationToken).ConfigureAwait(false);
            }

            if ((int)statusCode < 200 || (int)statusCode >= 300)
            {
                return TranslationResult.Failure(
                    FormatHttpError(statusCode, responseBody, config.LlmApiKey),
                    Name,
                    sw.ElapsedMilliseconds,
                    request.Text.Length);
            }

            var rawContent = ExtractMessageContent(responseBody);
            var (inputTokens, outputTokens) = ExtractTokenUsage(responseBody);
            if (string.IsNullOrWhiteSpace(rawContent))
                return TranslationResult.Failure("Provider returned an empty translation.", Name, sw.ElapsedMilliseconds, request.Text.Length);

            var (parsedTranslation, parsedBack) = ParseTranslationPayload(rawContent, request.IncludeBackTranslation);
            var isOutgoing = request.Direction == TranslationDirection.Outgoing;
            var cleanTranslation = TextFilterHelper.SanitizeProviderOutput(parsedTranslation, request.Text.Length, isOutgoing);
            var cleanBack = string.IsNullOrWhiteSpace(parsedBack)
                ? null
                : TextFilterHelper.SanitizeProviderOutput(parsedBack, request.Text.Length, isOutgoing: false);

            if (string.IsNullOrWhiteSpace(cleanTranslation))
                return TranslationResult.Failure("Could not parse translation from model response.", Name, sw.ElapsedMilliseconds, request.Text.Length);

            return new TranslationResult(
                TranslatedText: cleanTranslation,
                BackTranslation: cleanBack,
                FromCache: false,
                CacheSource: "API",
                ProviderName: Name,
                ElapsedMs: sw.ElapsedMilliseconds,
                InputTokens: inputTokens,
                OutputTokens: outputTokens,
                CharactersSent: request.Text.Length);
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return TranslationResult.Failure("Request timed out.", Name, sw.ElapsedMilliseconds, request.Text.Length);
        }
        catch (HttpRequestException ex)
        {
            var hint = isLoopback
                ? "Could not connect to local LLM server (is Ollama / LM Studio running?)."
                : $"Network error: {TextFilterHelper.SanitizeAndRedactError(ex.Message, 140, config.LlmApiKey)}";
            return TranslationResult.Failure(hint, Name, sw.ElapsedMilliseconds, request.Text.Length);
        }
        catch (Exception ex)
        {
            return TranslationResult.Failure(
                $"Unexpected error: {TextFilterHelper.SanitizeAndRedactError(ex.Message, 140, config.LlmApiKey)}",
                Name,
                sw.ElapsedMilliseconds,
                request.Text.Length);
        }
    }

    public async Task<Dictionary<int, TranslationResult>> TranslateBatchAsync(
        IReadOnlyList<string> texts,
        string sourceLanguage,
        string targetLanguage,
        CancellationToken cancellationToken = default)
    {
        var results = new Dictionary<int, TranslationResult>();
        if (texts.Count == 0)
            return results;

        var sw = Stopwatch.StartNew();
        var config = configAccessor();

        if (!ValidateEndpointUrl(config.LlmBaseUrl, out var baseUri, out var isLoopback, out var urlError) || baseUri is null)
            return FillBatchError(texts.Count, urlError ?? "Invalid Base URL.", Name);

        if (string.IsNullOrWhiteSpace(config.LlmModel))
            return FillBatchError(texts.Count, "LLM Model name is not configured.", Name);

        if (!isLoopback && string.IsNullOrWhiteSpace(config.LlmApiKey))
            return FillBatchError(texts.Count, "API Key is missing. Add your key in AetherLingo Settings.", Name);

        var baseUrl = baseUri.AbsoluteUri.TrimEnd('/');
        var endpoint = baseUrl.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase)
            ? baseUrl
            : $"{baseUrl}/chat/completions";

        var inputJson = new JsonObject();
        for (var i = 0; i < texts.Count; i++)
            inputJson[i.ToString()] = PromptBuilder.ClipBatchItem(texts[i]);

        var systemPrompt = PromptBuilder.BuildPfBatchSystemPrompt(sourceLanguage, targetLanguage, config.GlossaryEntries);
        var userPrompt = inputJson.ToJsonString();

        var isGeminiEndpoint = baseUri.Host.Equals("generativelanguage.googleapis.com", StringComparison.OrdinalIgnoreCase);
        var tryDisableThinking = isGeminiEndpoint && config.DisableGeminiThinking;
        var apiKeyToSend = ShouldAttachApiKey(config, isLoopback) ? config.LlmApiKey : string.Empty;

        try
        {
            var (statusCode, responseBody) = await SendCompletionRequestAsync(
                endpoint,
                apiKeyToSend,
                config.LlmModel,
                systemPrompt,
                userPrompt,
                tryDisableThinking,
                requestJsonFormat: true,
                cancellationToken).ConfigureAwait(false);

            if (statusCode == HttpStatusCode.BadRequest)
            {
                (statusCode, responseBody) = await SendCompletionRequestAsync(
                    endpoint,
                    apiKeyToSend,
                    config.LlmModel,
                    systemPrompt,
                    userPrompt,
                    disableThinking: false,
                    requestJsonFormat: false,
                    cancellationToken).ConfigureAwait(false);
            }

            if ((int)statusCode < 200 || (int)statusCode >= 300)
                return FillBatchError(texts.Count, FormatHttpError(statusCode, responseBody, config.LlmApiKey), Name, sw.ElapsedMilliseconds);

            var rawContent = ExtractMessageContent(responseBody);
            var (inputTokens, outputTokens) = ExtractTokenUsage(responseBody);
            var parsedMap = ParseBatchJsonResponse(rawContent);

            // Detect cross-key prompt injection tampering (multiple distinct inputs returning identical long outputs)
            if (HasSuspiciousCrossKeyDuplication(texts, parsedMap))
            {
                return FillBatchError(
                    texts.Count,
                    "Batch translation rejected due to inconsistent model output. Try translating individual rows instead.",
                    Name,
                    sw.ElapsedMilliseconds);
            }

            var tokensAssigned = false;

            for (var i = 0; i < texts.Count; i++)
            {
                var itemInTok = !tokensAssigned ? inputTokens : 0;
                var itemOutTok = !tokensAssigned ? outputTokens : 0;

                if (parsedMap.TryGetValue(i, out var rawTranslated))
                {
                    var clean = TextFilterHelper.SanitizeProviderOutput(rawTranslated, texts[i].Length, isOutgoing: false);
                    if (!string.IsNullOrWhiteSpace(clean))
                    {
                        tokensAssigned = true;
                        results[i] = new TranslationResult(
                            TranslatedText: clean,
                            BackTranslation: null,
                            FromCache: false,
                            CacheSource: "API (Batch)",
                            ProviderName: Name,
                            ElapsedMs: sw.ElapsedMilliseconds,
                            InputTokens: itemInTok,
                            OutputTokens: itemOutTok,
                            CharactersSent: texts[i].Length);
                        continue;
                    }
                }

                results[i] = TranslationResult.Failure("Batch response missed this row.", Name, sw.ElapsedMilliseconds, texts[i].Length);
            }

            return results;
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return FillBatchError(texts.Count, "Batch request timed out.", Name, sw.ElapsedMilliseconds);
        }
        catch (HttpRequestException ex)
        {
            var hint = isLoopback
                ? "Could not connect to local LLM server (is Ollama / LM Studio running?)."
                : $"Network error: {TextFilterHelper.SanitizeAndRedactError(ex.Message, 140, config.LlmApiKey)}";
            return FillBatchError(texts.Count, hint, Name, sw.ElapsedMilliseconds);
        }
        catch (Exception ex)
        {
            return FillBatchError(
                texts.Count,
                $"Unexpected batch error: {TextFilterHelper.SanitizeAndRedactError(ex.Message, 140, config.LlmApiKey)}",
                Name,
                sw.ElapsedMilliseconds);
        }
    }

    public static bool HasSuspiciousCrossKeyDuplication(
        IReadOnlyList<string> inputs,
        Dictionary<int, string> outputs)
    {
        if (inputs.Count < 3 || outputs.Count < 3)
            return false;

        // Count how many distinct input texts map to the exact same long (>= 25 char) output string
        var distinctInputsByOutput = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < inputs.Count; i++)
        {
            if (!outputs.TryGetValue(i, out var outText) || outText.Length < 25)
                continue;

            var normOut = outText.Trim();
            if (!distinctInputsByOutput.TryGetValue(normOut, out var srcSet))
            {
                srcSet = new HashSet<string>(StringComparer.Ordinal);
                distinctInputsByOutput[normOut] = srcSet;
            }
            srcSet.Add(inputs[i].Trim());

            if (srcSet.Count >= 3)
                return true;
        }

        return false;
    }

    public static Dictionary<int, string> ParseBatchJsonResponse(string rawContent)
    {
        var map = new Dictionary<int, string>();
        var cleaned = StripCodeFences(rawContent).Trim();

        var firstBrace = cleaned.IndexOf('{');
        var lastBrace = cleaned.LastIndexOf('}');
        if (firstBrace >= 0 && lastBrace > firstBrace)
            cleaned = cleaned[firstBrace..(lastBrace + 1)];

        try
        {
            using var doc = JsonDocument.Parse(cleaned);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return map;

            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (int.TryParse(prop.Name, out var index) && prop.Value.ValueKind == JsonValueKind.String)
                {
                    var val = prop.Value.GetString()?.Trim();
                    if (!string.IsNullOrWhiteSpace(val))
                        map[index] = val;
                }
            }
        }
        catch (JsonException)
        {
        }

        return map;
    }

    private static Dictionary<int, TranslationResult> FillBatchError(
        int count,
        string errorMessage,
        string providerName,
        long elapsedMs = 0)
    {
        var map = new Dictionary<int, TranslationResult>(count);
        for (var i = 0; i < count; i++)
            map[i] = TranslationResult.Failure(errorMessage, providerName, elapsedMs);
        return map;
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
            : (false, result.ErrorMessage ?? "Connection test failed.");
    }

    private async Task<(HttpStatusCode StatusCode, string Body)> SendCompletionRequestAsync(
        string endpoint,
        string apiKey,
        string model,
        string systemPrompt,
        string userPrompt,
        bool disableThinking,
        bool requestJsonFormat,
        CancellationToken cancellationToken)
    {
        var payload = new JsonObject
        {
            ["model"] = model,
            ["temperature"] = 0.2,
            ["messages"] = new JsonArray
            {
                new JsonObject { ["role"] = "system", ["content"] = systemPrompt },
                new JsonObject { ["role"] = "user", ["content"] = userPrompt },
            },
        };

        if (disableThinking)
            payload["reasoning_effort"] = "none";

        if (requestJsonFormat)
            payload["response_format"] = new JsonObject { ["type"] = "json_object" };

        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, endpoint);
        if (!string.IsNullOrWhiteSpace(apiKey))
            httpRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey.Trim());

        httpRequest.Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json");

        using var response = await httpClient.SendAsync(httpRequest, cancellationToken).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        return (response.StatusCode, body);
    }

    public static string ExtractMessageContent(string jsonBody)
    {
        using var doc = JsonDocument.Parse(jsonBody);
        var root = doc.RootElement;
        if (root.ValueKind == JsonValueKind.Array && root.GetArrayLength() > 0)
            root = root[0];

        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("choices", out var choices)
            || choices.ValueKind != JsonValueKind.Array
            || choices.GetArrayLength() == 0)
        {
            return string.Empty;
        }

        var first = choices[0];
        if (first.ValueKind != JsonValueKind.Object
            || !first.TryGetProperty("message", out var message)
            || message.ValueKind != JsonValueKind.Object
            || !message.TryGetProperty("content", out var content)
            || content.ValueKind != JsonValueKind.String)
        {
            return string.Empty;
        }

        var text = content.GetString() ?? string.Empty;
        return StripThinkingTags(text).Trim();
    }

    public static (int InputTokens, int OutputTokens) ExtractTokenUsage(string jsonBody)
    {
        try
        {
            using var doc = JsonDocument.Parse(jsonBody);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Array && root.GetArrayLength() > 0)
                root = root[0];

            if (root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty("usage", out var usage)
                && usage.ValueKind == JsonValueKind.Object)
            {
                var prompt = usage.TryGetProperty("prompt_tokens", out var p) && p.TryGetInt32(out var pv) ? pv : 0;
                var completion = usage.TryGetProperty("completion_tokens", out var c) && c.TryGetInt32(out var cv) ? cv : 0;
                return (Math.Max(0, prompt), Math.Max(0, completion));
            }
        }
        catch (JsonException)
        {
        }

        return (0, 0);
    }

    public static (string Translation, string? BackTranslation) ParseTranslationPayload(
        string rawContent,
        bool expectJson)
    {
        var cleaned = StripCodeFences(rawContent).Trim();
        if (!expectJson)
            return (cleaned, null);

        try
        {
            using var doc = JsonDocument.Parse(cleaned);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object)
            {
                var translation = root.TryGetProperty("translation", out var t) ? t.GetString()?.Trim() ?? string.Empty : string.Empty;
                var back = root.TryGetProperty("backTranslation", out var b) ? b.GetString()?.Trim() : null;
                if (!string.IsNullOrWhiteSpace(translation))
                    return (translation, string.IsNullOrWhiteSpace(back) ? null : back);
            }
        }
        catch (JsonException)
        {
        }

        return (cleaned, null);
    }

    private static string StripCodeFences(string text)
    {
        var trimmed = text.Trim();
        if (!trimmed.StartsWith("```", StringComparison.Ordinal))
            return trimmed;

        var firstNewline = trimmed.IndexOf('\n');
        if (firstNewline < 0)
            return trimmed.Trim('`').Trim();

        var inner = trimmed[(firstNewline + 1)..];
        var lastFence = inner.LastIndexOf("```", StringComparison.Ordinal);
        return lastFence >= 0 ? inner[..lastFence].Trim() : inner.Trim();
    }

    private static string StripThinkingTags(string text)
    {
        var start = text.IndexOf("<think>", StringComparison.OrdinalIgnoreCase);
        while (start >= 0)
        {
            var end = text.IndexOf("</think>", start, StringComparison.OrdinalIgnoreCase);
            if (end < 0)
                break;

            text = text.Remove(start, (end + "</think>".Length) - start);
            start = text.IndexOf("<think>", StringComparison.OrdinalIgnoreCase);
        }

        return text;
    }

    private static string FormatHttpError(HttpStatusCode statusCode, string responseBody, string? secretToRedact)
    {
        var detail = TextFilterHelper.SanitizeAndRedactError(ExtractApiErrorMessage(responseBody), 180, secretToRedact);
        return statusCode switch
        {
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden =>
                $"Authentication failed ({(int)statusCode}). Check your API key. {detail}".Trim(),
            HttpStatusCode.TooManyRequests =>
                $"Rate limit reached (429). Wait a moment or switch model/provider. {detail}".Trim(),
            HttpStatusCode.NotFound =>
                $"Model or endpoint not found (404). Check Base URL and Model name. {detail}".Trim(),
            _ => $"HTTP {(int)statusCode}: {(string.IsNullOrWhiteSpace(detail) ? statusCode.ToString() : detail)}",
        };
    }

    public static string ExtractApiErrorMessage(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
            return string.Empty;

        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;

            // Gemini's OpenAI-compatible endpoint wraps error objects inside a top-level JSON array: [ { "error": { ... } } ]
            if (root.ValueKind == JsonValueKind.Array && root.GetArrayLength() > 0)
                root = root[0];

            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("error", out var err))
            {
                if (err.ValueKind == JsonValueKind.Object && err.TryGetProperty("message", out var msg))
                    return msg.GetString() ?? string.Empty;
                if (err.ValueKind == JsonValueKind.String)
                    return err.GetString() ?? string.Empty;
            }
            else if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("message", out var topMsg))
            {
                return topMsg.GetString() ?? string.Empty;
            }
        }
        catch (JsonException)
        {
        }

        return body.Length > 180 ? body[..180] + "..." : body;
    }
}
