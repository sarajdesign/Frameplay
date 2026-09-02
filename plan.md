# Frameplay TEG Migration Plan

**Goal:** Scrap `frame_extractor.py:15` 15fps `VideoCapture`/`hop` slicing and move to `prompt.md` `MP4 -> Temporal Evidence Graph (TEG)` as the sole evidence engine. Build and test `MP4 -> TEG` first; only after production-ready hook into `Frameplay` and update `TUI`.

**Sample footage for all tests:** `C:\Users\iceon\Documents\GitHub\Frameplay\test_sample.mp4` (real Figma motion capture). Keep `Frameplay` (`C#` `Program.cs`/`TuiApp.cs`/`Providers/*`) running on current `frame_extractor.py` until TEG is validated.

---

## Phase 0: Freeze Host

- No changes to `Program.cs:337` `RunAsync`/`RunJsonAsync`, `TuiApp.cs:62`, `ConfigStore.cs:11`, `Providers/*`, `tui/src/engine.ts:13`, or `CLI` flags (`--fps`, `--model`, etc.).
- New module is isolated per `prompt.md:11`: no `provider SDK`, `network`, `LLM`, `scene_context`, `CLI` args, `global logging`, `sys.exit`, or project layout assumptions.

---

## Phase 1: Build TEG Module (Isolated)

**Deliverable:** One importable module `temporal_evidence_graph.py` (small package only if private helpers require it) per `prompt.md:17`:

```python
from pathlib import Path
from temporal_evidence_graph import TemporalEvidenceGraphAnalyzer, AnalysisConfig

result = TemporalEvidenceGraphAnalyzer(
    AnalysisConfig(coarse_samples_per_second=4.0, deterministic=True)
).analyze(video_path=Path("test_sample.mp4"), asset_directory=Path("analysis/keyframes"))

graph = result.graph           # versioned dict 1.0.0
keyframes = result.keyframes   # [KeyframeAsset]
warnings = result.warnings     # [AnalysisWarning]
```

* **Types `prompt.md:39`:** `AnalysisConfig` / `AnalysisResult` / `KeyframeAsset{id,path,timestamp_s/actual_pts_s,roles,sha256,quality{blur,exposure,overall}}` / `AnalysisWarning{code,message,time_range}` / `TemporalEvidenceGraphError{VideoDecodeError,AssetWriteError,GraphValidationError}` — `Pydantic v2` or `dataclass`, no `env`/`print`/`global` `prompt.md:41`.
* **Graph `prompt.md:49`:** `schema_version/graph_id: teg_<video_hash>_<config_hash>`, `source{content_sha256/duration_s/display{width,height,rotation_degrees}/timing{vfr_detected,timebase: pts_normalized_seconds}}`, `assets[]`, `nodes[{shot,observation{visual_change_interval,mean_flow_magnitude,changed_area_fraction},event_candidate{visual_transition,claims[{observation,inference_candidate}]}}]`, `edges[{contains/precedes/overlaps/supported_by/derived_from/same_scene_group}]`, `coverage{analyzed_time_ranges,unavailable_time_ranges,warnings}`. Ship `Draft 2020-12` `schema.json` + strict validation, no dangling `evidence_refs` `prompt.md:49`.
* **Config `prompt.md:198` (validated, canonical in `graph` metadata):**
  `coarse_samples_per_second` (4.0 for web), `max_samples`, `analysis_max_dimension` (512 for web vs 384), `hard_cut_threshold`, `gradual_change_threshold`, `minimum_shot_duration_s` (0.3 to suppress UI hover/scroll splits), `keyframe_budget` (35), `keyframe_format` (`png`), `enable_optical_flow` (`true`, `farneback`), `rounding_decimals` (6), `deterministic` (true), `strict_validation` (true)
