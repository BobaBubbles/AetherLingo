using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.System.String;
using FFXIVClientStructs.FFXIV.Client.UI;

namespace AetherLingo.Chat;

/// <summary>
/// Strictly user-initiated helper for sending a translated reply to Party Chat (`/p`)
/// via native `UIModule.ProcessChatBoxEntry` on the game framework thread.
/// Always sanitizes input (preserving CJK while blocking payloads/control bytes/leading slashes),
/// checks logged-in state & post-sanitization length, and frees native memory.
/// </summary>
public sealed class ChatSender
{
    private const AllowedEntities SafeChatEntities =
        AllowedEntities.UppercaseLetters
        | AllowedEntities.LowercaseLetters
        | AllowedEntities.Numbers
        | AllowedEntities.SpecialCharacters
        | AllowedEntities.OtherCharacters
        | AllowedEntities.CJK;

    private readonly IFramework framework;
    private readonly IPlayerState playerState;
    private readonly IPluginLog log;

    public ChatSender(IFramework framework, IPlayerState playerState, IPluginLog log)
    {
        this.framework = framework;
        this.playerState = playerState;
        this.log = log;
    }

    public Task<(bool Success, string Message)> SendToPartyAsync(string rawMessage)
    {
        var sanitized = TextFilterHelper.SanitizeOutgoingChatText(rawMessage, stripLeadingSlash: true);
        if (string.IsNullOrWhiteSpace(sanitized))
            return Task.FromResult((false, "Message is empty after sanitization."));

        if (!TextFilterHelper.FitsPartyChatLimit(sanitized))
        {
            return Task.FromResult((
                false,
                $"Message is {TextFilterHelper.GetUtf8ByteCount(sanitized)} UTF-8 bytes (max {TextFilterHelper.MaxPartyChatUtf8Bytes} bytes for /p). Shorten it before sending."));
        }

        var fullCommand = $"/p {sanitized}";
        return framework.RunOnFrameworkThread(() => SendRawOnFrameworkThread(fullCommand));
    }

    private unsafe (bool Success, string Message) SendRawOnFrameworkThread(string commandText)
    {
        try
        {
            if (!playerState.IsLoaded)
                return (false, "You must be logged in on a character to send party chat.");

            var uiModule = UIModule.Instance();
            if (uiModule == null)
                return (false, "Game UIModule is not available right now.");

            var utf8Str = Utf8String.FromString(commandText);
            if (utf8Str == null)
                return (false, "Failed to allocate native chat string.");

            try
            {
                utf8Str->SanitizeString(SafeChatEntities, null);

                // Ensure content remains after "/p " (3 bytes) following native sanitization
                if (utf8Str->Length <= 3)
                    return (false, "Message contained no valid characters after sanitization.");

                uiModule->ProcessChatBoxEntry(utf8Str, 0, false);
                return (true, "Sent to Party Chat.");
            }
            finally
            {
                utf8Str->Dtor(true);
            }
        }
        catch (Exception ex)
        {
            log.Error(ex, "Failed to send message to Party Chat.");
            return (false, $"Failed to send: {ex.Message}");
        }
    }
}
