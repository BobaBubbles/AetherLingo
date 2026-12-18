using System.Globalization;
using System.Text;

namespace AetherLingo.Chat;

/// <summary>
/// Pure-C# helpers for Japanese script detection, keyword matching, sanitization,
/// secret redaction, and FFXIV UTF-8 chat byte-limit validation.
/// </summary>
public static class TextFilterHelper
{
    /// <summary>
    /// FFXIV enforces a 500-byte UTF-8 chat input limit. Reserve margin for `/p ` (3 bytes) + null terminator.
    /// </summary>
    public const int MaxPartyChatUtf8Bytes = 490;

    public static bool ContainsJapanese(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return false;

        foreach (var ch in text)
        {
            if (IsJapaneseChar(ch))
                return true;
        }

        return false;
    }

    public static int CountJapaneseChars(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return 0;

        var count = 0;
        foreach (var ch in text)
        {
            if (IsJapaneseChar(ch))
                count++;
        }

        return count;
    }

    public static bool IsJapaneseChar(char ch)
        => (ch >= '\u3040' && ch <= '\u309F') // Hiragana
           || (ch >= '\u30A0' && ch <= '\u30FF') // Katakana
           || (ch >= '\u4E00' && ch <= '\u9FFF') // CJK Unified Ideographs
           || (ch >= '\u3400' && ch <= '\u4DBF') // CJK Extension A
           || (ch >= '\uFF65' && ch <= '\uFF9F'); // Half-width Katakana

    public static bool MatchesAnyKeyword(string text, IReadOnlyList<string> keywords)
    {
        if (string.IsNullOrWhiteSpace(text) || keywords.Count == 0)
            return false;

        foreach (var kw in keywords)
        {
            if (!string.IsNullOrWhiteSpace(kw)
                && text.Contains(kw.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public static int GetUtf8ByteCount(string? text)
        => string.IsNullOrEmpty(text) ? 0 : Encoding.UTF8.GetByteCount(text);

    public static bool FitsPartyChatLimit(string? text, int maxBytes = MaxPartyChatUtf8Bytes)
        => GetUtf8ByteCount(text) <= maxBytes;

    /// <summary>
    /// Sanitizes outgoing chat text before passing to native FFXIV chat box entry or clipboard:
    /// collapses newlines/tabs to spaces, strips control characters, Unicode format/BiDi overrides,
    /// FFXIV Private Use Area glyphs, and unsafe SeString start bytes (0x02 / 0x03).
    /// </summary>
    public static string SanitizeOutgoingChatText(string? text, bool stripLeadingSlash = false)
    {
        if (string.IsNullOrWhiteSpace(text))
            return string.Empty;

        var sb = new StringBuilder(text.Length);
        var lastWasSpace = false;

        foreach (var ch in text.Trim())
        {
            if (ch == '\r' || ch == '\n' || ch == '\t')
            {
                if (!lastWasSpace && sb.Length > 0)
                {
                    sb.Append(' ');
                    lastWasSpace = true;
                }
                continue;
            }

            if (char.IsControl(ch)
                || ch == '\u0002'
                || ch == '\u0003'
                || (ch >= '\uE000' && ch <= '\uF8FF')
                || CharUnicodeInfo.GetUnicodeCategory(ch) == UnicodeCategory.Format)
            {
                continue;
            }

            if (ch == ' ')
            {
                if (!lastWasSpace)
                {
                    sb.Append(' ');
                    lastWasSpace = true;
                }
                continue;
            }

            sb.Append(ch);
            lastWasSpace = false;
        }

        var result = sb.ToString().Trim();
        if (stripLeadingSlash)
            result = result.TrimStart('/', '／').TrimStart();

        return result;
    }

    /// <summary>
    /// Sanitizes translated output returned by an external provider before displaying or caching:
    /// strips null/control bytes, SeString payload markers, BiDi overrides, and caps abnormal expansion.
    /// Preserves newlines for multi-line raid macros unless singleLineOnly is true.
    /// </summary>
    public static string SanitizeProviderOutput(
        string? text,
        int sourceLength,
        bool isOutgoing = false)
    {
        if (string.IsNullOrWhiteSpace(text))
            return string.Empty;

        if (isOutgoing)
        {
            var outgoingClean = SanitizeOutgoingChatText(text, stripLeadingSlash: true);
            var maxOutgoing = Math.Max(400, sourceLength * 5);
            return outgoingClean.Length > maxOutgoing ? outgoingClean[..maxOutgoing].TrimEnd() : outgoingClean;
        }

        var maxLen = Math.Max(450, Math.Min(3000, sourceLength * 5));
        var sb = new StringBuilder(Math.Min(text.Length, maxLen));

        foreach (var ch in text.Trim())
        {
            if (sb.Length >= maxLen)
                break;

            if (ch == '\r')
                continue;

            if (ch == '\n' || ch == '\t')
            {
                sb.Append(ch == '\t' ? ' ' : '\n');
                continue;
            }

            if (char.IsControl(ch)
                || ch == '\u0002'
                || ch == '\u0003'
                || (ch >= '\uE000' && ch <= '\uF8FF')
                || CharUnicodeInfo.GetUnicodeCategory(ch) == UnicodeCategory.Format)
            {
                continue;
            }

            sb.Append(ch);
        }

        return sb.ToString().Trim();
    }

    /// <summary>
    /// Redacts any configured API keys/secrets from error strings and truncates safely before logging or displaying.
    /// </summary>
    public static string SanitizeAndRedactError(string? message, int maxLength = 180, params string?[] secrets)
    {
        if (string.IsNullOrWhiteSpace(message))
            return string.Empty;

        var cleaned = SanitizeOutgoingChatText(message);
        foreach (var secret in secrets)
        {
            var trimmedSecret = secret?.Trim();
            if (!string.IsNullOrEmpty(trimmedSecret) && trimmedSecret.Length >= 4)
                cleaned = cleaned.Replace(trimmedSecret, "[REDACTED]", StringComparison.Ordinal);
        }

        return cleaned.Length > maxLength ? cleaned[..maxLength] + "..." : cleaned;
    }

    /// <summary>
    /// Truncates a string cleanly on UTF-16 character boundaries so its UTF-8 encoding does not exceed maxBytes.
    /// </summary>
    public static string TruncateToUtf8Bytes(string text, int maxBytes = MaxPartyChatUtf8Bytes)
    {
        if (string.IsNullOrEmpty(text) || GetUtf8ByteCount(text) <= maxBytes)
            return text;

        var sb = new StringBuilder(text.Length);
        var currentBytes = 0;

        foreach (var rune in text.EnumerateRunes())
        {
            var runeBytes = rune.Utf8SequenceLength;
            if (currentBytes + runeBytes > maxBytes)
                break;

            sb.Append(rune);
            currentBytes += runeBytes;
        }

        return sb.ToString();
    }
}
