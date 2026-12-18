using System.Text;
using Dalamud.Game.Text.SeStringHandling;
using Dalamud.Game.Text.SeStringHandling.Payloads;

namespace AetherLingo.Chat;

public sealed record AnalyzedSeString(
    string CleanText,
    bool HasFreeText,
    bool HasAutoTranslate,
    bool IsPureAutoTranslate);

/// <summary>
/// Inspects Dalamud SeString payloads to extract translatable text, detect pure Auto-Translate messages,
/// and clean FFXIV party-slot glyph icons from sender names.
/// </summary>
public static class SeStringProcessor
{
    public static AnalyzedSeString AnalyzeMessage(SeString message)
    {
        var sb = new StringBuilder();
        var hasAutoTranslate = false;
        var hasMeaningfulFreeText = false;

        foreach (var payload in message.Payloads)
        {
            switch (payload)
            {
                case TextPayload textPayload:
                {
                    var text = StripPrivateUseChars(textPayload.Text);
                    if (!string.IsNullOrEmpty(text))
                    {
                        sb.Append(text);
                        if (ContainsMeaningfulContent(text))
                            hasMeaningfulFreeText = true;
                    }
                    break;
                }
                case AutoTranslatePayload autoTranslate:
                {
                    hasAutoTranslate = true;
                    // Include localized auto-translate phrase in braces so mixed sentences remain coherent
                    var autoText = StripPrivateUseChars(autoTranslate.Text).Trim();
                    if (!string.IsNullOrEmpty(autoText))
                    {
                        sb.Append('{');
                        sb.Append(autoText);
                        sb.Append('}');
                    }
                    break;
                }
            }
        }

        var cleanText = sb.ToString().Trim();
        var isPureAutoTranslate = hasAutoTranslate && !hasMeaningfulFreeText;

        return new AnalyzedSeString(
            CleanText: cleanText,
            HasFreeText: hasMeaningfulFreeText,
            HasAutoTranslate: hasAutoTranslate,
            IsPureAutoTranslate: isPureAutoTranslate);
    }

    public static (string SenderName, string SenderKey) ExtractSender(SeString sender)
    {
        foreach (var payload in sender.Payloads)
        {
            if (payload is PlayerPayload playerPayload && !string.IsNullOrWhiteSpace(playerPayload.PlayerName))
            {
                var name = StripPrivateUseChars(playerPayload.PlayerName).Trim();
                var world = playerPayload.World.ValueNullable?.Name.ExtractText() ?? string.Empty;
                var key = string.IsNullOrWhiteSpace(world) ? name : $"{name}@{world}";
                return (name, key);
            }
        }

        var fallback = StripPrivateUseChars(sender.TextValue).Trim();
        return (fallback, fallback);
    }

    public static string StripPrivateUseChars(string? input)
    {
        if (string.IsNullOrEmpty(input))
            return string.Empty;

        var sb = new StringBuilder(input.Length);
        foreach (var ch in input)
        {
            // FFXIV embeds party icons, cross-world icons, and bitmap font glyphs in the Unicode Private Use Area (E000-F8FF)
            if (ch >= '\uE000' && ch <= '\uF8FF')
                continue;
            sb.Append(ch);
        }

        return sb.ToString();
    }

    private static bool ContainsMeaningfulContent(string text)
    {
        foreach (var ch in text)
        {
            if (char.IsLetterOrDigit(ch))
                return true;
        }

        return false;
    }
}
