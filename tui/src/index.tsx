#!/usr/bin/env node
import React, { useState } from "react";
import { render, Box, Text, useInput, useApp } from "ink";
import TextInput from "ink-text-input";
import SelectInput from "ink-select-input";
import Spinner from "ink-spinner";
import { runPipeline, type RunArgs } from "./engine.js";

type Field = "video" | "fps" | "provider" | "model" | "apiKey" | "baseUrl" | "output";
const FIELDS: Field[] = ["video", "fps", "provider", "model", "apiKey", "baseUrl", "output"];

const PROVIDERS = [
  { label: "auto (detect from model)", value: "auto" },
  { label: "gemini — GEMINI_API_KEY", value: "gemini" },
  { label: "openai — OPENAI_API_KEY", value: "openai" },
  { label: "anthropic — ANTHROPIC_API_KEY", value: "anthropic" },
  { label: "openrouter — OPENROUTER_API_KEY", value: "openrouter" },
  { label: "groq", value: "groq" },
  { label: "ollama (local)", value: "ollama" },
];

const MODELS: Record<string, string[]> = {
  gemini: ["gemini-2.5-flash", "gemini-2.5-pro", "gemini-1.5-pro"],
  openai: ["gpt-4o", "gpt-4o-mini", "gpt-4-turbo", "o1"],
  anthropic: ["claude-3-5-sonnet-20241022", "claude-3-5-haiku-20241022", "claude-3-opus-20240229"],
  openrouter: ["openrouter/auto", "anthropic/claude-3.5-sonnet", "openai/gpt-4o"],
  groq: ["llama-3.2-90b-vision-preview", "llava-v1.5-7b"],
  ollama: ["llava", "qwen2-vl", "bakllava"],
  auto: ["gemini-2.5-flash", "gpt-4o", "claude-3-5-sonnet-20241022", "qwen2-vl", "llava"],
};

