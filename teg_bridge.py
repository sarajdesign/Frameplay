"""
TEG bridge for Frameplay C# host.
Invoked as subprocess: python teg_bridge.py <video> --asset-dir <dir> [--fps N] [--budget N]
Outputs graph JSON to stdout (single JSON object).
Diagnostics to stderr.
"""
import sys
import json
import argparse
from pathlib import Path

def main():
    p = argparse.ArgumentParser(description="TEG bridge for Frameplay")
    p.add_argument("video_path", help="Path to MP4")
    p.add_argument("--asset-dir", dest="asset_dir", required=True, help="Directory for keyframe PNGs")
    p.add_argument("--fps", type=float, default=0.0, help="Coarse samples per second — 0 = native FPS (local full-granularity, LLM still only keyframes) | 4 = web default")
    p.add_argument("--budget", type=int, default=35, help="Keyframe budget")
    p.add_argument("--format", dest="fmt", default="png", choices=["png","jpeg"])
    args = p.parse_args()

    video = Path(args.video_path)
    asset_dir = Path(args.asset_dir)

    try:
        from temporal_evidence_graph import TemporalEvidenceGraphAnalyzer, AnalysisConfig
    except Exception as e:
        print(f"Failed to import TEG: {e}", file=sys.stderr)
        sys.exit(2)

    cfg = AnalysisConfig(
        coarse_samples_per_second=float(args.fps),
        keyframe_budget=int(args.budget),
        keyframe_format=args.fmt,
        deterministic=True,
        strict_validation=True,
    )

    try:
        analyzer = TemporalEvidenceGraphAnalyzer(cfg)
        result = analyzer.analyze(video, asset_dir)
    except Exception as e:
        print(f"TEG analyze failed: {e}", file=sys.stderr)
        import traceback
        traceback.print_exc(file=sys.stderr)
        sys.exit(1)

    # Emit graph to stdout as single JSON (compact, deterministic)
    # Include graph + asset list for C# convenience (graph already contains assets)
    payload = {
        "graph": result.graph,
        "warnings": [w.model_dump(mode="json") for w in result.warnings],
        "assets": [a.model_dump(mode="json") for a in result.keyframes],
    }
    json.dump(payload, sys.stdout, separators=(",", ":"), sort_keys=False)
    sys.stdout.flush()
    print(f"TEG done: {len(result.keyframes)} keyframes, {len(result.graph['nodes'])} nodes, graph_id {result.graph['graph_id']}", file=sys.stderr)

if __name__ == "__main__":
    main()
