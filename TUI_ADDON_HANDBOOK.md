# Hookable Claude-Style TUI — Addon Handbook for Any CLI

> Add an interactive, Claude/Code-style terminal UI to any existing command-line tool as a **hookable addon**. The CLI stays headless and is the single source of truth; the TUI is a thin frontend that spawns it. No rewrite, no mandatory runtime. Works with `C#` + `Spectre.Console` + `TS Ink` (or any stack with the same contract).

---

## 1. Principles

1. **Headless is truth.** Keep your existing binary (`myapp`, `cli.exe`, etc.) as the sole owner of business logic (parsing, I/O, API calls, file handling). Do not duplicate domain code in the TUI.
2. **TUI is thin.** All frontends (built-in `Spectre` and optional `TS Ink`) only collect inputs and render. They spawn the headless binary for actual work.
3. **Hookable, not mandatory.** If the addon (`tui/dist/index.js`) or its runtime (`node`) is missing, the `tui` command falls back to the built-in `Spectre` TUI. No `Node` required for default use.
4. **Machine-readable contract.** Headless exposes `--json` `ndjson` (one JSON object per line on `stdout`, human logs on `stderr`) so any frontend (`TS`, `Python`, `Go`, `Rust`) can drive it.

---

## 2. Architecture

```mermaid
flowchart LR
    subgraph Headless [Headless Binary — source of truth]
        CLI["CLI Binary\n(e.g., C# / Python / Go)\nRunAsync / main()"]
        CORE["Core / Engine\n(e.g., Python, native lib)"]
        CLI --> CORE
    end
    subgraph TUI [Hookable Frontends]
        SPECTRE["Built-in TUI\n(Spectre.Console)\nalt-buffer, no Node"]
        INK["TS Ink Addon\ntui/src/index.tsx\n+ engine.ts"]
    end
    CLI -. "--json ndjson\nstdout" .-> INK
    INK -. "spawn BACKEND env" .-> CLI
    SPECTRE -. "direct calls" .-> CLI
    TUI -. "fallback if addon missing" .-> SPECTRE
```

**Data flow:**

```text
User → TUI (form) → spawn( headless --json [args] ) → stdout: ndjson → TUI renders Live
                                    stderr: human logs (not parsed)
```

---

## 3. Headless Contract (--json ndjson)

Add a flag that makes the CLI emit one JSON object per line on `stdout`. Human-readable progress stays on `stderr` so `stdout` remains pure and parseable.

