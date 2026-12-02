"""Local pyannote diarization and SpeechBrain ECAPA compatible with PersonalHub."""
from __future__ import annotations

import gc
import math
import os
import wave
from collections import defaultdict
from pathlib import Path
from typing import Any

from gpu_resource_manager import GpuResourceManager

DIARIZATION_MODEL = "pyannote/speaker-diarization-community-1"
EMBEDDING_MODEL = "speechbrain/spkrec-ecapa-voxceleb"
EMBEDDING_MODEL_VERSION = "speechbrain/spkrec-ecapa-voxceleb"
EMBEDDING_PREPROCESSING = "personalhub-ecapa-v1"
SAMPLE_RATE = 16_000
EMBEDDING_DIMENSION = 192
MATCH_THRESHOLD = 0.55
MATCH_MARGIN = 0.08
MIN_TURN_SECONDS = 1.5
MIN_SEGMENT_SECONDS = 0.25
MAX_SPEAKER_SECONDS = 30.0


def _load_waveform(path: str):
    import torch

    with wave.open(path, "rb") as audio:
        if (audio.getnchannels() != 1 or audio.getframerate() != SAMPLE_RATE
                or audio.getsampwidth() != 2 or audio.getcomptype() != "NONE"):
            raise ValueError("Speaker audio must be uncompressed mono 16 kHz PCM16 WAV")
        frame_count = audio.getnframes()
        if frame_count <= 0:
            raise ValueError("Speaker audio is empty")
        pcm = bytearray(audio.readframes(frame_count))
    waveform = torch.frombuffer(pcm, dtype=torch.int16)
    waveform = waveform.to(dtype=torch.float32).div_(32768.0).unsqueeze(0)
    return {"waveform": waveform, "sample_rate": SAMPLE_RATE}, waveform.squeeze(0), frame_count


def _serialize_annotation(annotation: Any) -> list[dict]:
    return sorted(
        [{"start": float(segment.start), "end": float(segment.end), "speaker": str(speaker)}
         for segment, _, speaker in annotation.itertracks(yield_label=True)],
        key=lambda item: (item["start"], item["end"], item["speaker"]),
    )


def build_speaker_annotations(turns: list[dict], exclusive_turns: list[dict],
                              segments: list[dict]) -> dict:
    bounds: dict[str, dict] = {}
    normalized_turns = []
    for item in turns:
        speaker = str(item["speaker"])
        start, end = float(item["start"]), float(item["end"])
        if start < 0 or end <= start:
            continue
        normalized_turns.append({"speaker": speaker, "start": start, "end": end})
        current = bounds.setdefault(speaker, {"first": start, "last": end, "turn_count": 0})
        current["first"] = min(current["first"], start)
        current["last"] = max(current["last"], end)
        current["turn_count"] += 1

    ordered = sorted(bounds, key=lambda key: (bounds[key]["first"], key))
    speakers = [{
        "speaker_key": key,
        "first_seen_seconds": bounds[key]["first"],
        "last_seen_seconds": bounds[key]["last"],
        "turn_count": bounds[key]["turn_count"],
    } for key in ordered]

    valid_exclusive = [
        {"speaker": str(item["speaker"]), "start": float(item["start"]), "end": float(item["end"])}
        for item in exclusive_turns
        if str(item["speaker"]) in bounds and float(item["start"]) >= 0
        and float(item["end"]) > float(item["start"])
    ]
    assignments = []
    for segment in segments:
        start, end = float(segment["start"]), float(segment["end"])
        duration = max(0.0, end - start)
        overlap: dict[str, float] = defaultdict(float)
        for turn in valid_exclusive:
            amount = max(0.0, min(end, turn["end"]) - max(start, turn["start"]))
            if amount:
                overlap[turn["speaker"]] += amount
        ranked = sorted(overlap.items(), key=lambda item: (-item[1], item[0]))
        if not ranked or duration <= 0:
            assignments.append({"speaker_key": None, "overlap_ratio": None})
            continue
        best_key, best = ranked[0]
        second = ranked[1][1] if len(ranked) > 1 else 0.0
        ratio = min(1.0, best / duration)
        if ratio >= 0.5 and best - second >= duration * 0.1:
            assignments.append({"speaker_key": best_key, "overlap_ratio": ratio})
        else:
            assignments.append({"speaker_key": None, "overlap_ratio": None})
    return {"speakers": speakers, "turns": normalized_turns, "assignments": assignments}


