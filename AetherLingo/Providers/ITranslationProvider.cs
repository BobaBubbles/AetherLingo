using AetherLingo.Models;

namespace AetherLingo.Providers;

public interface ITranslationProvider
{
    string Name { get; }

    Task<TranslationResult> TranslateAsync(
        TranslationRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Translates multiple short texts (e.g., all visible Party Finder listings) in a single batched API call.
    /// Returns a map from the input index (0..texts.Count-1) to its TranslationResult.
    /// </summary>
    Task<Dictionary<int, TranslationResult>> TranslateBatchAsync(
        IReadOnlyList<string> texts,
        string sourceLanguage,
        string targetLanguage,
        CancellationToken cancellationToken = default);

    Task<(bool Success, string Message)> TestConnectionAsync(
        CancellationToken cancellationToken = default);
}