* **Deps `prompt.md:215`:** `Python 3.11+ PyAV OpenCV NumPy`, optional `scikit-image` `SSIM` fallback, `Pillow/jsonschema`/`Pydantic` allowed, `FFmpeg/ffprobe` local only. No `cloud/OCR/audio/embeddings/DB/CLI/provider SDK`.
* **Pipeline `prompt.md:139` (deterministic, PTS `prompt.md:121`, six decimals `prompt.md:122`):**
  1. **Probe/decode** `ffprobe` + `PyAV` `PTS` — `duration/display/rotation/VFR`, `actual_pts_s` per frame, warnings vs `VideoDecodeError` `prompt.md:140`
  2. **Coarse 4/s** at `512px` longest side — `hist/pHash/dHash/lum/entropy/edge` `prompt.md:148`, streaming decode, release full-res
  3. **Shots/groups** weighted `hist/hash/lum/edge` `local peak` + denser verify, `fade/dissolve` hysteresis `prompt.md:160`, `same_scene_group` = visual continuity only `prompt.md:164`
  4. **Adaptive/keyframes** densify around boundaries, `keyframe_budget` `anchors/stable/peak/checkpoints`, `blur Laplacian/exposure/pHash dedup` `prompt.md:174`, export deterministic `asset_directory` `sha256`
  5. **Motion/events** `diff/SSIM/hash/Farneback` `→ boxes/changed_area_fraction` `prompt.md:179` → `shot_boundary/gradual_transition/visual_transition/global_view_change/local_region_change/small_local_motion/stable_hold` `prompt.md:183`, omit weak direction

* **Determinism `prompt.md:219`:** sorted keys/stable separators, no wall-clock, sorted collections, seq IDs, rounding at boundary, seeded random, `byte-identical` canonical `JSON`.

---

## Phase 2: Test MP4 -> TEG (Sample Footage)

**Test inputs:** Keep `Frameplay` on `frame_extractor.py` for production. For `TEG`, test both **synthetic `OpenCV` clips** and **real `test_sample.mp4`**:

- `static` 2s — sparse anchors, no invented transitions
- `hard-cut` at 1.2s — boundary evidenced near timestamp
- `fade 0.8s` — one `gradual_transition`, not cut spam
- `moving rect` — `local_region_change` + keyframes, no UI label
- `VFR PTS fixture` — `timestamp_s`/`actual_pts_s` derive from `PTS`
- `test_sample.mp4` — real `Figma` 1080p, `~8-12s` — expect `~12-18` shots if animated, `gradual` for dissolves, `visual_transition` for panel motion

**Required tests `prompt.md:225` (module only, no LLM/C#):**
- static/hard-cut/fade/moving-rect/VFR as above
- `repeat byte-identical` — same bytes + config → identical `graph.json` canonical
- `schema` — `time ranges valid`, `unique IDs`, `confidence 0-1`, `stable ordering`, `no dangling evidence_refs`
- `asset write failure` — `AssetWriteError`, no graph with broken refs

Run `pytest` isolated. **Done when:** All 7 suites green on synthetic + `test_sample.mp4` yields valid `1.0.0` graph, `≤40` assets for `12s`, `sha256` matches, `coverage` correct, `106 frames` case from `Image 1` would become `~25-35` keyframes.

---

## Phase 3: Hook into Frameplay (Production)

- Replace `FrameExtractor.cs:54` `spawn python frame_extractor.py` with `spawn python -c "from temporal_evidence_graph import TemporalEvidenceGraphAnalyzer; r=...; print(json.dumps(r.graph))"` returning `graph + keyframes` (keep `C#` `Providers/*` `SYSTEM_PROMPT` `Program.cs:10` for `scene_context.md` synthesis).
- `headless --json` `Program.cs:287` now emits `{"type":"graph","graph":{...}}` + `assets` instead of `frames`; `tui/src/engine.ts:13` `resolveBackend` unchanged (still spawns `FRAMEPLAY_BACKEND --json`).
- Keep `--fps` as compat alias → `AnalysisConfig(coarse_samples_per_second=fps)`, deprecate after `TEG` stable. No `TUI` changes yet.

---

## Phase 4: TUI Changes (After TEG Prod)

- `ConfigStore.cs:11` persist `AnalysisConfig` hash in `graph_id`, `TuiApp.cs:62` add `Analysis` section (`coarse/FPS`, `budget`, `threshold` sliders) + `TEG` preview (`shots`, `event_candidate`, `warnings[]`) in collapsible `Logs` panel, `keyframe` gallery. `TS` `tui/src/index.tsx` mirrors.
- No `C#` changes before Phase 2 passes. `Frameplay` remains runnable throughout.

---

## File Map During Migration

- New: `temporal_evidence_graph.py` (+ optional `temporal_evidence_graph/schema.json`), `tests/test_teg_*.py`
- Keep until Phase 3: `frame_extractor.py`, `motion-parser.py` (reference), `initial.md`
- Sample: `test_sample.mp4` (not committed if large — keep locally at `C:\Users\iceon\Documents\GitHub\Frameplay\test_sample.mp4`)
