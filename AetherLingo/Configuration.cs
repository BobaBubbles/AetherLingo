using System.Text.Json.Serialization;
using AetherLingo.Models;
using Dalamud.Configuration;
using Dalamud.Plugin;

namespace AetherLingo;

[Serializable]
public sealed class Configuration : IPluginConfiguration
{
    public int Version { get; set; } = 3;

    // Provider Configuration
    public ProviderKind ProviderKind { get; set; } = ProviderKind.OpenAiCompatible;
    public LlmPreset LlmPreset { get; set; } = LlmPreset.GeminiFlashLite;
    public string LlmBaseUrl { get; set; } = "https://generativelanguage.googleapis.com/v1beta/openai";
    public string LlmApiKey { get; set; } = string.Empty;
    public string LlmModel { get; set; } = "gemini-3.5-flash-lite";
    public bool DisableGeminiThinking { get; set; } = true;
    public int RequestTimeoutSeconds { get; set; } = 15;

    // Azure AI Translator
    public string AzureApiKey { get; set; } = string.Empty;
    public string AzureRegion { get; set; } = "japaneast";
    public bool AzureUseInlineGlossary { get; set; } = true;

    // DeepL
    public string DeepLApiKey { get; set; } = string.Empty;
    public string DeepLGlossaryId { get; set; } = string.Empty;
    public bool DeepLSendContext { get; set; } = true;

    // Languages
    public string UserLanguage { get; set; } = "en";
    public string ServerLanguage { get; set; } = "ja";

    // Selective Incoming Party Chat Translation
    public bool Enabled { get; set; } = true;
    public bool AttachClickableChatLink { get; set; } = true;
    public string ClickableLinkLabel { get; set; } = "[Tr]";
    public ushort ClickableLinkColorKey { get; set; } = 48; // Cyan/light blue UI color
    public bool PrintTranslationToChat { get; set; } = true;
    public string ChatOutputPrefix { get; set; } = "[AL]";
    public ushort ChatOutputColorKey { get; set; } = 43; // Soft green/teal

