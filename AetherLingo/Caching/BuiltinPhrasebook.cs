using System.Text.RegularExpressions;
using AetherLingo.Models;

namespace AetherLingo.Caching;

/// <summary>
/// Layer 1 zero-latency static phrasebook for ultra-common FFXIV JP party chat greetings & callouts.
/// Eliminates redundant API calls for messages repeated in virtually every duty and PF group.
/// </summary>
public static partial class BuiltinPhrasebook
{
    private static readonly Dictionary<string, string> JapaneseToEnglish = new(StringComparer.OrdinalIgnoreCase)
    {
        // Greetings
        ["よろしくお願いします"] = "Nice to meet you / let's have a good run!",
        ["よろしくおねがいします"] = "Nice to meet you / let's have a good run!",
        ["よろしくです"] = "Let's have a good run!",
        ["よろしく"] = "Hi / let's have a good run!",
        ["よろです"] = "Hi / let's have a good run!",
        ["よろ"] = "Hi / o/",
        ["よろー"] = "Hi / o/",
        ["初見です"] = "It's my first time here!",
        ["初見ですよろしくお願いします"] = "First time here, let's have a good run!",
        ["こんばんは"] = "Good evening!",
        ["こんにちは"] = "Hello!",
        ["おはようございます"] = "Good morning!",

        // Farewells / GG
        ["お疲れ様でした"] = "Good game / thanks for the party!",
        ["おつかれさまでした"] = "Good game / thanks for the party!",
        ["お疲れ様です"] = "Thanks for the run!",
        ["おつかれさまです"] = "Thanks for the run!",
        ["お疲れさまでした"] = "Good game / thanks for the party!",
        ["お疲れでした"] = "Thanks for the party!",
        ["おつかれでした"] = "Thanks for the party!",
        ["おつでした"] = "GG / thanks!",
        ["おつです"] = "GG / thanks!",
        ["おつ"] = "GG / thanks!",
        ["おつかれ"] = "GG / thanks!",
        ["お疲れ"] = "GG / thanks!",
        ["ありがとうございました"] = "Thank you very much!",
        ["ありがとうございます"] = "Thank you!",
        ["ありがとう"] = "Thanks!",
        ["ありです"] = "Thanks!",
        ["ありがとです"] = "Thanks!",
        ["またね"] = "See you!",

        // Acknowledgments / Reactions
        ["了解です"] = "Understood / roger!",
        ["了解"] = "Roger / understood!",
        ["りょうかいです"] = "Understood!",
        ["りょ"] = "Roger / got it",
        ["りょです"] = "Roger / got it!",
        ["おｋ"] = "OK",
        ["おけ"] = "OK",
        ["おけです"] = "OK!",
        ["わかりました"] = "Understood!",
        ["はい"] = "Yes",
        ["いいえ"] = "No",
        ["大丈夫です"] = "It's okay / no problem!",
        ["大丈夫"] = "It's fine / OK",
        ["平気です"] = "No problem!",
        ["助かります"] = "That helps a lot, thanks!",
        ["ノ"] = "o/ (claiming spot / raising hand)",
        ["の"] = "o/ (claiming spot / raising hand)",
        ["おめ"] = "Congrats!",
        ["おめでとう"] = "Congratulations!",
        ["おめでとうございます"] = "Congratulations!",
        ["ナイス"] = "Nice!",
        ["ないす"] = "Nice!",
        ["惜しい"] = "So close!",
        ["おしい"] = "So close!",

        // Apologies & Encouragement
        ["どんまい"] = "No worries / don't mind!",
        ["ドンマイ"] = "No worries / don't mind!",
        ["どんまいです"] = "No worries!",
        ["ドンマイです"] = "No worries!",
        ["すみません"] = "Sorry!",
        ["すいません"] = "Sorry!",
        ["ごめんなさい"] = "I'm sorry!",
        ["ごめん"] = "Sorry!",
        ["ごめんです"] = "Sorry!",
        ["ミスりました"] = "I messed up, sorry!",
        ["みすりました"] = "I messed up, sorry!",
        ["自分のミスです"] = "That was my mistake!",
        ["気にしないでください"] = "Please don't worry about it!",
        ["気にしないで"] = "Don't worry about it!",
        ["次いけます"] = "We've got it next pull!",

        // Ready / Raid flow
        ["マクロ流します"] = "Posting the strat macro now.",
        ["マクロ貼ります"] = "Posting the strat macro now.",
        ["レディチェします"] = "Doing a ready check.",
        ["カウントします"] = "Starting pull countdown.",
        ["カウント入れます"] = "Starting pull countdown.",
        ["少し待ちますか"] = "Should we wait a moment?",
        ["ちょっと待ってください"] = "Please wait a moment!",
        ["少々お待ちください"] = "One moment please!",
        ["戻りました"] = "I'm back!",
        ["ただいま"] = "I'm back!",
        ["準備OKです"] = "Ready!",
        ["準備できました"] = "I'm ready!",
        ["いきます"] = "Going in / pulling!",
        ["行きます"] = "Going in / pulling!",
        ["ラスト"] = "Last pull!",
        ["ラストです"] = "This is the last pull!",
        ["抜けます"] = "Leaving the party now.",
        ["解散します"] = "Disbanding the party.",
        ["補充します"] = "Refilling the party.",
        ["お疲れ様でしたありがとうございました"] = "GG! Thank you very much for the party!",
    };

