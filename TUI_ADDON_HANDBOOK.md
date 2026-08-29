# TUI Addon Handbook — Hookable Ink/Spectre Frontend for Any CLI

> Pattern extracted from Frameplay (`C#` headless + `Python` core + hookable `TS Ink` / `Spectre` TUI). Use this to add a Claude/Code-style TUI to any existing command-line tool without rewriting it.

---

## 1. Principles

1. **Headless is truth.** The existing CLI (`frameplay.exe`, `Program.cs:337` `RunAsync`) stays the single binary. All business logic (parsing, image processing, API calls) lives there.
2. **TUI is thin.** Both `Spectre` (`TuiApp.cs:62`) and `TS Ink` (`tui/src/index.tsx:1`) only collect inputs and render. They never re-implement domain logic; they spawn the headless CLI.
3. **Hookable, not mandatory.** If the addon (`tui/dist/index.js`) or its runtime (`node`) is missing, `frameplay tui` falls back to built-in `Spectre` (`TuiAddonHost.cs:8`). No `Node` required for default use.
4. **Machine-readable contract.** Headless exposes `--json` `ndjson` so any frontend (TS, Python, Go) can drive it.

---

## 2. Architecture

```mermaid
flowchart LR
    subgraph Headless [Headless Binary — source of truth]
        CLI["CLI (C# / Python / Go)\nProgram.cs:337 RunAsync"]
        CORE["Core (Python cv2, etc.)\nframe_extractor.py:15"]
        CLI --> CORE
    end
    subgraph TUI [Hookable Frontends]
        SPECTRE["Built-in Spectre\nTuiApp.cs:62\n(alt-buffer, no Node)"]
        INK["TS Ink Addon\n tui/src/index.tsx\ntui/src/engine.ts"]
    end
    CLI -. "--json ndjson\nstdin/stdout" .-> INK
    INK -. "spawn FRAMEPLAY_BACKEND" .-> CLI
    SPECTRE -. "direct calls" .-> CLI
    TUI -. "fallback" .-> SPECTRE
```

**Data flow:**
```
User → TUI (form) → spawn( headless --json ) → stdout: ndjson → TUI renders Live
```

---

## 3. Headless Contract (--json ndjson)

Add a flag that makes the CLI emit one JSON object per line on `stdout` (human logs go to `stderr`).

**C# example (`Program.cs:287` `RunJsonAsync`):**
```cs
// Parse args manually, then:
void Emit(string type, string msg, object? extra=null) {
  var obj = new Dictionary<string,object>{ ["type"]=type, ["msg"]=msg };
  if (extra!=null) foreach(var kv in (Dictionary<string,object>)extra) obj[kv.Key]=kv.Value;
  Console.WriteLine(JsonSerializer.Serialize(obj)); // stdout = ndjson
}
Emit("status", $"provider:{provider} model:{model} fps:{fps}");
if (!File.Exists(video)) { Emit("error", $"Video not found: {video}"); return 1; }
Emit("progress", $"extracted {frames.Count} frames", new(){["frames"]=frames.Count});
Emit("done", $"saved {output}", new(){["output"]=output, ["chars"]=script.Length});
```

**Types:**
```json
{"type":"status","msg":"slicing at 15 fps via python"}
{"type":"progress","msg":"extracted 12 frames","frames":12}
{"type":"done","msg":"saved scene_context.md","output":"scene_context.md","chars":4210}
{"type":"error","msg":"API key not valid"}
```

**Rules:**
- `stdout` = pure `ndjson` (parseable by `readline` / `JSON.parse` per line).
- `stderr` = human `Extracted 12 frames`, `Dispatching…` (so `stdout` stays pure).
- Provider logs (`Dispatching…`) must go to `stderr` when `--json` is active (else they pollute `ndjson`).

---

## 4. Addon Discovery (TuiAddonHost)

**File:** `TuiAddonHost.cs:8`

