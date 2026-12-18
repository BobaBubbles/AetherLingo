using System.Diagnostics;
using System.Net;
using System.Security;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AetherLingo.Chat;
using AetherLingo.Models;

namespace AetherLingo.Providers;

/// <summary>
/// Microsoft Azure AI Translator v3 REST provider.
/// Supports the F0 Free Tier (2M chars/month) and optional inline FFXIV dynamic dictionary tags,
/// while neutralizing untrusted pre-existing mstrans:dictionary tags in user/stranger input.
/// </summary>
public sealed partial class AzureTranslatorProvider : ITranslationProvider
{
    private const string EndpointBase = "https://api.cognitive.microsofttranslator.com/translate?api-version=3.0";

    private readonly HttpClient httpClient;
    private readonly Func<Configuration> configAccessor;

    public AzureTranslatorProvider(HttpClient httpClient, Func<Configuration> configAccessor)
    {
        this.httpClient = httpClient;
        this.configAccessor = configAccessor;
    }

    public string Name => "Azure AI Translator";

    public async Task<TranslationResult> TranslateAsync(
        TranslationRequest request,
        CancellationToken cancellationToken = default)
    {
        var sw = Stopwatch.StartNew();
        var config = configAccessor();

        if (string.IsNullOrWhiteSpace(config.AzureApiKey))
            return TranslationResult.Failure("Azure Translator API key is missing.", Name);

        try
        {
            var (textToSend, usedDynamicDict) = PrepareInputText(request, config);
            var rawTranslated = await TranslateSingleAsync(
                textToSend,
                request.SourceLanguage,
                request.TargetLanguage,
                config.AzureApiKey,
                config.AzureRegion,
                forceFromParam: usedDynamicDict,
                cancellationToken).ConfigureAwait(false);

            var isOutgoing = request.Direction == TranslationDirection.Outgoing;
            var translated = TextFilterHelper.SanitizeProviderOutput(rawTranslated, request.Text.Length, isOutgoing);

            string? backTranslation = null;
            if (request.IncludeBackTranslation && !string.IsNullOrWhiteSpace(translated))
            {
                var rawBack = await TranslateSingleAsync(
                    StripAzureDictionaryTags(translated),
                    request.TargetLanguage,
                    request.SourceLanguage,
                    config.AzureApiKey,
                    config.AzureRegion,
                    forceFromParam: true,
                    cancellationToken).ConfigureAwait(false);
                backTranslation = TextFilterHelper.SanitizeProviderOutput(rawBack, translated.Length, isOutgoing: false);
            }

            var charsSent = textToSend.Length + (request.IncludeBackTranslation ? translated.Length : 0);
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
            return TranslationResult.Failure("Azure Translator request timed out.", Name, sw.ElapsedMilliseconds);
        }
        catch (Exception ex)
        {
            return TranslationResult.Failure(
                TextFilterHelper.SanitizeAndRedactError(ex.Message, 180, config.AzureApiKey),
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
        if (string.IsNullOrWhiteSpace(config.AzureApiKey))
        {
            for (var i = 0; i < texts.Count; i++)
                results[i] = TranslationResult.Failure("Azure Translator API key is missing.", Name);
            return results;
        }

        try
        {
            var preparedItems = new List<object>(texts.Count);
            var usedDictAny = false;
            foreach (var text in texts)
            {
                var probe = new TranslationRequest(PromptBuilder.ClipBatchItem(text), sourceLanguage, targetLanguage, TranslationDirection.Incoming);
                var (prepared, usedDict) = PrepareInputText(probe, config);
                usedDictAny |= usedDict;
                preparedItems.Add(new { Text = prepared });
            }

            var url = $"{EndpointBase}&to={Uri.EscapeDataString(targetLanguage)}";
            if (usedDictAny || !string.IsNullOrWhiteSpace(sourceLanguage))
                url += $"&from={Uri.EscapeDataString(sourceLanguage)}";

            var bodyJson = JsonSerializer.Serialize(preparedItems);
            using var httpRequest = new HttpRequestMessage(HttpMethod.Post, url);
            httpRequest.Headers.Add("Ocp-Apim-Subscription-Key", config.AzureApiKey.Trim());
            if (!string.IsNullOrWhiteSpace(config.AzureRegion))
                httpRequest.Headers.Add("Ocp-Apim-Subscription-Region", config.AzureRegion.Trim());
            httpRequest.Content = new StringContent(bodyJson, Encoding.UTF8, "application/json");

            using var response = await httpClient.SendAsync(httpRequest, cancellationToken).ConfigureAwait(false);
            var responseBody = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                throw new InvalidOperationException(FormatHttpError(response.StatusCode, responseBody, config.AzureApiKey));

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
                    results[i] = TranslationResult.Failure("Empty Azure batch item.", Name, sw.ElapsedMilliseconds, texts[i].Length);
                }
            }
        }
        catch (Exception ex)
        {
            var safeErr = TextFilterHelper.SanitizeAndRedactError(ex.Message, 180, config.AzureApiKey);
            for (var i = 0; i < texts.Count; i++)
                results[i] = TranslationResult.Failure(safeErr, Name, sw.ElapsedMilliseconds);
        }

        return results;
    }

    public static List<string> ParseBatchTranslationResponse(string jsonBody)
    {
        var list = new List<string>();
        using var doc = JsonDocument.Parse(jsonBody);
        if (doc.RootElement.ValueKind != JsonValueKind.Array)
            return list;

        foreach (var item in doc.RootElement.EnumerateArray())
        {
            var translated = string.Empty;
            if (item.ValueKind == JsonValueKind.Object
                && item.TryGetProperty("translations", out var translations)
                && translations.ValueKind == JsonValueKind.Array
                && translations.GetArrayLength() > 0
                && translations[0].TryGetProperty("text", out var textProp))
            {
                translated = textProp.GetString()?.Trim() ?? string.Empty;
            }
            list.Add(translated);
        }

        return list;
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
            : (false, result.ErrorMessage ?? "Azure connection test failed.");
    }

