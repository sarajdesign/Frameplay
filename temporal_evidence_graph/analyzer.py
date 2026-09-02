"""Graph assembly + validation — final stage (Analyzer)"""
from __future__ import annotations

import hashlib
import json
from pathlib import Path
from typing import List, Optional, Tuple

from .exceptions import GraphValidationError, VideoDecodeError
from .models import AnalysisConfig, AnalysisResult, AnalysisWarning, KeyframeAsset, SourceMeta, DisplayInfo, TimingInfo
from .pipeline import (
    VideoProbe, probe_video, sample_coarse_frames,
    detect_shots_and_groups, select_and_export_keyframes,
    detect_motion_and_events, Observation, EventCandidate
)

# ──────────────────────────────────────────────────────────────
# Helpers
# ──────────────────────────────────────────────────────────────

def _round(v: float, d: int) -> float:
    return float(round(float(v), d))

def _canonical(obj: dict) -> str:
    return json.dumps(obj, sort_keys=True, separators=(",", ":"))

def _load_schema() -> dict:
    import json as _j
    from pathlib import Path as _P
    p = _P(__file__).with_name("schema.json")
    return _j.loads(p.read_text(encoding="utf-8"))

def _validate_graph(graph: dict, strict: bool) -> None:
    # jsonschema Draft 2020-12
    if strict:
        try:
            import jsonschema  # type: ignore
            schema = _load_schema()
            # jsonschema validates Draft 2020-12 via default
            jsonschema.validate(instance=graph, schema=schema)
        except ImportError as exc:
            raise GraphValidationError(f"jsonschema required for strict validation: {exc}") from exc
        except Exception as exc:  # jsonschema.ValidationError
            raise GraphValidationError(f"Graph failed schema validation: {exc}", details={"error": str(exc)}) from exc
    # additional deterministic checks regardless of strict
    # unique IDs
    asset_ids = [a["id"] for a in graph.get("assets", [])]
    node_ids = [n["id"] for n in graph.get("nodes", [])]
    if len(asset_ids) != len(set(asset_ids)):
        raise GraphValidationError("Duplicate asset IDs")
    if len(node_ids) != len(set(node_ids)):
        raise GraphValidationError("Duplicate node IDs")
    # confidence bounds
    for n in graph.get("nodes", []):
        c = n.get("confidence")
        if c is not None and not (0 <= c <= 1):
            raise GraphValidationError(f"Confidence out of bounds in node {n['id']}: {c}")
        if n.get("type") == "event_candidate":
            for cl in n.get("claims", []):
                if not (0 <= cl.get("confidence", 0) <= 1):
                    raise GraphValidationError(f"Claim confidence out of bounds in {n['id']}")
    # time ranges valid
    for n in graph.get("nodes", []):
        t = n.get("time", {})
        if t and t.get("end_s", 0) < t.get("start_s", 0) - 1e-9:
            raise GraphValidationError(f"Invalid time range in {n['id']}")
    for r in graph.get("coverage", {}).get("analyzed_time_ranges", []):
        if r["end_s"] < r["start_s"] - 1e-9:
            raise GraphValidationError("Invalid analyzed_time_ranges")
    # dangling evidence_refs
    all_ids = set(asset_ids) | set(node_ids)
    for n in graph.get("nodes", []):
        for ref in n.get("evidence_refs", []):
            if ref not in all_ids:
                raise GraphValidationError(f"Dangling evidence_ref in {n['id']}: {ref} not in assets/nodes")
        for cl in n.get("claims", []):
            for ref in cl.get("evidence_refs", []):
                if ref not in all_ids:
                    raise GraphValidationError(f"Dangling claim evidence_ref in {n['id']}: {ref}")
    for e in graph.get("edges", []):
        if e["from"] not in all_ids:
            raise GraphValidationError(f"Dangling edge from {e['from']}")
        if e["to"] not in all_ids:
            raise GraphValidationError(f"Dangling edge to {e['to']}")

# ──────────────────────────────────────────────────────────────
# Analyzer
# ──────────────────────────────────────────────────────────────