```cs
static bool TryResolveAddon(string? explicitPath, out string addonPath, out string kind) {
  if (!string.IsNullOrWhiteSpace(explicitPath) && TryClassify(explicitPath, out kind)) { addonPath=explicitPath; return true; }
  var env = Environment.GetEnvironmentVariable("FRAMEPLAY_TUI");
  if (!string.IsNullOrWhiteSpace(env) && TryClassify(env, out kind)) { addonPath=env; return true; }
  string[] candidates = {
    Path.Combine(AppContext.BaseDirectory, "tui/dist/index.js"),
    Path.Combine(Directory.GetCurrentDirectory(), "tui/dist/index.js"),
    Path.Combine(AppContext.BaseDirectory, "frameplay-tui.exe"),
  };
  foreach(var c in candidates) if (File.Exists(c) && TryClassify(c, out kind)) { addonPath=c; return true; }
  addonPath=""; kind=""; return false;
}
static bool TryClassify(string p, out string kind) {
  if (p.EndsWith(".js")) { kind="node"; return true; }
  if (p.EndsWith(".exe")) { kind="exe"; return true; }
  kind=""; return false;
}
```

**Launch (`Program.cs:174`):**
```cs
if (args.Length==0 && !Console.IsInputRedirected) return await LaunchTuiWithAddonFallbackAsync(null);
if (args[0]=="tui" || args[0]=="--tui") return await LaunchTuiWithAddonFallbackAsync(explicitPath);

async Task<int> LaunchTuiWithAddonFallbackAsync(string? explicitPath) {
  if (TryResolveAddon(explicitPath, out var addon, out var kind) && await CheckNodeAvailableAsync())
    return await LaunchAddonAsync(addon, kind, null); // node tui/dist/index.js, env FRAMEPLAY_BACKEND=frameplay.exe
  return await new TuiApp().RunAsync(); // fallback Spectre
}
```

**Contract:** `FRAMEPLAY_BACKEND` env is set to `Environment.ProcessPath` (the headless binary) so the addon knows what to spawn.

---

## 5. Built-in Spectre TUI (No Node)

**File:** `TuiApp.cs:62`

**Alt-buffer (no scroll spam):**
```cs
void EnterAltBuffer() { Console.Write("\x1b[?1049h"); AnsiConsole.Console.Cursor.Hide(); Console.Clear(); DragAcceptFiles(GetConsoleWindow(), true); }
void LeaveAltBuffer() { DragAcceptFiles(GetConsoleWindow(), false); Console.Write("\x1b[?1049l"); AnsiConsole.Console.Cursor.Show(); }

uint prevMode; IntPtr hIn = GetStdHandle(-10);
GetConsoleMode(hIn, out prevMode);
SetConsoleMode(hIn, (prevMode & ~(PROCESSED|LINE|ECHO)) | WINDOW|MOUSE|EXTENDED); // no VIRTUAL_TERMINAL_INPUT (prevents \x1b[A -> "[A" buffer spam)
SetConsoleMode(hOut, prevOutMode | VIRTUAL_TERMINAL_PROCESSING); // for ANSI art
```

**In-place render (not Clear per keystroke):**
```cs
void Render() {
  try { Console.SetCursorPosition(0,0); } catch { AnsiConsole.Clear(); }
  // build header/form/run/drop/status panels
  AnsiConsole.Write(header); AnsiConsole.Write(formPanel); AnsiConsole.Write(runPanel); ...
  Console.Write("\x1b[J"); // erase tail
}
```

**Responsive loop (no keystroke needed):**
```cs
while (true) {
  Render();
  var deadline = DateTime.Now.AddMilliseconds(150);
  while (DateTime.Now < deadline && !Console.KeyAvailable) {
    Thread.Sleep(30);
    if (Console.WindowWidth != prevW || Console.WindowHeight != prevH) { prevW=...; Render(); }
  }
  if (!Console.KeyAvailable) continue;
  var key = Console.ReadKey(intercept:true);
  // Tab/Up/Down cycle _active, Enter edits or runs
}
```

**Fields:** `CurrentFields = ["Video","FPS","Provider","↳ API Key","↳ Base URL","Model","Output","Drop MP4"]` + separate `Run` (`IsRunActive => _active==CurrentFields.Length`). Navigation `totalFields = CurrentFields.Length+1`, `Tab`/`Shift+Tab`/`Up`/`Down` wrap, `Enter` on `Run` → `ExecutePipelineAsync`.

