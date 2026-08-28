"""
Core image processing helper for Frameplay C# CLI.
Keeps cv2 frame slicing in Python; invoked by the C# host via subprocess.

Outputs a JSON array to stdout: [{"timestamp_ms": int, "data": base64_jpeg}, ...]
Writes diagnostics to stderr so stdout stays pure JSON.
"""
import sys
import cv2
import json
import base64
import argparse


def extract_frames_to_memory(video_path: str, target_fps: int):
    """Slices video at target FPS and encodes frames to JPEG bytes in memory."""
    vid = cv2.VideoCapture(video_path)
    if not vid.isOpened():
        raise ValueError(f"Could not open video file: {video_path}")

    source_fps = vid.get(cv2.CAP_PROP_FPS)
    # Fallback if fps metadata is missing/corrupt
    if source_fps is None or source_fps <= 0 or source_fps != source_fps:  # NaN check
        source_fps = float(target_fps)

    hop = max(1, round(source_fps / target_fps))

    frame_idx = 0
    encoded_frames = []

    while vid.isOpened():
        ret, frame = vid.read()
        if not ret:
            break

        if frame_idx % hop == 0:
            timestamp_ms = int((frame_idx / source_fps) * 1000)
            success, buffer = cv2.imencode('.jpg', frame)
            if success:
                encoded_frames.append((timestamp_ms, buffer.tobytes()))

        frame_idx += 1

    vid.release()
    return encoded_frames


def main():
    parser = argparse.ArgumentParser(description="Extract frames to base64 JSON for Frameplay C# host")
    parser.add_argument("video_path", help="Path to MP4 prototype video")
    parser.add_argument("--fps", type=int, default=15, help="Target frame rate extraction frequency")
    args = parser.parse_args()

    try:
        frames = extract_frames_to_memory(args.video_path, args.fps)
    except Exception as e:
        print(f"Error slicing video: {e}", file=sys.stderr)
        sys.exit(1)

    # Emit JSON array to stdout (pure, no logs)
    payload = [
        {"timestamp_ms": ts, "data": base64.b64encode(data).decode("ascii")}
        for ts, data in frames
    ]
    json.dump(payload, sys.stdout)
    sys.stdout.flush()

    # Diagnostics to stderr (not stdout) so C# can parse stdout cleanly
    print(f"Extracted {len(payload)} frames", file=sys.stderr)


if __name__ == "__main__":
    main()