class TemporalEvidenceGraphAnalyzer:
    """One-shot MP4 -> TEG. Host owns asset_directory lifecycle."""

    def __init__(self, config: Optional[AnalysisConfig] = None):
        self.config = config or AnalysisConfig()

    def analyze(self, video_path: Path, asset_directory: Path) -> AnalysisResult:
        video_path = Path(video_path)
        asset_directory = Path(asset_directory)
        d = int(self.config.rounding_decimals)

        # Stage 1: probe (once, native PTS)
        probe, w_probe = probe_video(video_path)
        passes = int(getattr(self.config, "teg_passes", 2))
        passes = max(1, min(5, passes))
        coarse = None
        shots = groups = boundaries = None
        w_coarse_all = []
        w_shots_all = []
        w_motion_all = []
        # Iterative passes: Pass 1 global (4/s overview when native would be too dense for initial), Pass 2+ dense native around Pass 1 boundaries
        # If native (0) is requested, Pass 1 still uses 4/s for global overview, Pass 2 uses native for dense verification — this gives true multi-granular evidence seeking
        for pi in range(passes):
            if pi == 0:
                # Pass 1: 4/s overview (or native if explicitly requested and passes==1)
                # When passes>=2, force Pass 1 to 4/s for global overview even if config is native
                cfg_pass1 = self.config.model_copy(update={"coarse_samples_per_second": 4.0}) if passes >= 2 and self.config.coarse_samples_per_second == 0 else self.config
                coarse, w_coarse = sample_coarse_frames(video_path, probe, cfg_pass1)
                w_coarse_all.extend(w_coarse)
            else:
                # Pass 2+: denser native around previous boundaries
                # Keep all Pass 1 coarses and add denser windows ±0.2s around each previous boundary/event
                prev_boundaries = boundaries or []
                prev_events = events if 'events' in locals() else []
                # Collect window centers
                centers = []
                for b in prev_boundaries:
                    centers.append(b.timestamp_s)
                for ev in prev_events:
                    # Only for significant events (not stable)
                    if getattr(ev, "event_kind", "") not in ("stable_hold",):
                        centers.append((ev.start_s + ev.end_s)/2)
                # Generate denser targets around centers and re-sample
                # Instead of resampling whole video, we add extra coarse samples at those windows
                # We do this by sampling at native and then merging
                coarse_dense, w_dense = sample_coarse_frames(video_path, probe, self.config)  # native
                # Merge: keep all Pass 1 coarses plus those dense coarses that fall within windows
                # For determinism, take dense coarses within ±0.25s of any center
                window = 0.25
                extra = [c for c in coarse_dense if any(abs(c.timestamp_s - ctr) <= window for ctr in centers)]
                # Merge and dedup by timestamp ±0.01
                merged = {round(c.timestamp_s, 6): c for c in coarse}
                for c in extra:
                    key = round(c.timestamp_s, 6)
                    if key not in merged:
                        merged[key] = c
                coarse = sorted(merged.values(), key=lambda x: x.timestamp_s)
                # Re-index deterministically
                for new_i, c in enumerate(sorted(coarse, key=lambda x: x.timestamp_s)):
                    c.index = new_i
                w_coarse_all.extend(w_dense)
                # Add warning about denser pass
                w_coarse_all.append(AnalysisWarning(code="TEG_PASS_DENSER", message=f"Pass {pi+1}/{passes} added {len(extra)} denser coarses around {len(centers)} centers", details={"added": len(extra)}))
            # Stage 3: shots (each pass refines)
            shots, groups, boundaries, w_shots = detect_shots_and_groups(coarse, probe, self.config)
            w_shots_all.extend(w_shots)
            # Stage 5: motion/events (use empty assets for intermediate passes, final assets after Stage 4)
            # For intermediate passes, use empty assets to avoid needing keyframes yet
            tmp_assets = [] if pi < passes - 1 else None  # will be filled after Stage 4 for final pass
            # For final pass, we need assets, so we will run Stage 4 after loop
            if pi < passes - 1:
                # Intermediate motion with no assets (evidence will be coarse only)
                observations, events, w_motion = detect_motion_and_events(coarse, shots, boundaries, [], probe, self.config)
                w_motion_all.extend(w_motion)
            else:
                # Final pass will be done after Stage 4, so break and do Stage 4 next
                pass
        # After passes, do final Stage 4 and Stage 5 with assets
        # Stage 4: keyframes (exports) — single split after all passes
        assets, w_assets = select_and_export_keyframes(video_path, probe, coarse, shots, boundaries, asset_directory, self.config)
        # Stage 5: final motion/events with real assets
        observations, events, w_motion = detect_motion_and_events(coarse, shots, boundaries, assets, probe, self.config)
        w_motion_all.extend(w_motion)
        # Consolidate warnings
        w_coarse = w_coarse_all
        w_shots = w_shots_all
        w_motion = w_motion_all

        # Coverage audit — guarantee every event/observation has a keyframe within ±0.05s, up to hard limit
        # Soft cap (40) may have dropped a stable, but events must be covered
        try:
            from .pipeline import _decode_frame_at, _phash, _dhash, _variance_of_laplacian, _exposure_score
            import cv2
            hard = int(getattr(self.config, "hard_keyframe_limit", 100))
            # Build quick lookup
            def _has_asset(start: float, end: float) -> bool:
                return any(start - 0.05 <= a.timestamp_s <= end + 0.05 for a in assets)
            # Collect uncovered intervals (prefer events over observations)
            uncovered = []
            for evt in events:
                if not _has_asset(evt.start_s, evt.end_s):
                    uncovered.append((evt.start_s, evt.end_s, f"event:{evt.id}"))
            for obs in observations:
                if not _has_asset(obs.start_s, obs.end_s):
                    # Only add if not already covered by an event at same time
                    if not any(abs((obs.start_s+obs.end_s)/2 - (u[0]+u[1])/2) < 0.05 for u in uncovered):
                        uncovered.append((obs.start_s, obs.end_s, f"obs:{obs.id}"))
            # 0 hard means disabled (no cap)
            if uncovered and (hard == 0 or len(assets) < hard):
                # Prioritize by event significance (shot_boundary/gradual > local > stable)
                kind_prio = {"shot_boundary":0, "gradual_transition":0, "visual_transition":1, "global_view_change":1, "local_region_change":1, "small_local_motion":2, "stable_hold":3}
                # Map uncovered to kind via events/obs
                def _kind_of(u):
                    tag = u[2]
                    if tag.startswith("event:"):
                        eid = tag.split(":",1)[1]
                        for e in events:
                            if e.id == eid:
                                return kind_prio.get(e.event_kind, 2)
                    else:
                        oid = tag.split(":",1)[1]
                        for o in observations:
                            if o.id == oid:
                                # stable is 3, others 1
                                return 3 if o.observation_type=="stable_interval" else 1
                    return 2
                uncovered.sort(key=lambda u: (_kind_of(u), u[0]))
                added = 0
                for (s, e, tag) in uncovered:
                    if hard > 0 and len(assets) >= hard:
                        w_assets.append(AnalysisWarning(code="HARD_CAP", message=f"Hard limit {hard} reached; {len(uncovered)-added} uncovered intervals remain without keyframe", details={"hard": hard}))
                        break
                    mid = (s+e)/2
                    # Avoid duplicate near existing asset
                    if any(abs(a.timestamp_s - mid) < 0.03 for a in assets):
                        continue
                    try:
                        img, ts, actual, pts = _decode_frame_at(video_path, probe, mid)
                        gray = cv2.cvtColor(img, cv2.COLOR_RGB2GRAY) if img.ndim==3 else img
                        ph = _phash(gray); dh = _dhash(gray)
                        blur = _variance_of_laplacian(gray); exposure = _exposure_score(gray)
                        # Deduplicate via pHash vs existing assets' gray (approx via phash)
                        # If very close to existing asset (<8 ham) and dt<0.5, skip unless it's a gradual/event interval
                        ham_close = False
                        for a in assets:
                            # We don't have stored phash for assets, recompute quickly from file? Instead use timestamp proximity already checked
                            pass
                        # Export
                        import hashlib
                        from .models import KeyframeAsset, QualityMetrics
                        seq = len(assets)+1
                        fname = f"kf_{seq:06d}_{int(round(ts*1000)):010d}.png"
                        fpath = asset_directory / fname
                        bgr = cv2.cvtColor(img, cv2.COLOR_RGB2BGR) if img.ndim==3 else img
                        if not cv2.imwrite(str(fpath), bgr):
                            raise IOError(f"cv2.imwrite failed {fpath}")
                        sha = hashlib.sha256(fpath.read_bytes()).hexdigest()
                        overall = 0.6*blur + 0.4*exposure
                        asset = KeyframeAsset(
                            id=f"asset_kf_{seq:06d}",
                            kind="keyframe",
                            path=str(fname),
                            sha256=sha,
                            timestamp_s=float(round(ts,6)),
                            actual_pts_s=float(round(actual,6)),
                            roles=["event_peak"],
                            width=int(img.shape[1]),
                            height=int(img.shape[0]),
                            quality=QualityMetrics(blur=float(blur), exposure=float(exposure), overall=float(overall)),
                        )
                        assets.append(asset)
                        # Also attach this new asset to the uncovered event/obs so graph evidence is correct
                        tag_kind, tag_id = tag.split(":",1)
                        if tag_kind == "event":
                            for evt in events:
                                if evt.id == tag_id and asset.id not in evt.evidence_refs:
                                    # Keep obs ref, add asset
                                    evt.evidence_refs.append(asset.id)
                                    # Also add to its claim inference
                                    if evt.claims and len(evt.claims)>=2 and asset.id not in evt.claims[1].evidence_refs:
                                        evt.claims[1].evidence_refs.append(asset.id)
                        else:
                            for obs in observations:
                                if obs.id == tag_id and asset.id not in obs.evidence_refs:
                                    obs.evidence_refs.append(asset.id)
                        added += 1
                    except Exception as exc:
                        w_assets.append(AnalysisWarning(code="COVERAGE_ADD_FAILED", message=f"Failed to add covering keyframe at {mid:.3f}s: {exc}"))
                if added>0:
                    w_assets.append(AnalysisWarning(code="COVERAGE_ADDED", message=f"Added {added} event-covering keyframes to ensure every event has a keyframe (soft {self.config.keyframe_budget} → {len(assets)} ≤ hard {hard})", details={"added": added}))
                # Keep deterministic order by timestamp for graph (ids already sequential by creation, but sort for coverage check)
                assets.sort(key=lambda a: (a.timestamp_s, a.id))
        except Exception as exc:
            w_assets.append(AnalysisWarning(code="COVERAGE_AUDIT_FAILED", message=f"Coverage audit failed: {exc}"))

        warnings: List[AnalysisWarning] = []
        warnings.extend(w_probe); warnings.extend(w_coarse); warnings.extend(w_shots); warnings.extend(w_assets); warnings.extend(w_motion)

        # Build graph
        graph_id = f"teg_{probe.content_sha256[:12]}_{self.config.config_hash()[:8]}"
        # source
        source = {
            "content_sha256": probe.content_sha256,
            "duration_s": _round(probe.duration_s, d),
            "display": {
                "width": int(probe.display_width),
                "height": int(probe.display_height),
                "rotation_degrees": int(probe.rotation_degrees),
            },
            "timing": {
                "vfr_detected": bool(probe.vfr_detected),
                "timebase": "pts_normalized_seconds",
            },
        }
        # assets: sorted, rounded
        asset_dicts = []
        for a in sorted(assets, key=lambda x: x.id):
            asset_dicts.append({
                "id": a.id,
                "kind": a.kind,
                "path": a.path,
                "sha256": a.sha256,
                "timestamp_s": _round(a.timestamp_s, d),
                "actual_pts_s": _round(a.actual_pts_s, d),
                "roles": sorted(a.roles),
                "width": int(a.width),
                "height": int(a.height),
                "quality": {
                    "blur": _round(a.quality.blur, 4),
                    "exposure": _round(a.quality.exposure, 4),
                    "overall": _round(a.quality.overall, 4),
                },
            })
        # nodes: shots + observations + events, sorted by time then id
        nodes = []
        # shots
        for sh in sorted(shots, key=lambda s: (s.start_s, s.id)):
            # evidence: observations that lie within shot + nearest assets
            ev = []
            for obs in observations:
                # if obs interval overlaps shot
                if not (obs.end_s < sh.start_s - 1e-9 or obs.start_s > sh.end_s + 1e-9):
                    ev.append(obs.id)
                    if len(ev) >= 2:
                        break
            if not ev:
                # fallback to first obs or asset
                if observations:
                    ev = [observations[0].id]
                elif asset_dicts:
                    ev = [asset_dicts[0]["id"]]
                else:
                    ev = []
            # ensure at least one asset ref if available and not already
            asset_refs = [a["id"] for a in asset_dicts if sh.start_s - 0.05 <= a["timestamp_s"] <= sh.end_s + 0.05]
            if asset_refs:
                for aid in asset_refs[:1]:
                    if aid not in ev:
                        ev.append(aid)
            if not ev:
                # last resort: keep something to satisfy schema minItems 1
                ev = [f"shot_{sh.index+1:04d}"]  # will be dangling, so use asset if any else skip
                # but we must not produce dangling; if no assets and no obs, we cannot satisfy schema
                # In that case, skip node creation? For now, ensure at least one asset exists; Stage 4 always produces >=2 for non-empty video
                # So this fallback should not happen
                if asset_dicts:
                    ev = [asset_dicts[0]["id"]]
                elif observations:
                    ev = [observations[0].id]
                else:
                    # create self-ref not dangling? We must have at least one evidence_ref that exists — use shot itself is not allowed (not in all_ids yet)
                    # So we will keep empty and let validation handle? Instead we skip adding this shot node if no evidence (should not happen)
                    ev = []
            # if still empty, we need to ensure schema passes — create a dummy self evidence not dangling by referencing first asset after we know assets exist
            # For now, if ev empty and asset_dicts empty, we cannot satisfy schema; raise
            if not ev:
                raise GraphValidationError(f"Shot {sh.id} has no evidence_refs and no assets/observations available")
            nodes.append({
                "id": sh.id,
                "type": "shot",
                "time": {"start_s": _round(sh.start_s, d), "end_s": _round(sh.end_s, d)},
                "confidence": _round(sh.confidence, 3),
                "evidence_refs": ev[:3],  # limit
            })
        # observations
        for obs in sorted(observations, key=lambda o: (o.start_s, o.id)):
            # measurements: already rounded, but re-round per graph decimals
            meas = {}
            if "mean_flow_magnitude" in obs.measurements:
                meas["mean_flow_magnitude"] = _round(obs.measurements["mean_flow_magnitude"], 3)
            if "dominant_flow_direction_deg" in obs.measurements:
                meas["dominant_flow_direction_deg"] = _round(obs.measurements["dominant_flow_direction_deg"], 1)
            meas["changed_area_fraction"] = _round(obs.measurements.get("changed_area_fraction", 0.0), 4)
            if "boxes" in obs.measurements and obs.measurements["boxes"]:
                # boxes are normalized, round to 4 decimals
                meas["boxes"] = [[_round(v, 4) for v in box] for box in obs.measurements["boxes"]]
            nodes.append({
                "id": obs.id,
                "type": "observation",
                "observation_type": obs.observation_type,
                "time": {"start_s": _round(obs.start_s, d), "end_s": _round(obs.end_s, d)},
                "confidence": _round(obs.confidence, 3),
                "measurements": meas,
                "evidence_refs": obs.evidence_refs,
            })
        # events
        for evt in sorted(events, key=lambda e: (e.start_s, e.id)):
            claims = []
            for cl in evt.claims:
                claims.append({
                    "kind": cl.kind,
                    "text": cl.text,
                    "confidence": _round(cl.confidence, 3),
                    "requires_visual_review": bool(cl.requires_visual_review),
                    "evidence_refs": cl.evidence_refs,
                })
            nodes.append({
                "id": evt.id,
                "type": "event_candidate",
                "event_kind": evt.event_kind,
                "time": {"start_s": _round(evt.start_s, d), "end_s": _round(evt.end_s, d)},
                "confidence": _round(evt.confidence, 3),
                "status": evt.status,
                "claims": claims,
                "evidence_refs": evt.evidence_refs,
            })

        # deterministic node ordering: shot < observation < event_candidate, then time, then id
        type_order = {"shot": 0, "observation": 1, "event_candidate": 2}
        nodes.sort(key=lambda n: (type_order.get(n["type"], 3), n["time"]["start_s"], n["id"]))

        # edges: contains, precedes, supported_by, same_scene_group, overlaps, derived_from
        edges = []
        # shot precedes next shot
        shot_ids_sorted = [n["id"] for n in nodes if n["type"] == "shot"]
        for i in range(len(shot_ids_sorted) - 1):
            edges.append({"from": shot_ids_sorted[i], "to": shot_ids_sorted[i + 1], "relation": "precedes"})
        # shot contains event / observation where time inside shot
        for sh in shots:
            sh_node_id = sh.id
            for evt in events:
                if sh.start_s - 1e-9 <= evt.start_s and evt.end_s <= sh.end_s + 1e-9:
                    edges.append({"from": sh_node_id, "to": evt.id, "relation": "contains"})
            for obs in observations:
                if sh.start_s - 1e-9 <= obs.start_s and obs.end_s <= sh.end_s + 1e-9:
                    edges.append({"from": sh_node_id, "to": obs.id, "relation": "contains"})
        # event supported_by observation (already via evidence_refs)
        for evt in events:
            for ref in evt.evidence_refs:
                if ref.startswith("obs_"):
                    edges.append({"from": evt.id, "to": ref, "relation": "supported_by"})
        # observation derived_from asset (via evidence_refs)
        for obs in observations:
            for ref in obs.evidence_refs:
                if ref.startswith("asset_"):
                    edges.append({"from": obs.id, "to": ref, "relation": "derived_from"})
        # shot derived_from asset (precedence)
        for sh in [n for n in nodes if n["type"] == "shot"]:
            for ref in sh.get("evidence_refs", []):
                if ref.startswith("asset_"):
                    edges.append({"from": sh["id"], "to": ref, "relation": "derived_from"})
                    break
        # same_scene_group: for each SceneGroup, connect consecutive shots in same group
        for grp in groups:
            sids = grp.shot_ids
            for i in range(len(sids) - 1):
                edges.append({"from": sids[i], "to": sids[i + 1], "relation": "same_scene_group"})
        # overlaps: for nodes that overlap but not contained (interval overlap)
        # simple: for any two nodes of same type that overlap (start < other.end and end > other.start) and not contains, add overlaps edge once
        # limit to avoid explosion: only for events/observations within same shot
        # We'll add for events that overlap
        all_nodes_by_time = sorted([n for n in nodes if n["type"] in ("observation", "event_candidate")], key=lambda x: x["time"]["start_s"])
        for i in range(len(all_nodes_by_time)):
            for j in range(i + 1, len(all_nodes_by_time)):
                a = all_nodes_by_time[i]; b = all_nodes_by_time[j]
                if a["time"]["end_s"] <= b["time"]["start_s"] + 1e-9:
                    break
                # overlap if not contains
                a_contains_b = a["time"]["start_s"] <= b["time"]["start_s"] and a["time"]["end_s"] >= b["time"]["end_s"]
                b_contains_a = b["time"]["start_s"] <= a["time"]["start_s"] and b["time"]["end_s"] >= a["time"]["end_s"]
                if not a_contains_b and not b_contains_a and a["time"]["start_s"] < b["time"]["end_s"] and b["time"]["start_s"] < a["time"]["end_s"]:
                    # check not already contains edge
                    if not any(e["from"] == a["id"] and e["to"] == b["id"] for e in edges):
                        edges.append({"from": a["id"], "to": b["id"], "relation": "overlaps"})
        # deterministic edge ordering
        edges.sort(key=lambda e: (e["from"], e["to"], e["relation"]))

        # coverage
        analyzed = [{"start_s": _round(0.0, d), "end_s": _round(probe.duration_s, d)}]
        coverage_warnings = []
        for w in warnings:
            item = {"code": w.code, "message": w.message}
            if w.time_range is not None:
                item["time_range"] = {"start_s": _round(w.time_range.start_s, d), "end_s": _round(w.time_range.end_s, d)}
            if w.details:
                item["details"] = w.details
            coverage_warnings.append(item)
        coverage = {
            "analyzed_time_ranges": analyzed,
            "unavailable_time_ranges": [],
            "warnings": coverage_warnings,
        }

        graph = {
            "schema_version": "1.0.0",
            "graph_id": graph_id,
            "source": source,
            "assets": asset_dicts,
            "nodes": nodes,
            "edges": edges,
            "coverage": coverage,
        }

        # validate
        _validate_graph(graph, self.config.strict_validation)

        # source meta and effective config
        source_meta = SourceMeta(
            content_sha256=probe.content_sha256,
            duration_s=float(probe.duration_s),
            display=DisplayInfo(width=int(probe.display_width), height=int(probe.display_height), rotation_degrees=int(probe.rotation_degrees)),
            timing=TimingInfo(vfr_detected=bool(probe.vfr_detected), timebase="pts_normalized_seconds"),
        )
        effective = self.config.model_dump(mode="json")

        return AnalysisResult(
            graph=graph,
            keyframes=assets,
            warnings=warnings,
            source_meta=source_meta,
            effective_config=effective,
        )

def analyze_mp4_to_teg(video_path: Path, asset_directory: Path, config: Optional[AnalysisConfig] = None) -> AnalysisResult:
    """Convenience wrapper."""
    analyzer = TemporalEvidenceGraphAnalyzer(config or AnalysisConfig())
    return analyzer.analyze(video_path, asset_directory)