**File picker (Windows):**
```cs
<UseWindowsForms>true</UseWindowsForms> // Frameplay.csproj:12 net8.0-windows
string? BrowseMp4Dialog() {
  string? r=null; var t=new Thread(()=>{ using var dlg=new OpenFileDialog{Filter="MP4|*.mp4", Title="Select MP4"}; if(dlg.ShowDialog()== DialogResult.OK) r=dlg.FileName; });
  t.SetApartmentState(ApartmentState.STA); t.Start(); t.Join(); return r;
}
// In EditFieldAsync for Video/Drop: var picked=BrowseMp4Dialog(); if(picked!=null) _state.VideoPath=picked;
```

**API key UX:**
```cs
// Display first 4 + * (TuiApp.cs:648)
if (key.Length<=4) return new string('*', key.Length);
return key[..4] + new string('*', Math.Min(12, key.Length-4)) + $" ({key.Length} chars)";
// Prompt to save per-field
if (AnsiConsole.Confirm($"Save {field} persistently?", defaultValue:false)) { ConfigStore...; Save(); }
```

---

## 6. TS Ink Addon (Hookable)

**Files:** `tui/package.json:1` (`ink@5`, `react@18`, `ink-text-input`, `ink-select-input`, `ink-spinner`), `tui/src/engine.ts:13`, `tui/src/index.tsx:1`

**engine.ts — spawn headless:**
```ts
import { spawn } from "node:child_process";
import { createInterface } from "node:readline";

function resolveBackend(): {cmd:string, argsPrefix:string[]} {
  const env = process.env.FRAMEPLAY_BACKEND;
  if (env && existsSync(env)) return env.endsWith(".dll") ? {cmd:"dotnet", argsPrefix:[env]} : {cmd:env, argsPrefix:[]};
  // try bin/Release/net8.0/frameplay.exe etc.
  return {cmd:"dotnet", argsPrefix:["run","--project","Frameplay.csproj","--"]};
}

export function runPipeline(args: RunArgs, onEvent:(e:ProgressEvent)=>void): Promise<number> {
  const backend = resolveBackend();
  const cliArgs = [ ...backend.argsPrefix, args.video, "--fps", String(args.fps), "--model", args.model, "--output", args.output, "--json" ];
  const child = spawn(backend.cmd, cliArgs, {stdio:["ignore","pipe","pipe"]});
  const rl = createInterface({input: child.stdout as any});
  rl.on("line", line => { try { onEvent(JSON.parse(line)); } catch { onEvent({type:"status", msg:line}); } });
  child.on("close", code => resolve(code??1));
}
```

**index.tsx — Ink UI (mirrors TuiApp):**
```tsx
import { render, Box, Text, useInput } from "ink";
import TextInput from "ink-text-input";
import SelectInput from "ink-select-input";

function App() {
  const [active, setActive] = useState(0);
  const [state, setState] = useState<RunArgs>({video:"", fps:15, model:"gemini-2.5-flash", provider:"auto", output:"scene_context.md"});
  useInput((input, key) => {
    if (key.tab) setActive(a => (a+1)%FIELDS.length);
    if (key.return) void execute();
  });
  // SelectInput for provider/model, TextInput for video/apiKey, Box borderStyle="round" gray/cyan
}
render(<App />);
```

**Build:** `cd tui && npm install && npm run build` → `tui/dist/index.js` (copied to `bin/Release/net8.0/tui/dist` via `Frameplay.csproj:24`).

---

## 7. Config Persistence

**File:** `ConfigStore.cs:11`

```cs
sealed class FrameplayConfig {
  public Dictionary<string,string> ApiKeys {get;set;} = new();
  public string? Provider, Model, BaseUrl, Output, Video;
  public int? Fps;
}
static string ConfigPath => OperatingSystem.IsWindows()
  ? Path.Combine(Environment.GetFolderPath(SpecialFolder.ApplicationData), "Frameplay/config.json")
  : Path.Combine(Environment.GetFolderPath(UserProfile), ".config/frameplay/config.json");

static FrameplayConfig Load() => File.Exists(path) ? JsonSerializer.Deserialize<FrameplayConfig>(File.ReadAllText(path)) ?? new() : new();
static void Save(FrameplayConfig c) { Directory.CreateDirectory(Path.GetDirectoryName(path)!); File.WriteAllText(path, JsonSerializer.Serialize(c, new(){WriteIndented=true})); }
```