def _normalise(vector: list[float]) -> list[float]:
    norm = math.sqrt(sum(value * value for value in vector))
    if not norm:
        raise ValueError("Speaker embedding has zero norm")
    return [value / norm for value in vector]


def _extract_embeddings(waveform, frame_count: int, turns: list[dict], hf_home: Path) -> dict[str, list[float]]:
    import torch
    from speechbrain.inference.speaker import EncoderClassifier

    grouped: dict[str, list[tuple[int, int]]] = defaultdict(list)
    for turn in turns:
        key = str(turn["speaker"])
        start = max(0, int(float(turn["start"]) * SAMPLE_RATE))
        end = min(frame_count, int(float(turn["end"]) * SAMPLE_RATE))
        if end - start >= int(MIN_SEGMENT_SECONDS * SAMPLE_RATE):
            grouped[key].append((start, end))
    if not grouped:
        return {}

    savedir = hf_home / "speaker-embedding-ecapa"
    savedir.mkdir(parents=True, exist_ok=True)
    encoder = EncoderClassifier.from_hparams(
        source=EMBEDDING_MODEL, savedir=str(savedir), run_opts={"device": "cpu"}
    )
    result: dict[str, list[float]] = {}
    try:
        for speaker, intervals in grouped.items():
            chunks, remaining = [], int(MAX_SPEAKER_SECONDS * SAMPLE_RATE)
            for start, end in sorted(intervals, key=lambda pair: pair[1] - pair[0], reverse=True):
                if remaining <= 0:
                    break
                stop = min(end, start + remaining)
                crop = waveform[start:stop]
                if crop.numel():
                    chunks.append(crop)
                    remaining -= crop.numel()
            if not chunks:
                continue
            speech = torch.cat(chunks)
            if speech.numel() < int(MIN_TURN_SECONDS * SAMPLE_RATE):
                continue
            vectors = []
            chunk_size = 8 * SAMPLE_RATE
            for offset in range(0, speech.numel(), chunk_size):
                crop = speech[offset:offset + chunk_size]
                if crop.numel() < int(MIN_TURN_SECONDS * SAMPLE_RATE):
                    continue
                with torch.inference_mode():
                    encoded = encoder.encode_batch(crop.unsqueeze(0))
                vector = [float(value) for value in encoded.detach().cpu().reshape(-1).tolist()]
                if len(vector) != EMBEDDING_DIMENSION:
                    raise ValueError("SpeechBrain ECAPA returned an unexpected embedding dimension")
                vectors.append(_normalise(vector))
            if vectors:
                width = len(vectors[0])
                mean = [sum(vector[i] for vector in vectors) / len(vectors) for i in range(width)]
                result[speaker] = _normalise(mean)
    finally:
        del encoder
        gc.collect()
    return result


def _match_profile(embedding: list[float], profiles: list[dict]) -> str | None:
    ranked = []
    for profile in profiles:
        vector = profile.get("embedding")
        if not isinstance(vector, list) or len(vector) != EMBEDDING_DIMENSION:
            continue
        if profile.get("embedding_model") != EMBEDDING_MODEL:
            continue
        if profile.get("embedding_model_version") != EMBEDDING_MODEL_VERSION:
            continue
        if profile.get("embedding_preprocessing") != EMBEDDING_PREPROCESSING:
            continue
        norm = math.sqrt(sum(float(value) ** 2 for value in vector))
        if not 0.98 <= norm <= 1.02:
            continue
        score = sum(float(a) * float(b) for a, b in zip(embedding, vector, strict=True))
        ranked.append((score, str(profile["id"])))
    ranked.sort(reverse=True)
    if not ranked or ranked[0][0] < MATCH_THRESHOLD:
        return None
    if len(ranked) > 1 and ranked[0][0] - ranked[1][0] < MATCH_MARGIN:
        return None
    return ranked[0][1]


