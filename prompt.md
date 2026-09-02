# Build a self-contained Python module: MP4 to Temporal Evidence Graph

Implement **only one drop-in Python module** for an existing animation-context-generator application. The surrounding application already owns its CLI, configuration, provider integrations, prompts, and `scene_context.md` generation. Do not create or redesign application-level structure.

The module has one job:

```text
MP4 video -> deterministic Temporal Evidence Graph (TEG) JSON-compatible dict + optional keyframe image assets
```

Other scripts later provide this graph and selected images to Gemini, OpenAI, Anthropic, or another multimodal model. Do not import provider SDKs, make network calls, invoke an LLM, generate scene context, parse CLI arguments, configure global logging, or assume a project layout.

## Public integration contract

Create one importable module, such as `temporal_evidence_graph.py`, or a small package only if private helpers/models require it. Keep all implementation details private.

```python
from pathlib import Path
from temporal_evidence_graph import TemporalEvidenceGraphAnalyzer, AnalysisConfig

result = TemporalEvidenceGraphAnalyzer(
    AnalysisConfig(coarse_samples_per_second=3.0, deterministic=True)
).analyze(
    video_path=Path(\"capture.mp4\"),
    asset_directory=Path(\"analysis/keyframes\"),
)

graph = result.graph
keyframes = result.keyframes
warnings = result.warnings
```

A convenience `analyze_mp4_to_teg(video_path, asset_directory, config)` is fine. The result must be completely usable in memory. A `to_json()`/`write_json()` helper is optional, but the module must not require a particular output directory, create a cache directory silently, or write a graph file on its own.

Use typed public dataclasses or Pydantic v2 models:

- `AnalysisConfig`: validated settings with safe defaults.
- `AnalysisResult`: graph, keyframes, warnings, source/probe metadata.
- `KeyframeAsset`: stable ID, relative path, timestamp/PTS, roles, dimensions, SHA-256, quality.
- `AnalysisWarning`: code, message, optional time range, details.
- `TemporalEvidenceGraphError`, with `VideoDecodeError`, `AssetWriteError`, and `GraphValidationError`.

No application-specific imports, environment variables, mutable global state, output printing, `sys.exit`, or working-directory changes.

## Graph contract

Return one versioned, JSON-serializable graph that is an auditable evidence package, not a semantic scene description. Include source metadata and timing; sampled-frame feature summaries; shots and conservative visual-continuity groups; exported keyframes; visual-change/motion observations; event candidates; graph edges/evidence references; coverage and warnings.

Ship a JSON Schema Draft 2020-12 definition (package constant or schema file), validate every output, and reject dangling references.