**Usage in TUI (`TuiApp.cs:63` `RunAsync` load, `EditFieldAsync` save with Confirm):**
```cs
var cfg = ConfigStore.Load();
_state.Provider = cfg.Provider ?? "gemini";
_state.ApiKey = ConfigStore.GetApiKey(_state.Provider);
// on edit:
if (AnsiConsole.Confirm($"Save {field} persistently?", false)) { cfg.Video = _state.VideoPath; Save(cfg); }
```
Headless also falls back: `ResolveApiKey(...) ?? GetApiKey(provider)`.

---

## 8. Gotchas & Fixes

| Symptom | Cause | Fix |
|---|---|---|
| `frameplay: command not found` | `bin/` not in `PATH` | `dotnet run -- tui` or `./bin/Release/net8.0/frameplay.exe tui` or `dotnet publish` + add to `PATH` |
| Bell on every key | `ENABLE_PROCESSED_INPUT` beeps on `Tab` | `SetConsoleMode(~PROCESSED|LINE|ECHO)` + `intercept:true`, swallow `default:` |
| `[A[A[B` in drop zone | `ENABLE_VIRTUAL_TERMINAL_INPUT` makes arrows `→ \x1b[A` | Remove `VIRTUAL_TERMINAL_INPUT` from input mode (keep for output) |
| `IndexOutOfRange` on `Up` beyond top | `fields[_active]` when `_active==Run(8)` | Guard `IsRunActive` / ` _active < fields.Length` |
| Flicker / viewport stuck bottom | `AnsiConsole.Clear()` per key + log height > window | Alt-buffer + `SetCursorPosition(0,0)` + `\x1b[J`, height-limit log `avail = winH - used -4`, collapsed by default, scroll with `Up/Down` when `Logs` active |
| Right border clipped (Image 4) | `Expand()` + long `C:\Users\...` > `WindowWidth` | `TruncateMiddle(value, panelWidth-28)`, `panelWidth = min(winW-1,120)` |
| Header art `PLAY` clipped (Image 1) | `artMaxWidth = panelWidth-4` substring | Compute `artWidth`, `requiredWidth=artWidth+6`, `EnsureMinWidth(requiredWidth)` via `SetWindowSize`/`BufferWidth`; fallback to plain `FRAMEPLAY` if `winW < requiredWidth` |
| `tui/dist/index.js` not found / red 🚫 on drag | `tui` not built or `node` missing | `TuiAddonHost` falls back to `Spectre`; `DragAcceptFiles(GetConsoleWindow(), true)` for drop zone |

---

## 9. Checklist to Add to Any CLI

- [ ] Add `--json` ndjson to your headless binary (stdout pure, stderr human).
- [ ] Extract TUI discovery: `TuiAddonHost.TryResolveAddon` + `FRAMEPLAY_BACKEND` env + `CheckNodeAvailableAsync`.
- [ ] Implement `TuiApp` alt-buffer, `SetConsoleMode`, `Render()` in-place, `150ms` resize poll, `Run` separate panel, `OpenFileDialog` for file fields.
- [ ] Implement `tui/` with `engine.ts` `resolveBackend` + `runPipeline` + `index.tsx` Ink form mirroring headless flags.
- [ ] Add `ConfigStore` per-field `Confirm` save, load on start, headless fallback.
- [ ] Copy `ART.txt` + `frame_extractor.py` (or your core) via `csproj` `<None Update>` `CopyToOutputDirectory`.
- [ ] Update `README.md` with `mermaid` architecture and `tui/` dev steps.
- [ ] `.gitignore` `bin/ obj/ __pycache__/ tui/node_modules/ tui/dist/`.

Copy `TuiApp.cs`, `TuiAddonHost.cs`, `ConfigStore.cs`, `tui/` and adapt `CurrentFields`, `ProviderFactory`, and `RunAsync`/`ExecutePipelineAsync` to your domain — the shell stays the same.
