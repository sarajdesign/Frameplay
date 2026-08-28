# Frameplay

**MP4 prototype → Director's Script.** Extract timestamped frames from Figma motion prototypes (Python OpenCV) and ship them as a single multimodal request to any vision LLM (C#) for chronological analysis.

> `Figma MP4` → `frame_extractor.py` (cv2, in-memory JPEG) → `frameplay.exe` (provider abstraction) → `scene_context.md` `[0ms-Xms] ... [end_scene]`

Initial spec — single `motion-parser.py` with `click` + `cv2` + `google-genai`. This repo ports it to **C# CLI + Python core + optional TS Ink TUI**, model-agnostic.

---

## Features

- **Zero disk I/O** — frames `JPEG`-encoded in memory, `base64` streamed via `stdout` JSON (`frame_extractor.py:38` → `Program.cs:145`)
- **Model-agnostic** — `gemini` / `openai` (+ compatible) / `anthropic` via `Providers/IVisionProvider.cs:3`; auto-detected from `--model` (`ProviderFactory.cs:18`)
- **Deterministic** — `temperature=0.1` + strict `SYSTEM_PROMPT` (`Program.cs:10`) → raw `[start_scene]` code block
- **Dual TUI** — built-in `Spectre.Console` (`TuiApp.cs:11`) + hookable `TS Ink` addon (`tui/src/index.tsx`, like Claude Code)
- **Headless `--json` ndjson** for scripting / addon hook (`Program.cs:287`)

---

## Architecture

```mermaid
flowchart LR
    MP4["MP4 Video<br/>(Figma)"] -->|JSON base64| PY["frame_extractor.py<br/>(cv2)"]
    PY --> EXE["frameplay.exe (C#)<br/>TuiApp.cs<br/>Providers/*"]
    EXE -->|HTTPS| LLM["Gemini /<br/>GPT-4o /<br/>Claude ..."]
    LLM --> OUT["scene_context.md"]
    EXE -. "--json ndjson" .-> TUI["tui/dist/index.js<br/>Ink (React)<br/>optional addon<br/>spawns FRAMEPLAY_BACKEND"]

    style MP4 fill:#f3f4f6,stroke:#9ca3af
    style PY fill:#f3f4f6,stroke:#9ca3af
    style EXE fill:#111827,stroke:#06b6d4,color:#fff
    style LLM fill:#f3f4f6,stroke:#9ca3af
    style OUT fill:#ecfdf5,stroke:#10b981
    style TUI fill:#faf5ff,stroke:#a78bfa,stroke-dasharray: 5 5
```

- `C#` owns CLI parsing (`System.CommandLine`), orchestration, vision API, output.
- `Python` owns only `cv2` slicing (`FrameExtractor.cs:54` spawns `python`/`python3` → `frame_extractor.py`).
- `TS` never re-implements vision — it spawns `FRAMEPLAY_BACKEND=frameplay.exe --json`.

---

## Prerequisites

| Dependency | Version | Purpose |
| --- | --- | --- |
| `.NET SDK` | `8.0` (`Frameplay.csproj:5`) | Build `frameplay.exe` |
| `Python` | `3.10+` | `frame_extractor.py` |
| `opencv-python` | any | `pip install opencv-python` |
| `Node` | `>=18` | Optional, only for `tui/` addon (`tui/package.json:30`) |

---

## Installation

```sh
git clone https://github.com/your-org/Frameplay && cd Frameplay

# Python core
pip install opencv-python

# C# binary
dotnet build -c Release
# → bin/Release/net8.0/frameplay.exe (+ frame_extractor.py + tui/dist if built)

# (optional) TS addon — hookable, not required
cd tui && npm install && npm run build && cd ..
# → tui/dist/index.js auto-discovered by frameplay tui

# Self-contained publish (no .NET runtime needed)
dotnet publish -c Release -r win-x64 --self-contained
dotnet publish -c Release -r linux-x64 --self-contained
```

Set an API key for your provider (or pass `--api-key`):

```sh
export GEMINI_API_KEY="..."      # gemini
export OPENAI_API_KEY="sk-..."   # openai / openrouter / groq
export ANTHROPIC_API_KEY="..."   # claude
# Generic fallback: API_KEY / LLM_API_KEY / VISION_API_KEY
```

On PowerShell:

```sh
$env:GEMINI_API_KEY="..."
```

---

## Usage

### Headless CLI (scriptable)