    private static readonly Dictionary<string, string> EnglishToJapanese = new(StringComparer.OrdinalIgnoreCase)
    {
        ["hello"] = "よろしくお願いします！",
        ["hi"] = "よろしくお願いします！",
        ["ready"] = "準備OKです！",
        ["im ready"] = "準備OKです！",
        ["i'm ready"] = "準備OKです！",
        ["one sec"] = "少々お待ちください！",
        ["one moment"] = "少々お待ちください！",
        ["brb"] = "少し離席します、すぐ戻ります！",
        ["back"] = "戻りました！",
        ["sorry"] = "すみません！",
        ["my bad"] = "すみません、自分のミスです！",
        ["no worries"] = "どんまいです！",
        ["np"] = "大丈夫です！",
        ["ok"] = "了解です！",
        ["okay"] = "了解です！",
        ["got it"] = "了解です！",
        ["understood"] = "了解です！",
        ["thanks"] = "ありがとうございます！",
        ["thank you"] = "ありがとうございます！",
        ["gg"] = "お疲れ様でした！ありがとうございました！",
        ["tyfp"] = "お疲れ様でした！ありがとうございました！",
        ["good game"] = "お疲れ様でした！ありがとうございました！",
        ["congrats"] = "おめでとうございます！",
    };

    /// <summary>
    /// Normalizes text for stable cache & phrasebook lookup while preserving meaningful content.
    /// </summary>
    public static string NormalizeForCache(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return string.Empty;

        var trimmed = text.Trim();
        return WhitespaceRegex().Replace(trimmed, " ");
    }

    /// <summary>
    /// More aggressive normalization solely for static phrasebook lookup (strips trailing punctuation/decorators).
    /// </summary>
    public static string NormalizeForPhrasebook(string text)
    {
        var normalized = NormalizeForCache(text);
        if (normalized.Length == 0)
            return string.Empty;

        return TrailingPunctuationRegex().Replace(normalized, string.Empty).Trim();
    }

    public static bool TryLookup(
        string text,
        string sourceLang,
        string targetLang,
        TranslationDirection direction,
        out string translation)
    {
        translation = string.Empty;
        var key = NormalizeForPhrasebook(text);
        if (key.Length == 0)
            return false;

        if (direction == TranslationDirection.Incoming
            && sourceLang.StartsWith("ja", StringComparison.OrdinalIgnoreCase)
            && targetLang.StartsWith("en", StringComparison.OrdinalIgnoreCase))
        {
            return JapaneseToEnglish.TryGetValue(key, out translation!);
        }

        if (direction == TranslationDirection.Outgoing
            && sourceLang.StartsWith("en", StringComparison.OrdinalIgnoreCase)
            && targetLang.StartsWith("ja", StringComparison.OrdinalIgnoreCase))
        {
            return EnglishToJapanese.TryGetValue(key, out translation!);
        }

        return false;
    }

    [GeneratedRegex(@"[ \t]+")]
    private static partial Regex WhitespaceRegex();

    [GeneratedRegex(@"[!！?？。、.~～ー…\s]+$")]
    private static partial Regex TrailingPunctuationRegex();
}
