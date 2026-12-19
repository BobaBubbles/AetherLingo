# <img src="images/icon.png" alt="AetherLingo" width="42" height="42" align="absmiddle" /> AetherLingo

A lightweight FFXIV **Dalamud (API 15 / .NET 10)** plugin built for playing on Japanese servers and Party Finder (PF) without constantly alt-tabbing to copy/paste translations.

## How to Install (Dalamud Custom Repository)

1. In FFXIV, open `/xlsettings` → **Experimental** tab.
2. Under **Custom Plugin Repositories**, paste this URL:
   ```text
   https://raw.githubusercontent.com/BobaBubbles/AetherLingo/main/repo.json
   ```
3. Click **`+`** to add it, then click **Save and Close**.
4. Open `/xlplugins` → **All Plugins**, search for **AetherLingo**, and click **Install**.
5. Run `/alconfig` to add your free API key (instructions below or built right into the Settings window!).

## Getting a Free API Key (Recommended: Google Gemini)

1. Open [Google AI Studio API Keys](https://aistudio.google.com/apikey) and sign in with any Google account (**no credit card required** for the free tier).
2. Click **Create API key** (create a project if prompted) and copy the key (starts with `AIza...`).
3. In FFXIV, run `/alconfig` → keep **Google Gemini 3.5 Flash-Lite** selected → paste your key into **API Key** → click **Test Connection**.
4. Track your local API calls/tokens in `/alconfig` → **Usage & Cache**, and check exact live Google quota at [aistudio.google.com/usage](https://aistudio.google.com/usage).

*(Alternative free providers: **Groq** at [console.groq.com/keys](https://console.groq.com/keys), **Azure AI Translator F0** for 2M chars/month free, **DeepL**, or local offline **Ollama** / **LM Studio** — step-by-step instructions and direct links for each are built right into `/alconfig`.)*

## Features

- **Selective Party Chat Translation** (supports both `Party` and `CrossParty`):
  - **Click-to-Translate (`[Tr]`)**: Appends a subtle clickable `[Tr]` link to incoming Japanese party messages — **0 API calls** until you click a line you want translated.
  - **Per-Player Auto-Translate**: Right-click any player in the Chat Log or Party List (or use the **`Auto`** menu in `/al`) to auto-translate only specific teammates (e.g., the JP party leader).
  - **Macro Burst Grouping**: Groups rapid multi-line raid strat macros into a single translation request and skips pure `{Auto-Translate}` / English lines.
- **Scroll-Synced Party Finder (PF) Side Panel (Normal & Compact Views)**:
  - Docks flush beside FFXIV's Party Finder window, locking each row 1:1 with your scrolling (drag the right edge to resize).
  - Click **`Translate`** / **`Tr`** on any listing you want to read — its translation stays saved right beside that row in memory so you never have to click into it or translate it twice (hover any row for full unwrapped English + Japanese; click to copy).
  - Click **`-`** at the top-right to minimize to a tiny **`AL +`** tab (or right-click to hide completely) — your choice is remembered across sessions.
  - Also includes an anchored **PF Detail Overlay** and **Right-Click → Translate PF Description** directly from the PF list.
- **In-Game Japanese Reply Composer**:
  - Docked right inside the compact `/al` window with **Polite (`です/ます`)** or **Casual/Short** tone presets, optional **back-translation check**, live **UTF-8 byte counter**, one-click **Quick PF Reply Presets** (0 API cost), **Copy**, and user-initiated **Send `/p`**.
- **3-Layer Caching & Built-in Usage Tracker**:
  - 0 ms built-in FFXIV phrasebook (`よろしくお願いします`, `お疲れ様でした`, `どんまい`, etc.) + bounded LRU memory cache + optional 14-day disk cache (outgoing replies stay in session memory only).
  - Tracks Session / Today / Month / All-Time API calls, live 60s RPM, tokens, characters, and calls saved by cache.

## Commands

| Command | Action |
| :--- | :--- |
| `/al` or `/alingo` | Toggle the compact AetherLingo Party Translator & Japanese Reply window |
| `/al pf` | Toggle minimize/expand (or re-show) the Party Finder side panel |
| `/alr <message>` | Translate `<message>` to Japanese right in the compact window for preview/sending |
| `/altest [macro \| pf \| <jp text>]` | Simulate an incoming JP party message, 4-line macro burst, or PF description for solo testing |
| `/alconfig` | Open AetherLingo Settings |

## Building from Source (Developers)

1. Requires **.NET 10 SDK** and XIVLauncher/Dalamud API 15:
   ```powershell
   dotnet build AetherLingo.sln
   ```
2. For local dev loading, add `AetherLingo\bin\x64\Debug\AetherLingo.dll` in `/xlsettings` → **Experimental** → **Dev Plugin Locations**.
3. To publish a new release for custom repo users: bump `<Version>` in `AetherLingo/AetherLingo.csproj` and `AssemblyVersion` in `repo.json`, commit/push, and push a version tag (e.g., `git tag v1.0.1; git push origin v1.0.1`) — GitHub Actions automatically builds and attaches `latest.zip`.
