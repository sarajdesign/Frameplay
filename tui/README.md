# frameplay-tui — hookable TS addon

Claude/Opencode-inspired Ink TUI that hooks into `frameplay.exe` without replacing it.

## How hooking works
- `frameplay.exe` is the single source of truth (C# + Python `cv2` + `Providers/*`).
- `tui/` is optional. `TuiAddonHost.cs` discovers it at:
  ` --tui-addon <path> | $FRAMEPLAY_TUI | ./tui/dist/index.js | ./frameplay-tui(.exe)`
- If found and `node` is available, `frameplay tui` spawns `node tui/dist/index.js`; otherwise falls back to built-in `TuiApp.cs` (Spectre).
- TS addon never re-implements vision/frames — it spawns `FRAMEPLAY_BACKEND` (set by host to `frameplay.exe`) with `--json` ndjson progress and renders it.

## Backend contract (--json)
```
frameplay <video> --fps 15 --model gpt-4o --provider openai --output out.md --json
```
Each line is JSON:
`{"type":"status","msg":"..."}` | `{"type":"progress","msg":"extracted 5 frames","frames":5}` | `{"type":"error","msg":"..."}` | `{"type":"done","msg":"saved out.md","output":"out.md","chars":1234}`

## Dev
```sh
cd tui
npm ci
npm run dev      # tsx src/index.tsx (needs built frameplay.exe)
npm run build    # tsc -> dist/index.js
```

## Build single binary (optional)
```sh
npm run build
# optional: bun build --compile dist/index.js --outfile ../frameplay-tui.exe
```

## Install as hookable addon
- Dev: just `npm run build` — `frameplay tui` auto-discovers `tui/dist/index.js`
- Prod: `FRAMEPLAY_TUI=/path/to/dist/index.js frameplay tui` or `frameplay tui --tui-addon ./tui/dist/index.js`

## Fallback guarantee
If `node` missing or `tui/dist` not built, `frameplay tui` still works via `TuiApp.cs` (no Node required).