```sh
# defaults: --fps 15 --model gemini-2.5-flash --output scene_context.md
dotnet run -- my_prototype.mp4
frameplay.exe my_prototype.mp4 --fps 15 --model gemini-2.5-flash

# custom fidelity
frameplay.exe complex.mp4 --fps 30 --model gemini-2.5-pro --output login_flow.md

# model-agnostic examples
frameplay.exe demo.mp4 --model gpt-4o --provider openai
frameplay.exe demo.mp4 --model claude-3-5-sonnet-20241022 --provider anthropic
frameplay.exe demo.mp4 --model openrouter/auto --provider openrouter --base-url https://openrouter.ai/api/v1
frameplay.exe demo.mp4 --model llava --provider ollama --base-url http://localhost:11434 --api-key ollama
```

**Options:**

| Flag | Default | Description |
| --- | --- | --- |
| `<video_path>` | — | `MP4` file (required) |
| `--fps` | `15` | Extraction frequency (`1-60`). Lower = cheaper, higher = finer micro-interactions |
| `--model` | `gemini-2.5-flash` | Vision model ID (`gemini-*`, `gpt-4o`, `claude-3-5-*`, `qwen2-vl`, `llava`, `openrouter/auto`…) |
| `--provider` | `auto` | `gemini`/`openai`/`anthropic`/`openrouter`/`groq`/`ollama` — auto-detected from `--model` if omitted |
| `--api-key` | env | Override env key |
| `--base-url` | — | Custom endpoint (Ollama `http://localhost:11434`, OpenRouter `https://openrouter.ai/api`) |
| `--output` | `scene_context.md` | Output markdown file |
| `--json` | — | Machine-readable `ndjson` progress (for `tui` addon / CI) |

`--json` streams one JSON per line on `stdout` (`stderr` stays human-readable):

```json
{"type":"status","msg":"provider:openai model:gpt-4o fps:15"}
{"type":"progress","msg":"extracted 12 frames","frames":12}
{"type":"done","msg":"saved scene_context.md","output":"scene_context.md","chars":4210}
{"type":"error","msg":"..."}
```

### Interactive TUI

**Built-in (no Node):**

```sh
frameplay tui
frameplay --tui
frameplay              # no args + tty → auto TUI
```

`Spectre.Console` (`TuiApp.cs:11`) — muted grey/cyan, `Tab`/`↑↓` navigate, `Enter` edit, `Ctrl+R`/`F5` run, `Esc` quit. Covers `Video`/`FPS`/`Provider`/`Model`/`API Key`/`Base URL`/`Output` + live `run log`.

**TS Ink addon (hookable, Claude-inspired):**

```sh
cd tui && npm install && npm run build
frameplay tui                          # auto-discovers tui/dist/index.js if node present
frameplay tui --tui-addon ./tui/dist/index.js
FRAMEPLAY_TUI=/path/to/index.js frameplay tui
```

- Addon is **optional**. If `node` missing or `tui/dist` not built, `TuiAddonHost.cs:8` falls back to built-in `Spectre` TUI.
- Addon hooks via `FRAMEPLAY_BACKEND` (`TuiAddonHost.cs:60` sets it to `frameplay.exe`); it spawns `frameplay <video> --json` (`tui/src/engine.ts:25`) and renders `ndjson` with `Ink` (`React` + `Yoga`).

| Frontend | Needs Node | Style | When |
| --- | --- | --- | --- |
| `TuiApp.cs` (Spectre) | No | Claude/Opencode muted panels | Default / single-binary / CI |
| `tui/dist/index.js` (Ink) | Yes (`>=18`) | True Claude Code `Ink` + `ink-text-input`/`select`/`spinner` | Dev, frequent TUI churn |

---

## Providers

`Providers/ProviderFactory.cs:18` auto-detects; override with `--provider`.

| Provider | Env vars | Models (examples) | Endpoint |
| --- | --- | --- | --- |
| `gemini` | `GEMINI_API_KEY` `GOOGLE_API_KEY` | `gemini-2.5-flash`, `gemini-2.5-pro`, `gemini-1.5-pro` | `generativelanguage.googleapis.com/v1beta` |
| `openai` | `OPENAI_API_KEY` (`OPENROUTER_API_KEY`, `GROQ_API_KEY` also) | `gpt-4o`, `gpt-4o-mini`, `o1`, `qwen2-vl`, `llava` | `api.openai.com/v1/chat/completions` (or `--base-url`) |
| `anthropic` | `ANTHROPIC_API_KEY` | `claude-3-5-sonnet-20241022`, `claude-3-opus-…` | `api.anthropic.com/v1/messages` |
| `openrouter`/`groq`/`ollama` | — | `openrouter/auto`, `llama-3.2-90b-vision`, `llava` | `--base-url` required for local |

