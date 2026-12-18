using Dalamud.Game.Text;

namespace AetherLingo.Models;

public enum ProviderKind
{
    OpenAiCompatible = 0,
    AzureTranslator = 1,
    DeepL = 2,
}

public enum LlmPreset
{
    GeminiFlashLite = 0,
    GeminiFlash = 1,
    Groq = 2,
    OpenAiNano = 3,
    OpenRouter = 4,
    Ollama = 5,
    LmStudio = 6,
    Custom = 7,
}

public enum ReplyTone
{
    Polite = 0,
    CasualShort = 1,
}

public enum TranslationDirection
{
    Incoming = 0,
    Outgoing = 1,
}

public enum TranslationStatus
{
    None = 0,
    Pending = 1,
    Translated = 2,
    Failed = 3,
}

public sealed class GlossaryEntry
{
    public string Japanese { get; set; } = string.Empty;
    public string English { get; set; } = string.Empty;
    public string Notes { get; set; } = string.Empty;
    public bool Enabled { get; set; } = true;
}

public sealed class QuickReplyPreset
{
    public string Label { get; set; } = string.Empty;
    public string SourceText { get; set; } = string.Empty;
    public string JapaneseText { get; set; } = string.Empty;
}

public sealed record TranslationContextMessage(string Sender, string Text);

public sealed record TranslationRequest(
    string Text,
    string SourceLanguage,
    string TargetLanguage,
    TranslationDirection Direction,
    ReplyTone Tone = ReplyTone.Polite,
    IReadOnlyList<TranslationContextMessage>? ContextLines = null,
    bool BypassCache = false,
    bool IncludeBackTranslation = false);

public sealed record TranslationResult(
    string TranslatedText,
    string? BackTranslation = null,
    bool FromCache = false,
    string CacheSource = "API",
    string ProviderName = "",
    long ElapsedMs = 0,
    string? ErrorMessage = null,
    int InputTokens = 0,
    int OutputTokens = 0,
    int CharactersSent = 0)
{
    public bool IsSuccess => string.IsNullOrEmpty(ErrorMessage) && !string.IsNullOrWhiteSpace(TranslatedText);

    public static TranslationResult Failure(string errorMessage, string providerName = "", long elapsedMs = 0, int charactersSent = 0)
        => new(string.Empty, null, false, "Error", providerName, elapsedMs, errorMessage, 0, 0, charactersSent);
}

public sealed class ChatRecord
{
    public uint Id { get; init; }
    public DateTimeOffset Timestamp { get; init; } = DateTimeOffset.Now;
    public XivChatType ChatType { get; init; }
    public string SenderName { get; init; } = string.Empty;
    public string SenderKey { get; init; } = string.Empty;
    public string OriginalText { get; set; } = string.Empty;
    public bool IsMacroGroup { get; set; }
    public int LineCount { get; set; } = 1;
    public bool HasJapanese { get; init; }

    public TranslationStatus Status { get; set; } = TranslationStatus.None;
    public string TranslatedText { get; set; } = string.Empty;
    public bool FromCache { get; set; }
    public string CacheSource { get; set; } = string.Empty;
    public string ErrorMessage { get; set; } = string.Empty;
    public long ElapsedMs { get; set; }
}
