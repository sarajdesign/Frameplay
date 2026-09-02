from __future__ import annotations
from dataclasses import dataclass, field
from pathlib import Path
from typing import Any, Literal, Optional
from pydantic import BaseModel, Field, field_validator, model_validator, ConfigDict
import hashlib
import json


class QualityMetrics(BaseModel):
    """Quality metrics for a keyframe asset."""
    model_config = ConfigDict(frozen=True, extra='forbid')
    
    blur: float = Field(ge=0.0, le=1.0, description="Laplacian variance normalized, higher=sharper")
    exposure: float = Field(ge=0.0, le=1.0, description="Exposure/clipping score, higher=better")
    overall: float = Field(ge=0.0, le=1.0, description="Combined quality score")


class TimeRange(BaseModel):
    """Time range in seconds."""
    model_config = ConfigDict(frozen=True, extra='forbid')
    
    start_s: float = Field(ge=0.0)
    end_s: float = Field(ge=0.0)
    
    @model_validator(mode='after')
    def validate_range(self) -> TimeRange:
        if self.end_s < self.start_s:
            raise ValueError("end_s must be >= start_s")
        return self


class DisplayInfo(BaseModel):
    """Display properties of the video."""
    model_config = ConfigDict(frozen=True, extra='forbid')
    
    width: int = Field(gt=0)
    height: int = Field(gt=0)
    rotation_degrees: int = Field(ge=0, le=360, default=0)


class TimingInfo(BaseModel):
    """Timing properties of the video."""
    model_config = ConfigDict(frozen=True, extra='forbid')
    
    vfr_detected: bool
    timebase: str = Field(default="pts_normalized_seconds")


class SourceMeta(BaseModel):
    """Source video metadata."""
    model_config = ConfigDict(frozen=True, extra='forbid')
    
    content_sha256: str
    duration_s: float = Field(gt=0.0)
    display: DisplayInfo
    timing: TimingInfo


class KeyframeAsset(BaseModel):
    """Exported keyframe asset metadata."""
    model_config = ConfigDict(frozen=True, extra='forbid')
    
    id: str
    kind: Literal["keyframe"] = "keyframe"
    path: str
    sha256: str
    timestamp_s: float = Field(ge=0.0)
    actual_pts_s: float = Field(ge=0.0)
    roles: list[str] = Field(default_factory=list)
    width: int = Field(gt=0)
    height: int = Field(gt=0)
    quality: QualityMetrics


class AnalysisWarning(BaseModel):
    """Warning generated during analysis."""
    model_config = ConfigDict(frozen=True, extra='forbid')
    
    code: str
    message: str
    time_range: Optional[TimeRange] = None
    details: dict = Field(default_factory=dict)


class AnalysisConfig(BaseModel):
    """Configuration for TEG analysis. All values validated at construction."""
    model_config = ConfigDict(frozen=True, extra='forbid')
    
    coarse_samples_per_second: float = Field(default=0.0, ge=0.0, le=60.0, description="0 = native FPS (probe avg/nominal), else fixed c/s. 0 is native for local TEG.")
    max_samples: int = Field(default=500, gt=0, le=10000)
    analysis_max_dimension: int = Field(default=512, gt=0, le=2048)
    hard_cut_threshold: float = Field(default=0.35, ge=0.0, le=1.0)
    gradual_change_threshold: float = Field(default=0.12, ge=0.0, le=1.0)
    minimum_shot_duration_s: float = Field(default=0.3, ge=0.05, le=5.0)
    keyframe_budget: int = Field(default=0, ge=0, le=200, description="Soft cap — 0=disabled (no cap), else preferred max keyframes; exceeded only to cover uncovered events up to hard limit")
    hard_keyframe_limit: int = Field(default=0, ge=0, le=500, description="Hard safety cap — 0=disabled (no cap), never exceed even for event coverage")
    teg_passes: int = Field(default=2, ge=1, le=5, description="Number of TEG passes — 1=single, 2=verify (default, denser around Pass 1 boundaries), 3+=refine")
    keyframe_format: Literal["png", "jpeg"] = Field(default="png")
    enable_optical_flow: bool = Field(default=True)
    optical_flow_method: Literal["farneback", "dis"] = Field(default="farneback")
    rounding_decimals: int = Field(default=6, ge=0, le=12)
    deterministic: bool = Field(default=True)
    strict_validation: bool = Field(default=True)
    
    @field_validator('coarse_samples_per_second')
    @classmethod
    def validate_fps(cls, v: float) -> float:
        if v < 0:
            raise ValueError("coarse_samples_per_second must be >= 0")
        return v
    
    def canonical_json(self) -> str:
        """Return canonical JSON for hashing (sorted keys, no whitespace)."""
        return json.dumps(
            self.model_dump(mode='json'),
            separators=(',', ':'),
            sort_keys=True
        )
    
    def config_hash(self) -> str:
        """SHA-256 hash of canonical config (first 16 chars)."""
        return hashlib.sha256(self.canonical_json().encode()).hexdigest()[:16]


class AnalysisResult(BaseModel):
    """Result of TEG analysis."""
    model_config = ConfigDict(frozen=True, extra='forbid')
    
    graph: dict
    keyframes: list[KeyframeAsset]
    warnings: list[AnalysisWarning]
    source_meta: SourceMeta
    effective_config: dict