    public bool AutoTranslateAllParty { get; set; } = false;
    public HashSet<string> AutoTranslatePlayers { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> IgnoredPlayers { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public bool EnableKeywordAutoTranslate { get; set; } = false;
    // Note: Keep List<T> defaults empty here so Newtonsoft.Json does not append defaults on every reload;
    // defaults are seeded in Initialize() when empty.
    public List<string> AutoTranslateKeywords { get; set; } = [];
    public bool EnableMinLengthAutoTranslate { get; set; } = false;
    public int MinJapaneseCharsForAutoTranslate { get; set; } = 20;

    public bool SkipOwnMessages { get; set; } = true;
    public bool SkipPureAutoTranslateMessages { get; set; } = true;
    public bool SkipNonJapaneseIncoming { get; set; } = true;

    // Macro Burst Grouping
    public bool EnableMacroBurstGrouping { get; set; } = true;
    public int MacroBurstWindowMs { get; set; } = 300;
    public int ContextWindowSize { get; set; } = 3;

    // Party Finder (PF) Description Translation
    public bool EnablePfListSidePanel { get; set; } = true;
    public bool PfListSidePanelCollapsed { get; set; } = false;
    public bool AutoTranslatePfList { get; set; } = false;
    public float PfListSidePanelWidth { get; set; } = 380f;
    public int PfScrollDebounceMs { get; set; } = 350;
    public bool EnablePfOverlay { get; set; } = true;
    public bool AutoTranslatePfDetail { get; set; } = true;
    public bool PrintPfTranslationToChat { get; set; } = false;

    // 3-Layer Cache
    public bool UseBuiltinPhrasebook { get; set; } = true;
    public int MaxMemoryCacheEntries { get; set; } = 3000;
    public bool PersistCacheToDisk { get; set; } = true;

    // Outgoing Reply Composer
    public ReplyTone DefaultReplyTone { get; set; } = ReplyTone.Polite;
    public bool IncludeBackTranslation { get; set; } = true;
    public bool EnableDirectPartySend { get; set; } = true;
    public bool ShowReplyBarOnStartup { get; set; } = false;
    public bool ClearComposerAfterSend { get; set; } = true;

    // Editable FFXIV Glossary (seeded in Initialize() when empty to avoid Newtonsoft.Json list duplication)
    public List<GlossaryEntry> GlossaryEntries { get; set; } = [];

    [NonSerialized]
    private IDalamudPluginInterface? pluginInterface;

    public void Initialize(IDalamudPluginInterface pluginInterface)
    {
        this.pluginInterface = pluginInterface;

        AutoTranslatePlayers ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        IgnoredPlayers ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var migrated = false;

        if (GlossaryEntries is null || GlossaryEntries.Count == 0)
        {
            GlossaryEntries = CreateDefaultGlossary();
            migrated = true;
        }
        else
        {
            // Clean up any duplicate glossary entries accumulated from earlier Newtonsoft list-append reloads
            var dedupedGlossary = DeduplicateGlossary(GlossaryEntries);
            if (dedupedGlossary.Count != GlossaryEntries.Count)
            {
                GlossaryEntries = dedupedGlossary;
                migrated = true;
            }
        }

        if (AutoTranslateKeywords is null || AutoTranslateKeywords.Count == 0)
        {
            AutoTranslateKeywords = CreateDefaultKeywords();
            migrated = true;
        }
        else
        {
            var dedupedKeywords = AutoTranslateKeywords
                .Where(k => !string.IsNullOrWhiteSpace(k))
                .Select(k => k.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (dedupedKeywords.Count != AutoTranslateKeywords.Count)
            {
                AutoTranslateKeywords = dedupedKeywords;
                migrated = true;
            }
        }

        // Auto-migrate retired Gemini 2.5 model IDs to current Gemini 3.5 Flash-Lite
        if (LlmModel is "gemini-2.5-flash" or "gemini-2.5-flash-lite")
        {
            LlmModel = "gemini-3.5-flash-lite";
            LlmPreset = LlmPreset.GeminiFlashLite;
            migrated = true;
        }

        // Version 2: switch PF Side Panel default to click-to-translate per row
        if (Version < 2)
        {
            AutoTranslatePfList = false;
            Version = 2;
            migrated = true;
        }

        // Version 3: switch default clickable chat link from [訳] to [Tr]
        if (Version < 3)
        {
            if (ClickableLinkLabel == "[訳]")
                ClickableLinkLabel = "[Tr]";
            Version = 3;
            migrated = true;
        }

        if (migrated)
            Save();
    }

    public void Save()
    {
        pluginInterface?.SavePluginConfig(this);
    }

    public void ApplyLlmPreset(LlmPreset preset)
    {
        LlmPreset = preset;
        switch (preset)
        {
            case LlmPreset.GeminiFlashLite:
                LlmBaseUrl = "https://generativelanguage.googleapis.com/v1beta/openai";
                LlmModel = "gemini-3.5-flash-lite";
                DisableGeminiThinking = true;
                break;
            case LlmPreset.GeminiFlash:
                LlmBaseUrl = "https://generativelanguage.googleapis.com/v1beta/openai";
                LlmModel = "gemini-3.5-flash";
                DisableGeminiThinking = true;
                break;
            case LlmPreset.Groq:
                LlmBaseUrl = "https://api.groq.com/openai/v1";
                LlmModel = "qwen/qwen3-32b";
                break;
            case LlmPreset.OpenAiNano:
                LlmBaseUrl = "https://api.openai.com/v1";
                LlmModel = "gpt-4.1-nano";
                break;
            case LlmPreset.OpenRouter:
                LlmBaseUrl = "https://openrouter.ai/api/v1";
                LlmModel = "google/gemini-3.5-flash-lite";
                break;
            case LlmPreset.Ollama:
                LlmBaseUrl = "http://localhost:11434/v1";
                LlmModel = "qwen2.5:7b";
                break;
            case LlmPreset.LmStudio:
                LlmBaseUrl = "http://localhost:1234/v1";
                LlmModel = "local-model";
                break;
            case LlmPreset.Custom:
                break;
        }
    }

    [JsonIgnore]
    public string ActiveProviderKey => ProviderKind switch
    {
        ProviderKind.OpenAiCompatible => $"llm:{LlmModel}",
        ProviderKind.AzureTranslator => "azure",
        ProviderKind.DeepL => "deepl",
        _ => "unknown",
    };

    public static List<GlossaryEntry> CreateDefaultGlossary() =>
    [
        new() { Japanese = "クリ目", English = "clear party / aiming to clear" },
        new() { Japanese = "消化", English = "weekly reclear" },
        new() { Japanese = "初見", English = "first-timer" },
        new() { Japanese = "練習", English = "prog / practice" },
        new() { Japanese = "頭割り", English = "stack marker" },
        new() { Japanese = "散開", English = "spread / clock spots" },
        new() { Japanese = "ペア割り", English = "partner stack (2-person stack)" },
        new() { Japanese = "誘導", English = "baiting / boss positioning" },
        new() { Japanese = "ノ", English = "o/ (raising hand / claiming a spot)" },
        new() { Japanese = "マクロ", English = "raid strat macro" },
        new() { Japanese = "ワイプ", English = "wipe" },
        new() { Japanese = "半壊", English = "half-wipe / heavy deaths" },
        new() { Japanese = "出荷", English = "carry / getting cleared" },
        new() { Japanese = "予習済み", English = "watched guide / studied mech" },
        new() { Japanese = "どんまい", English = "no worries / don't mind" },
        new() { Japanese = "ドンマイ", English = "no worries / don't mind" },
        new() { Japanese = "野良", English = "PF / pug" },
        new() { Japanese = "固定", English = "static group" },
        new() { Japanese = "周回", English = "farm party" },
        new() { Japanese = "箱", English = "loot coffer / chest" },
        new() { Japanese = "取り抜け", English = "left-to-right / 1 loot per player" },
        new() { Japanese = "フリロ", English = "free-for-all loot" },
        new() { Japanese = "レディチェ", English = "ready check" },
        new() { Japanese = "カウント", English = "pull countdown" },
        new() { Japanese = "バースト", English = "burst window" },
        new() { Japanese = "軽減", English = "mitigation" },
        new() { Japanese = "無敵", English = "invuln" },
        new() { Japanese = "スイッチ", English = "tank swap" },
        new() { Japanese = "タゲサ", English = "boss hitbox / target ring" },
        new() { Japanese = "外周", English = "arena edge / outer wall" },
        new() { Japanese = "中央", English = "center / middle" },
        new() { Japanese = "安置", English = "safe spot" },
        new() { Japanese = "アムレン", English = "Arm's Length / knockback immune" },
        new() { Japanese = "堅実", English = "Surecast / knockback immune" },
        new() { Japanese = "よろしくお願いします", English = "o/ let's have a good run" },
        new() { Japanese = "お疲れ様でした", English = "gg / thanks for the party" },
        new() { Japanese = "クリ済", English = "already cleared / duty complete" },
        new() { Japanese = "2滅解散", English = "disband after 2 wipes" },
        new() { Japanese = "1飯", English = "1 food (30 minutes)" },
        new() { Japanese = "不問", English = "any / doesn't matter" },
        new() { Japanese = "〆", English = "filled / closed" },
        new() { Japanese = "募集", English = "recruiting / LF" },
        new() { Japanese = "傭兵", English = "merc run (gil for loot)" },
        new() { Japanese = "サブジョブ", English = "alt job" },
        new() { Japanese = "ギミック", English = "mechanics" },
        new() { Japanese = "フェーズ", English = "phase" },
    ];

    public static List<string> CreateDefaultKeywords() =>
        ["マクロ", "散開", "頭割り", "相談", "質問", "ロット"];

    public static List<GlossaryEntry> DeduplicateGlossary(IEnumerable<GlossaryEntry> entries)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<GlossaryEntry>();
        foreach (var entry in entries)
        {
            if (entry is null || string.IsNullOrWhiteSpace(entry.Japanese))
                continue;

            var key = entry.Japanese.Trim();
            if (seen.Add(key))
                result.Add(entry);
        }

        return result;
    }
}
