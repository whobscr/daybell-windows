"""Allowlisted final Whisper transcription for DayBell's isolated audio runtime."""
from __future__ import annotations

import json
import os
from pathlib import Path
from typing import Any

MODEL_ID = "small"
MODEL_REPOSITORY = "Systran/faster-whisper-small"
ALLOWED_MODELS = {"tiny", "base", "small"}
LANGUAGE = "ru"


def data_root() -> Path:
    local = Path(os.environ.get("LOCALAPPDATA") or (Path.home() / "AppData" / "Local"))
    return local / "DayBell"


def model_root(model_id: str = MODEL_ID) -> Path:
    if model_id not in ALLOWED_MODELS:
        raise ValueError("Unsupported Whisper model")
    root = (data_root() / "models").resolve()
    target = (root / ("whisper-" + model_id)).resolve()
    if target.parent != root:
        raise ValueError("Invalid Whisper model path")
    return target


def model_status(model_id: str = MODEL_ID) -> dict[str, Any]:
    target = model_root(model_id)
    required = ("config.json", "model.bin", "tokenizer.json")
    installed = target.is_dir() and all((target / name).is_file() for name in required)
    files = {
        name: {"size_bytes": (target / name).stat().st_size}
        for name in required if installed
    }
    return {
        "id": model_id,
        "repository": MODEL_REPOSITORY if model_id == "small" else "Systran/faster-whisper-" + model_id,
        "installed": installed,
        "path": str(target),
        "files": files,
        "language": LANGUAGE,
        "provider": "CPU",
        "compute_type": "int8",
    }


def install_model(model_id: str = MODEL_ID) -> dict[str, Any]:
    from faster_whisper.utils import download_model

    target = model_root(model_id)
    target.parent.mkdir(parents=True, exist_ok=True)
    cache = data_root() / "hf-cache"
    cache.mkdir(parents=True, exist_ok=True)
    download_model(model_id, output_dir=str(target), cache_dir=str(cache))
    status = model_status(model_id)
    if not status["installed"]:
        raise RuntimeError("Whisper download completed but required model files are missing")
    (target / "daybell-model.json").write_text(json.dumps({
        "id": model_id,
        "repository": status["repository"],
        "language": LANGUAGE,
        "installed_by": "DayBell",
    }, ensure_ascii=False, indent=2), encoding="utf-8")
    return model_status(model_id)


def remove_model(model_id: str = MODEL_ID) -> dict[str, Any]:
    import shutil

    target = model_root(model_id)
    if target.exists():
        shutil.rmtree(target)
    return {"id": model_id, "removed": True, "path": str(target)}


def transcribe(
    source_path: str,
    model_id: str = MODEL_ID,
    language: str = LANGUAGE,
    beam_size: int = 5,
    word_timestamps: bool = True,
) -> dict[str, Any]:
    """Transcribe a media file with the allowlisted CPU int8 model.

    faster-whisper decodes common audio/video containers through PyAV, which
    bundles FFmpeg libraries. The current version uses the first audio stream.
    """
    source = Path(source_path).expanduser().resolve()
    if not source.is_file():
        raise FileNotFoundError("Recording file does not exist")
    if source.stat().st_size <= 0:
        raise ValueError("Recording file is empty")
    if model_id not in ALLOWED_MODELS:
        raise ValueError("Unsupported Whisper model")
    if language not in {"ru", "en", "auto"}:
        raise ValueError("Unsupported transcription language")
    target = model_root(model_id)
    if not model_status(model_id)["installed"]:
        raise FileNotFoundError("Whisper model is not installed")
    from faster_whisper import WhisperModel

    model = WhisperModel(str(target), device="cpu", compute_type="int8", cpu_threads=max(1, min(os.cpu_count() or 4, 8)))
    try:
        segments, info = model.transcribe(
            str(source),
            language=None if language == "auto" else language,
            beam_size=max(1, min(int(beam_size), 5)),
            word_timestamps=bool(word_timestamps),
            vad_filter=False,
            condition_on_previous_text=True,
        )
        result_segments = []
        full_text = []
        for segment in segments:
            text = segment.text.strip()
            if text:
                full_text.append(text)
            words = []
            if word_timestamps and segment.words:
                words = [{
                    "start": float(word.start),
                    "end": float(word.end),
                    "text": word.word,
                    "probability": float(word.probability),
                } for word in segment.words]
            result_segments.append({
                "start": float(segment.start),
                "end": float(segment.end),
                "text": text,
                "words": words,
                "avg_logprob": float(segment.avg_logprob),
                "no_speech_prob": float(segment.no_speech_prob),
            })
        return {
            "model_id": model_id,
            "model_repository": MODEL_REPOSITORY if model_id == "small" else "Systran/faster-whisper-" + model_id,
            "language": info.language,
            "language_probability": float(info.language_probability),
            "duration": float(info.duration),
            "duration_after_vad": float(info.duration_after_vad) if info.duration_after_vad is not None else None,
            "device": "cpu",
            "compute_type": "int8",
            "source_name": source.name,
            "text": "\n".join(full_text),
            "segments": result_segments,
        }
    finally:
        del model