**Example (C#):**

```cs
// Inside your headless RunJsonAsync / main --json path:
void Emit(string type, string msg, object? extra = null) {
  var obj = new Dictionary<string,object> { ["type"]=type, ["msg"]=msg };
  if (extra != null) foreach (var kv in (Dictionary<string,object>)extra) obj[kv.Key] = kv.Value;
  Console.WriteLine(JsonSerializer.Serialize(obj)); // stdout = ndjson
}

Emit("status", "starting");
if (!File.Exists(input)) { Emit("error", $"File not found: {input}"); return 1; }
Emit("progress", "processed 12 items", new Dictionary<string,object>{["count"]=12});
Emit("done", $"saved {output}", new Dictionary<string,object>{["output"]=output, ["chars"]=text.Length});
```

**Event types (adapt to your domain):**

```json
{"type":"status","msg":"slicing at 15 fps"}
{"type":"progress","msg":"extracted 12 items","count":12}
{"type":"done","msg":"saved output.md","output":"output.md","chars":4210}
{"type":"error","msg":"API key not valid"}
```

**Rules:**

- `stdout` = pure `ndjson` (`readline` / `JSON.parse` per line, no other writes).
- `stderr` = human logs (`Extracted 12`, `Dispatching…`) — keeps `stdout` clean.
- Any `Console.WriteLine("Dispatching…")` that would pollute `ndjson` must go to `stderr` when `--json` is active.

---

## 4. Addon Discovery

The headless binary discovers the optional `TS` addon at runtime. No hard dependency.

**Pattern (C#):**

```cs
static bool TryResolveAddon(string? explicitPath, out string addonPath, out string kind) {
  if (!string.IsNullOrWhiteSpace(explicitPath) && TryClassify(explicitPath, out kind)) { addonPath = explicitPath; return true; }
  var env = Environment.GetEnvironmentVariable("YOURAPP_TUI");
  if (!string.IsNullOrWhiteSpace(env) && TryClassify(env, out kind)) { addonPath = env; return true; }
  string[] candidates = {
    Path.Combine(AppContext.BaseDirectory, "tui/dist/index.js"),
    Path.Combine(Directory.GetCurrentDirectory(), "tui/dist/index.js"),
    Path.Combine(AppContext.BaseDirectory, "yourapp-tui.exe"),
  };
  foreach (var c in candidates) if (File.Exists(c) && TryClassify(c, out kind)) { addonPath = c; return true; }
  addonPath = ""; kind = ""; return false;
}
static bool TryClassify(string p, out string kind) {
  if (p.EndsWith(".js")) { kind = "node"; return true; }
  if (p.EndsWith(".exe")) { kind = "exe"; return true; }
  kind = ""; return false;
}

async Task<int> LaunchTuiWithAddonFallbackAsync(string? explicitPath) {
  if (TryResolveAddon(explicitPath, out var addon, out var kind) && await CheckNodeAvailableAsync())
    return await LaunchAddonAsync(addon, kind, null); // env BACKEND = headless .exe
  return await new BuiltInTui().RunAsync(); // fallback
}
```

**Entry (`Main`):**

```cs
if (args.Length==0 && !Console.IsInputRedirected) return await LaunchTuiWithAddonFallbackAsync(null);
if (args[0]=="tui" || args[0]=="--tui") return await LaunchTuiWithAddonFallbackAsync(explicitPath);
```

**Contract:** Before spawning the addon, set `YOURAPP_BACKEND = Environment.ProcessPath` (the headless binary) so the addon knows what to spawn for `--json` runs.

---

## 5. Built-in TUI (Spectre.Console, No Node)

**Alt-buffer (no scroll history):**

```cs
void EnterAltBuffer() { Console.Write("\x1b[?1049h"); AnsiConsole.Console.Cursor.Hide(); Console.Clear(); DragAcceptFiles(GetConsoleWindow(), true); }
void LeaveAltBuffer() { DragAcceptFiles(GetConsoleWindow(), false); Console.Write("\x1b[?1049l"); AnsiConsole.Console.Cursor.Show(); }

uint prevMode; var hIn = GetStdHandle(-10);
GetConsoleMode(hIn, out prevMode);
SetConsoleMode(hIn, (prevMode & ~(PROCESSED|LINE|ECHO)) | WINDOW|MOUSE|EXTENDED); // no VIRTUAL_TERMINAL_INPUT (prevents \x1b[A → "[A")
SetConsoleMode(hOut, prevOutMode | VIRTUAL_TERMINAL_PROCESSING); // enable ANSI for output
```

**In-place render (no flicker):**

```cs
void Render() {
  try { Console.SetCursorPosition(0,0); } catch { AnsiConsole.Clear(); }
  AnsiConsole.Write(header); AnsiConsole.Write(formPanel); AnsiConsole.Write(runPanel); ...
  Console.Write("\x1b[J"); // erase tail, no scroll
}
```

**Responsive loop (resize without keystroke):**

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

**Fields & navigation:**

```cs
string[] CurrentFields = ["Input", "Option", "Provider", "↳ API Key", "↳ Base URL", "Model", "Output", "Drop"];
bool IsRunActive => _active == CurrentFields.Length; // Run is separate full-width panel below form
int totalFields = CurrentFields.Length + 1; // + Run
// Tab/Shift+Tab/Up/Down wrap with % totalFields, Enter on Run → ExecuteAsync()
```

**File picker (Windows):**

```cs
// .csproj: <UseWindowsForms>true</UseWindowsForms> <TargetFramework>net8.0-windows</TargetFramework>
string? BrowseFileDialog() {
  string? r=null; var t=new Thread(()=>{ using var dlg=new OpenFileDialog{Filter="Video|*.mp4", Title="Select file"}; if(dlg.ShowDialog()== DialogResult.OK) r=dlg.FileName; });
  t.SetApartmentState(ApartmentState.STA); t.Start(); t.Join(); return r;
}
// LeaveAltBuffer(); var picked=BrowseFileDialog(); EnterAltBuffer();
```

**Header art with fallback:**

```cs
var artLines = File.ReadAllLines("ART.txt").Where(l=>l.Trim().Length>0).Take(7).ToArray();
int artWidth = artLines.Max(l=>l.Length);
int requiredWidth = artWidth+6;
EnsureMinWidth(requiredWidth); // try BufferWidth/WindowWidth via SetWindowSize
bool usePlain = Console.WindowWidth < requiredWidth;
var headerContent = usePlain ? "[#Accent]APP[/] [dim]subtitle[/]" : string.Join("\n", artLines.Select(l=> $"[#Accent]{Escape(l)}[/]")) + "\n[dim]subtitle[/]";
```

---

## 6. TS Ink Addon (Hookable)

**Files:** `tui/package.json` (`ink@5`, `react@18`, `ink-text-input`, `ink-select-input`, `ink-spinner`), `tui/src/engine.ts`, `tui/src/index.tsx`

**engine.ts — spawn headless:**

```ts
import { spawn } from "node:child_process";
import { createInterface } from "node:readline";
import { existsSync } from "node:fs";

function resolveBackend(): {cmd:string, argsPrefix:string[]} {
  const env = process.env.YOURAPP_BACKEND;
  if (env && existsSync(env)) return env.endsWith(".dll") ? {cmd:"dotnet", argsPrefix:[env]} : {cmd:env, argsPrefix:[]};
  return {cmd:"dotnet", argsPrefix:["run","--project","YourApp.csproj","--"]};
}

export function runPipeline(args: Args, onEvent:(e:Event)=>void): Promise<number> {
  const backend = resolveBackend();
  const cliArgs = [...backend.argsPrefix, args.input, "--flag", String(args.flag), "--output", args.output, "--json"];
  const child = spawn(backend.cmd, cliArgs, {stdio:["ignore","pipe","pipe"]});
  const rl = createInterface({input: child.stdout as any});
  rl.on("line", line => { try { onEvent(JSON.parse(line)); } catch { onEvent({type:"status", msg:line}); } });
  child.on("close", code => resolve(code ?? 1));
  return new Promise(res => child.on("close", c => res(c ?? 1)));
}
```

**index.tsx — Ink UI (mirrors built-in):**

```tsx
import { render, Box, Text, useInput } from "ink";
import TextInput from "ink-text-input";
import SelectInput from "ink-select-input";

function App() {
  const [active, setActive] = useState(0);
  const [state, setState] = useState<Args>({input:"", flag:15, provider:"auto", output:"out.md"});
  useInput((input, key) => {
    if (key.tab) setActive(a => (a+1)%FIELDS.length);
    if (key.return) void execute();
  });
  // Box borderStyle="round", SelectInput for enums, TextInput for paths/keys
}
render(<App />);
```

**Build:** `cd tui && npm install && npm run build` → `tui/dist/index.js` (copy to `bin/Release/net8.0/tui/dist` via `.csproj` `<None Update="tui/dist/**/*" CopyToOutputDirectory>`).

---

## 7. Config Persistence (Per-Field Save)

**File:** `ConfigStore.cs`

```cs
sealed class AppConfig {
  public Dictionary<string,string> ApiKeys {get;set;} = new();
  public string? Provider, Model, BaseUrl, Output, Input;
  public int? Flag;
}
static string ConfigPath => OperatingSystem.IsWindows()
  ? Path.Combine(Environment.GetFolderPath(SpecialFolder.ApplicationData), "YourApp/config.json")
  : Path.Combine(Environment.GetFolderPath(UserProfile), ".config/yourapp/config.json");

static AppConfig Load() => File.Exists(path) ? JsonSerializer.Deserialize<AppConfig>(File.ReadAllText(path)) ?? new() : new();
static void Save(AppConfig c) { Directory.CreateDirectory(Path.GetDirectoryName(path)!); File.WriteAllText(path, JsonSerializer.Serialize(c, new(){WriteIndented=true})); }
```

**Usage in TUI:** Load on `RunAsync` start (`_state.* = cfg.* ?? default`), and on each `EditFieldAsync` after `PromptText`/`SelectInput`, `if (AnsiConsole.Confirm($"Save {field} persistently?", false)) { cfg.Field = _state.Field; Save(cfg); }`. Headless falls back: `ResolveApiKey(...) ?? GetApiKey(provider) ?? GetApiKey("custom")`, `baseUrl ??= Load().BaseUrl`.

---

## 8. Gotchas & Fixes

| Symptom | Cause | Fix |
| --- | --- | --- |
| `myapp: command not found` | `bin/` not in `PATH` | `dotnet run -- tui` or `./bin/Release/net8.0/myapp tui` or `dotnet publish` + add to `PATH` |
| Bell on every key | `ENABLE_PROCESSED_INPUT` beeps on `Tab` | `SetConsoleMode(~PROCESSED \| LINE \| ECHO)` + `ReadKey(intercept:true)`, swallow`default:` |
| `[A[A[B` in drop zone | `ENABLE_VIRTUAL_TERMINAL_INPUT` makes arrows → `\x1b[A` | Remove `VIRTUAL_TERMINAL_INPUT` from input mode (keep for output) |
| `IndexOutOfRange` on `Up` beyond top | `fields[_active]` when `_active==Run` (separate panel) | Guard `IsRunActive` / `_active < fields.Length` |
| Flicker / viewport stuck bottom | `AnsiConsole.Clear()` per key + log height > window | Alt-buffer + `SetCursorPosition(0,0)` + `\x1b[J`, height-limit log `avail = winH - used -4`, collapsed by default, scroll with `Up/Down` when `Logs` active |
| Right border clipped | `Expand()` + long path > `WindowWidth` | `TruncateMiddle(value, panelWidth-28)`, `panelWidth = min(winW-1,120)` |
| Header `PLAY` clipped | `artMaxWidth = panelWidth-4` substring | Compute `artWidth`, `requiredWidth=artWidth+6`, `EnsureMinWidth(requiredWidth)` via `SetWindowSize`/`BufferWidth`; fallback to plain `APP` text if `winW < requiredWidth` |
| `tui/dist/index.js` not found / red 🚫 on drag | `tui` not built or `node` missing | `TuiAddonHost` falls back to built-in; `DragAcceptFiles(GetConsoleWindow(), true)` for drop zone |

---

## 9. Checklist to Add to Any CLI

- [ ] Add `--json` ndjson to headless (stdout pure, stderr human).
- [ ] Add `TuiAddonHost.TryResolveAddon` + `YOURAPP_BACKEND` env + `CheckNodeAvailableAsync`.
- [ ] Implement `BuiltInTui` alt-buffer, `SetConsoleMode`, `Render()` in-place, `150ms` resize poll, `Run` separate panel, `OpenFileDialog` for file fields.
- [ ] Implement `tui/` with `engine.ts` `resolveBackend` + `runPipeline` + `index.tsx` Ink form mirroring headless flags.
- [ ] Add `ConfigStore` per-field `Confirm` save, load on start, headless fallback.
- [ ] Copy `ART.txt` + core files via `csproj` `<None Update>` `CopyToOutputDirectory`.
- [ ] Add `mermaid` architecture to `README.md` and `tui/` dev steps.
- [ ] `.gitignore` `bin/ obj/ __pycache__/ tui/node_modules/ tui/dist/`.

Copy `TuiApp` (Spectre alt-buffer), `TuiAddonHost`, `ConfigStore`, and `tui/` and adapt `CurrentFields`, `ProviderFactory` (or your domain enums), and `RunAsync`/`ExecutePipelineAsync` to your domain — the shell stays the same.