def prepare_first_audio_stream(source_path: str, output_path: str) -> str:
    """Decode the first media audio stream to mono 16 kHz PCM16 WAV.

    PyAV uses the FFmpeg libraries already shipped with faster-whisper. The
    current local route deliberately selects the first stream; multi-track
    OBS mixing and explicit track selection remain a separate phase.
    """
    import av
    import numpy as np

    source = Path(source_path).expanduser().resolve()
    target = Path(output_path).expanduser().resolve()
    target.parent.mkdir(parents=True, exist_ok=True)
    with av.open(str(source), mode="r") as container:
        streams = [stream for stream in container.streams if stream.type == "audio"]
        if not streams:
            raise ValueError("Recording contains no audio stream")
        stream = streams[0]
        resampler = av.AudioResampler(format="s16", layout="mono", rate=SAMPLE_RATE)
        with wave.open(str(target), "wb") as output:
            output.setnchannels(1)
            output.setsampwidth(2)
            output.setframerate(SAMPLE_RATE)
            written = 0
            for frame in container.decode(stream):
                converted = resampler.resample(frame)
                if converted is None:
                    continue
                frames = converted if isinstance(converted, list) else [converted]
                for item in frames:
                    samples = item.to_ndarray().reshape(-1).astype(np.int16, copy=False)
                    if samples.size:
                        output.writeframesraw(samples.tobytes())
                        written += samples.size
            flushed = resampler.resample(None)
            if flushed is not None:
                frames = flushed if isinstance(flushed, list) else [flushed]
                for item in frames:
                    samples = item.to_ndarray().reshape(-1).astype(np.int16, copy=False)
                    if samples.size:
                        output.writeframesraw(samples.tobytes())
                        written += samples.size
            if written <= 0:
                raise ValueError("The first audio stream decoded to no samples")
    return str(target)


def diarize_and_embed(audio_path: str, hf_token: str, profiles: list[dict],
                      segments: list[dict], prefer_gpu: bool = True) -> dict:
    """Run pyannote and ECAPA serially; never retain raw audio or model objects."""
    if not isinstance(hf_token, str) or not hf_token.strip():
        raise ValueError("A Hugging Face token is required for pyannote Community-1 access")
    if not isinstance(profiles, list) or len(profiles) > 1000:
        raise ValueError("Invalid speaker profile cache")
    waveform_dict, waveform, frame_count = _load_waveform(audio_path)
    import torch

    manager = GpuResourceManager()

    def run_pipeline(device: str):
        from pyannote.audio import Pipeline
        pipeline = Pipeline.from_pretrained(DIARIZATION_MODEL, token=hf_token)
        if pipeline is None:
            raise RuntimeError("Unable to load pyannote Community-1; verify model access and token")
        try:
            pipeline.to(torch.device(device))
            output = pipeline(waveform_dict)
            regular_result = _serialize_annotation(output.speaker_diarization)
            exclusive_annotation = getattr(output, "exclusive_speaker_diarization", None)
            exclusive_result = _serialize_annotation(exclusive_annotation or output.speaker_diarization)
            return regular_result, exclusive_result
        finally:
            del pipeline
            gc.collect()
            if torch.cuda.is_available():
                torch.cuda.empty_cache()

    with manager.acquire("diarization", prefer_gpu=prefer_gpu, allow_cpu_fallback=True) as lease:
        try:
            regular, exclusive = run_pipeline(lease.device)
        except Exception as exc:
            message = str(exc).casefold()
            cuda_failure = lease.device.startswith("cuda") and any(
                marker in message for marker in ("out of memory", "cuda", "cudnn", "cublas", "device-side")
            )
            if not cuda_failure:
                raise
            # A device may report enough free VRAM yet fail during actual model
            # allocation. Retry on CPU after releasing CUDA allocations.
            gc.collect()
            if torch.cuda.is_available():
                torch.cuda.empty_cache()
            regular, exclusive = run_pipeline("cpu")

    annotations = build_speaker_annotations(regular, exclusive, segments)
    hf_home = Path(os.environ.get("HF_HOME") or (Path.home() / ".cache" / "huggingface"))
    embeddings = _extract_embeddings(waveform, frame_count, exclusive or regular, hf_home)

    for speaker in annotations["speakers"]:
        vector = embeddings.get(speaker["speaker_key"])
        speaker["embedding"] = vector
        speaker["profile_id"] = _match_profile(vector, profiles) if vector else None
        speaker["embedding_model"] = EMBEDDING_MODEL if vector else None
        speaker["embedding_model_version"] = EMBEDDING_MODEL_VERSION if vector else None
        speaker["embedding_preprocessing"] = EMBEDDING_PREPROCESSING if vector else None

    for segment, assignment in zip(segments, annotations["assignments"], strict=True):
        segment["speaker_key"] = assignment["speaker_key"]
        segment["speaker_overlap_ratio"] = assignment["overlap_ratio"]

    return {
        "diarization_model": DIARIZATION_MODEL,
        "diarization_model_version": DIARIZATION_MODEL,
        "device": lease.device,
        "speakers": annotations["speakers"],
        "turns": annotations["turns"],
        "segments": segments,
    }