All use `temperature=0.1` for deterministic code-block output.

---

## Image Format Note

Current `frame_extractor.py:38` hardcodes `cv2.imencode('.jpg')` (default `q95`, `~64KB` per `1080p` UI frame, `5ms` encode). For Figma flat-color UI:

- `PNG c9` is lossless and actually smaller (`19KB`, but `107ms` encode)
- `WEBP q85` is smallest (`11KB`, `79%` smaller than `JPEG q85`, `132ms` encode, all three providers support `image/webp`)
- `JPEG` artifacts blur sharp text/hex colors, harming `Opacity`/`Scale` detection

Recommended future: `--image-format {jpg,png,webp}` + `--quality` (default `webp q85`). Resolution (`--fps` already) and downscale (`720p`) matter more for token cost than codec.

---

## Configuration

Priority: `--api-key` > `provider` env > `API_KEY` / `LLM_API_KEY` / `VISION_API_KEY`

```sh
# Per-provider
export GEMINI_API_KEY=...
export OPENAI_API_KEY=...
export ANTHROPIC_API_KEY=...

# Custom base URL (Ollama local, no real key needed)
frameplay demo.mp4 --model llava --base-url http://localhost:11434 --api-key ollama
```

---

## Project Structure

```sh
Frameplay/
├── Program.cs               # CLI (System.CommandLine), prompts, headless --json
├── FrameExtractor.cs        # (inside Program.cs:48) spawn python → frame_extractor.py
├── TuiApp.cs                # Built-in Spectre TUI
├── TuiAddonHost.cs          # Discovers/launches TS addon, sets FRAMEPLAY_BACKEND
├── frame_extractor.py       # Python core — cv2 slicing, base64 JSON over stdout
├── Providers/
│   ├── IVisionProvider.cs
│   ├── ProviderFactory.cs   # auto-detect + ResolveApiKey
│   ├── GeminiProvider.cs    # inline_data + system_instruction
│   ├── OpenAIProvider.cs    # image_url + system message (also openrouter/groq/ollama)
│   └── AnthropicProvider.cs # image base64 + x-api-key
├── tui/
│   ├── package.json         # ink@5 + react@18 + ink-* (Node>=18)
│   ├── src/index.tsx        # Ink App (Claude-style)
│   ├── src/engine.ts        # spawns FRAMEPLAY_BACKEND --json, parses ndjson
│   └── tsconfig.json
├── Frameplay.csproj         # net8.0, Spectre.Console + System.CommandLine
├── README.md
└── .gitignore               # ignores bin/, obj/, __pycache__/, tui/node_modules/, tui/dist/
```

---

## Development

```sh
# C#
dotnet build -c Release
dotnet run -- --help
dotnet run -- tui  # TUI (built-in or TS if tui/dist present)

# Python helper standalone
python frame_extractor.py --help
python frame_extractor.py demo.mp4 --fps 15 > frames.json

# TS addon
cd tui
npm install
npm run typecheck
npm run dev        # tsx src/index.tsx (needs built frameplay.exe)
npm run build      # → dist/index.js
```

**Testing without API key:**

```sh
# Creates synthetic video, exercises extraction + provider validation
python -c "import cv2,numpy as np; ..."
dotnet run -- probe.mp4 --fps 5 --model gpt-4o --api-key sk-test --json
```

---

## Troubleshooting

| Symptom | Fix |
| --- | --- |
| `Could not open video file` | Check path, codec (mp4v/avc). Try `python -c "import cv2; print(cv2.VideoCapture('x.mp4').isOpened())"` |
| `GEMINI_API_KEY not set` | `export GEMINI_API_KEY` or `--api-key` (provider-specific, see table) |
| `frame_extractor.py failed` | `pip install opencv-python`; try `python` vs `python3` (FrameExtractor.cs:58 tries both) |
| `API 401 invalid_api_key` | Key for wrong provider — gpt-4o needs OPENAI_API_KEY, not GEMINI_API_KEY |
| `TUI handle is invalid` | Running `frameplay tui` with piped output — run in real terminal, not piped output |
| `node not available — falling back` | `tui/dist` exists but `node --version` failed — install Node>=18 or use built-in Spectre TUI |

---

## License

Private.
