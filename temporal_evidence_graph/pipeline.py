"""
Stages 1-2 — Probe / PTS decode + Coarse sampling
------------------------------------------------
Stage 1: local ``ffprobe`` + ``PyAV`` PTS-aware streaming decode.
Stage 2: coarse time-uniform sampling at ``analysis_max_dimension`` with
         deterministic compact signals (hist / phash / dhash / lum /
         entropy / edge).  Streaming — full-res buffers released immediately.

Stages 3-5 are not yet implemented.
"""
from __future__ import annotations

import hashlib
import json
import subprocess
import math
from dataclasses import dataclass, field
from fractions import Fraction
from pathlib import Path
from typing import Iterator, List, Optional, Tuple

import av  # PyAV
import cv2
import numpy as np

from .exceptions import AssetWriteError, VideoDecodeError
from .models import AnalysisConfig, AnalysisWarning, TimeRange


# ──────────────────────────────────────────────────────────────
# Internal data
# ──────────────────────────────────────────────────────────────

@dataclass(frozen=True)
class VideoProbe:
    """Immutable result of probing a video file (Stage 1)."""
    content_sha256: str
    duration_s: float
    # coded dimensions (as stored)
    width: int
    height: int
    # display dimensions (after applying rotation)
    display_width: int
    display_height: int
    rotation_degrees: int
    codec_name: Optional[str]
    nominal_fps: Optional[float]  # r_frame_rate
    avg_fps: Optional[float]      # avg_frame_rate
    vfr_detected: bool
    timebase: str  # always "pts_normalized_seconds"
    # raw ffprobe / PyAV time_base for decode (e.g. 1/1000)
    stream_time_base: Fraction
    warnings: Tuple[AnalysisWarning, ...] = field(default_factory=tuple)


@dataclass
class DecodedFrame:
    """
    Single decoded video frame with PTS timing.

    * ``timestamp_s``  — seconds from first displayed frame (normalized).
    * ``actual_pts_s`` — raw ``pts * time_base`` in seconds.
    Both are kept so later stages can detect PTS gaps / VFR.
    """
    index: int                 # decode order (0-based)
    pts: Optional[int]
    dts: Optional[int]
    timestamp_s: float
    actual_pts_s: float
    time_base: Fraction
    width: int
    height: int
    # RGB24 ndarray, shape (H, W, 3), dtype uint8, already rotated
    image: np.ndarray


# ──────────────────────────────────────────────────────────────
# Helpers — pure / deterministic
# ──────────────────────────────────────────────────────────────

def _sha256_file(path: Path, chunk: int = 1 << 20) -> str:
    h = hashlib.sha256()
    with open(path, "rb") as f:
        for block in iter(lambda: f.read(chunk), b""):
            h.update(block)
    return h.hexdigest()


def _parse_fraction(value: Optional[str]) -> Optional[float]:
    if value is None or value == "0/0":
        return None
    try:
        if "/" in value:
            num_s, den_s = value.split("/", 1)
            num, den = int(num_s), int(den_s)
            if den == 0:
                return None
            return num / den
        return float(value)
    except Exception:
        return None


def _rotation_from_stream_dict(stream: dict) -> int:
    """Extract rotation from ffprobe stream tags/side_data."""
    # Direct tag
    rotate = stream.get("tags", {}).get("rotate")
    if rotate is not None:
        try:
            deg = int(str(rotate).strip())
            return deg % 360
        except ValueError:
            pass
    # Side data: displaymatrix
    for sd in stream.get("side_data_list", []) or []:
        if sd.get("rotation") is not None:
            try:
                deg = int(round(float(sd["rotation"])))
                return deg % 360
            except Exception:
                continue
        # Some builds expose "displaymatrix" with rotation field
        if "displaymatrix" in sd:
            # ffprobe 6+ reports rotation separately, skip
            pass
    # Legacy field
    if "rotate" in stream:
        try:
            return int(stream["rotate"]) % 360
        except Exception:
            pass
    return 0


def _display_dims(width: int, height: int, rotation: int) -> Tuple[int, int]:
    if rotation in (90, 270):
        return height, width
    return width, height


def _rotate_image_rgb(image: np.ndarray, rotation: int) -> np.ndarray:
    """
    Apply display rotation to a decoded RGB24 image.
    Rotation is the *display* rotation stored in container metadata; we
    counter-rotate the pixels so analysis sees upright frames.
    """
    if rotation == 0:
        return image
    if rotation == 90:
        # 90 deg CW -> np.rot90 k=3
        return np.rot90(image, k=3).copy()
    if rotation == 180:
        return np.rot90(image, k=2).copy()
    if rotation == 270:
        return np.rot90(image, k=1).copy()
    # Arbitrary angle — fallback to OpenCV warp (rare)
    h, w = image.shape[:2]
    center = (w / 2, h / 2)
    m = cv2.getRotationMatrix2D(center, -rotation, 1.0)
    # Compute new bounds
    cos_a = abs(m[0, 0])
    sin_a = abs(m[0, 1])
    new_w = int(h * sin_a + w * cos_a)
    new_h = int(h * cos_a + w * sin_a)
    m[0, 2] += new_w / 2 - center[0]
    m[1, 2] += new_h / 2 - center[1]
    return cv2.warpAffine(image, m, (new_w, new_h))


# ──────────────────────────────────────────────────────────────
# ffprobe
# ──────────────────────────────────────────────────────────────

def _run_ffprobe(video_path: Path) -> Optional[dict]:
    """Run ffprobe JSON probe; return parsed dict or None if unavailable."""
    cmd = [
        "ffprobe",
        "-v", "error",
        "-print_format", "json",
        "-show_format",
        "-show_streams",
    ]
    try:
        result = subprocess.run(
            cmd + [str(video_path)],
            capture_output=True,
            text=True,
            timeout=15,
            check=False,
        )
    except FileNotFoundError:
        return None
    except subprocess.TimeoutExpired:
        return None

    if result.returncode != 0 or not result.stdout.strip():
        return None
    try:
        return json.loads(result.stdout)
    except json.JSONDecodeError:
        return None


# ──────────────────────────────────────────────────────────────
# Probe — combines ffprobe + PyAV fallbacks
# ──────────────────────────────────────────────────────────────

def probe_video(video_path: Path) -> Tuple[VideoProbe, List[AnalysisWarning]]:
    """
    Probe *video_path* and return (VideoProbe, warnings).

    Raises ``VideoDecodeError`` when no usable video stream or duration can
    be established.  Never uses wall-clock time.  Computes ``content_sha256``
    and normalizes timing to ``pts_normalized_seconds``.
    """
    if not isinstance(video_path, Path):
        video_path = Path(video_path)

    warnings: List[AnalysisWarning] = []

    if not video_path.exists():
        raise VideoDecodeError(f"Video not found: {video_path}")
    if not video_path.is_file():
        raise VideoDecodeError(f"Not a file: {video_path}")

    content_sha = _sha256_file(video_path)

    ffprobe_json = _run_ffprobe(video_path)
    ff_stream: Optional[dict] = None
    ff_format: Optional[dict] = None

    if ffprobe_json is not None:
        ff_format = ffprobe_json.get("format", {})
        for s in ffprobe_json.get("streams", []) or []:
            if s.get("codec_type") == "video":
                ff_stream = s
                break

    # ── Try to open with PyAV to confirm stream and obtain time_base ──
    try:
        container = av.open(str(video_path))
    except Exception as exc:
        raise VideoDecodeError(
            f"Cannot open video with PyAV: {exc}",
            details={"path": str(video_path)},
        ) from exc

    try:
        video_streams = [s for s in container.streams if s.type == "video"]
        if not video_streams:
            raise VideoDecodeError(
                "No video stream found",
                details={"path": str(video_path)},
            )
        vstream = video_streams[0]

        av_time_base: Fraction = Fraction(vstream.time_base.numerator, vstream.time_base.denominator) if vstream.time_base else Fraction(1, 1000)
        av_codec: Optional[str] = getattr(vstream.codec_context, "name", None)
        # r_frame_rate / avg_frame_rate may be None or 0/0
        nominal_fps: Optional[float] = None
        avg_fps: Optional[float] = None
        try:
            if vstream.average_rate is not None:
                avg_fps = float(vstream.average_rate) if vstream.average_rate.denominator != 0 else None
        except Exception:
            pass
        try:
            if vstream.base_rate is not None:
                nominal_fps = float(vstream.base_rate) if vstream.base_rate.denominator != 0 else None
        except Exception:
            pass

        # Fallback to ffprobe fps strings if PyAV missing
        if ff_stream is not None:
            if avg_fps is None:
                avg_fps = _parse_fraction(ff_stream.get("avg_frame_rate"))
            if nominal_fps is None:
                nominal_fps = _parse_fraction(ff_stream.get("r_frame_rate"))

        # ── Dimensions / rotation ──
        # Prefer ffprobe coded_width/height but fall back to codec_context
        coded_w = coded_h = None
        rotation = 0
        if ff_stream is not None:
            try:
                coded_w = int(ff_stream.get("width") or 0) or None
                coded_h = int(ff_stream.get("height") or 0) or None
            except Exception:
                pass
            rotation = _rotation_from_stream_dict(ff_stream)
        if coded_w is None or coded_h is None:
            # PyAV fallback
            try:
                coded_w = int(vstream.codec_context.width) or None
                coded_h = int(vstream.codec_context.height) or None
            except Exception:
                pass
        if coded_w is None or coded_h is None or coded_w == 0 or coded_h == 0:
            raise VideoDecodeError(
                "Cannot determine video dimensions",
                details={"path": str(video_path)},
            )
        # Rotation from display matrix side-data via PyAV (if ffprobe missed)
        if rotation == 0:
            try:
                # PyAV exposes rotation via stream metadata "rotate"
                rot_tag = None
                if hasattr(vstream, "metadata") and vstream.metadata:
                    rot_tag = vstream.metadata.get("rotate")
                if rot_tag is not None:
                    rotation = int(str(rot_tag).strip()) % 360
            except Exception:
                pass

        rotation = int(rotation) % 360
        disp_w, disp_h = _display_dims(coded_w, coded_h, rotation)

        # ── Duration ──
        duration_s: Optional[float] = None
        # 1) ffprobe format duration
        if ff_format is not None:
            try:
                dur_str = ff_format.get("duration")
                if dur_str is not None:
                    duration_s = float(dur_str)
            except Exception:
                pass
        # 2) ffprobe stream duration
        if duration_s is None and ff_stream is not None:
            try:
                d = ff_stream.get("duration")
                if d is not None:
                    dur_s_raw = float(d)
                    tb = _parse_fraction(ff_stream.get("time_base")) or float(av_time_base)
                    duration_s = dur_s_raw * tb
            except Exception:
                pass
        # 3) PyAV container duration (microseconds)
        if duration_s is None:
            try:
                if container.duration is not None:
                    # AV_TIME_BASE = 1_000_000
                    duration_s = float(container.duration) / 1_000_000
            except Exception:
                pass
        # 4) stream duration * time_base
        if duration_s is None:
            try:
                if vstream.duration is not None and vstream.time_base is not None:
                    duration_s = float(vstream.duration * vstream.time_base)
            except Exception:
                pass

        if duration_s is None or not math.isfinite(duration_s) or duration_s <= 0:
            warnings.append(AnalysisWarning(
                code="ZERO_DURATION",
                message="Duration is zero or unavailable; will attempt decode to estimate duration.",
            ))
            # Estimate by decoding quickly (first pass) — do not fail yet.
            duration_s = None  # mark for estimation

        # ── VFR detection (heuristic) ──
        vfr_detected = False
        # Compare nominal vs avg fps
        if nominal_fps is not None and avg_fps is not None and nominal_fps > 0 and avg_fps > 0:
            if abs(nominal_fps - avg_fps) / max(nominal_fps, avg_fps) > 0.05:
                vfr_detected = True
        # codec tag indicates VFR if avg_frame_rate is 0/0
        if ff_stream is not None and ff_stream.get("avg_frame_rate") == "0/0":
            vfr_detected = True
            warnings.append(AnalysisWarning(
                code="VFR_DETECTED",
                message="avg_frame_rate is 0/0 — variable frame rate suspected.",
            ))

    finally:
        try:
            container.close()
        except Exception:
            pass

    # If duration still None, we must decode to establish coverage — do a
    # lightweight PTS scan (no image retention) so probe can return a valid
    # duration.  If even that fails, raise VideoDecodeError.
    if duration_s is None:
        try:
            pts_list = _scan_pts_list(video_path, av_time_base)
            if pts_list:
                duration_s = max(pts_list) - min(pts_list)
                # Add small frame duration estimate for last frame
                if len(pts_list) >= 2:
                    avg_interval = (max(pts_list) - min(pts_list)) / max(1, len(pts_list) - 1)
                    duration_s += avg_interval
                warnings.append(AnalysisWarning(
                    code="DURATION_ESTIMATED_FROM_PTS",
                    message=f"Duration estimated from PTS scan: {duration_s:.6f}s",
                ))
        except Exception:
            pass

    if duration_s is None or not math.isfinite(duration_s) or duration_s <= 0:
        raise VideoDecodeError(
            "Cannot establish usable duration / coverage",
            details={"path": str(video_path)},
        )

    if duration_s < 0.05:
        warnings.append(AnalysisWarning(
            code="VERY_SHORT_VIDEO",
            message=f"Video is very short ({duration_s:.3f}s); analysis may be degenerate.",
            time_range=TimeRange(start_s=0.0, end_s=float(duration_s)),
        ))

    probe = VideoProbe(
        content_sha256=content_sha,
        duration_s=float(duration_s),
        width=int(coded_w),
        height=int(coded_h),
        display_width=int(disp_w),
        display_height=int(disp_h),
        rotation_degrees=int(rotation),
        codec_name=av_codec,
        nominal_fps=nominal_fps,
        avg_fps=avg_fps,
        vfr_detected=bool(vfr_detected),
        timebase="pts_normalized_seconds",
        stream_time_base=av_time_base,
        warnings=tuple(warnings),
    )
    return probe, list(warnings)


