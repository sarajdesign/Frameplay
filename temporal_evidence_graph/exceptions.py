from typing import Optional


class TemporalEvidenceGraphError(Exception):
    """Base exception for Temporal Evidence Graph errors."""
    
    def __init__(self, message: str, details: Optional[dict] = None):
        super().__init__(message)
        self.message = message
        self.details = details or {}
    
    def __str__(self) -> str:
        if self.details:
            return f"{self.message} | Details: {self.details}"
        return self.message


class VideoDecodeError(TemporalEvidenceGraphError):
    """Raised when video cannot be decoded or probed."""
    pass


class AssetWriteError(TemporalEvidenceGraphError):
    """Raised when keyframe asset cannot be written."""
    pass


class GraphValidationError(TemporalEvidenceGraphError):
    """Raised when graph fails schema validation or has dangling references."""
    pass


class ConfigurationError(TemporalEvidenceGraphError):
    """Raised when AnalysisConfig validation fails."""
    pass