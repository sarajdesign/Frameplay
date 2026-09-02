"""Public API — single importable module per prompt.md:17"""
from .models import AnalysisConfig, AnalysisResult, KeyframeAsset, AnalysisWarning, SourceMeta, DisplayInfo, TimingInfo
from .exceptions import TemporalEvidenceGraphError, VideoDecodeError, AssetWriteError, GraphValidationError
from .analyzer import TemporalEvidenceGraphAnalyzer, analyze_mp4_to_teg
from .pipeline import VideoProbe, CoarseSample, DetectedShot, SceneGroup, ShotBoundary, Observation, EventCandidate

__all__ = [
    "TemporalEvidenceGraphAnalyzer",
    "AnalysisConfig",
    "AnalysisResult",
    "KeyframeAsset",
    "AnalysisWarning",
    "SourceMeta",
    "DisplayInfo",
    "TimingInfo",
    "TemporalEvidenceGraphError",
    "VideoDecodeError",
    "AssetWriteError",
    "GraphValidationError",
    "analyze_mp4_to_teg",
    # pipeline internals exposed for advanced use/testing
    "VideoProbe",
    "CoarseSample",
    "DetectedShot",
    "SceneGroup",
    "ShotBoundary",
    "Observation",
    "EventCandidate",
]