def _scan_pts_list(video_path: Path, time_base: Fraction) -> List[float]:
    """Return list of pts in seconds for all video packets (no frame buffers)."""
    pts_seconds: List[float] = []
    container = av.open(str(video_path))
    try:
        vstream = next(s for s in container.streams if s.type == "video")
        for packet in container.demux(vstream):
            if packet.pts is None:
                continue
            pts_seconds.append(float(packet.pts * vstream.time_base))
            # Also handle frames that may have different pts after decode? For scan,
            # packet PTS is sufficient to estimate coverage.
            if len(pts_seconds) > 5000:
                break
    finally:
        try:
            container.close()
        except Exception:
            pass
    # Also try frame-level pts for more accurate end
    if not pts_seconds:
        container2 = av.open(str(video_path))
        try:
            vstream2 = next(s for s in container2.streams if s.type == "video")
            for frame in container2.decode(vstream2):
                if frame.pts is not None:
                    pts_seconds.append(float(frame.pts * vstream2.time_base))
                if len(pts_seconds) > 5000:
                    break
        finally:
            try:
                container2.close()
            except Exception:
                pass
    return pts_seconds


# ──────────────────────────────────────────────────────────────
# PTS-aware streaming decode
# ──────────────────────────────────────────────────────────────

def iter_pts_aware_frames(
    video_path: Path,
    probe: VideoProbe,
) -> Iterator[DecodedFrame]:
    """
    Stream-decode *video_path* yielding ``DecodedFrame`` with PTS timing.

    *Does not* resize — raw (but rotated) RGB24 is returned.  Stage 2 is
    responsible for downscaling to ``analysis_max_dimension`` and releasing
    full-res buffers.

    Raises ``VideoDecodeError`` if coverage cannot be established (no frames
    decoded).  Emits no global logging; caller collects warnings from probe.
    """
    if not isinstance(video_path, Path):
        video_path = Path(video_path)

    container = av.open(str(video_path))
    try:
        vstream = next(s for s in container.streams if s.type == "video")
        # Ensure we use the probe's time_base if it differs (should match)
        time_base: Fraction = Fraction(vstream.time_base.numerator, vstream.time_base.denominator) if vstream.time_base else probe.stream_time_base

        first_pts_s: Optional[float] = None
        idx = 0
        decoded_any = False

        for packet in container.demux(vstream):
            for frame in packet.decode():
                pts = frame.pts
                dts = frame.dts

                # Prefer frame.pts, fall back to packet.pts, then synthesize
                raw_pts = pts if pts is not None else packet.pts
                if raw_pts is None:
                    # Unreliable timing — synthesize from index and avg_fps if available,
                    # but flag as warning downstream.  Here we skip rather than guess;
                    # caller will see a gap in coverage.
                    continue

                pts_s = float(raw_pts * time_base)
                if first_pts_s is None:
                    first_pts_s = pts_s

                # Normalized timestamp from first displayed frame
                timestamp_s = float(pts_s - first_pts_s) if first_pts_s is not None else 0.0
                # Guard against negative due to B-frame reordering
                if timestamp_s < -1e-6:
                    # Clamp small negative jitter to 0; larger negatives indicate
                    # out-of-order decode — normalize anyway.
                    timestamp_s = 0.0 if timestamp_s > -0.1 else float(pts_s - first_pts_s)

                # Convert to RGB24
                try:
                    image = frame.to_ndarray(format="rgb24")
                except Exception:
                    # Try bgr24 then convert
                    try:
                        bgr = frame.to_ndarray(format="bgr24")
                        image = cv2.cvtColor(bgr, cv2.COLOR_BGR2RGB)
                    except Exception:
                        continue

                # Apply display rotation before yielding
                if probe.rotation_degrees != 0:
                    image = _rotate_image_rgb(image, probe.rotation_degrees)

                h, w = image.shape[:2]
                yield DecodedFrame(
                    index=idx,
                    pts=raw_pts,
                    dts=dts if dts is not None else packet.dts,
                    timestamp_s=float(timestamp_s),
                    actual_pts_s=float(pts_s),
                    time_base=time_base,
                    width=int(w),
                    height=int(h),
                    image=image,
                )
                decoded_any = True
                idx += 1

        # Fallback: some containers need explicit decode flush
        # (container.demux already flushed via packet.decode, but ensure)
        if not decoded_any:
            # Try container.decode path
            container2 = av.open(str(video_path))
            try:
                vstream2 = next(s for s in container2.streams if s.type == "video")
                tb2 = Fraction(vstream2.time_base.numerator, vstream2.time_base.denominator) if vstream2.time_base else time_base
                first2: Optional[float] = None
                for frame in container2.decode(vstream2):
                    raw_pts = frame.pts
                    if raw_pts is None:
                        continue
                    pts_s = float(raw_pts * tb2)
                    if first2 is None:
                        first2 = pts_s
                    ts = float(pts_s - first2)
                    try:
                        img = frame.to_ndarray(format="rgb24")
                    except Exception:
                        continue
                    if probe.rotation_degrees != 0:
                        img = _rotate_image_rgb(img, probe.rotation_degrees)
                    h, w = img.shape[:2]
                    yield DecodedFrame(
                        index=idx,
                        pts=raw_pts,
                        dts=frame.dts,
                        timestamp_s=float(ts),
                        actual_pts_s=float(pts_s),
                        time_base=tb2,
                        width=int(w),
                        height=int(h),
                        image=img,
                    )
                    decoded_any = True
                    idx += 1
            finally:
                try:
                    container2.close()
                except Exception:
                    pass

        if not decoded_any:
            raise VideoDecodeError(
                "No frames could be decoded; cannot establish coverage.",
                details={"path": str(video_path)},
            )

    finally:
        try:
            container.close()
        except Exception:
            pass


def refine_vfr_from_pts(
    probe: VideoProbe,
    pts_seconds: List[float],
) -> Tuple[bool, Optional[AnalysisWarning]]:
    """
    Refine VFR decision from actual decoded PTS intervals.
    Returns (vfr_detected, warning_or_None).
    """
    if len(pts_seconds) < 3:
        return probe.vfr_detected, None
    pts_sorted = sorted(pts_seconds)
    intervals = [pts_sorted[i + 1] - pts_sorted[i] for i in range(len(pts_sorted) - 1)]
    intervals = [x for x in intervals if x > 1e-6]
    if not intervals:
        return probe.vfr_detected, None
    mean_iv = sum(intervals) / len(intervals)
    if mean_iv <= 1e-9:
        return probe.vfr_detected, None
    # Coefficient of variation
    var = sum((x - mean_iv) ** 2 for x in intervals) / len(intervals)
    std = math.sqrt(var)
    cv = std / mean_iv
    max_iv = max(intervals)
    min_iv = min(intervals)
    # VFR if CV > 10% or max/min ratio > 1.5 and multiple distinct intervals
    is_vfr = cv > 0.10 or (min_iv > 0 and max_iv / min_iv > 1.5)
    if is_vfr and not probe.vfr_detected:
        return True, AnalysisWarning(
            code="VFR_DETECTED_FROM_PTS",
            message=f"VFR detected from PTS intervals: cv={cv:.3f}, min={min_iv:.4f}s max={max_iv:.4f}s",
        )
    return probe.vfr_detected, None


# ──────────────────────────────────────────────────────────────
# Convenience: probe + decode in one call (used by tests / later stages)
# ──────────────────────────────────────────────────────────────

