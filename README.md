# Unacquirable Completions for Visual Studio

[![Build](https://img.shields.io/github/actions/workflow/status/AhmetDmr02/unacquirable-completions/build.yml?label=build)](https://github.com/AhmetDmr02/unacquirable-completions/actions) [![License](https://img.shields.io/badge/license-MIT-lightgrey)](https://github.com/AhmetDmr02/unacquirable-completions/blob/main/LICENSE)

Free inline AI completions for **Visual Studio 2022 and Visual Studio 2026**. Your API, your model, nobody can pull the plug.

Fork of [ollama-code-completions](https://github.com/profanter-dev/ollama-code-completions) by Markus Profanter, extended to work with any OpenAI-compatible API as well as Ollama.

---

It debounces your typing, sends the code before _and_ after the cursor to your configured provider, and renders the result as inline ghost text. **Tab** to accept, **Esc** to dismiss. Works with Ollama, FIM endpoints such as Mistral Codestral and DeepSeek, local servers (LM Studio, llama.cpp, vLLM), and chat APIs such as OpenAI, Grok, Gemini and OpenRouter. API keys and passwords are stored in the **Windows Credential Manager**, never in plaintext settings.

```
def quicksort(arr):
    if len(arr) <= 1:
        return arr
    pivot = arr[len(arr) // 2]
    █ left = [x for x in arr if x < pivot]    ← ghost text (Tab to accept)
        middle = [x for x in arr if x == pivot]
        right = [x for x in arr if x > pivot]
        return quicksort(left) + middle + quicksort(right)
```

---

## Features

- **Any provider** — Ollama, OpenAI-compatible FIM endpoints, or OpenAI-compatible chat APIs, with presets for common services (see [Providers](#providers)).
- **FIM autocomplete** — sends prefix and suffix natively where the API supports it, or wraps them in the model's FIM tokens, so FIM-capable code models (qwen2.5-coder, codellama, codegemma, deepseek-coder, starcoder2, Codestral, …) work out of the box.
- **Debounced** — 300 ms by default; in-flight requests are cancelled the moment you keep typing.
- **Instant cache replay** — backspacing over a recent suggestion or typing the first character of one re-shows it immediately from an in-memory LRU cache, with no network call and no debounce delay.
- **File-path prompt header** — the file's solution-relative path is prepended as a comment (`// File: src/Services/UserService.cs`) so the model knows the language and can pick up project conventions from directory names.
- **Output post-processing** — raw FIM output is cleaned before display: leading newlines on fresh lines are stripped, mid-line completions are truncated to one line, suffix overlap with existing buffer text is removed, unbalanced brackets are truncated, echoed prefix text is stripped, and a configurable line cap is applied.
- **Smart multi-line control** — a built-in classifier decides whether to request a single-line or multi-line completion based on the context (comment, block opener, blank line, etc.). Overridable via the _Multi-line completions_ setting, or cycled on the fly with **Alt+M**: Auto → OFF (single-line) → ON (always multi-line) → Auto. The Tools menu shows the current mode; rebind under Tools → Options → Environment → Keyboard, command `UnacquirableCompletions.ToggleMultiline`.
- **Related C# types** — for C# files, the members of classes, structs, interfaces and enums used near the cursor but declared elsewhere are added to the prompt (signatures only), so the model sees which fields and methods really exist.
- **Inline ghost text** — multi-line suggestions render in a faded color directly in the editor, aligned with your code's font.
- **Tab to accept, Esc to dismiss** — only intercepted when a suggestion is actually showing.
- **HTTP Basic auth** — for self-hosted instances behind a reverse proxy (nginx, Caddy, Traefik, Cloudflare Access).
- **Secure credential storage** — API keys (per server host) and Basic auth credentials stored in the Windows Credential Manager.
- **Status bar feedback** — shows `Unacquirable Completions: thinking…` while a request is in flight.
- **Crash-safe** — connection failures, timeouts, and bad config never throw out of the extension.

---

## Installation

### From the prebuilt VSIX

1. Build the project (see below) or download a release.
2. Double-click `UnacquirableCompletions.vsix`.
3. Pick the VS instances you want to install into (VS 2022 and/or VS 2026).
4. Restart Visual Studio.

### Building from source

Prerequisites:

- Visual Studio 2022 (17.x) or VS 2026 with the **Visual Studio extension development** workload.
- .NET Framework 4.7.2 targeting pack.

Then:

```
git clone <this-repo>
cd unacquirable-completions
dotnet restore UnacquirableCompletions.sln
msbuild UnacquirableCompletions.sln /p:Configuration=Release
```

The VSIX will land at `bin/Release/UnacquirableCompletions.vsix`.

> **Note on VS 2026:** A single `[17.0,)` install target covers both VS 2022 and VS 2026. VS 2026 introduced an API-version-based compatibility model, so VS 2022 VSIXes load unchanged when they target supported APIs — which this extension does.

---

## Configuration

Open **Tools → Options → Unacquirable Completions → General**.

| Section        | Setting                       | Default                  | Notes                                                               |
| -------------- | ----------------------------- | ------------------------ | ------------------------------------------------------------------- |
| Provider       | Preset                        | `Ollama`                 | Fills in provider type, URLs and authentication for a known service. `Custom` leaves them alone. |
| Provider       | Provider type                 | `Ollama`                 | `Ollama`, `OpenAiFim` or `OpenAiChat` (see below).                  |
| Provider       | Server URL                    | `http://localhost:11434` | Base URL, e.g. `https://api.openai.com/v1`.                         |
| Provider       | Endpoint path                 | `/api/generate`          | Appended to the server URL for completion requests.                 |
| Provider       | Model                         | `qwen2.5-coder:1.5b`     | **Refresh models** lists what the server offers. **Test** sends a real completion and shows the reply and latency. |
| Authentication | Authentication                | `None`                   | `None`, `Bearer` (API key), `Basic` (username/password) or `Header` (API key in a custom header). |
| Authentication | Header name                   | `x-api-key`              | Only for `Header` mode.                                             |
| Authentication | API key                       | _(empty)_                | Stored in Windows Credential Manager **per server host**, so switching presets never sends one service's key to another. |
| Authentication | Username / Password           | _(empty)_                | Basic auth. Stored in Windows Credential Manager.                   |
| Generation     | Multi-line completions        | `Auto`                   | `Auto` chooses single-line for comments and string values, multi-line for block openers and blank lines, default single-line otherwise. `Always` never restricts. `Never` always single-line. In every mode, code after the cursor forces single-line. |
| Generation     | Max completion lines          | `12`                     | Hard ceiling on lines per suggestion, applied after all other filters. Only meaningful when multi-line is allowed. |
| Generation     | Max tokens (single-line)      | `64`                     | Hard ceiling for single-line suggestions.                           |
| Generation     | Max tokens (multi-line)       | `256`                    | Hard ceiling for multi-line suggestions.                            |
| Generation     | Send temperature / Temperature | on / `0.2`              | Untick for models that reject `temperature`.                        |
| Generation     | Send top_p / top_p            | on / `0.95`              | Untick for models that reject `top_p`.                              |
| Generation     | Request timeout (seconds)     | `30`                     | Per-request HTTP timeout.                                           |
| Context        | Max prefix characters         | `4096`                   | Context before the cursor.                                          |
| Context        | Max suffix characters         | `1024`                   | Context after the cursor.                                           |
| Context        | Related C# types              | on, `3000`               | C# only: members of types used near the cursor that are declared elsewhere, closest first, up to this many characters. Built from Visual Studio's own C# compiler with a 400 ms limit. |
| Behavior       | Enabled                       | `true`                   | Global kill-switch.                                                 |
| Behavior       | Debounce delay (ms)           | `300`                    | Idle time after the last keystroke before a request fires.          |
| Advanced       | FIM template                  | `None`                   | `OpenAiFim` only. `None` sends `prompt` + `suffix`; otherwise the prompt is wrapped in Qwen, DeepSeek, CodeLlama or StarCoder FIM tokens. |
| Advanced       | Extra request JSON            | _(empty)_                | JSON object merged into every request body. A `null` value removes a field. |

### Providers

| Provider type | Request                                   | Use for |
| ------------- | ----------------------------------------- | ------- |
| `Ollama`      | `POST /api/generate` with `prompt` + `suffix` | Ollama, local or self-hosted. |
| `OpenAiFim`   | `POST <endpoint>` with `prompt` + `suffix`, or a templated `prompt` | Mistral Codestral (`/fim/completions`), DeepSeek (`/beta/completions`), LM Studio, llama.cpp, vLLM. |
| `OpenAiChat`  | `POST /chat/completions` with a "fill in at `<CURSOR>`" prompt | OpenAI, xAI Grok, Google Gemini (OpenAI-compatible endpoint), OpenRouter, anything else that speaks the OpenAI chat format. |

FIM models are the better fit for inline completion. Chat models have no fill-in-the-middle endpoint, so they are slower, cost more per suggestion, and occasionally wrap replies in code fences (which are stripped).

The **Extra request JSON** field covers provider-specific options without code changes, for example:

```json
{ "options": { "num_ctx": 8192, "top_k": 20 } }
```

for a larger Ollama context window, or

```json
{ "max_tokens": null, "max_completion_tokens": 256 }
```

for OpenAI models that only accept `max_completion_tokens`.

### Recommended models

For the qwen2.5-coder family (which the defaults assume):

```
ollama pull qwen2.5-coder:1.5b   # very fast, fine for completions
ollama pull qwen2.5-coder:7b     # noticeably better, needs ~5 GB VRAM
ollama pull qwen2.5-coder:14b    # great quality if you have the hardware
```

Other solid options: `codellama:7b-code`, `deepseek-coder:6.7b-base`, `codegemma:2b-code`, `starcoder2:7b`.

> Make sure to use the **base / code** variant (not `-instruct`) for FIM completion — instruct-tuned models tend to wrap completions in prose.

---

## Self-hosting Ollama with Basic Auth

A typical setup behind nginx:

```nginx
server {
    listen 443 ssl http2;
    server_name ollama.yourdomain.com;

    ssl_certificate     /etc/letsencrypt/live/ollama.yourdomain.com/fullchain.pem;
    ssl_certificate_key /etc/letsencrypt/live/ollama.yourdomain.com/privkey.pem;

    auth_basic           "Ollama";
    auth_basic_user_file /etc/nginx/.htpasswd;

    location / {
        proxy_pass http://127.0.0.1:11434;
        proxy_set_header Host $host;
        proxy_buffering off;
        proxy_read_timeout 300s;
    }
}
```

Then in Tools → Options:

- **Server URL**: `https://ollama.yourdomain.com`
- **Authentication**: `Basic`
- **Username** / **Password**: your htpasswd creds

---

## Usage

1. Start typing in any editor window for a supported content type (most code files qualify).
2. Pause for ~300 ms.
3. Ghost text appears inline.
4. **Tab** to insert it, **Esc** (or just keep typing) to dismiss.

The extension is a no-op if:

- **Enabled** is off in settings, or
- the cursor is in an empty file with no surrounding context, or
- the provider is unreachable or rejects the request (you'll see `Unacquirable Completions: <error>` in the status bar; the IDE keeps working normally).

---

## How it works

```
keystroke
   ↓
TextBuffer.Changed                   ← in SuggestionSession
   ↓ cancel in-flight CTS
cache hit? ──yes──→ render immediately (no debounce, no network)
   ↓ miss
Task.Delay(debounceMs, ct)           ← cancellable wait
   ↓
snapshot prefix + suffix around caret
prepend "// File: <solution-relative-path>\n" header
   ↓
cache hit (second check)? ──yes──→ render
   ↓ miss
ProviderFactory → ICompletionProvider  ← Ollama, OpenAI-compatible FIM or chat
POST {url}{endpoint path}
   ↓
CompletionPostProcessor.Clean()      ← strip noise from raw FIM output
store cleaned completion in LRU cache
   ↓
re-validate caret hasn't moved
   ↓
add WPF Canvas of TextBlocks to a custom adornment layer
```

Tab / Esc are handled by an `IOleCommandTarget` (`CommandFilter`) that's chained into the legacy command pipeline of each `IVsTextView`. It only steals those keys when a suggestion is actually visible — otherwise commands fall straight through to the editor.

### File map

```
unacquirable-completions/
├── UnacquirableCompletions.csproj       SDK-style net472 VSIX project
├── UnacquirableCompletions.sln
├── source.extension.vsixmanifest      install targets + assets
├── UnacquirableCompletionsPackage.cs   AsyncPackage, registers OptionsPage
│
├── Editor/
│   ├── TextViewListener.cs            MEF: defines adornment layer, attaches sessions
│   ├── SuggestionSession.cs           Per-view: debounce, cache, request, render, accept
│   ├── CommandFilter.cs               Tab/Esc interception
│   ├── CommandFilterProvider.cs       MEF: chains the filter into IVsTextView
│   ├── GhostTextLineTransformSource.cs  Extra vertical space for multi-line ghost text
│   ├── CompletionPostProcessor.cs     Cleans raw FIM output (8-stage pipeline, incl. line cap)
│   ├── MultilineDecider.cs            Classifies context → single-line or multi-line decision
│   ├── RelatedTypes.cs                Roslyn: outlines of C# types used near the cursor
│   ├── ToggleMultilineCommand.cs      Alt+M command that cycles multi-line mode
│   └── CompletionCache.cs             Per-view bounded LRU cache (prefix, suffix) → completion
│
├── Providers/
│   ├── ProviderTypes.cs               ICompletionProvider, CompletionRequest, ProviderConfig
│   ├── HttpProviderBase.cs            Shared HTTP, auth, timeouts, error messages, extra JSON
│   ├── OllamaProvider.cs              /api/generate + suffix
│   ├── OpenAiFimProvider.cs           OpenAI-style completions with prompt + suffix or FIM template
│   ├── OpenAiChatProvider.cs          OpenAI-style chat completions
│   ├── ProviderFactory.cs             Builds the provider from settings, rebuilt on Apply
│   ├── ProviderPresets.cs             Known services (URLs, auth, default model)
│   ├── FimText.cs                     FIM templates and sentinel stripping
│   ├── ChatPrompt.cs                  Chat prompt and reply cleanup
│   └── JsonMerge.cs                   Extra request JSON merge
│
├── Settings/
│   ├── OptionsPage.cs                 UIElementDialogPage (persisted properties)
│   ├── OptionsPageControl.xaml        WPF Options UI (custom layout)
│   ├── OptionsPageControl.xaml.cs     Refresh / Test connection / Open log handlers
│   └── CredentialStorage.cs           Windows Credential Manager P/Invoke
│
├── Infrastructure/
│   ├── Logger.cs                      Diagnostic logger (file + Output pane sinks)
│   ├── StatusBar.cs                   Status bar helper
│   └── FileHeaderBuilder.cs           Builds the "// File: …" prompt header
│
├── Tests/
│   ├── CompletionPostProcessor.Tests.cs
│   ├── CompletionCache.Tests.cs
│   ├── FileHeaderBuilder.Tests.cs
│   ├── MultilineDecider.Tests.cs
│   └── Providers.Tests.cs
│
└── README.md                          this file
```

---

## Troubleshooting

**No suggestions appear.** Click **Test** in Tools → Options → Unacquirable Completions; it sends a real completion and shows the error if one comes back. For Ollama, also check the server is reachable: `curl http://your-server/api/tags`. Then confirm the model is FIM-capable and pulled. Check the status bar for an error.

**Suggestions appear but always look like prose / explanations.** You're using an instruct-tuned model. Switch to the base or `:code` variant — for example `qwen2.5-coder:7b-base` or `codellama:7b-code`.

**Auth always fails.** Open _Credential Manager_ (Windows) → _Windows Credentials_ and look for `UnacquirableCompletions:Auth`. You can delete it there to reset. Re-enter the password in Tools → Options.

**Tab never inserts the suggestion.** Another extension may be eating Tab earlier in the command chain. Try briefly disabling other AI / IntelliSense extensions to isolate.

**Ghost text is misaligned.** Caused by mid-line completions when the line already has trailing text — a known limitation; accept the suggestion to see the real result.

---

## License

[MIT](LICENSE)