```json
{
  \"schema_version\": \"1.0.0\",
  \"graph_id\": \"teg_<video_hash_prefix>_<config_hash_prefix>\",
  \"source\": {
    \"content_sha256\": \"...\",
    \"duration_s\": 12.34,
    \"display\": {\"width\": 1920, \"height\": 1080, \"rotation_degrees\": 0},
    \"timing\": {\"vfr_detected\": false, \"timebase\": \"pts_normalized_seconds\"}
  },
  \"assets\": [{
    \"id\": \"asset_kf_000001\",
    \"kind\": \"keyframe\",
    \"path\": \"kf_000001_000012340.png\",
    \"sha256\": \"...\",
    \"timestamp_s\": 1.234,
    \"actual_pts_s\": 1.233,
    \"roles\": [\"shot_start\", \"event_peak\"],
    \"quality\": {\"blur\": 0.92, \"exposure\": 0.98, \"overall\": 0.95}
  }],
  \"nodes\": [{
    \"id\": \"shot_0001\",
    \"type\": \"shot\",
    \"time\": {\"start_s\": 0.0, \"end_s\": 3.42},
    \"confidence\": 0.87,
    \"evidence_refs\": [\"obs_boundary_0001\", \"asset_kf_000001\"]
  }, {
    \"id\": \"obs_change_0003\",
    \"type\": \"observation\",
    \"observation_type\": \"visual_change_interval\",
    \"time\": {\"start_s\": 1.22, \"end_s\": 1.84},
    \"confidence\": 0.81,
    \"measurements\": {\"mean_flow_magnitude\": 3.7, \"dominant_flow_direction_deg\": 91.0, \"changed_area_fraction\": 0.36},
    \"evidence_refs\": [\"asset_kf_000004\", \"asset_kf_000005\"]
  }, {
    \"id\": \"event_0002\",
    \"type\": \"event_candidate\",
    \"event_kind\": \"visual_transition\",
    \"time\": {\"start_s\": 1.22, \"end_s\": 1.84},
    \"confidence\": 0.73,
    \"status\": \"observed_pattern\",
    \"claims\": [{
      \"kind\": \"observation\",
      \"text\": \"A contiguous region changes substantially while overall composition remains similar.\",
      \"confidence\": 0.78,
      \"evidence_refs\": [\"obs_change_0003\"]
    }, {
      \"kind\": \"inference_candidate\",
      \"text\": \"This may be a panel-like element moving downward.\",
      \"confidence\": 0.42,
      \"requires_visual_review\": true,
      \"evidence_refs\": [\"obs_change_0003\", \"asset_kf_000004\"]
    }],
    \"evidence_refs\": [\"obs_change_0003\"]
  }],
  \"edges\": [
    {\"from\": \"shot_0001\", \"to\": \"event_0002\", \"relation\": \"contains\"},
    {\"from\": \"event_0002\", \"to\": \"obs_change_0003\", \"relation\": \"supported_by\"}
  ],
  \"coverage\": {
    \"analyzed_time_ranges\": [{\"start_s\": 0.0, \"end_s\": 12.34}],
    \"unavailable_time_ranges\": [],
    \"warnings\": []
  }
}
```

Rules:

- Relations are limited to `contains`, `precedes`, `overlaps`, `supported_by`, `derived_from`, and `same_scene_group`.
- Use seconds normalized from first displayed frame and decoded presentation timestamps (PTS), never only `frame_index / FPS`.
- Round values to a documented precision, such as six decimals.
- IDs/assets/nodes/edges are stable and deterministically ordered.
- Asset paths are relative to supplied `asset_directory`.
- `confidence` is 0–1 detector/measurement reliability, not semantic certainty.
- Store compact feature summaries only, not full vectors/thumbnails.

## Evidence versus inference

Keep observation and interpretation strictly separate.

An observation is measured or conservatively visible: histogram distance rose, changed-area fraction is 0.36, visual change ran 1.22–1.84 s, or a region changed while broad composition was similar.

An inference candidate is explicitly provisional: “this may be a panel moving down.” It must be tagged `inference_candidate`, cite evidence, and is never promoted automatically. Do not assert button clicks, modals, menus, navigation, user intent, or UI semantics from classical vision signals. Every event and claim must cite actual assets and/or observation nodes.

## Pipeline

### 1. Probe and timestamp-aware decode

Use local `ffprobe` for metadata and PyAV for PTS-aware decoding/seeking. Capture duration, dimensions, rotation, codec, nominal/average FPS, and VFR indication. Apply display rotation before analysis/export. Do not rely only on OpenCV seeking for VFR input.

All frame records must retain requested timestamp and actual decoded PTS. If timing is unreliable, return a warning and lower affected confidence; raise `VideoDecodeError` when usable coverage cannot be established.

### 2. Coarse sampling

Sample by target time over the full video, default 2–4 samples/second, respecting configurable `max_samples`. Decode streamingly.

At a fixed analysis resolution (for example maximum 384px on the longest side), derive deterministic compact signals:

- normalized luminance and colour histograms;
- mean luminance and entropy;
- pHash or dHash;
- edge density/Sobel energy;
- grayscale frames held only as needed for motion analysis.

Release full-resolution frames unless selected for export.

### 3. Shots and conservative scene groups

