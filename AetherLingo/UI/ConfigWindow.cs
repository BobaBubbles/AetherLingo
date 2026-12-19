using System.Collections.Concurrent;
using System.Numerics;
using AetherLingo.Models;
using AetherLingo.Services;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Windowing;
using Dalamud.Utility;

namespace AetherLingo.UI;

public sealed class ConfigWindow : Window
{
    private readonly Configuration config;
    private readonly TranslationCoordinator coordinator;
    private readonly ConcurrentQueue<Action> uiActions = new();

    private bool showApiKeys;
    private bool isTestingConnection;
    private string testStatus = string.Empty;
    private bool testSuccess;

    private bool isCheckingDeepLQuota;
    private string deepLQuotaStatus = string.Empty;
    private bool deepLQuotaSuccess;

    private string newKeyword = string.Empty;
    private string newGlossaryJp = string.Empty;
    private string newGlossaryEn = string.Empty;
    private string newPresetLabel = string.Empty;
    private string newPresetSource = string.Empty;
    private string newPresetJp = string.Empty;

    public ConfigWindow(Configuration config, TranslationCoordinator coordinator)
        : base("AetherLingo Settings###AetherLingoConfig")
    {
        this.config = config;
        this.coordinator = coordinator;

        Size = new Vector2(640, 540);
        SizeCondition = ImGuiCond.FirstUseEver;
        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(480, 380),
            MaximumSize = new Vector2(float.MaxValue, float.MaxValue),
        };
    }

    public override void OnClose()
    {
        // Always re-mask API keys when closing Settings so they aren't exposed on reopen or stream
        showApiKeys = false;
    }

    public override void Draw()
    {
        while (uiActions.TryDequeue(out var pending))
            pending();

        if (ImGui.BeginTabBar("AetherLingoConfigTabs"))
        {
            if (ImGui.BeginTabItem("Provider & API"))
            {
                DrawProviderTab();
                ImGui.EndTabItem();
            }

            if (ImGui.BeginTabItem("Selection & Filters"))
            {
                DrawSelectionTab();
                ImGui.EndTabItem();
            }

            if (ImGui.BeginTabItem("FFXIV Glossary"))
            {
                DrawGlossaryTab();
                ImGui.EndTabItem();
            }

            if (ImGui.BeginTabItem("Quick Replies"))
            {
                DrawQuickRepliesTab();
                ImGui.EndTabItem();
            }

            if (ImGui.BeginTabItem("Usage & Cache"))
            {
                DrawCacheAndOutgoingTab();
                ImGui.EndTabItem();
            }

            ImGui.EndTabBar();
        }
    }

    private void DrawProviderTab()
    {
        var providerIndex = (int)config.ProviderKind;
        if (ImGui.Combo(
                "Translation Engine",
                ref providerIndex,
                "OpenAI-Compatible LLM (Gemini / Groq / OpenAI / Ollama)\0Microsoft Azure AI Translator (2M chars/mo Free)\0DeepL API\0"))
        {
            config.ProviderKind = (ProviderKind)providerIndex;
            config.Save();
        }

        ImGui.Checkbox("Show API Keys", ref showApiKeys);
        var keyFlags = showApiKeys ? ImGuiInputTextFlags.None : ImGuiInputTextFlags.Password;

        ImGui.Separator();

        switch (config.ProviderKind)
        {
            case ProviderKind.OpenAiCompatible:
                DrawLlmSettings(keyFlags);
                break;
            case ProviderKind.AzureTranslator:
                DrawAzureSettings(keyFlags);
                break;
            case ProviderKind.DeepL:
                DrawDeepLSettings(keyFlags);
                break;
        }

        ImGui.Separator();

        // Language codes
        var userLang = config.UserLanguage;
        ImGui.SetNextItemWidth(120f);
        if (ImGui.InputText("Your Language Code", ref userLang, 16))
        {
            config.UserLanguage = userLang.Trim();
            config.Save();
        }
        ImGui.SameLine();
        ImGui.TextDisabled("(e.g. en, zh-cn, ko, fr, de, es)");

        var serverLang = config.ServerLanguage;
        ImGui.SetNextItemWidth(120f);
        if (ImGui.InputText("Server Language Code", ref serverLang, 16))
        {
            config.ServerLanguage = serverLang.Trim();
            config.Save();
        }
        ImGui.SameLine();
        ImGui.TextDisabled("(ja for Japanese servers)");

        var timeout = config.RequestTimeoutSeconds;
        ImGui.SetNextItemWidth(160f);
        if (ImGui.SliderInt("Request Timeout (sec)", ref timeout, 5, 45))
        {
            config.RequestTimeoutSeconds = timeout;
            config.Save();
        }

        ImGui.Spacing();
        ImGui.BeginDisabled(isTestingConnection);
        if (ImGui.Button(isTestingConnection ? "Testing..." : "Test Connection"))
        {
            isTestingConnection = true;
            testStatus = "Sending sample translation...";
            _ = Task.Run(async () =>
            {
                var (ok, msg) = await coordinator.TestActiveProviderAsync().ConfigureAwait(false);
                uiActions.Enqueue(() =>
                {
                    testSuccess = ok;
                    testStatus = msg;
                    isTestingConnection = false;
                });
            });
        }
        ImGui.EndDisabled();

        if (!string.IsNullOrWhiteSpace(testStatus))
        {
            ImGui.Spacing();
            ImGui.PushStyleColor(
                ImGuiCol.Text,
                testSuccess ? new Vector4(0.6f, 0.95f, 0.65f, 1.0f) : new Vector4(1.0f, 0.45f, 0.45f, 1.0f));
            ImGui.TextWrapped(testStatus);
            ImGui.PopStyleColor();
        }
    }

    private void DrawLlmSettings(ImGuiInputTextFlags keyFlags)
    {
        var presetIndex = (int)config.LlmPreset;
        if (ImGui.Combo(
                "Preset",
                ref presetIndex,
                "Google Gemini 3.5 Flash-Lite (Free AI Studio)\0Google Gemini 3.5 Flash (Free AI Studio)\0Groq Cloud (Free)\0OpenAI GPT-4.1 nano\0OpenRouter\0Ollama (Local Offline)\0LM Studio (Local Offline)\0Custom Endpoint\0"))
        {
            config.ApplyLlmPreset((LlmPreset)presetIndex);
            config.Save();
        }

        var baseUrl = config.LlmBaseUrl;
        if (ImGui.InputText("API Base URL", ref baseUrl, 256))
        {
            config.LlmBaseUrl = baseUrl;
            config.LlmPreset = LlmPreset.Custom;
            config.Save();
        }

        var apiKey = config.LlmApiKey;
        if (ImGui.InputText("API Key", ref apiKey, 256, keyFlags))
        {
            config.LlmApiKey = apiKey;
            config.Save();
        }

        var model = config.LlmModel;
        if (ImGui.InputText("Model Name", ref model, 128))
        {
            config.LlmModel = model;
            config.Save();
        }

        var disableThinking = config.DisableGeminiThinking;
        if (ImGui.Checkbox("Disable Gemini thinking tokens (faster sub-second chat)", ref disableThinking))
        {
            config.DisableGeminiThinking = disableThinking;
            config.Save();
        }

        DrawLlmApiKeyGuide();
    }

    private void DrawLlmApiKeyGuide()
    {
        var (title, buttonText, url, steps) = config.LlmPreset switch
        {
            LlmPreset.GeminiFlashLite or LlmPreset.GeminiFlash => (
                "How to get a FREE Google Gemini API Key (No credit card)",
                "Open Google AI Studio",
                "https://aistudio.google.com/apikey",
                new[]
                {
                    "1. Click 'Open Google AI Studio' and sign in with any Google account.",
                    "2. Click 'Create API key' (create a new project if prompted) and copy the key (starts with AIza...).",
                    "3. Paste it into API Key above and click 'Test Connection'.",
                }),
            LlmPreset.Groq => (
                "How to get a FREE Groq API Key (No credit card)",
                "Open Groq Console",
                "https://console.groq.com/keys",
                new[]
                {
                    "1. Click 'Open Groq Console' and sign in.",
                    "2. Click 'Create API Key' and copy the key (starts with gsk_...).",
                    "3. Paste it into API Key above and click 'Test Connection'.",
                }),
            LlmPreset.OpenAiNano => (
                "How to get an OpenAI API Key",
                "Open OpenAI Platform",
                "https://platform.openai.com/api-keys",
                new[]
                {
                    "1. Sign in to OpenAI Platform and add prepaid API credits ($5 minimum under Billing).",
                    "2. Go to API Keys -> 'Create new secret key' and copy the key (starts with sk-...).",
                    "3. Paste it into API Key above and click 'Test Connection'.",
                }),
            LlmPreset.OpenRouter => (
                "How to get an OpenRouter API Key",
                "Open OpenRouter Keys",
                "https://openrouter.ai/keys",
                new[]
                {
                    "1. Sign in to OpenRouter and click 'Create Key'.",
                    "2. Copy the key (starts with sk-or-...) and paste it into API Key above.",
                    "3. Click 'Test Connection'.",
                }),
            LlmPreset.Ollama => (
                "How to run Ollama locally (100% Free & Offline)",
                "Download Ollama",
                "https://ollama.com/download",
                new[]
                {
                    "1. Install and start Ollama on your PC.",
                    "2. Run a model once in terminal (e.g. 'ollama run qwen2.5:7b' or 'ollama run translategemma').",
                    "3. Leave API Key blank and click 'Test Connection'.",
                }),
            LlmPreset.LmStudio => (
                "How to run LM Studio locally (100% Free & Offline)",
                "Download LM Studio",
                "https://lmstudio.ai/",
                new[]
                {
                    "1. Install LM Studio and download a Japanese-capable model (e.g. Qwen 2.5 or TranslateGemma).",
                    "2. Start the Local Server (default http://localhost:1234/v1).",
                    "3. Leave API Key blank and click 'Test Connection'.",
                }),
            _ => (
                "Custom OpenAI-Compatible Endpoint Setup",
                string.Empty,
                string.Empty,
                new[]
                {
                    "1. Enter your provider's OpenAI-compatible Base URL (ending in /v1 or /openai).",
                    "2. Enter the exact Model Name and API Key (leave key blank for local servers).",
                    "3. Click 'Test Connection' to verify.",
                }),
        };

        DrawKeyGuideBox(title, buttonText, url, steps);
    }

    private void DrawAzureSettings(ImGuiInputTextFlags keyFlags)
    {
        var key = config.AzureApiKey;
        if (ImGui.InputText("Azure Subscription Key", ref key, 256, keyFlags))
        {
            config.AzureApiKey = key;
            config.Save();
        }

        var region = config.AzureRegion;
        if (ImGui.InputText("Azure Region", ref region, 64))
        {
            config.AzureRegion = region;
            config.Save();
        }

        var useInline = config.AzureUseInlineGlossary;
        if (ImGui.Checkbox("Inject FFXIV glossary via <mstrans:dictionary> (JP → EN)", ref useInline))
        {
            config.AzureUseInlineGlossary = useInline;
            config.Save();
        }

        DrawKeyGuideBox(
            "How to get a FREE Azure Translator Key (2M chars/month forever)",
            "Open Azure Portal",
            "https://portal.azure.com/#create/Microsoft.CognitiveServicesTextTranslation",
            [
                "1. Sign in to Azure Portal and create a 'Translator' resource using Pricing Tier: Free F0 (hard-capped, never bills).",
                "2. Open the resource -> 'Keys and Endpoint' -> copy Key 1 and Location/Region (e.g. japaneast).",
                "3. Paste both above and click 'Test Connection'.",
            ]);
    }

    private void DrawDeepLSettings(ImGuiInputTextFlags keyFlags)
    {
        var key = config.DeepLApiKey;
        if (ImGui.InputText("DeepL Auth Key", ref key, 256, keyFlags))
        {
            config.DeepLApiKey = key;
            config.Save();
        }

        var glossaryId = config.DeepLGlossaryId;
        if (ImGui.InputText("Glossary ID (optional)", ref glossaryId, 128))
        {
            config.DeepLGlossaryId = glossaryId;
            config.Save();
        }

        var sendContext = config.DeepLSendContext;
        if (ImGui.Checkbox("Send recent party lines as unbilled context", ref sendContext))
        {
            config.DeepLSendContext = sendContext;
            config.Save();
        }

        DrawKeyGuideBox(
            "How to get a DeepL API Key",
            "Open DeepL API Keys",
            "https://www.deepl.com/en/your-account/keys",
            [
                "1. Sign up for a DeepL API account and open Account -> API Keys.",
                "2. Copy your Authentication Key (keys ending in ':fx' automatically use api-free.deepl.com).",
                "3. Paste it above and click 'Test Connection'.",
            ]);
    }

    private static void DrawKeyGuideBox(string title, string buttonText, string url, string[] steps)
    {
        var missingKeyHint = ImGui.CollapsingHeader($"{title}###ApiKeyGuide", ImGuiTreeNodeFlags.DefaultOpen);
        if (!missingKeyHint)
            return;

        ImGui.Indent(8f);
        foreach (var step in steps)
            ImGui.TextWrapped(step);

        if (!string.IsNullOrWhiteSpace(url) && !string.IsNullOrWhiteSpace(buttonText))
        {
            ImGui.Spacing();
            if (ImGui.SmallButton($"{buttonText} (Opens Browser)"))
                Util.OpenLink(url);

            ImGui.SameLine();
            if (ImGui.SmallButton("Copy Link"))
                ImGui.SetClipboardText(url);

            ImGui.SameLine();
            ImGui.TextDisabled(url);
        }

        ImGui.Unindent(8f);
        ImGui.Spacing();
    }

    private void DrawSelectionTab()
    {
        var attachLink = config.AttachClickableChatLink;
        if (ImGui.Checkbox("Attach clickable translate link to Party Chat lines", ref attachLink))
        {
            config.AttachClickableChatLink = attachLink;
            config.Save();
        }

        var linkLabel = config.ClickableLinkLabel;
        ImGui.SetNextItemWidth(100f);
        if (ImGui.InputText("Link Label", ref linkLabel, 16))
        {
            config.ClickableLinkLabel = linkLabel;
            config.Save();
        }

        var printToChat = config.PrintTranslationToChat;
        if (ImGui.Checkbox("Print translations into FFXIV Chat (client-side Echo)", ref printToChat))
        {
            config.PrintTranslationToChat = printToChat;
            config.Save();
        }

        var prefix = config.ChatOutputPrefix;
        ImGui.SetNextItemWidth(100f);
        if (ImGui.InputText("Chat Prefix", ref prefix, 16))
        {
            config.ChatOutputPrefix = prefix;
            config.Save();
        }

        ImGui.Separator();
        ImGui.Text("Party Finder (PF) Description Translation:");

        var enableSidePanel = config.EnablePfListSidePanel;
        if (ImGui.Checkbox("Show scroll-synced side panel beside Party Finder (Normal & Compact views)", ref enableSidePanel))
        {
            config.EnablePfListSidePanel = enableSidePanel;
            config.Save();
        }

        if (config.EnablePfListSidePanel)
        {
            var collapsed = config.PfListSidePanelCollapsed;
            if (ImGui.Checkbox("Keep PF side panel minimized to a compact [AL +] tab", ref collapsed))
            {
                config.PfListSidePanelCollapsed = collapsed;
                config.Save();
            }

            var autoList = config.AutoTranslatePfList;
            if (ImGui.Checkbox("Auto batch-translate visible JP PF rows after scrolling pauses", ref autoList))
            {
                config.AutoTranslatePfList = autoList;
                config.Save();
            }

            var panelWidth = config.PfListSidePanelWidth;
            ImGui.SetNextItemWidth(180f);
            if (ImGui.SliderFloat("PF Side Panel Width (px)", ref panelWidth, 260f, 700f, "%.0f"))
            {
                config.PfListSidePanelWidth = panelWidth;
                config.Save();
            }

            var debounceMs = config.PfScrollDebounceMs;
            ImGui.SetNextItemWidth(180f);
            if (ImGui.SliderInt("Scroll Pause Before Batch (ms)", ref debounceMs, 150, 1000))
            {
                config.PfScrollDebounceMs = debounceMs;
                config.Save();
            }
        }

        var enablePf = config.EnablePfOverlay;
        if (ImGui.Checkbox("Show anchored translation overlay when viewing a PF detail window", ref enablePf))
        {
            config.EnablePfOverlay = enablePf;
            config.Save();
        }

        if (config.EnablePfOverlay)
        {
            var autoPf = config.AutoTranslatePfDetail;
            if (ImGui.Checkbox("Auto-translate Japanese PF descriptions on open (cached in memory)", ref autoPf))
            {
                config.AutoTranslatePfDetail = autoPf;
                config.Save();
            }

            var printPf = config.PrintPfTranslationToChat;
            if (ImGui.Checkbox("Also print PF translations to client-side Echo chat", ref printPf))
            {
                config.PrintPfTranslationToChat = printPf;
                config.Save();
            }
        }

        ImGui.Separator();
        ImGui.Text("Selective Auto-Translate Rules:");

        var autoAll = config.AutoTranslateAllParty;
        if (ImGui.Checkbox("Auto-translate ALL qualifying Party Chat (uses more quota)", ref autoAll))
        {
            config.AutoTranslateAllParty = autoAll;
            config.Save();
        }

        var kwEnabled = config.EnableKeywordAutoTranslate;
        if (ImGui.Checkbox("Auto-translate messages containing keywords", ref kwEnabled))
        {
            config.EnableKeywordAutoTranslate = kwEnabled;
            config.Save();
        }

        if (config.EnableKeywordAutoTranslate)
        {
            ImGui.Indent(16f);
            ImGui.SetNextItemWidth(200f);
            ImGui.InputTextWithHint("##AddKeyword", "Add keyword (e.g. 散開)", ref newKeyword, 64);
            ImGui.SameLine();
            if (ImGui.Button("Add##Kw") && !string.IsNullOrWhiteSpace(newKeyword))
            {
                config.AutoTranslateKeywords.Add(newKeyword.Trim());
                newKeyword = string.Empty;
                config.Save();
            }

            for (var i = config.AutoTranslateKeywords.Count - 1; i >= 0; i--)
            {
                ImGui.TextUnformatted($"• {config.AutoTranslateKeywords[i]}");
                ImGui.SameLine();
                if (ImGui.SmallButton($"X##kw_{i}"))
                {
                    config.AutoTranslateKeywords.RemoveAt(i);
                    config.Save();
                }
            }
            ImGui.Unindent(16f);
        }

        var minLenEnabled = config.EnableMinLengthAutoTranslate;
        if (ImGui.Checkbox("Auto-translate longer Japanese messages", ref minLenEnabled))
        {
            config.EnableMinLengthAutoTranslate = minLenEnabled;
            config.Save();
        }

        if (config.EnableMinLengthAutoTranslate)
        {
            var minChars = config.MinJapaneseCharsForAutoTranslate;
            ImGui.SetNextItemWidth(180f);
            if (ImGui.SliderInt("Min JP characters", ref minChars, 5, 80))
            {
                config.MinJapaneseCharsForAutoTranslate = minChars;
                config.Save();
            }
        }

        ImGui.Separator();
        ImGui.Text("Local Pre-Filters & Macro Grouping:");

        var skipOwn = config.SkipOwnMessages;
        if (ImGui.Checkbox("Skip my own messages", ref skipOwn))
        {
            config.SkipOwnMessages = skipOwn;
            config.Save();
        }

        var skipAutoTr = config.SkipPureAutoTranslateMessages;
        if (ImGui.Checkbox("Skip pure FFXIV {Auto-Translate} messages", ref skipAutoTr))
        {
            config.SkipPureAutoTranslateMessages = skipAutoTr;
            config.Save();
        }

        var skipNonJp = config.SkipNonJapaneseIncoming;
        if (ImGui.Checkbox("Skip incoming messages without Japanese characters (e.g. EN / rdy / gg)", ref skipNonJp))
        {
            config.SkipNonJapaneseIncoming = skipNonJp;
            config.Save();
        }

        var macroGroup = config.EnableMacroBurstGrouping;
        if (ImGui.Checkbox("Group rapid multi-line raid macros into 1 translation", ref macroGroup))
        {
            config.EnableMacroBurstGrouping = macroGroup;
            config.Save();
        }

        if (config.EnableMacroBurstGrouping)
        {
            var windowMs = config.MacroBurstWindowMs;
            ImGui.SetNextItemWidth(180f);
            if (ImGui.SliderInt("Macro Burst Window (ms)", ref windowMs, 100, 800))
            {
                config.MacroBurstWindowMs = windowMs;
                config.Save();
            }
        }

        var ctxLines = config.ContextWindowSize;
        ImGui.SetNextItemWidth(180f);
        if (ImGui.SliderInt("Rolling Context Lines (LLM / DeepL)", ref ctxLines, 0, 6))
        {
            config.ContextWindowSize = ctxLines;
            config.Save();
        }

        if (config.AutoTranslatePlayers.Count > 0)
        {
            ImGui.Separator();
            ImGui.Text("Auto-Translated Players:");
            foreach (var player in config.AutoTranslatePlayers.ToList())
            {
                ImGui.TextUnformatted($"• {player}");
                ImGui.SameLine();
                if (ImGui.SmallButton($"Remove##atp_{player}"))
                {
                    config.AutoTranslatePlayers.Remove(player);
                    config.Save();
                }
            }
        }
    }

    private void DrawGlossaryTab()
    {
        ImGui.TextDisabled("FFXIV JP ↔ EN terms injected into LLM prompts and Azure dynamic dictionaries.");

        ImGui.SetNextItemWidth(150f);
        ImGui.InputTextWithHint("##GlossJp", "Japanese (e.g. 頭割り)", ref newGlossaryJp, 64);
        ImGui.SameLine();
        ImGui.SetNextItemWidth(220f);
        ImGui.InputTextWithHint("##GlossEn", "English (e.g. stack marker)", ref newGlossaryEn, 128);
        ImGui.SameLine();
        if (ImGui.Button("Add Term")
            && !string.IsNullOrWhiteSpace(newGlossaryJp)
            && !string.IsNullOrWhiteSpace(newGlossaryEn))
        {
            config.GlossaryEntries.Add(new GlossaryEntry
            {
                Japanese = newGlossaryJp.Trim(),
                English = newGlossaryEn.Trim(),
                Enabled = true,
            });
            newGlossaryJp = string.Empty;
            newGlossaryEn = string.Empty;
            config.Save();
        }

        ImGui.SameLine();
        if (ImGui.Button("Reset Defaults"))
        {
            config.GlossaryEntries = Configuration.CreateDefaultGlossary();
            config.Save();
        }

        ImGui.Separator();
        if (ImGui.BeginChild("GlossaryListChild", new Vector2(0, 0), true))
        {
            for (var i = 0; i < config.GlossaryEntries.Count; i++)
            {
                var entry = config.GlossaryEntries[i];
                ImGui.PushID(i);

                var enabled = entry.Enabled;
                if (ImGui.Checkbox("##en", ref enabled))
                {
                    entry.Enabled = enabled;
                    config.Save();
                }

                ImGui.SameLine();
                ImGui.SetNextItemWidth(140f);
                var jp = entry.Japanese;
                if (ImGui.InputText("##jp", ref jp, 64))
                {
                    entry.Japanese = jp;
                    config.Save();
                }

                ImGui.SameLine();
                ImGui.SetNextItemWidth(240f);
                var en = entry.English;
                if (ImGui.InputText("##enText", ref en, 128))
                {
                    entry.English = en;
                    config.Save();
                }

                ImGui.SameLine();
                if (ImGui.SmallButton("Del"))
                {
                    config.GlossaryEntries.RemoveAt(i);
                    config.Save();
                    ImGui.PopID();
                    break;
                }

                ImGui.PopID();
            }
        }
        ImGui.EndChild();
    }

    private void DrawQuickRepliesTab()
    {
        ImGui.TextDisabled("One-click pre-translated JP PF replies (0 API calls).");

        ImGui.SetNextItemWidth(120f);
        ImGui.InputTextWithHint("##QrLabel", "Button Label", ref newPresetLabel, 48);
        ImGui.SameLine();
        ImGui.SetNextItemWidth(180f);
        ImGui.InputTextWithHint("##QrSrc", "English Meaning", ref newPresetSource, 128);
        ImGui.SameLine();
        ImGui.SetNextItemWidth(200f);
        ImGui.InputTextWithHint("##QrJp", "Japanese Text", ref newPresetJp, 256);

        if (ImGui.Button("Add Preset")
            && !string.IsNullOrWhiteSpace(newPresetLabel)
            && !string.IsNullOrWhiteSpace(newPresetJp))
        {
            config.QuickReplyPresets.Add(new QuickReplyPreset
            {
                Label = newPresetLabel.Trim(),
                SourceText = newPresetSource.Trim(),
                JapaneseText = newPresetJp.Trim(),
            });
            newPresetLabel = string.Empty;
            newPresetSource = string.Empty;
            newPresetJp = string.Empty;
            config.Save();
        }

        ImGui.SameLine();
        if (ImGui.Button("Reset Presets"))
        {
            config.QuickReplyPresets = Configuration.CreateDefaultQuickReplies();
            config.Save();
        }

        ImGui.Separator();
        if (ImGui.BeginChild("QuickRepliesChild", new Vector2(0, 0), true))
        {
            for (var i = 0; i < config.QuickReplyPresets.Count; i++)
            {
                var p = config.QuickReplyPresets[i];
                ImGui.PushID(i);
                ImGui.Text($"{p.Label}:");
                ImGui.SameLine();
                ImGui.TextColored(new Vector4(0.65f, 0.96f, 0.72f, 1.0f), p.JapaneseText);
                ImGui.SameLine();
                if (ImGui.SmallButton("Del"))
                {
                    config.QuickReplyPresets.RemoveAt(i);
                    config.Save();
                    ImGui.PopID();
                    break;
                }
                if (!string.IsNullOrWhiteSpace(p.SourceText))
                    ImGui.TextDisabled($"   {p.SourceText}");
                ImGui.PopID();
            }
        }
        ImGui.EndChild();
    }

    private void DrawCacheAndOutgoingTab()
    {
        var snap = coordinator.Usage.GetSnapshot();

        ImGui.TextColored(new Vector4(0.55f, 0.85f, 1.0f, 1.0f), $"API Usage Tracker  ({coordinator.ActiveProvider.Name})");
        ImGui.SameLine();
        ImGui.TextDisabled($"|  Last 60s: {snap.RequestsLastMinute} req");

        if (ImGui.BeginTable("UsageSummaryTable", 5, ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingStretchSame))
        {
            ImGui.TableSetupColumn("Metric");
            ImGui.TableSetupColumn("Session");
            ImGui.TableSetupColumn($"Today ({snap.DayKey})");
            ImGui.TableSetupColumn($"Month ({snap.MonthKey})");
            ImGui.TableSetupColumn("All-Time");
            ImGui.TableHeadersRow();

            DrawUsageRow("API Calls", snap.Session.ApiRequests, snap.Today.ApiRequests, snap.ThisMonth.ApiRequests, snap.AllTime.ApiRequests);
            DrawUsageRow("Items Translated", snap.Session.ItemsTranslated, snap.Today.ItemsTranslated, snap.ThisMonth.ItemsTranslated, snap.AllTime.ItemsTranslated);
            DrawUsageRow("Saved by Cache", snap.Session.CacheSavedCalls, snap.Today.CacheSavedCalls, snap.ThisMonth.CacheSavedCalls, snap.AllTime.CacheSavedCalls);
            DrawUsageRow("Input Tokens", snap.Session.InputTokens, snap.Today.InputTokens, snap.ThisMonth.InputTokens, snap.AllTime.InputTokens);
            DrawUsageRow("Output Tokens", snap.Session.OutputTokens, snap.Today.OutputTokens, snap.ThisMonth.OutputTokens, snap.AllTime.OutputTokens);
            DrawUsageRow("Chars Sent", snap.Session.CharactersSent, snap.Today.CharactersSent, snap.ThisMonth.CharactersSent, snap.AllTime.CharactersSent);
            DrawUsageRow("Failed Calls", snap.Session.FailedRequests, snap.Today.FailedRequests, snap.ThisMonth.FailedRequests, snap.AllTime.FailedRequests);

            ImGui.EndTable();
        }

        // Provider-specific quota helper
        if (config.ProviderKind == ProviderKind.AzureTranslator)
        {
            const float azureFreeLimit = 2_000_000f;
            var ratio = Math.Clamp(snap.ThisMonth.CharactersSent / azureFreeLimit, 0f, 1f);
            ImGui.ProgressBar(ratio, new Vector2(-1, 18f), $"Azure F0 Est: {snap.ThisMonth.CharactersSent:N0} / 2,000,000 chars ({ratio * 100f:F1}%)");
        }
        else if (config.ProviderKind == ProviderKind.DeepL)
        {
            ImGui.BeginDisabled(isCheckingDeepLQuota);
            if (ImGui.Button(isCheckingDeepLQuota ? "Checking..." : "Check Live DeepL Quota"))
            {
                isCheckingDeepLQuota = true;
                deepLQuotaStatus = "Querying DeepL /v2/usage...";
                _ = Task.Run(async () =>
                {
                    var (ok, msg) = await coordinator.CheckDeepLQuotaAsync().ConfigureAwait(false);
                    uiActions.Enqueue(() =>
                    {
                        deepLQuotaSuccess = ok;
                        deepLQuotaStatus = msg;
                        isCheckingDeepLQuota = false;
                    });
                });
            }
            ImGui.EndDisabled();

            if (!string.IsNullOrWhiteSpace(deepLQuotaStatus))
            {
                ImGui.SameLine();
                ImGui.TextColored(
                    deepLQuotaSuccess ? new Vector4(0.65f, 0.95f, 0.7f, 1.0f) : new Vector4(1.0f, 0.45f, 0.45f, 1.0f),
                    deepLQuotaStatus);
            }
        }
        else
        {
            if (ImGui.SmallButton("Open Google AI Studio Usage"))
                Util.OpenLink("https://aistudio.google.com/usage");
            ImGui.SameLine();
            ImGui.TextDisabled("View exact live Gemini RPM / daily quota");
        }

        if (ImGui.SmallButton("Reset Usage Stats"))
            coordinator.ResetUsageStats();

        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();

        var cache = coordinator.Cache;
        ImGui.Text($"Memory Cache: {cache.EntryCount} / {config.MaxMemoryCacheEntries} entries  |  Session Hit Rate: {cache.HitRate:F1}% ({cache.PhrasebookHits} phrasebook, {cache.MemoryHits} memory)");

        ImGui.Spacing();
        var usePhrasebook = config.UseBuiltinPhrasebook;
        if (ImGui.Checkbox("Use Built-in FFXIV Phrasebook (0 ms instant common greetings)", ref usePhrasebook))
        {
            config.UseBuiltinPhrasebook = usePhrasebook;
            coordinator.SyncCacheSettings();
            config.Save();
        }

        var persist = config.PersistCacheToDisk;
        if (ImGui.Checkbox("Persist incoming chat/PF cache to disk (14-day expiry; outgoing replies stay in memory)", ref persist))
        {
            config.PersistCacheToDisk = persist;
            config.Save();
        }

        var maxEntries = config.MaxMemoryCacheEntries;
        ImGui.SetNextItemWidth(200f);
        if (ImGui.SliderInt("Max Memory Cache Entries", ref maxEntries, 200, 10000))
        {
            config.MaxMemoryCacheEntries = maxEntries;
            coordinator.SyncCacheSettings();
            config.Save();
        }

        if (ImGui.Button("Save Cache Now"))
            coordinator.SaveCacheIfEnabled();

        ImGui.SameLine();
        if (ImGui.Button("Clear All Cache"))
            coordinator.ClearCacheAndDisk();

        ImGui.Separator();
        ImGui.Text("Outgoing Reply Options:");

        var directSend = config.EnableDirectPartySend;
        if (ImGui.Checkbox("Enable one-click [Send to /p] button (user-initiated only)", ref directSend))
        {
            config.EnableDirectPartySend = directSend;
            config.Save();
        }

        var clearAfter = config.ClearComposerAfterSend;
        if (ImGui.Checkbox("Clear composer after sending to /p", ref clearAfter))
        {
            config.ClearComposerAfterSend = clearAfter;
            config.Save();
        }

        var showBar = config.ShowReplyBarOnStartup;
        if (ImGui.Checkbox("Open compact AetherLingo window on startup", ref showBar))
        {
            config.ShowReplyBarOnStartup = showBar;
            config.Save();
        }
    }

    private static void DrawUsageRow(string label, long session, long today, long month, long allTime)
    {
        ImGui.TableNextRow();
        ImGui.TableNextColumn();
        ImGui.TextUnformatted(label);
        ImGui.TableNextColumn();
        ImGui.TextUnformatted(session.ToString("N0"));
        ImGui.TableNextColumn();
        ImGui.TextUnformatted(today.ToString("N0"));
        ImGui.TableNextColumn();
        ImGui.TextUnformatted(month.ToString("N0"));
        ImGui.TableNextColumn();
        ImGui.TextUnformatted(allTime.ToString("N0"));
    }
}
