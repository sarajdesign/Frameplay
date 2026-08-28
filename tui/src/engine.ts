/**
 * Engine — how the TS addon hooks into frameplay.exe.
 * The addon NEVER re-implements vision/frame logic; it spawns the C# backend
 * in headless --json ndjson mode and streams progress.
 *
 * BACKEND env: FRAMEPLAY_BACKEND (set by TuiAddonHost.cs) else resolves to
 *   ../bin/Release/net8.0/frameplay.exe or `dotnet <dll>` fallback.
 */
import { spawn, SpawnOptions } from "node:child_process";
import { createInterface } from "node:readline";
import * as path from "node:path";
import * as fs from "node:fs";

export type ProgressEvent =
  | { type: "status"; msg: string }
  | { type: "progress"; msg: string; frames?: number }
  | { type: "error"; msg: string }
  | { type: "done"; msg: string; output?: string; chars?: number };

export type RunArgs = {
  video: string;
  fps: number;
  model: string;
  provider?: string;
  apiKey?: string;
  baseUrl?: string;
  output: string;
};

function resolveBackend(): { cmd: string; argsPrefix: string[] } {
  const env = process.env.FRAMEPLAY_BACKEND;
  if (env && fs.existsSync(env)) {
    if (env.endsWith(".dll")) return { cmd: "dotnet", argsPrefix: [env] };
    return { cmd: env, argsPrefix: [] };
  }
  // Try relative to this file: ../../bin/Release/net8.0/frameplay.exe
  const candidates = [
    path.resolve(process.cwd(), "bin/Release/net8.0/frameplay.exe"),
    path.resolve(process.cwd(), "bin/Debug/net8.0/frameplay.exe"),
    path.resolve(import.meta.dirname ?? process.cwd(), "../../bin/Release/net8.0/frameplay.exe"),
    path.resolve(import.meta.dirname ?? process.cwd(), "../../bin/Release/net8.0/frameplay.dll"),
  ];
  for (const c of candidates) {
    if (fs.existsSync(c)) {
      if (c.endsWith(".dll")) return { cmd: "dotnet", argsPrefix: [c] };
      return { cmd: c, argsPrefix: [] };
    }
  }
  // Fallback to dotnet run (dev)
  return { cmd: "dotnet", argsPrefix: ["run", "--project", path.resolve(process.cwd(), "Frameplay.csproj"), "--"] };
}

export function runPipeline(args: RunArgs, onEvent: (e: ProgressEvent) => void): Promise<number> {
  return new Promise((resolve) => {
    const backend = resolveBackend();
    const cliArgs = [
      ...backend.argsPrefix,
      args.video,
      "--fps", String(args.fps),
      "--model", args.model,
      ...(args.provider && args.provider !== "auto" ? ["--provider", args.provider] : []),
      ...(args.apiKey ? ["--api-key", args.apiKey] : []),
      ...(args.baseUrl ? ["--base-url", args.baseUrl] : []),
      "--output", args.output,
      "--json",
    ];

    const child = spawn(backend.cmd, cliArgs, { stdio: ["ignore", "pipe", "pipe"] } as SpawnOptions);

    const rl = createInterface({ input: child.stdout as any });
    rl.on("line", (line) => {
      try {
        const evt = JSON.parse(line) as ProgressEvent;
        onEvent(evt);
      } catch {
        // non-json line (should not happen in --json mode) — surface as status
        if (line.trim()) onEvent({ type: "status", msg: line.trim() });
      }
    });

    let stderr = "";
    child.stderr?.on("data", (d) => (stderr += d.toString()));

    child.on("close", (code) => {
      rl.close();
      if (code !== 0 && stderr.trim()) onEvent({ type: "error", msg: stderr.trim().slice(0, 400) });
      resolve(code ?? 1);
    });
    child.on("error", (err) => {
      onEvent({ type: "error", msg: `spawn failed: ${err.message} (${backend.cmd} ${cliArgs.join(" ")})` });
      resolve(1);
    });
  });
}