Generate hard-cut candidates from weighted histogram, hash, luminance, and edge changes. Require a local peak and verify candidates with denser nearby sampling.

Detect fades/dissolves as sustained gradual-change intervals, not cascades of cuts. Use hysteresis and minimum duration so normal UI movement, scrolling, hover change, and cursor motion are not split into shots.

A scene group means only conservative visual continuity across adjacent shots; never infer a narrative scene. Preserve detector scores and ambiguity as observations/debug metadata.

### 4. Adaptive sampling and keyframes

Densify around boundaries and elevated change. Within a configurable budget select:

- start/end anchors per shot;
- central stable representatives;
- peak-change frames;
- start, quarter, half, three-quarter, and end checkpoints for sufficiently long gradual transitions.

Score blur using variance of Laplacian and exposure/clipping. Deduplicate near-identical images using pHash distance plus temporal separation, except when images prove transition progress. Export selected images only to the supplied asset directory using deterministic names; record hashes and metadata.

### 5. Motion/change and events

For neighboring adaptive samples calculate pixel/SSIM-like difference, histogram/hash distance, and optional optical flow (OpenCV Farneback or DIS). Derive coarse normalized changed-region boxes and changed-area fraction only when stable.

Group adjacent above-threshold samples into observations/events. Use this neutral taxonomy:

- `shot_boundary`
- `gradual_transition`
- `visual_transition`
- `global_view_change`
- `local_region_change`
- `small_local_motion`
- `stable_hold`

Each event needs interval, confidence, evidence, and uncertainties. For weak, multi-directional, or camera-like flow, omit direction rather than guess. Do not emit excessive stable holds.

## Configuration and dependencies

Expose at least:

```python
coarse_samples_per_second: float
max_samples: int
analysis_max_dimension: int
hard_cut_threshold: float
gradual_change_threshold: float
minimum_shot_duration_s: float
keyframe_budget: int
keyframe_format: Literal[\"png\", \"jpeg\"]
enable_optical_flow: bool
optical_flow_method: Literal[\"farneback\", \"dis\"]
rounding_decimals: int
deterministic: bool
strict_validation: bool
```

Validate values at construction. Serialize effective config canonically in graph metadata. The host owns caching; if you offer caching, require an explicit cache object/path and never create it implicitly.

Use Python 3.11+, PyAV, OpenCV, and NumPy. `scikit-image` may be optional for SSIM with a simpler fallback. Pillow and `jsonschema`/Pydantic are allowed. FFmpeg/ffprobe are local decoder/probe tools only. No cloud, OCR, audio analysis, embeddings, database, web server, telemetry, CLI framework, or provider SDK.

## Determinism and failures

Strict deterministic mode must produce byte-identical canonical graph JSON for identical video bytes, module/dependency versions, and effective config. Sort JSON keys/use stable separators, omit wall-clock data from semantic graph content, sort collections, use sequence-derived IDs, round only at graph boundaries, and seed/record any random operation.

Use typed exceptions or structured warnings for corrupt files, absent video streams, VFR/seek limitations, zero duration, frozen frames, strobing/compression noise, camera-like global motion, asset-write failure, and schema failure. Never return a graph that references missing assets. Never claim full coverage when sampling caps leave gaps.

## Required tests

Add only focused module tests; do not test LLMs or application integration:

- static clip: valid graph, sparse anchors, no invented transitions;
- hard-cut clip: evidence-backed boundary near known timestamp;
- fade/dissolve: one gradual interval, not cut spam;
- moving rectangle: local-change evidence and keyframes, no semantic UI label;
- irregular/VFR PTS fixture: timestamps derive from PTS;
- repeat execution: byte-identical canonical JSON;
- schema/property tests: valid time ranges, unique IDs, confidence bounds, stable ordering, no dangling evidence refs;
- asset write failure: no successful graph with broken references.

Inspect the existing codebase only for import/style conventions. Add one isolated, well-tested module with minimal dependencies and no unrelated changes.