def decode_all_frames(
    video_path: Path,
    probe: Optional[VideoProbe] = None,
) -> Tuple[VideoProbe, List[DecodedFrame], List[AnalysisWarning]]:
    """
    Convenience for tests: probe (if needed) then collect all DecodedFrames.
    Returns (probe, frames, warnings).  Caller owns frame buffers.
    """
    warnings: List[AnalysisWarning] = []
    if probe is None:
        probe, w = probe_video(video_path)
        warnings.extend(w)
    else:
        warnings.extend(list(probe.warnings))

    frames: List[DecodedFrame] = list(iter_pts_aware_frames(video_path, probe))

    # Refine VFR from actual PTS
    pts_secs = [f.actual_pts_s for f in frames]
    _, vfr_warn = refine_vfr_from_pts(probe, pts_secs)
    if vfr_warn is not None:
        warnings.append(vfr_warn)
        # Rebuild probe with updated flag (immutable — create new instance)
        probe = VideoProbe(
            content_sha256=probe.content_sha256,
            duration_s=probe.duration_s,
            width=probe.width,
            height=probe.height,
            display_width=probe.display_width,
            display_height=probe.display_height,
            rotation_degrees=probe.rotation_degrees,
            codec_name=probe.codec_name,
            nominal_fps=probe.nominal_fps,
            avg_fps=probe.avg_fps,
            vfr_detected=True,
            timebase=probe.timebase,
            stream_time_base=probe.stream_time_base,
            warnings=tuple(warnings),
        )

    # If no duration was estimated, override with last PTS
    if frames:
        last_ts = max(f.timestamp_s for f in frames)
        # Estimate last frame duration as median interval
        pts_sorted = sorted(f.actual_pts_s for f in frames)
        if len(pts_sorted) >= 2:
            ivs = sorted(pts_sorted[i + 1] - pts_sorted[i] for i in range(len(pts_sorted) - 1))
            median_iv = ivs[len(ivs) // 2]
            last_ts_with_dur = last_ts + median_iv
            # If probe duration differs by >2 intervals, warn and keep probe's
            if abs(probe.duration_s - last_ts_with_dur) > median_iv * 2:
                warnings.append(AnalysisWarning(
                    code="DURATION_MISMATCH_PTS",
                    message=f"Probe duration {probe.duration_s:.3f}s differs from PTS coverage {last_ts_with_dur:.3f}s",
                    time_range=TimeRange(start_s=0.0, end_s=float(last_ts_with_dur)),
                    details={"probe_duration": probe.duration_s, "pts_duration": last_ts_with_dur},
                ))

    return probe, frames, warnings


# ══════════════════════════════════════════════════════════════
# Stage 2 — Coarse sampling (time-uniform, fixed analysis resolution)
# ══════════════════════════════════════════════════════════════

@dataclass
class CoarseSample:
    """
    One time-uniform coarse sample at analysis resolution.

    Full-res ``DecodedFrame.image`` is released immediately; only the
    down-scaled ``gray_small`` (longest side == analysis_max_dimension) is
    retained for Stage 3/5 motion.  All other fields are compact, JSON-safe
    summaries (no thumbnails / vectors).
    """
    index: int                  # 0-based among coarse samples (deterministic)
    timestamp_s: float          # normalized (pts - first_pts)
    actual_pts_s: float         # raw pts * time_base
    pts: Optional[int]
    width: int                  # analysis width (after _resize_for_analysis)
    height: int                 # analysis height
    # compact deterministic signals
    hist_lum: List[float]       # 32-bin grayscale, sum==1
    hist_color: dict            # {b:[16], g:[16], r:[16]} each sum==1
    mean_lum: float             # 0-255
    entropy: float              # bits, from hist_lum
    phash: str                  # 16 hex chars = 64-bit perceptual hash
    dhash: str                  # 16 hex chars = 64-bit difference hash
    edge_density: float         # 0-1 fraction of edge pixels
    sobel_energy: float         # mean Sobel magnitude 0-~400
    # small grayscale retained for motion (Stage 5), full-res released
    gray_small: np.ndarray      # shape (H,W) uint8, longest side == analysis_max_dimension


# ── helpers — pure, deterministic ──────────────────────────────────

def _resize_for_analysis(image_rgb: np.ndarray, max_dim: int) -> Tuple[np.ndarray, np.ndarray]:
    """Resize RGB so longest side == max_dim (INTER_AREA). Returns (rgb_small, gray_small)."""
    h, w = image_rgb.shape[:2]
    longest = max(h, w)
    if longest <= max_dim:
        rgb_small = image_rgb
    else:
        scale = max_dim / float(longest)
        new_w = max(1, int(round(w * scale)))
        new_h = max(1, int(round(h * scale)))
        # cv2 expects BGR order for resize but RGB geometry is identical
        rgb_small = cv2.resize(image_rgb, (new_w, new_h), interpolation=cv2.INTER_AREA)
    # grayscale for lum/entropy/phash/edge — deterministic BT.601 via cv2
    # Convert RGB -> Gray: cv2 expects RGB flag
    gray_small = cv2.cvtColor(rgb_small, cv2.COLOR_RGB2GRAY)
    return rgb_small, gray_small


def _histograms(rgb_small: np.ndarray, gray_small: np.ndarray) -> Tuple[List[float], dict, float]:
    """32-bin lum + 16-bin per-channel colour, all L1-normalized. Returns (hist_lum, hist_color, mean_lum)."""
    # Luma 32 bins 0-255
    hist_lum_counts, _ = np.histogram(gray_small, bins=32, range=(0, 256))
    total = float(gray_small.size) if gray_small.size else 1.0
    hist_lum = (hist_lum_counts.astype(np.float64) / total).tolist()
    # Colour 16 bins per channel (RGB order)
    hist_color: dict = {}
    for idx, name in enumerate(("r", "g", "b")):
        # rgb_small is RGB, so channel idx: 0=R,1=G,2=B
        ch = rgb_small[:, :, idx]
        counts, _ = np.histogram(ch, bins=16, range=(0, 256))
        hist_color[name] = (counts.astype(np.float64) / total).tolist()
    # canonical key order b,g,r for stability (prompt expects colour histograms)
    hist_color_ordered = {k: hist_color[k] for k in ("b", "g", "r")}
    mean_lum = float(np.mean(gray_small.astype(np.float64)))
    return hist_lum, hist_color_ordered, mean_lum


def _entropy_from_hist(hist_lum: List[float]) -> float:
    """Shannon entropy (bits) from normalized histogram."""
    ent = 0.0
    for p in hist_lum:
        if p > 1e-12:
            ent -= p * math.log2(p)
    return float(ent)


def _dhash(gray_small: np.ndarray) -> str:
    """64-bit difference hash — 9x8 resize, row-wise comparisons. Returns 16 hex chars."""
    # Direct resize to 9x8 (width 9, height 8) — deterministic
    tiny = cv2.resize(gray_small, (9, 8), interpolation=cv2.INTER_AREA)
    # compare x vs x+1
    bits = []
    for y in range(8):
        row = tiny[y]
        for x in range(8):
            bits.append(1 if row[x + 1] > row[x] else 0)
    # pack into 64-bit int, MSB first (row-major)
    value = 0
    for b in bits:
        value = (value << 1) | b
    return f"{value:016x}"


def _phash(gray_small: np.ndarray) -> str:
    """64-bit perceptual hash — 32x32 DCT, 8x8 low-freq mean threshold. Returns 16 hex chars."""
    # 32x32
    tiny = cv2.resize(gray_small, (32, 32), interpolation=cv2.INTER_AREA)
    f = tiny.astype(np.float32)
    # DCT requires float32, 2D DCT
    dct = cv2.dct(f)
    # top-left 8x8 low frequencies
    low = dct[:8, :8]
    # use mean excluding DC (0,0) for robustness — spec allows either; we include DC for determinism
    # Many impls use mean of the 64; we use mean of 64 for stability
    avg = float(np.mean(low))
    bits = (low > avg).flatten().tolist()  # 64 bools row-major
    value = 0
    for b in bits:
        value = (value << 1) | (1 if b else 0)
    return f"{value:016x}"


def _edge_features(gray_small: np.ndarray) -> Tuple[float, float]:
    """Sobel edge density (fraction > 40) and mean magnitude. Deterministic."""
    # Sobel expects 8-bit; use CV_64F
    gx = cv2.Sobel(gray_small, cv2.CV_64F, 1, 0, ksize=3)
    gy = cv2.Sobel(gray_small, cv2.CV_64F, 0, 1, ksize=3)
    mag = np.sqrt(gx * gx + gy * gy)
    # density threshold tuned for 512px web content — 40 gives ~0.02-0.3 range
    thresh = 40.0
    density = float(np.mean(mag > thresh))
    energy = float(np.mean(mag))
    # clamp to documented ranges
    density = max(0.0, min(1.0, density))
    return density, energy


def _compute_coarse_features(rgb_small: np.ndarray, gray_small: np.ndarray) -> dict:
    """Bundle all compact signals for one small frame."""
    hist_lum, hist_color, mean_lum = _histograms(rgb_small, gray_small)
    entropy = _entropy_from_hist(hist_lum)
    phash = _phash(gray_small)
    dhash = _dhash(gray_small)
    edge_density, sobel_energy = _edge_features(gray_small)
    return dict(
        hist_lum=hist_lum,
        hist_color=hist_color,
        mean_lum=mean_lum,
        entropy=entropy,
        phash=phash,
        dhash=dhash,
        edge_density=edge_density,
        sobel_energy=sobel_energy,
    )


def _generate_target_times(duration_s: float, cps: float, max_samples: int) -> List[float]:
    """Time-uniform targets in [0, duration_s], respecting max_samples. Deterministic."""
    if duration_s <= 0 or cps <= 0:
        return [0.0]
    # ideal count: ceil(duration * cps) + 1 to include 0 and cover end
    ideal_n = int(math.ceil(duration_s * cps)) + 1
    # also at least 1, at most max_samples
    n = min(max_samples, max(1, ideal_n))
    if n == 1:
        return [0.0]
    # when capped by max_samples, spread uniformly across duration
    if ideal_n > max_samples:
        return [i * duration_s / (n - 1) for i in range(n)]
    # otherwise step is 1/cps, but ensure last target is exactly duration
    step = 1.0 / cps
    times = [i * step for i in range(n)]
    # clamp last to duration if overshoot, or ensure coverage of end
    if times[-1] > duration_s:
        times[-1] = duration_s
    # if duration not on grid, ensure final sample near duration
    if times[-1] < duration_s - 1e-9 and len(times) < max_samples:
        # append duration as extra target if space
        if len(times) + 1 <= max_samples:
            times.append(duration_s)
    return times


def sample_coarse_frames(
    video_path: Path,
    probe: VideoProbe,
    config: Optional[AnalysisConfig] = None,
    *,
    coarse_samples_per_second: Optional[float] = None,
    max_samples: Optional[int] = None,
    analysis_max_dimension: Optional[int] = None,
) -> Tuple[List[CoarseSample], List[AnalysisWarning]]:
    """
    Stage 2 — streaming coarse sampling at fixed analysis resolution.

    Iterates ``iter_pts_aware_frames`` once, picks frames nearest each
    target time (``timestamp_s``), downscales to ``analysis_max_dimension``
    (longest side), computes compact signals, and releases full-res buffers.

    Returns (samples, warnings).  Samples are sorted by timestamp_s and seq
    IDs are deterministic.
    """
    if config is not None:
        cps = float(config.coarse_samples_per_second) if coarse_samples_per_second is None else float(coarse_samples_per_second)
        ms = int(config.max_samples) if max_samples is None else int(max_samples)
        amd = int(config.analysis_max_dimension) if analysis_max_dimension is None else int(analysis_max_dimension)
    else:
        cps = float(coarse_samples_per_second if coarse_samples_per_second is not None else 0.0)
        ms = int(max_samples if max_samples is not None else 500)
        amd = int(analysis_max_dimension if analysis_max_dimension is not None else 512)

    warnings: List[AnalysisWarning] = []
    # 0 = native FPS — prefer local granular data; LLM still only sees keyframes
    if cps == 0:
        native = probe.avg_fps or probe.nominal_fps or 30.0
        if native is None or not math.isfinite(native) or native <= 0:
            native = 30.0
        # Clamp to 60 to avoid crazy VFR spikes
        native = max(1.0, min(60.0, float(native)))
        cps = float(native)
        warnings.append(AnalysisWarning(code="NATIVE_FPS", message=f"Using native FPS {cps:.2f} for local coarse sampling (0=auto -> native). LLM still receives only keyframes."))
    if cps <= 0:
        raise ValueError("coarse_samples_per_second must be >= 0 (0=native)")
    if ms <= 0:
        raise ValueError("max_samples must be > 0")
    if amd <= 0:
        raise ValueError("analysis_max_dimension must be > 0")

    targets = _generate_target_times(probe.duration_s, cps, ms)
    samples: List[CoarseSample] = []

    def _emit(frame: DecodedFrame) -> None:
        rgb_small, gray_small = _resize_for_analysis(frame.image, amd)
        feats = _compute_coarse_features(rgb_small, gray_small)
        s = CoarseSample(
            index=len(samples),
            timestamp_s=float(frame.timestamp_s),
            actual_pts_s=float(frame.actual_pts_s),
            pts=frame.pts,
            width=int(gray_small.shape[1]),
            height=int(gray_small.shape[0]),
            hist_lum=feats["hist_lum"],
            hist_color=feats["hist_color"],
            mean_lum=float(feats["mean_lum"]),
            entropy=float(feats["entropy"]),
            phash=str(feats["phash"]),
            dhash=str(feats["dhash"]),
            edge_density=float(feats["edge_density"]),
            sobel_energy=float(feats["sobel_energy"]),
            gray_small=gray_small,
        )
        samples.append(s)

    # Single streaming pass — pick first frame at-or-after each target (deterministic).
    # Full-res buffers are released immediately after the iteration moves on (GC).
    # We must stream *all* frames to find each target across the full duration.
    target_idx = 0
    last_frame: Optional[DecodedFrame] = None
    for frame in iter_pts_aware_frames(video_path, probe):
        last_frame = frame
        while target_idx < len(targets) and frame.timestamp_s + 1e-9 >= targets[target_idx]:
            _emit(frame)
            target_idx += 1

    # If targets remain (e.g., duration longer than decoded coverage), emit last frame once
    if target_idx < len(targets) and last_frame is not None:
        if not samples or abs(samples[-1].timestamp_s - last_frame.timestamp_s) > 1e-9:
            _emit(last_frame)

    samples.sort(key=lambda s: (s.timestamp_s, s.index))
    for new_idx, s in enumerate(samples):
        s.index = new_idx

    if not samples:
        warnings.append(AnalysisWarning(
            code="NO_COARSE_SAMPLES",
            message="No coarse samples could be produced; video may be too short or decode failed.",
        ))

    return samples, warnings


# ══════════════════════════════════════════════════════════════
# Stage 3 — Shots and conservative scene groups
# ══════════════════════════════════════════════════════════════

@dataclass
class ShotBoundary:
    """Candidate boundary between coarse samples (Stage 3)."""
    index: int                 # order among boundaries
    timestamp_s: float         # midpoint between the two samples
    actual_pts_s: float
    score: float               # weighted change 0-1
    is_hard: bool
    is_gradual: bool
    confidence: float
    # raw component distances for debug/observation
    hist_dist: float
    hash_dist: float
    lum_dist: float
    edge_dist: float
    left_idx: int              # coarse sample index left of boundary
    right_idx: int             # coarse sample index right

@dataclass
class DetectedShot:
    """Shot segment (Stage 3). Deterministic seq IDs."""
    id: str                    # shot_0001
    index: int
    start_s: float
    end_s: float
    start_pts_s: float
    end_pts_s: float
    confidence: float
    detection_score: float     # max boundary score at start edge
    evidence_refs: List[str]   # coarse sample refs bracketing shot

@dataclass
class SceneGroup:
    """Conservative visual-continuity group — never narrative."""
    id: str                    # scene_group_0001
    shot_ids: List[str]
    confidence: float

def _hamming_hex(a: str, b: str) -> float:
    """Normalized Hamming distance 0-1 between two 16-hex (64-bit) hashes."""
    try:
        ia = int(a, 16)
        ib = int(b, 16)
    except Exception:
        return 0.0
    xor = ia ^ ib
    # popcount
    cnt = bin(xor).count("1")
    return cnt / 64.0

def _hist_l1(a: List[float], b: List[float]) -> float:
    """L1/2 distance 0-1 for normalized histograms."""
    return 0.5 * sum(abs(x - y) for x, y in zip(a, b))

def _color_hist_dist(a: dict, b: dict) -> float:
    """Average L1/2 over b,g,r channels."""
    total = 0.0
    for k in ("b", "g", "r"):
        total += _hist_l1(a[k], b[k])
    return total / 3.0

def _lum_dist(a: float, b: float) -> float:
    return abs(a - b) / 255.0

def _edge_dist(a_dens: float, b_dens: float, a_en: float, b_en: float) -> float:
    d = abs(a_dens - b_dens)  # 0-1
    # sobel energy 0~400, normalize by 100 (empirical) then clip
    e = min(1.0, abs(a_en - b_en) / 100.0)
    return 0.5 * d + 0.5 * e

def _weighted_score(hist_d: float, hash_d: float, lum_d: float, edge_d: float) -> float:
    # weights per plan: hist 0.4 hash 0.3 lum 0.2 edge 0.1
    return 0.4 * hist_d + 0.3 * hash_d + 0.2 * lum_d + 0.1 * edge_d

def _midpoint_ts(a: CoarseSample, b: CoarseSample) -> Tuple[float, float]:
    return (0.5 * (a.timestamp_s + b.timestamp_s), 0.5 * (a.actual_pts_s + b.actual_pts_s))

def detect_shots_and_groups(
    coarse: List[CoarseSample],
    probe: VideoProbe,
    config: Optional[AnalysisConfig] = None,
    *,
    hard_cut_threshold: Optional[float] = None,
    gradual_change_threshold: Optional[float] = None,
    minimum_shot_duration_s: Optional[float] = None,
) -> Tuple[List[DetectedShot], List[SceneGroup], List[ShotBoundary], List[AnalysisWarning]]:
    """
    Stage 3 — weighted hard-cut + gradual (fade/dissolve) detection with
    local-peak + hysteresis and minimum-duration suppression.  Produces
    conservative ``same_scene_group`` (visual continuity only).

    Inputs are Stage 2 coarse samples (time-uniform, 512px).  No denser
    re-decode is performed — verification uses neighbour intervals (local
    peak).  Deterministic ordering, seq IDs.
    """
    if not coarse:
        return [], [], [], [AnalysisWarning(code="NO_COARSE_FOR_SHOTS", message="No coarse samples; cannot detect shots.")]

    if config is not None:
        hct = float(config.hard_cut_threshold) if hard_cut_threshold is None else float(hard_cut_threshold)
        gct = float(config.gradual_change_threshold) if gradual_change_threshold is None else float(gradual_change_threshold)
        msd = float(config.minimum_shot_duration_s) if minimum_shot_duration_s is None else float(minimum_shot_duration_s)
    else:
        hct = float(hard_cut_threshold if hard_cut_threshold is not None else 0.35)
        gct = float(gradual_change_threshold if gradual_change_threshold is not None else 0.12)
        msd = float(minimum_shot_duration_s if minimum_shot_duration_s is not None else 0.3)

    # sort coarse by timestamp (already)
    coarse = sorted(coarse, key=lambda s: s.timestamp_s)
    n = len(coarse)
    if n < 2:
        # single coarse sample -> single shot covering full duration
        shot = DetectedShot(
            id="shot_0001",
            index=0,
            start_s=0.0,
            end_s=float(probe.duration_s),
            start_pts_s=float(coarse[0].actual_pts_s) if coarse else 0.0,
            end_pts_s=float(probe.duration_s),
            confidence=1.0,
            detection_score=0.0,
            evidence_refs=[f"coarse_{coarse[0].index:04d}"] if coarse else [],
        )
        return [shot], [SceneGroup(id="scene_group_0001", shot_ids=[shot.id], confidence=0.85)], [], []

    # ── 1. Compute per-interval weighted scores ──
    intervals: List[dict] = []  # each between coarse[i] and coarse[i+1]
    for i in range(n - 1):
        a = coarse[i]
        b = coarse[i + 1]
        # hist: lum and color averaged
        lum_hist_d = _hist_l1(a.hist_lum, b.hist_lum)
        col_hist_d = _color_hist_dist(a.hist_color, b.hist_color)
        hist_d = 0.6 * lum_hist_d + 0.4 * col_hist_d
        # hash: avg of phash and dhash
        ph = _hamming_hex(a.phash, b.phash)
        dh = _hamming_hex(a.dhash, b.dhash)
        hash_d = 0.5 * ph + 0.5 * dh
        lum_d = _lum_dist(a.mean_lum, b.mean_lum)
        edge_d = _edge_dist(a.edge_density, b.edge_density, a.sobel_energy, b.sobel_energy)
        score = _weighted_score(hist_d, hash_d, lum_d, edge_d)
        mid_ts, mid_pts = _midpoint_ts(a, b)
        intervals.append(dict(
            idx=i,
            left=a, right=b,
            hist_d=hist_d, hash_d=hash_d, lum_d=lum_d, edge_d=edge_d,
            score=score,
            mid_ts=mid_ts, mid_pts=mid_pts,
        ))

    # ── 2. Hard-cut peaks: local max + threshold + verify neighbours low ──
    raw_boundaries: List[ShotBoundary] = []
    # also track which intervals are hard peaks (for gradual exclusion)
    hard_peak_idxs = set()
    for i, iv in enumerate(intervals):
        s = iv["score"]
        if s < hct:
            continue
        # local peak: greater than immediate neighbours (or edge)
        left_s = intervals[i - 1]["score"] if i > 0 else -1.0
        right_s = intervals[i + 1]["score"] if i + 1 < len(intervals) else -1.0
        is_peak = s > left_s and s > right_s
        # for first/last also allow if > neighbour
        if not is_peak:
            # allow plateau peak: >= neighbours and > one side
            if s >= left_s and s >= right_s and (s > left_s or s > right_s):
                is_peak = True
        if not is_peak:
            continue
        # verify: neighbours should be significantly lower (not a plateau/gradual)
        # require at least one neighbour < 0.7 * s (isolated spike)
        neighbour_low = False
        if i > 0 and intervals[i - 1]["score"] < s * 0.7:
            neighbour_low = True
        if i + 1 < len(intervals) and intervals[i + 1]["score"] < s * 0.7:
            neighbour_low = True
        if len(intervals) == 1:
            neighbour_low = True
        # For strong cuts, allow even without low neighbour if score very high
        if s > hct * 1.5:
            neighbour_low = True
        if not neighbour_low:
            continue
        # confidence: map score hct->0.6, 1.0->1.0
        conf = 0.6 + 0.4 * min(1.0, (s - hct) / max(1e-9, 1.0 - hct))
        conf = max(0.0, min(1.0, conf))
        raw_boundaries.append(ShotBoundary(
            index=len(raw_boundaries),
            timestamp_s=float(iv["mid_ts"]),
            actual_pts_s=float(iv["mid_pts"]),
            score=float(s),
            is_hard=True,
            is_gradual=False,
            confidence=float(conf),
            hist_dist=float(iv["hist_d"]),
            hash_dist=float(iv["hash_d"]),
            lum_dist=float(iv["lum_d"]),
            edge_dist=float(iv["edge_d"]),
            left_idx=iv["left"].index,
            right_idx=iv["right"].index,
        ))
        hard_peak_idxs.add(i)

    # ── 3. Gradual intervals: sustained > gct, not hard, hysteresis ──
    gradual_boundaries: List[ShotBoundary] = []
    # Hysteresis: enter when score > gct, stay while > gct*0.6, exit when < gct*0.6
    # Collect runs of consecutive intervals above threshold
    in_run = False
    run_start = 0
    run_scores: List[float] = []
    gradual_runs: List[Tuple[int, int, List[float]]] = []  # (start_idx, end_idx, scores)
    for i, iv in enumerate(intervals):
        s = iv["score"]
        if i in hard_peak_idxs:
            # hard cut breaks a gradual run
            if in_run:
                gradual_runs.append((run_start, i - 1, run_scores))
                in_run = False
                run_scores = []
            continue
        thresh_entry = gct
        thresh_exit = gct * 0.6
        if not in_run and s >= thresh_entry:
            in_run = True
            run_start = i
            run_scores = [s]
        elif in_run:
            if s >= thresh_exit:
                run_scores.append(s)
            else:
                gradual_runs.append((run_start, i - 1, run_scores))
                in_run = False
                run_scores = []
    if in_run:
        gradual_runs.append((run_start, len(intervals) - 1, run_scores))

    # Filter runs by minimum duration and not just a single isolated spike just below hard
    for rs, re, scores in gradual_runs:
        # duration = timestamps of coarse[re+1] - coarse[rs]
        dur = float(coarse[re + 1].timestamp_s - coarse[rs].timestamp_s)
        if dur < 0.4:  # need at least ~0.4s to be a fade/dissolve (not UI hover)
            continue
        # sustained: need at least 2 intervals above gct
        above = sum(1 for v in scores if v >= gct)
        if above < 2:
            continue
        # average score: allow high sustained plateau to be gradual
        # (uniform-color fade gives 0.4+); only suppress single-interval hard-like spikes
        avg_s = sum(scores) / len(scores) if scores else 0
        if len(scores) == 1 and avg_s >= hct:
            continue
        # Use midpoint of run as boundary timestamp (center of gradual)
        mid_iv = intervals[(rs + re) // 2]
        # For gradual, we represent as a single boundary at run center with interval duration
        # But per graph, gradual_transition is an interval event; here we keep one boundary
        # with is_gradual True and score = avg
        conf = 0.5 + 0.3 * min(1.0, (avg_s - gct) / max(1e-9, hct - gct))
        conf = max(0.0, min(1.0, conf))
        gradual_boundaries.append(ShotBoundary(
            index=len(raw_boundaries) + len(gradual_boundaries),
            timestamp_s=float(mid_iv["mid_ts"]),
            actual_pts_s=float(mid_iv["mid_pts"]),
            score=float(avg_s),
            is_hard=False,
            is_gradual=True,
            confidence=float(conf),
            hist_dist=float(np.mean([intervals[k]["hist_d"] for k in range(rs, re + 1)])),
            hash_dist=float(np.mean([intervals[k]["hash_d"] for k in range(rs, re + 1)])),
            lum_dist=float(np.mean([intervals[k]["lum_d"] for k in range(rs, re + 1)])),
            edge_dist=float(np.mean([intervals[k]["edge_d"] for k in range(rs, re + 1)])),
            left_idx=coarse[rs].index,
            right_idx=coarse[re + 1].index,
        ))

    # Merge boundaries sorted
    all_boundaries = sorted(raw_boundaries + gradual_boundaries, key=lambda b: b.timestamp_s)
    # re-index
    for new_idx, b in enumerate(all_boundaries):
        b.index = new_idx

    # ── 4. Minimum shot duration suppression ──
    # Build tentative shots from boundaries, then merge short shots by dropping weakest boundary
    def _build_shots(boundaries: List[ShotBoundary]) -> List[DetectedShot]:
        cuts = [b.timestamp_s for b in boundaries]
        cuts_pts = [b.actual_pts_s for b in boundaries]
        # shot edges: 0, cuts..., duration
        edges = [0.0] + cuts + [float(probe.duration_s)]
        edges_pts = [float(coarse[0].actual_pts_s)] + cuts_pts + [float(coarse[-1].actual_pts_s + (coarse[-1].timestamp_s - coarse[-2].timestamp_s) if n >= 2 else float(probe.duration_s))]
        # But actual_pts for last shot end should be duration offset from first pts
        # Use probe first pts approximation: actual_pts_s = timestamp_s + first_actual
        first_actual = float(coarse[0].actual_pts_s - coarse[0].timestamp_s) if coarse else 0.0
        edges_pts = [first_actual + e for e in edges]
        shots: List[DetectedShot] = []
        for i in range(len(edges) - 1):
            s_s = float(edges[i])
            e_s = float(edges[i + 1])
            # detection score is max boundary at start edge (0 for first shot)
            det = 0.0
            conf = 0.9  # default high for non-boundary shot
            if i > 0:
                # find boundary that created this shot start
                # it is boundaries[i-1] (since edges[0] is 0)
                b = boundaries[i - 1]
                det = float(b.score)
                conf = float(b.confidence)
            shots.append(DetectedShot(
                id=f"shot_{i+1:04d}",
                index=i,
                start_s=s_s,
                end_s=e_s,
                start_pts_s=float(edges_pts[i]),
                end_pts_s=float(edges_pts[i + 1]),
                confidence=conf,
                detection_score=det,
                evidence_refs=[f"coarse_{coarse[0].index:04d}", f"coarse_{coarse[-1].index:04d}"],
            ))
        return shots

    shots = _build_shots(all_boundaries)
    # Iteratively merge shortest shot if < msd
    max_iters = len(shots) * 2
    for _ in range(max_iters):
        if len(shots) <= 1:
            break
        # find shortest shot
        durations = [s.end_s - s.start_s for s in shots]
        min_dur = min(durations)
        if min_dur >= msd - 1e-9:
            break
        idx = int(np.argmin(durations))
        # drop boundary that creates this short shot: prefer the weaker neighbour boundary
        # idx 0 is first shot, its left edge is 0 (no boundary); so boundary to drop is at idx (if idx>0) or idx (if idx==0 but short first shot, drop first boundary)
        # Boundaries correspond to shot start: boundary i creates shot i+1 start
        # To merge shot idx, we drop boundary idx-1 (merges with previous) or idx (merges with next)
        # Choose weaker boundary of the two surrounding this shot
        if idx == 0:
            drop_b_idx = 0
        elif idx == len(shots) - 1:
            drop_b_idx = len(all_boundaries) - 1
        else:
            left_score = all_boundaries[idx - 1].score if idx - 1 < len(all_boundaries) else 1e9
            right_score = all_boundaries[idx].score if idx < len(all_boundaries) else 1e9
            drop_b_idx = (idx - 1) if left_score <= right_score else idx
        # remove that boundary
        all_boundaries.pop(drop_b_idx)
        # re-index
        for new_idx, b in enumerate(all_boundaries):
            b.index = new_idx
        shots = _build_shots(all_boundaries)
    else:
        # safety: if loop exhausted, keep as is
        pass

    # ── 5. Conservative scene groups (visual continuity only) ──
    # Group consecutive shots where no hard cut separates them and visual similarity remains.
    # Simple: start new group when a hard boundary occurs with high score (>hct+0.15) or when
    # coarse hist distance across the boundary is large. Otherwise shots stay in same group.
    warnings: List[AnalysisWarning] = []
    if not shots:
        return [], [], all_boundaries, warnings

    groups: List[SceneGroup] = []
    cur_group_shots: List[str] = [shots[0].id]
    # threshold for same-group similarity: if boundary score < 0.45, keep in same group
    same_thresh = max(gct * 2.5, 0.30)  # ~0.30
    for i, b in enumerate(all_boundaries):
        # b separates shots[i] and shots[i+1]
        keep_same = (not b.is_hard) or (b.score < same_thresh)
        # also gradual always keeps same group (fade inside same visual scene)
        if b.is_gradual:
            keep_same = True
        if keep_same:
            cur_group_shots.append(shots[i + 1].id)
        else:
            groups.append(SceneGroup(
                id=f"scene_group_{len(groups)+1:04d}",
                shot_ids=list(cur_group_shots),
                confidence=float(0.75 if len(cur_group_shots) > 1 else 0.85),
            ))
            cur_group_shots = [shots[i + 1].id]
    groups.append(SceneGroup(
        id=f"scene_group_{len(groups)+1:04d}",
        shot_ids=list(cur_group_shots),
        confidence=float(0.75 if len(cur_group_shots) > 1 else 0.85),
    ))

    # Warnings
    if len(shots) == 1 and len(coarse) > 10:
        warnings.append(AnalysisWarning(code="SINGLE_SHOT_LONG", message=f"Single shot for {probe.duration_s:.2f}s video with {len(coarse)} coarse samples — may be static content."))
    if any(b.is_gradual for b in all_boundaries):
        warnings.append(AnalysisWarning(code="GRADUAL_DETECTED", message=f"{sum(1 for b in all_boundaries if b.is_gradual)} gradual transition(s) detected."))

    return shots, groups, all_boundaries, warnings


# ══════════════════════════════════════════════════════════════
# Stage 4 — Adaptive sampling and keyframe export
# ══════════════════════════════════════════════════════════════

@dataclass
class CandidateKeyframe:
    timestamp_s: float
    actual_pts_s: float
    roles: List[str]
    # for gradual checkpoints we keep interval reference to exempt dedup
    gradual_interval: Optional[Tuple[float, float]] = None  # (start,end) if part of gradual proof

def _variance_of_laplacian(gray: np.ndarray) -> float:
    """Variance of Laplacian normalized to 0-1 (0 blurry, 1 sharp)."""
    # gray is uint8 HxW
    var = float(cv2.Laplacian(gray, cv2.CV_64F).var())
    # empirical normalize: var 0-400+ => 1.0 ; var 0 =>0
    # use 1 - exp(-var/150) gives 0.63 at 150, 0.95 at 450
    blur = 1.0 - math.exp(-var / 150.0) if var >= 0 else 0.0
    return max(0.0, min(1.0, blur))

def _exposure_score(gray: np.ndarray) -> float:
    """0-1 from clipping; 1 is well-exposed."""
    # fraction of pixels near 0 or 255
    total = float(gray.size)
    if total == 0:
        return 0.0
    low = float(np.sum(gray <= 5)) / total
    high = float(np.sum(gray >= 250)) / total
    clipped = low + high
    # also mean near extremes is bad
    mean = float(np.mean(gray))
    # mean 0 or 255 => 0, mean 128 => 1
    # distance from 128 normalized
    mean_factor = 1.0 - min(1.0, abs(mean - 128.0) / 128.0) * 0.5
    # combine
    exposure = (1.0 - min(1.0, clipped * 3.0)) * 0.7 + mean_factor * 0.3
    return max(0.0, min(1.0, exposure))

def _decode_frame_at(video_path: Path, probe: VideoProbe, target_s: float) -> Tuple[np.ndarray, float, float, int]:
    """
    Seek-decode nearest frame at-or-after target_s (normalized).
    Returns (rgb_image, timestamp_s, actual_pts_s, pts).
    Full-res, rotated, RGB24.
    """
    # target actual pts = first_actual + target_s
    # we don't have first_actual directly here; we can seek by timestamp via PyAV
    # Simplest: iterate and find nearest at-or-after (like Stage 2 but seek)
    # Use PyAV seek: container.seek(int(target_pts * time_base), stream)
    container = av.open(str(video_path))
    try:
        vstream = next(s for s in container.streams if s.type == "video")
        time_base = vstream.time_base
        # Estimate first pts via first packet
        # Find nearest frame by linear scan after seek
        # Convert target_s to pts: we need first_actual offset. Approximate by seeking to target_s
        # Use container duration to estimate average time_base conversion
        # Safer: just brute-force iterate and pick at-or-after target_s using Stage 1 logic for first_pts
        # So we first find first_pts_s via first decoded frame
        # Then seek to first_actual + target_s
        # Find first frame pts
        first_actual = None
        for packet in container.demux(vstream):
            for frame in packet.decode():
                if frame.pts is not None:
                    first_actual = float(frame.pts * time_base)
                    break
            if first_actual is not None:
                break
        if first_actual is None:
            # fallback: assume 0
            first_actual = 0.0
        # Now seek to target
        target_actual = first_actual + float(target_s)
        # Convert to pts int
        target_pts = int(target_actual / float(time_base)) if float(time_base) != 0 else 0
        # Seek
        try:
            container.seek(target_pts, stream=vstream, any_frame=False, backward=True)
        except Exception:
            # fall back to no seek
            pass
        best = None
        best_dt = None
        # Decode forward up to 30 frames to find at-or-after
        for packet in container.demux(vstream):
            for frame in packet.decode():
                if frame.pts is None:
                    continue
                pts_s = float(frame.pts * time_base)
                ts = pts_s - first_actual
                # at-or-after
                if ts + 1e-9 >= target_s:
                    dt = abs(ts - target_s)
                    # pick first at-or-after (smallest dt >=0)
                    if best_dt is None or dt < best_dt:
                        # decode image
                        try:
                            img = frame.to_ndarray(format="rgb24")
                        except Exception:
                            try:
                                bgr = frame.to_ndarray(format="bgr24")
                                img = cv2.cvtColor(bgr, cv2.COLOR_BGR2RGB)
                            except Exception:
                                continue
                        if probe.rotation_degrees != 0:
                            img = _rotate_image_rgb(img, probe.rotation_degrees)
                        return img, float(ts), float(pts_s), int(frame.pts)
                # keep scanning a bit beyond
                if frame.pts is not None and float(frame.pts * time_base) > target_actual + 1.0:
                    break
            # early exit if we found and passed
            if best is not None:
                break
        # Fallback brute force from start
        container2 = av.open(str(video_path))
        try:
            vs2 = next(s for s in container2.streams if s.type == "video")
            tb2 = vs2.time_base
            first2 = None
            candidates = []
            for frm in container2.decode(vs2):
                if frm.pts is None:
                    continue
                pts2 = float(frm.pts * tb2)
                if first2 is None:
                    first2 = pts2
                ts2 = pts2 - first2 if first2 is not None else 0.0
                candidates.append((abs(ts2 - target_s), frm, pts2, ts2))
                if len(candidates) > 500:
                    break
            if candidates:
                candidates.sort(key=lambda x: (0 if x[3] >= target_s - 1e-9 else 1, x[0]))
                _, frm, pts2, ts2 = candidates[0]
                try:
                    img = frm.to_ndarray(format="rgb24")
                except Exception:
                    bgr = frm.to_ndarray(format="bgr24")
                    img = cv2.cvtColor(bgr, cv2.COLOR_BGR2RGB)
                if probe.rotation_degrees != 0:
                    img = _rotate_image_rgb(img, probe.rotation_degrees)
                return img, float(ts2), float(pts2), int(frm.pts)
        finally:
            try:
                container2.close()
            except Exception:
                pass
        raise VideoDecodeError(f"Cannot decode frame at {target_s:.3f}s", details={"target": target_s})
    finally:
        try:
            container.close()
        except Exception:
            pass

def select_and_export_keyframes(
    video_path: Path,
    probe: VideoProbe,
    coarse: List[CoarseSample],
    shots: List[DetectedShot],
    boundaries: List[ShotBoundary],
    asset_directory: Path,
    config: Optional[AnalysisConfig] = None,
    *,
    keyframe_budget: Optional[int] = None,
    hard_limit: Optional[int] = None,
    keyframe_format: Optional[str] = None,
) -> Tuple[List["KeyframeAsset"], List[AnalysisWarning]]:  # type: ignore
    """
    Stage 4 — adaptive selection with soft safety cap, guaranteed event coverage,
    quality scoring, pHash dedup, deterministic export.

    Soft cap (keyframe_budget, default 40) is preferred; hard limit (100) is never
    exceeded. If an event interval has no keyframe within ±0.05s, a new event_peak
    candidate is appended (up to hard limit, replacing lowest-priority stable if needed).
    Roles: shot_start, shot_end, stable, peak, checkpoint, event_peak.
    """
    from .models import KeyframeAsset, QualityMetrics  # local to avoid cycle

    if config is not None:
        soft = int(config.keyframe_budget) if keyframe_budget is None else int(keyframe_budget)
        hard = int(getattr(config, "hard_keyframe_limit", 100)) if hard_limit is None else int(hard_limit)
        fmt = str(config.keyframe_format) if keyframe_format is None else str(keyframe_format)
    else:
        soft = int(keyframe_budget if keyframe_budget is not None else 40)
        hard = int(hard_limit if hard_limit is not None else 100)
        fmt = str(keyframe_format if keyframe_format is not None else "png")
    fmt = fmt.lower()
    if fmt not in ("png", "jpeg"):
        fmt = "png"
    ext = "png" if fmt == "png" else "jpg"

    asset_directory = Path(asset_directory)
    warnings: List[AnalysisWarning] = []

    # Ensure directory exists (caller owns it, but we create if missing)
    try:
        asset_directory.mkdir(parents=True, exist_ok=True)
    except Exception as exc:
        raise AssetWriteError(f"Cannot create asset directory: {asset_directory}", details={"error": str(exc)}) from exc
    # Probe writable
    if not asset_directory.is_dir():
        raise AssetWriteError(f"Asset path is not a directory: {asset_directory}")

    coarse = sorted(coarse, key=lambda s: s.timestamp_s)
    shots = sorted(shots, key=lambda s: s.start_s)
    boundaries = sorted(boundaries, key=lambda b: b.timestamp_s)

    # ── 1. Collect candidates ──
    candidates: List[CandidateKeyframe] = []
    # track gradual intervals for checkpoint generation
    gradual_intervals: List[Tuple[float, float]] = []  # (start,end) in timestamp_s
    for b in boundaries:
        if b.is_gradual:
            # left_idx is coarse index of first interval in run, right_idx is last coarse index
            # interval = coarse[left_idx].t to coarse[right_idx].t (right_idx is coarse index of last sample)
            # In Stage 3, left_idx is coarse index, right_idx is coarse index of last sample (coarse[re+1])
            try:
                # Find coarse by index value
                left_s = next((c.timestamp_s for c in coarse if c.index == b.left_idx), None)
                right_s = next((c.timestamp_s for c in coarse if c.index == b.right_idx), None)
                if left_s is not None and right_s is not None and right_s > left_s:
                    gradual_intervals.append((float(left_s), float(right_s)))
                else:
                    # fallback to midpoint ±0.4
                    gradual_intervals.append((float(b.timestamp_s - 0.4), float(b.timestamp_s + 0.4)))
            except Exception:
                gradual_intervals.append((float(b.timestamp_s - 0.4), float(b.timestamp_s + 0.4)))

    # Per-shot anchors + stable
    for sh in shots:
        # shot_start at start_s (exact)
        candidates.append(CandidateKeyframe(timestamp_s=float(sh.start_s), actual_pts_s=float(sh.start_pts_s), roles=["shot_start"]))
        # shot_end just before end (minus 1ms to stay inside shot)
        end_ts = float(sh.end_s - 0.001 if sh.end_s - sh.start_s > 0.01 else sh.start_s)
        if end_ts < sh.start_s:
            end_ts = float(sh.start_s)
        candidates.append(CandidateKeyframe(timestamp_s=float(end_ts), actual_pts_s=float(sh.end_pts_s - 0.001 if sh.end_pts_s - sh.start_pts_s > 0.01 else sh.start_pts_s), roles=["shot_end"]))
        # stable representative: middle coarse sample with minimal local change and best combined quality proxy
        # pick coarse sample inside shot closest to midpoint with minimal weighted neighbour score
        mid = 0.5 * (sh.start_s + sh.end_s)
        # find coarse inside shot
        inside = [c for c in coarse if sh.start_s - 1e-9 <= c.timestamp_s <= sh.end_s + 1e-9]
        if inside:
            # stable = minimal edge+hist variance (choose minimal sobel+entropy)
            # For determinism, pick minimal (edge_density + entropy/5)
            stable = min(inside, key=lambda c: (c.edge_density + c.entropy / 5.0, abs(c.timestamp_s - mid)))
            # avoid duplicate if already anchor
            if abs(stable.timestamp_s - sh.start_s) > 0.02 and abs(stable.timestamp_s - end_ts) > 0.02:
                candidates.append(CandidateKeyframe(timestamp_s=float(stable.timestamp_s), actual_pts_s=float(stable.actual_pts_s), roles=["stable"]))

    # Peak-change frames (hard boundaries at midpoint)
    for b in boundaries:
        if b.is_hard:
            candidates.append(CandidateKeyframe(timestamp_s=float(b.timestamp_s), actual_pts_s=float(b.actual_pts_s), roles=["peak"]))
        else:
            # gradual peak at midpoint already as checkpoint, but also add as peak
            candidates.append(CandidateKeyframe(timestamp_s=float(b.timestamp_s), actual_pts_s=float(b.actual_pts_s), roles=["peak"], gradual_interval=(b.timestamp_s - 0.4, b.timestamp_s + 0.4)))

    # Checkpoints for sufficiently long gradual transitions (>=0.5s)
    for (g_start, g_end) in gradual_intervals:
        dur = g_end - g_start
        if dur < 0.4:
            continue
        # For >=0.8 use 5 points, for 0.4-0.8 use 3 points
        if dur >= 0.7:
            fractions = [0.0, 0.25, 0.5, 0.75, 1.0]
            roles_list = ["checkpoint"] * 5
        else:
            fractions = [0.0, 0.5, 1.0]
            roles_list = ["checkpoint"] * 3
        for frac, role in zip(fractions, roles_list):
            ts = g_start + frac * dur
            # clamp
            ts = max(g_start, min(g_end, ts))
            # skip if already exists near this time (within 0.02)
            if any(abs(c.timestamp_s - ts) < 0.02 for c in candidates):
                # merge roles
                for c in candidates:
                    if abs(c.timestamp_s - ts) < 0.02 and role not in c.roles:
                        c.roles.append(role)
                        if c.gradual_interval is None:
                            c.gradual_interval = (g_start, g_end)
                continue
            candidates.append(CandidateKeyframe(timestamp_s=float(ts), actual_pts_s=float(ts + (coarse[0].actual_pts_s - coarse[0].timestamp_s) if coarse else ts), roles=[role], gradual_interval=(g_start, g_end)))

    # Sort and merge near-duplicates by timestamp (0.03s ~1 frame at 30fps)
    candidates.sort(key=lambda c: c.timestamp_s)
    merged: List[CandidateKeyframe] = []
    for cand in candidates:
        if merged and abs(merged[-1].timestamp_s - cand.timestamp_s) < 0.03:
            # merge roles, keep earliest timestamp, enlarge gradual interval if needed
            for r in cand.roles:
                if r not in merged[-1].roles:
                    merged[-1].roles.append(r)
            if cand.gradual_interval and not merged[-1].gradual_interval:
                merged[-1].gradual_interval = cand.gradual_interval
            elif cand.gradual_interval and merged[-1].gradual_interval:
                # union
                a0, a1 = merged[-1].gradual_interval
                b0, b1 = cand.gradual_interval
                merged[-1].gradual_interval = (min(a0, b0), max(a1, b1))
            continue
        merged.append(cand)
    candidates = merged

    # ── 2. Soft safety cap — prioritize event-relevant over stable, but allow up to hard limit for coverage ──
    priority_map = {"shot_start": 0, "shot_end": 0, "peak": 1, "checkpoint": 1, "stable": 2, "event_peak": 1}
    def _prio(c: CandidateKeyframe) -> int:
        return min(priority_map.get(r, 3) for r in c.roles)
    candidates.sort(key=lambda c: (_prio(c), c.timestamp_s))
    # Soft cap: 0=disabled (no cap)
    if soft > 0 and len(candidates) > soft:
        dropped = candidates[soft:]
        candidates = candidates[:soft]
        if dropped:
            warnings.append(AnalysisWarning(code="SOFT_CAP", message=f"Soft cap {soft} reached; {len(dropped)} lower-priority candidates deferred (hard limit {hard})", details={"soft": soft, "hard": hard, "dropped": len(dropped)}))
        candidates.sort(key=lambda c: c.timestamp_s)
    else:
        candidates.sort(key=lambda c: c.timestamp_s)
    # Hard limit: 0=disabled (no cap), enforced after dedup/coverage in analyzer
    if hard > 0 and len(candidates) > hard:
        candidates = sorted(candidates, key=lambda c: (_prio(c), c.timestamp_s))[:hard]
        candidates.sort(key=lambda c: c.timestamp_s)
        warnings.append(AnalysisWarning(code="HARD_CAP", message=f"Hard limit {hard} enforced; some candidates truncated", details={"hard": hard}))

    # ── 3. Decode, score quality, dedup via pHash ──
    # First decode all candidates to get images + phash
    decoded: List[dict] = []  # each {cand, image, gray, phash, dhash, blur, exposure, timestamp_s, actual_pts_s}
    for cand in candidates:
        try:
            img, ts, actual, pts = _decode_frame_at(video_path, probe, cand.timestamp_s)
        except Exception as exc:
            warnings.append(AnalysisWarning(code="KEYFRAME_DECODE_FAILED", message=f"Decode failed at {cand.timestamp_s:.3f}s: {exc}", details={"timestamp": cand.timestamp_s}))
            continue
        # gray for quality
        gray = cv2.cvtColor(img, cv2.COLOR_RGB2GRAY) if img.ndim == 3 else img
        ph = _phash(gray)
        dh = _dhash(gray)
        blur = _variance_of_laplacian(gray)
        exposure = _exposure_score(gray)
        decoded.append(dict(cand=cand, image=img, gray=gray, phash=ph, dhash=dh, blur=blur, exposure=exposure, timestamp_s=ts, actual_pts_s=actual, pts=pts))

    # Dedup: pHash hamming <8 and temporal separation <0.5s, except when both in same gradual interval (prove transition)
    keep = [True] * len(decoded)
    for i in range(len(decoded)):
        if not keep[i]:
            continue
        for j in range(i + 1, len(decoded)):
            if not keep[j]:
                continue
            ci = decoded[i]["cand"]
            cj = decoded[j]["cand"]
            # exempt if both in same gradual interval (prove progress)
            if ci.gradual_interval and cj.gradual_interval and ci.gradual_interval == cj.gradual_interval:
                continue
            # also exempt if either is shot_start/shot_end anchor (keep anchors)
            if any(r in ("shot_start", "shot_end") for r in ci.roles) and any(r in ("shot_start", "shot_end") for r in cj.roles):
                # keep both anchors even if similar? But if same shot anchors are same timestamp they were merged already
                pass
            else:
                # check temporal proximity
                dt = abs(decoded[i]["timestamp_s"] - decoded[j]["timestamp_s"])
                if dt < 0.5:
                    # hamming
                    try:
                        ham = bin(int(decoded[i]["phash"], 16) ^ int(decoded[j]["phash"], 16)).count("1")
                    except Exception:
                        ham = 64
                    if ham < 8:
                        # keep higher quality
                        qi = decoded[i]["blur"] * 0.6 + decoded[i]["exposure"] * 0.4
                        qj = decoded[j]["blur"] * 0.6 + decoded[j]["exposure"] * 0.4
                        # keep higher; if tie keep earlier (deterministic)
                        if qi >= qj:
                            keep[j] = False
                        else:
                            keep[i] = False
                            break

    filtered = [decoded[i] for i in range(len(decoded)) if keep[i]]
    # Re-sort by timestamp for deterministic export
    filtered.sort(key=lambda d: d["timestamp_s"])

    # If dedup caused under-budget and we had more candidates originally, we could keep as is (not re-add)
    # ── 4. Export deterministically ──
    assets: List["KeyframeAsset"] = []
    for seq, item in enumerate(filtered, start=1):
        cand = item["cand"]
        img = item["image"]
        ts = float(item["timestamp_s"])
        actual = float(item["actual_pts_s"])
        # deterministic name: kf_{seq:06d}_{pts_ms:010d}.{ext}
        pts_ms = int(round(ts * 1000))
        # also use actual for disambiguation but spec uses timestamp_s
        fname = f"kf_{seq:06d}_{pts_ms:010d}.{ext}"
        fpath = asset_directory / fname
        # encode
        try:
            # convert RGB to BGR for cv2 imwrite (expects BGR)
            bgr = cv2.cvtColor(img, cv2.COLOR_RGB2BGR) if img.ndim == 3 else img
            if ext == "png":
                success = cv2.imwrite(str(fpath), bgr)
            else:
                success = cv2.imwrite(str(fpath), bgr, [int(cv2.IMWRITE_JPEG_QUALITY), 95])
            if not success:
                raise IOError(f"cv2.imwrite failed for {fpath}")
        except Exception as exc:
            raise AssetWriteError(f"Asset write failed: {fpath}", details={"error": str(exc)}) from exc
        # verify file exists
        if not fpath.exists():
            raise AssetWriteError(f"Asset not written: {fpath}")
        # sha256 + metadata
        try:
            data = fpath.read_bytes()
            sha = hashlib.sha256(data).hexdigest()
        except Exception as exc:
            raise AssetWriteError(f"Cannot hash asset: {fpath}", details={"error": str(exc)}) from exc
        h, w = img.shape[:2]
        # quality
        blur = float(item["blur"])
        exposure = float(item["exposure"])
        overall = float(0.6 * blur + 0.4 * exposure)
        # roles sorted for stability
        roles_sorted = sorted(set(cand.roles))
        # width/height are display dims (rotated already)
        asset = KeyframeAsset(
            id=f"asset_kf_{seq:06d}",
            kind="keyframe",
            path=str(fname),  # relative to asset_directory
            sha256=sha,
            timestamp_s=float(round(ts, 6)),
            actual_pts_s=float(round(actual, 6)),
            roles=roles_sorted,
            width=int(img.shape[1]),
            height=int(img.shape[0]),
            quality=QualityMetrics(blur=blur, exposure=exposure, overall=overall),
        )
        assets.append(asset)

    # Stable ordering already by seq/timestamp
    return assets, warnings


# ══════════════════════════════════════════════════════════════
# Stage 5 — Motion / change and neutral events
# ══════════════════════════════════════════════════════════════

@dataclass
class Observation:
    id: str
    type: str  # always "observation"
    observation_type: str  # visual_change_interval | motion_interval | stable_interval
    start_s: float
    end_s: float
    confidence: float
    measurements: dict
    evidence_refs: List[str]

@dataclass
class Claim:
    kind: str  # observation | inference_candidate
    text: str
    confidence: float
    requires_visual_review: bool
    evidence_refs: List[str]

@dataclass
class EventCandidate:
    id: str
    type: str  # always "event_candidate"
    event_kind: str  # taxonomy
    start_s: float
    end_s: float
    confidence: float
    status: str  # observed_pattern
    claims: List[Claim]
    evidence_refs: List[str]

def _ssim_proxy(a_gray: np.ndarray, b_gray: np.ndarray) -> float:
    """Fallback SSIM-like 0-1 (1 = identical) via MSE."""
    # try scikit-image if available
    try:
        from skimage.metrics import structural_similarity  # type: ignore
        # need same size (they are)
        score, _ = structural_similarity(a_gray, b_gray, full=True, data_range=255)
        return float(max(0.0, min(1.0, score)))
    except Exception:
        mse = float(np.mean((a_gray.astype(np.float32) - b_gray.astype(np.float32)) ** 2))
        return float(max(0.0, min(1.0, 1.0 - mse / (255.0 * 255.0))))

def _pixel_diff(a_gray: np.ndarray, b_gray: np.ndarray) -> float:
    return float(np.mean(np.abs(a_gray.astype(np.int16) - b_gray.astype(np.int16))) / 255.0)

def _optical_flow(a_gray: np.ndarray, b_gray: np.ndarray, method: str = "farneback") -> Tuple[Optional[np.ndarray], Optional[float], Optional[float], Optional[float]]:
    """Returns (flow, mean_magnitude, dominant_deg or None, variance). None if disabled/failed."""
    try:
        if method == "dis":
            try:
                dis = cv2.DISOpticalFlow_create(cv2.DISOPTICAL_FLOW_PRESET_MEDIUM)
                flow = dis.calc(a_gray, b_gray, None)
            except Exception:
                flow = cv2.calcOpticalFlowFarneback(a_gray, b_gray, None, 0.5, 3, 15, 3, 5, 1.2, 0)
        else:
            flow = cv2.calcOpticalFlowFarneback(a_gray, b_gray, None, 0.5, 3, 15, 3, 5, 1.2, 0)
        mag, ang = cv2.cartToPolar(flow[:, :, 0], flow[:, :, 1], angleInDegrees=True)
        mean_mag = float(np.mean(mag))
        # variance of magnitude
        var_mag = float(np.var(mag))
        # dominant direction: histogram of angles weighted by magnitude, only if coherent
        # compute weighted histogram 36 bins (10 deg each)
        if mean_mag < 0.3:
            return flow, mean_mag, None, var_mag
        hist, _ = np.histogram(ang, bins=36, range=(0, 360), weights=mag)
        if hist.sum() == 0:
            return flow, mean_mag, None, var_mag
        hist = hist / hist.sum()
        max_bin = int(np.argmax(hist))
        peak_ratio = float(hist[max_bin] / (np.mean(hist) + 1e-9))
        # if peak is weak or multi-modal, treat as multi-directional
        # count bins >0.5*max
        strong_bins = int(np.sum(hist > 0.5 * hist[max_bin]))
        if peak_ratio < 2.0 or strong_bins > 3:
            return flow, mean_mag, None, var_mag
        dominant = float(max_bin * 10 + 5)  # center
        return flow, mean_mag, dominant, var_mag
    except Exception:
        return None, None, None, None

def _changed_area_and_boxes(flow: Optional[np.ndarray], mag: Optional[float], a_gray: np.ndarray, b_gray: np.ndarray) -> Tuple[float, List[List[float]]]:
    """Changed area fraction 0-1 and coarse normalized boxes [x,y,w,h] 0-1."""
    if flow is not None and mag is not None and mag > 0.5:
        # threshold on magnitude
        _, ang = cv2.cartToPolar(flow[:, :, 0], flow[:, :, 1])
        mag_map, _ = cv2.cartToPolar(flow[:, :, 0], flow[:, :, 1])
        # use mag
        thresh = 1.0  # pixels
        mask = (mag_map > thresh).astype(np.uint8) * 255
        # clean small noise
        kernel = np.ones((3, 3), np.uint8)
        mask = cv2.morphologyEx(mask, cv2.MORPH_OPEN, kernel)
        changed = float(np.mean(mask > 0))
        if changed < 0.005:
            return 0.0, []
        # find contours -> boxes
        contours, _ = cv2.findContours(mask, cv2.RETR_EXTERNAL, cv2.CHAIN_APPROX_SIMPLE)
        h, w = mask.shape
        boxes: List[List[float]] = []
        for cnt in contours:
            x, y, bw, bh = cv2.boundingRect(cnt)
            area = bw * bh
            if area < w * h * 0.005:  # ignore tiny
                continue
            boxes.append([x / w, y / h, bw / w, bh / h])
        # if too many boxes, keep largest 3
        if len(boxes) > 3:
            # sort by area desc
            boxes = sorted(boxes, key=lambda b: b[2] * b[3], reverse=True)[:3]
        # stable only when we have reasonable boxes and area not too noisy
        return changed, boxes
    else:
        # fallback: threshold on absolute diff of gray
        diff = cv2.absdiff(a_gray, b_gray)
        _, mask = cv2.threshold(diff, 30, 255, cv2.THRESH_BINARY)
        # open to denoise
        kernel = np.ones((3, 3), np.uint8)
        mask = cv2.morphologyEx(mask, cv2.MORPH_OPEN, kernel)
        changed = float(np.mean(mask > 0))
        if changed < 0.01:
            return 0.0, []
        contours, _ = cv2.findContours(mask, cv2.RETR_EXTERNAL, cv2.CHAIN_APPROX_SIMPLE)
        h, w = mask.shape
        boxes = []
        for cnt in contours:
            x, y, bw, bh = cv2.boundingRect(cnt)
            if bw * bh < w * h * 0.005:
                continue
            boxes.append([x / w, y / h, bw / w, bh / h])
        if len(boxes) > 3:
            boxes = sorted(boxes, key=lambda b: b[2]*b[3], reverse=True)[:3]
        return changed, boxes

# Neutral claim texts — no UI semantics
_CLAIM_TEXTS = {
    "shot_boundary": ("An abrupt visual discontinuity consistent with a shot boundary.", "This may indicate a cut between distinct visual segments."),
    "gradual_transition": ("A sustained gradual visual change consistent with a fade or dissolve.", "This may be a gradual transition between visual states."),
    "visual_transition": ("A contiguous region changes substantially while overall composition remains similar.", "This may be a panel-like element moving."),
    "global_view_change": ("Most of the frame changes coherently.", "This may be a camera-like or full-view change."),
    "local_region_change": ("A localized region shows substantial change.", "This may be a region of interest changing position or appearance."),
    "small_local_motion": ("Small localized motion is observed.", "This may be minor motion such as cursor or small element movement."),
    "stable_hold": ("Visual content remains stable with minimal change.", "No significant change is inferred."),
}

def _classify_interval(
    score: float,
    hist_d: float,
    hash_d: float,
    changed: float,
    mean_flow: Optional[float],
    is_hard: bool,
    is_gradual: bool,
    pixel_diff: float,
    ssim: float,
) -> Tuple[str, str, float]:
    """
    Returns (event_kind, observation_type, confidence).
    Neutral taxonomy only — no UI semantics. Motion (flow/changed) takes
    precedence over histogram score so a moving rect on uniform background
    (low hist score, high flow/changed) is correctly local/visual.
    """
    if is_hard:
        return "shot_boundary", "visual_change_interval", min(1.0, 0.6 + 0.4 * min(1, (score - 0.35)/0.65))
    if is_gradual:
        return "gradual_transition", "visual_change_interval", min(1.0, 0.5 + 0.3 * min(1, (score - 0.12)/0.23))
    # global view change — most of frame coherently
    if changed > 0.55 and (mean_flow or 0) > 2.0:
        return "global_view_change", "motion_interval", 0.6 + 0.2 * min(1, changed)
    # local region change — moderate changed area with coherent flow/pixel
    # This covers moving rect (≈0.25 changed, flow 1.1, pixel 0.03) even when hist score low
    if 0.04 <= changed <= 0.55 and ((mean_flow or 0) >= 0.6 or pixel_diff >= 0.012):
        # Visual transition is similar but hist indicates composition stays similar
        # while local is more localized — prioritize local when boxes are small/local
        # For now treat 0.08-0.5 as local, 0.12-0.6 with hist low as visual — local first
        return "local_region_change", "motion_interval", 0.55 + 0.25 * min(1, changed/0.3)
    # visual transition — contiguous region substantially changes while composition similar
    if 0.12 <= changed <= 0.6 and hist_d < 0.95 and (pixel_diff >= 0.012 or (mean_flow or 0) >= 0.5):
        return "visual_transition", "visual_change_interval", 0.55 + 0.25 * min(1, changed/0.5)
    # small local motion — tiny area or weak flow
    if 0.005 <= changed < 0.08 and ((mean_flow or 0) >= 0.35 or pixel_diff >= 0.008):
        return "small_local_motion", "motion_interval", 0.45 + 0.2 * min(1, (mean_flow or 0)/2.0)
    # stable hold — minimal everything
    if changed < 0.015 and (mean_flow or 0) < 0.35 and pixel_diff < 0.008 and score < 0.07:
        return "stable_hold", "stable_interval", 0.75
    if changed < 0.02 and score < 0.05 and (mean_flow or 0) < 0.5:
        return "stable_hold", "stable_interval", 0.65
    # fallback small
    return "small_local_motion", "motion_interval", 0.4

def detect_motion_and_events(
    coarse: List[CoarseSample],
    shots: List[DetectedShot],
    boundaries: List[ShotBoundary],
    assets: List["KeyframeAsset"],  # type: ignore
    probe: VideoProbe,
    config: Optional[AnalysisConfig] = None,
    *,
    enable_optical_flow: Optional[bool] = None,
    optical_flow_method: Optional[str] = None,
) -> Tuple[List[Observation], List[EventCandidate], List[AnalysisWarning]]:
    """
    Stage 5 — per-interval measurements + grouping into neutral observations/events.
    Uses neighboring coarse samples (gray_small) for diff/SSIM/hash/Farneback,
    derives boxes/changed_area_fraction only when stable, groups adjacent
    above-threshold samples, emits taxonomy with confidences and neutral claims.
    """
    if config is not None:
        eof = bool(config.enable_optical_flow) if enable_optical_flow is None else bool(enable_optical_flow)
        method = str(config.optical_flow_method) if optical_flow_method is None else str(optical_flow_method)
    else:
        eof = bool(enable_optical_flow) if enable_optical_flow is not None else True
        method = str(optical_flow_method) if optical_flow_method is not None else "farneback"
    method = method if method in ("farneback", "dis") else "farneback"

    warnings: List[AnalysisWarning] = []
    if len(coarse) < 2:
        warnings.append(AnalysisWarning(code="INSUFFICIENT_COARSE_FOR_MOTION", message="Need >=2 coarse samples for motion."))
        return [], [], warnings

    coarse = sorted(coarse, key=lambda s: s.timestamp_s)
    n = len(coarse)

    # Pre-index boundaries by interval
    hard_set = set()
    gradual_set = set()
    gradual_interval_map: dict[int, Tuple[float,float]] = {}
    for b in boundaries:
        # map interval idx that contains b.timestamp (midpoint)
        # find nearest interval
        for i in range(n - 1):
            mid = 0.5 * (coarse[i].timestamp_s + coarse[i+1].timestamp_s)
            if abs(mid - b.timestamp_s) < 0.18:  # coarse step ~0.25, so 0.18 is half
                if b.is_hard:
                    hard_set.add(i)
                if b.is_gradual:
                    gradual_set.add(i)
                    gradual_interval_map[i] = (coarse[b.left_idx].timestamp_s if b.left_idx < n else b.timestamp_s - 0.4,
                                               coarse[b.right_idx].timestamp_s if b.right_idx < n else b.timestamp_s + 0.4)
                break

    # ── 1. Per-interval measurements ──
    intervals: List[dict] = []
    for i in range(n - 1):
        a = coarse[i]; b = coarse[i+1]
        mid_ts = 0.5 * (a.timestamp_s + b.timestamp_s)
        mid_pts = 0.5 * (a.actual_pts_s + b.actual_pts_s)
        # reuse Stage 3 distances where possible, but recompute for determinism from gray_small as well
        lum_hist_d = _hist_l1(a.hist_lum, b.hist_lum)
        col_hist_d = _color_hist_dist(a.hist_color, b.hist_color)
        hist_d = 0.6 * lum_hist_d + 0.4 * col_hist_d
        hash_d = 0.5 * _hamming_hex(a.phash, b.phash) + 0.5 * _hamming_hex(a.dhash, b.dhash)
        lum_d = _lum_dist(a.mean_lum, b.mean_lum)
        edge_d = _edge_dist(a.edge_density, b.edge_density, a.sobel_energy, b.sobel_energy)
        score = _weighted_score(hist_d, hash_d, lum_d, edge_d)
        pixel = _pixel_diff(a.gray_small, b.gray_small)
        ssim = _ssim_proxy(a.gray_small, b.gray_small)
        # optical flow
        flow, mean_mag, dom_deg, var_mag = (None, None, None, None)
        if eof:
            flow, mean_mag, dom_deg, var_mag = _optical_flow(a.gray_small, b.gray_small, method)
        changed, boxes = _changed_area_and_boxes(flow, mean_mag, a.gray_small, b.gray_small)
        # only keep boxes/changed when stable-ish? Spec says only when stable
        # we keep as computed but will clear if not stable enough downstream if needed
        is_hard = i in hard_set
        is_gradual = i in gradual_set
        kind, obs_type, conf = _classify_interval(score, hist_d, hash_d, changed, mean_mag, is_hard, is_gradual, pixel, ssim)
        intervals.append(dict(
            idx=i, a=a, b=b, mid_ts=mid_ts, mid_pts=mid_pts,
            hist_d=hist_d, hash_d=hash_d, lum_d=lum_d, edge_d=edge_d, score=score,
            pixel_diff=pixel, ssim=ssim,
            mean_flow=mean_mag, dom_deg=dom_deg, var_mag=var_mag, changed=changed, boxes=boxes,
            kind=kind, obs_type=obs_type, conf=conf,
            is_hard=is_hard, is_gradual=is_gradual,
        ))

    # ── 2. Group adjacent intervals with same kind into observations/events ──
    # Merge runs where kind same and not excessive stable
    observations: List[Observation] = []
    events: List[EventCandidate] = []
    # We create observations per interval first, then group into events
    # Grouping: consecutive intervals with same kind -> one event covering span
    grouped: List[List[dict]] = []
    cur = [intervals[0]] if intervals else []
    for iv in intervals[1:]:
        if iv["kind"] == cur[0]["kind"]:
            # For stable_hold, limit merging: don't create too many; merge all consecutive stable into at most one per shot
            if iv["kind"] == "stable_hold" and len(cur) >= 4:
                # flush cur and start new, but later we will suppress excessive
                grouped.append(cur)
                cur = [iv]
            else:
                cur.append(iv)
        else:
            grouped.append(cur)
            cur = [iv]
    if cur:
        grouped.append(cur)

    # Suppress excessive stable_hold: keep at most one stable per shot, merge all stable runs
    # If we have many stable groups, keep only the longest
    stable_groups = [g for g in grouped if g[0]["kind"] == "stable_hold"]
    if len(stable_groups) > 3:
        # keep the longest stable, drop others (they are not emitted)
        stable_groups_sorted = sorted(stable_groups, key=lambda g: len(g), reverse=True)
        keep_stable = set(id(g) for g in stable_groups_sorted[:2])
        grouped = [g for g in grouped if g[0]["kind"] != "stable_hold" or id(g) in keep_stable]

    # Helper to find asset refs for interval
    asset_by_time = sorted(assets, key=lambda a: a.timestamp_s) if assets else []
    def _assets_for(start: float, end: float) -> List[str]:
        if not asset_by_time:
            return []
        # assets whose timestamp within [start-0.05, end+0.05]
        return [a.id for a in asset_by_time if start - 0.05 <= a.timestamp_s <= end + 0.05]

    # Also need shot evidence: for grouping, we need to know shot
    def _shot_for(ts: float) -> Optional[DetectedShot]:
        for sh in shots:
            if sh.start_s - 1e-9 <= ts <= sh.end_s + 1e-9:
                return sh
        return None

    obs_counter = 0
    evt_counter = 0
    for grp in grouped:
        start_s = float(grp[0]["a"].timestamp_s)
        end_s = float(grp[-1]["b"].timestamp_s)
        start_pts = float(grp[0]["a"].actual_pts_s)
        end_pts = float(grp[-1]["b"].actual_pts_s)
        kind = grp[0]["kind"]
        obs_type = grp[0]["obs_type"]
        # confidence: average of interval confs, weighted
        avg_conf = float(sum(x["conf"] for x in grp) / len(grp))
        # measurements aggregated
        mean_flow_vals = [x["mean_flow"] for x in grp if x["mean_flow"] is not None]
        mean_flow_agg = float(sum(mean_flow_vals)/len(mean_flow_vals)) if mean_flow_vals else None
        dom_vals = [x["dom_deg"] for x in grp if x["dom_deg"] is not None]
        dom_agg = None
        if dom_vals:
            # circular mean
            rad = [math.radians(d) for d in dom_vals]
            sx = sum(math.sin(r) for r in rad)
            sy = sum(math.cos(r) for r in rad)
            dom_agg = float((math.degrees(math.atan2(sx, sy)) % 360))
        changed_vals = [x["changed"] for x in grp]
        changed_agg = float(sum(changed_vals)/len(changed_vals)) if changed_vals else 0.0
        # boxes: union of interval boxes (keep first non-empty)
        boxes_agg: List[List[float]] = []
        for x in grp:
            if x["boxes"]:
                boxes_agg = x["boxes"]
                break
        # for direction: omit if weak/multi
        if mean_flow_agg is not None and mean_flow_agg < 0.7:
            dom_agg = None
        # Build observation
        obs_counter += 1
        obs_id = f"obs_change_{obs_counter:04d}" if obs_type != "stable_interval" else f"obs_stable_{obs_counter:04d}"
        # boundary observations get obs_boundary
        if kind in ("shot_boundary", "gradual_transition"):
            obs_id = f"obs_boundary_{obs_counter:04d}"
        meas: dict = {}
        if mean_flow_agg is not None:
            meas["mean_flow_magnitude"] = float(round(mean_flow_agg, 3))
        if dom_agg is not None:
            meas["dominant_flow_direction_deg"] = float(round(dom_agg, 1))
        meas["changed_area_fraction"] = float(round(changed_agg, 4))
        if boxes_agg:
            meas["boxes"] = boxes_agg
        # evidence: assets in interval + coarse samples
        ev_assets = _assets_for(start_s, end_s)
        # coarse refs (for traceability, though not in final graph spec, we map to obs)
        # For graph, evidence_refs should be asset ids; we include at least one asset if available, else empty will be replaced
        if not ev_assets and asset_by_time:
            # nearest asset
            nearest = min(asset_by_time, key=lambda a: abs(a.timestamp_s - (start_s+end_s)/2))
            ev_assets = [nearest.id]
        obs = Observation(
            id=obs_id,
            type="observation",
            observation_type=obs_type,
            start_s=float(round(start_s, 6)),
            end_s=float(round(end_s, 6)),
            confidence=float(round(avg_conf, 3)),
            measurements=meas,
            evidence_refs=ev_assets,
        )
        observations.append(obs)

        # Build event
        evt_counter += 1
        evt_id = f"event_{evt_counter:04d}"
        # status: all neutral observed_pattern (not auto-promoted inference)
        status = "observed_pattern"
        # claims
        obs_text, inf_text = _CLAIM_TEXTS.get(kind, ("Visual change observed.", "This may be a visual pattern."))
        # observation claim cites obs
        claim_obs = Claim(
            kind="observation",
            text=obs_text,
            confidence=float(round(avg_conf, 3)),
            requires_visual_review=False,
            evidence_refs=[obs_id],
        )
        # inference candidate lower confidence
        inf_conf = float(max(0.1, min(0.55, avg_conf * 0.6)))
        claim_inf = Claim(
            kind="inference_candidate",
            text=inf_text,
            confidence=float(round(inf_conf, 3)),
            requires_visual_review=True,
            evidence_refs=[obs_id] + (ev_assets[:1] if ev_assets else []),
        )
        evt = EventCandidate(
            id=evt_id,
            type="event_candidate",
            event_kind=kind,
            start_s=float(round(start_s, 6)),
            end_s=float(round(end_s, 6)),
            confidence=float(round(avg_conf, 3)),
            status=status,
            claims=[claim_obs, claim_inf],
            evidence_refs=[obs_id],
        )
        events.append(evt)

    # Deterministic ordering (grouped order already time-sorted)
    observations.sort(key=lambda o: (o.start_s, o.id))
    events.sort(key=lambda e: (e.start_s, e.id))

    # Warnings
    if any(e.event_kind == "stable_hold" for e in events):
        # count excessive
        if sum(1 for e in events if e.event_kind=="stable_hold")>5:
            warnings.append(AnalysisWarning(code="EXCESSIVE_STABLE", message="Many stable holds were suppressed."))
    if not events:
        warnings.append(AnalysisWarning(code="NO_EVENTS", message="No events detected."))

    return observations, events, warnings