function App() {
  const { exit } = useApp();
  const [active, setActive] = useState(0);
  const [editing, setEditing] = useState<Field | null>(null);
  const [draft, setDraft] = useState("");
  const [running, setRunning] = useState(false);
  const [log, setLog] = useState<string[]>([]);
  const [status, setStatus] = useState<string | null>(null);
  const [isError, setIsError] = useState(false);

  const [state, setState] = useState<RunArgs>({
    video: "",
    fps: 15,
    model: "gemini-2.5-flash",
    provider: "auto",
    apiKey: "",
    baseUrl: "",
    output: "scene_context.md",
  });

  const field = FIELDS[active]!;

  useInput((input, key) => {
    if (running || editing) return;
    if (key.escape) exit();
    if (key.tab) setActive((a) => (key.shift ? (a - 1 + FIELDS.length) % FIELDS.length : (a + 1) % FIELDS.length));
    if (key.upArrow) setActive((a) => (a - 1 + FIELDS.length) % FIELDS.length);
    if (key.downArrow) setActive((a) => (a + 1) % FIELDS.length);
    if (key.return) {
      if (field === "provider" || field === "model") {
        setEditing(field);
      } else {
        setDraft(String((state as any)[field] ?? ""));
        setEditing(field);
      }
    }
    if ((key.ctrl && input === "r") || (key as any).f5) void execute();
    if (input === "q" && !editing) exit();
  });

  async function execute() {
    if (!state.video) {
      setStatus("Video path required");
      setIsError(true);
      return;
    }
    setRunning(true);
    setIsError(false);
    setStatus("starting…");
    setLog([]);
    const code = await runPipeline(
      { ...state, provider: state.provider || "auto" },
      (evt) => {
        if (evt.type === "error") {
          setStatus(evt.msg);
          setIsError(true);
          setLog((l) => [...l.slice(-7), `error: ${evt.msg}`]);
        } else if (evt.type === "done") {
          setStatus(`Done → ${evt.output} (${evt.chars} chars)`);
          setIsError(false);
          setLog((l) => [...l.slice(-7), evt.msg]);
        } else {
          setLog((l) => [...l.slice(-7), evt.msg]);
          setStatus(evt.msg);
        }
      }
    );
    setRunning(false);
    if (code !== 0 && !isError) {
      // already surfaced via error event
    }
  }

  const valueOf = (f: Field) => {
    const v = (state as any)[f];
    if (f === "apiKey") return v ? "•".repeat(Math.min(12, String(v).length)) : `env:${process.env.GEMINI_API_KEY || process.env.OPENAI_API_KEY ? "set" : "not set"}`;
    return String(v ?? "");
  };

  if (editing === "provider") {
    return (
      <Box flexDirection="column" padding={1}>
        <Box borderStyle="round" borderColor="gray" paddingX={1}>
          <Text>Select provider (auto = detect from model)</Text>
        </Box>
        <SelectInput
          items={PROVIDERS}
          initialIndex={PROVIDERS.findIndex((p) => p.value === state.provider)}
          onSelect={(it) => {
            const nextProv = it.value;
            let nextModel = state.model;
            const avail = MODELS[nextProv] ?? MODELS.auto;
            if (!avail.includes(nextModel)) nextModel = avail[0]!;
            setState((s) => ({ ...s, provider: nextProv, model: nextModel }));
            setEditing(null);
          }}
        />
        <Text dimColor>Esc to cancel</Text>
      </Box>
    );
  }

  if (editing === "model") {
    const avail = MODELS[state.provider ?? "auto"] ?? MODELS.auto;
    const items = [...avail.map((m) => ({ label: m, value: m })), { label: "<custom>…", value: "__custom" }];
    return (
      <Box flexDirection="column" padding={1}>
        <Box borderStyle="round" borderColor="gray" paddingX={1}>
          <Text>Model for {state.provider}</Text>
        </Box>
        <SelectInput
          items={items}
          onSelect={(it) => {
            if (it.value === "__custom") {
              setDraft(state.model);
              setEditing("model" as any);
              // handled by custom branch below — re-enter as text
              setTimeout(() => setEditing("model"), 0);
              // hack: keep provider select closed, open text
            } else {
              setState((s) => ({ ...s, model: it.value }));
              setEditing(null);
            }
          }}
        />
        <Text dimColor>Enter to select • Esc to cancel</Text>
      </Box>
    );
  }

  if (editing && (editing as string) !== "provider" && (editing as string) !== "model") {
    const labelMap: Record<string, string> = {
      video: "Video path (e.g. ./prototype.mp4)",
      fps: "FPS 1-60",
      apiKey: "API key (empty = env)",
      baseUrl: "Base URL (empty = default, e.g. http://localhost:11434)",
      output: "Output file",
    };
    return (
      <Box flexDirection="column" padding={1}>
        <Box borderStyle="round" borderColor="cyan" paddingX={1}>
          <Text>{labelMap[editing] ?? editing}</Text>
        </Box>
        <Box marginTop={1}>
          <Text color="cyan">› </Text>
          <TextInput
            value={draft}
            onChange={setDraft}
            onSubmit={(val) => {
              if ((editing as string) === "fps") {
                const n = parseInt(val, 10);
                if (Number.isFinite(n) && n >= 1 && n <= 60) setState((s) => ({ ...s, fps: n }));
              } else if ((editing as string) === "video") setState((s) => ({ ...s, video: (val as string).trim().replace(/^"|"$/g, "") }));
              else if ((editing as string) === "model") setState((s) => ({ ...s, model: (val as string).trim() }));
              else (setState as any)((s: any) => ({ ...s, [editing as string]: (val as string).trim() }));
              setEditing(null);
            }}
            mask={editing === "apiKey" ? "•" : undefined}
            placeholder={valueOf(editing)}
          />
        </Box>
        <Text dimColor>Enter to save • Esc to cancel</Text>
      </Box>
    );
  }

  // custom model via text after <custom> — if draft was model and we need freeform
  // handled by staying in editing==="model" text mode via draft; fallback: press Enter on provider/model re-enters

  return (
    <Box flexDirection="column" padding={1}>
      <Box borderStyle="round" borderColor="gray" paddingX={1}>
        <Text color="white" bold>frameplay</Text>
        <Text dimColor> — model-agnostic director's script • Python OpenCV + vision LLM • TS addon</Text>
      </Box>

      <Box borderStyle="round" borderColor="gray" flexDirection="column" paddingX={1} marginTop={1}>
        <Text dimColor>configuration — hookable addon (FRAMEPLAY_BACKEND → frameplay.exe --json)</Text>
        {FIELDS.map((f, i) => {
          const isActive = i === active && !running;
          const label = f.padEnd(9);
          const val = valueOf(f) || "—";
          return (
            <Box key={f}>
              <Text color={isActive ? "cyan" : "gray"}>{isActive ? "› " : "  "}{label}</Text>
              <Text color={isActive ? "black" : "white"} backgroundColor={isActive ? "cyan" : undefined}> {val} </Text>
            </Box>
          );
        })}
      </Box>

      <Box borderStyle="round" borderColor={isError ? "red" : running ? "yellow" : "gray"} paddingX={1} marginTop={1}>
        {running ? <Spinner type="dots" /> : null}
        <Text color={isError ? "red" : running ? "yellow" : "gray"}> {status ?? "ready — Tab/↑↓ navigate • Enter edit • Ctrl+R/F5 run • Esc/q quit"} </Text>
      </Box>

      {log.length > 0 && (
        <Box borderStyle="round" borderColor="gray" flexDirection="column" paddingX={1} marginTop={1}>
          <Text dimColor>run log</Text>
          {log.slice(-8).map((l, i) => (
            <Text key={i} dimColor>{l}</Text>
          ))}
        </Box>
      )}

      <Text dimColor> backend: {process.env.FRAMEPLAY_BACKEND ?? "auto (frameplay.exe --json)"} • addon: tui/dist/index.js (hookable, falls back to Spectre if node missing) </Text>
    </Box>
  );
}

render(<App />);