    /// <summary>
    /// Neutralizes any untrusted mstrans:dictionary tags (including nested split-tag attempts)
    /// so strangers cannot spoof Azure translations.
    /// </summary>
    public static string StripAzureDictionaryTags(string text)
    {
        if (string.IsNullOrEmpty(text))
            return string.Empty;

        var current = text;
        for (var pass = 0; pass < 5; pass++)
        {
            var next = AzureDictionaryTagRegex().Replace(current, string.Empty);
            if (string.Equals(next, current, StringComparison.Ordinal))
                break;
            current = next;
        }

        // Defense-in-depth fallback in case of deeply nested split tags
        return current.Replace("mstrans:dictionary", string.Empty, StringComparison.OrdinalIgnoreCase);
    }

    public static (string PreparedText, bool UsedDynamicDictionary) PrepareInputText(
        TranslationRequest request,
        Configuration config)
    {
        // Always strip pre-existing mstrans:dictionary XML tags from untrusted input even when inline glossary is off
        var sanitizedInput = StripAzureDictionaryTags(request.Text);

        var isJpToEn = request.SourceLanguage.StartsWith("ja", StringComparison.OrdinalIgnoreCase)
                       && request.TargetLanguage.StartsWith("en", StringComparison.OrdinalIgnoreCase);

        if (!config.AzureUseInlineGlossary || !isJpToEn || config.GlossaryEntries.Count == 0)
            return (sanitizedInput, false);

        var matched = config.GlossaryEntries
            .Where(g => g.Enabled
                        && !string.IsNullOrWhiteSpace(g.Japanese)
                        && !string.IsNullOrWhiteSpace(g.English)
                        && sanitizedInput.Contains(g.Japanese, StringComparison.Ordinal))
            .OrderByDescending(g => g.Japanese.Length)
            .ToList();

        if (matched.Count == 0)
            return (sanitizedInput, false);

        // Use a per-call random nonce so untrusted input cannot collide with placeholder tokens
        var nonce = Guid.NewGuid().ToString("N");
        var working = sanitizedInput;
        var replacements = new List<(string Placeholder, string Markup)>(matched.Count);
        var idx = 0;

        foreach (var entry in matched)
        {
            if (!working.Contains(entry.Japanese, StringComparison.Ordinal))
                continue;

            var placeholder = $"__AL_{nonce}_{idx++}__";
            var escapedTarget = SecurityElement.Escape(entry.English.Trim()) ?? entry.English.Trim();
            var escapedSource = SecurityElement.Escape(entry.Japanese) ?? entry.Japanese;
            var markup = $"<mstrans:dictionary translation=\"{escapedTarget}\">{escapedSource}</mstrans:dictionary>";
            working = working.Replace(entry.Japanese, placeholder, StringComparison.Ordinal);
            replacements.Add((placeholder, markup));
        }

        if (replacements.Count == 0)
            return (sanitizedInput, false);

        foreach (var (placeholder, markup) in replacements)
            working = working.Replace(placeholder, markup, StringComparison.Ordinal);

        return (working, true);
    }

    private async Task<string> TranslateSingleAsync(
        string text,
        string sourceLang,
        string targetLang,
        string apiKey,
        string region,
        bool forceFromParam,
        CancellationToken cancellationToken)
    {
        var url = $"{EndpointBase}&to={Uri.EscapeDataString(targetLang)}";
        if (forceFromParam || !string.IsNullOrWhiteSpace(sourceLang))
            url += $"&from={Uri.EscapeDataString(sourceLang)}";

        var bodyJson = JsonSerializer.Serialize(new[] { new { Text = text } });

        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, url);
        httpRequest.Headers.Add("Ocp-Apim-Subscription-Key", apiKey.Trim());
        if (!string.IsNullOrWhiteSpace(region))
            httpRequest.Headers.Add("Ocp-Apim-Subscription-Region", region.Trim());

        httpRequest.Content = new StringContent(bodyJson, Encoding.UTF8, "application/json");

        using var response = await httpClient.SendAsync(httpRequest, cancellationToken).ConfigureAwait(false);
        var responseBody = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException(FormatHttpError(response.StatusCode, responseBody, apiKey));

        return ParseTranslationResponse(responseBody);
    }

    private static string FormatHttpError(HttpStatusCode statusCode, string responseBody, string? apiKey)
    {
        var safeBody = TextFilterHelper.SanitizeAndRedactError(responseBody, 140, apiKey);
        return statusCode switch
        {
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden =>
                "Azure authentication failed. Verify your Subscription Key and Region.",
            HttpStatusCode.TooManyRequests =>
                "Azure rate limit or monthly F0 quota reached (429).",
            _ => $"Azure Translator HTTP {(int)statusCode}: {safeBody}",
        };
    }

    public static string ParseTranslationResponse(string jsonBody)
    {
        using var doc = JsonDocument.Parse(jsonBody);
        if (doc.RootElement.ValueKind != JsonValueKind.Array || doc.RootElement.GetArrayLength() == 0)
            return string.Empty;

        var first = doc.RootElement[0];
        if (!first.TryGetProperty("translations", out var translations)
            || translations.ValueKind != JsonValueKind.Array
            || translations.GetArrayLength() == 0)
        {
            return string.Empty;
        }

        return translations[0].TryGetProperty("text", out var textProp)
            ? textProp.GetString()?.Trim() ?? string.Empty
            : string.Empty;
    }

    [GeneratedRegex(@"</?\s*mstrans:dictionary\b[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex AzureDictionaryTagRegex();
}
