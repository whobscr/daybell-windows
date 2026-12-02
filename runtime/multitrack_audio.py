"""Inspect and prepare multi-track recordings for local transcription."""
from __future__ import annotations

import math
import wave
from pathlib import Path


SAMPLE_RATE = 16_000


def inspect_audio_streams(source_path: str) -> dict:
    """Return stable stream-index metadata without decoding or modifying the source."""
    import av

    source = Path(source_path).expanduser().resolve()
    if not source.is_file():
        raise FileNotFoundError("Recording file does not exist")
    streams = []
    with av.open(str(source), mode="r") as container:
        for stream in container.streams:
            if stream.type != "audio":
                continue
            context = stream.codec_context
            layout = getattr(context, "layout", None)
            channels = getattr(layout, "nb_channels", None)
            duration = None
            if stream.duration is not None and stream.time_base is not None:
                duration = float(stream.duration * stream.time_base)
            start = None
            if stream.start_time is not None and stream.time_base is not None:
                start = float(stream.start_time * stream.time_base)
            streams.append({
                "stream_index": int(stream.index),
                "codec": str(context.name or "unknown"),
                "sample_rate_hz": int(context.sample_rate or 0),
                "channels": int(channels or 0),
                "channel_layout": str(layout.name if layout is not None else "unknown"),
                "duration_seconds": duration,
                "start_seconds": start,
                "language": (stream.metadata or {}).get("language"),
                "title": (stream.metadata or {}).get("title"),
                "default": bool((stream.disposition or {}).get("default", False)),
            })
    if not streams:
        raise ValueError("Recording contains no audio streams")
    return {"streams": streams, "default_stream_index": streams[0]["stream_index"]}


def _decode_stream(container, stream):
    import numpy as np
    import av

    resampler = av.AudioResampler(format="s16", layout="mono", rate=SAMPLE_RATE)
    chunks = []
    first_timestamp = None
    def collect(frames):
        nonlocal first_timestamp
        if frames is None:
            return
        for frame in frames if isinstance(frames, list) else [frames]:
            if first_timestamp is None and frame.pts is not None and frame.time_base is not None:
                first_timestamp = float(frame.pts * frame.time_base)
            values = frame.to_ndarray().reshape(-1).astype(np.int16, copy=False)
            if values.size:
                chunks.append(values.copy())

    for frame in container.decode(stream):
        collect(resampler.resample(frame))
    collect(resampler.resample(None))
    if not chunks:
        raise ValueError(f"Audio stream {stream.index} decoded to no samples")
    return np.concatenate(chunks), (first_timestamp or 0.0)


def prepare_audio_streams(source_path: str, output_path: str,
                          stream_indices: list[int] | None = None) -> dict:
    """Decode selected streams, align by media timestamps, and mix to mono PCM16/16k.

    The default is the first audio stream, preserving the previous behaviour.
    When several streams are selected, they are aligned to their first decoded
    timestamps and averaged to avoid clipping. The original file is never changed.
    """
    import av
    import numpy as np

    source = Path(source_path).expanduser().resolve()
    target = Path(output_path).expanduser().resolve()
    target.parent.mkdir(parents=True, exist_ok=True)
    with av.open(str(source), mode="r") as container:
        available = [stream for stream in container.streams if stream.type == "audio"]
        if not available:
            raise ValueError("Recording contains no audio stream")
        by_index = {int(stream.index): stream for stream in available}
        selected = [by_index[available[0].index]] if stream_indices is None else [
            by_index[index] for index in stream_indices if index in by_index
        ]
        if not selected or len(selected) != len(set(stream_indices or [selected[0].index])):
            raise ValueError("Select one or more valid audio stream indices")
        decoded = []
        for stream in selected:
            container.seek(0, backward=True, any_frame=False)
            decoded.append(_decode_stream(container, stream))

    origin = min(offset for _, offset in decoded)
    starts = [max(0, int(round((offset - origin) * SAMPLE_RATE))) for _, offset in decoded]
    total = max(start + samples.size for (samples, _), start in zip(decoded, starts, strict=True))
    mixed = np.zeros(total, dtype=np.float64)
    contributors = np.zeros(total, dtype=np.float64)
    for (samples, _), start in zip(decoded, starts, strict=True):
        end = start + samples.size
        mixed[start:end] += samples.astype(np.float64)
        contributors[start:end] += 1.0
    active = contributors > 0
    mixed[active] /= contributors[active]
    pcm = np.clip(np.rint(mixed), -32768, 32767).astype(np.int16)

    with wave.open(str(target), "wb") as output:
        output.setnchannels(1)
        output.setsampwidth(2)
        output.setframerate(SAMPLE_RATE)
        output.writeframes(pcm.tobytes())

    return {
        "path": str(target),
        "selected_stream_indices": [int(stream.index) for stream in selected],
        "sample_rate_hz": SAMPLE_RATE,
        "channels": 1,
        "duration_seconds": pcm.size / SAMPLE_RATE,
        "mix": len(selected) > 1,
    }
