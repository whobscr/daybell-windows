"""Local media preparation and final ASR/diarization pipeline for DayBell."""
from __future__ import annotations

import gc
import array
import math
import os
import shutil
import subprocess
import tempfile
import wave
from collections import defaultdict
from pathlib import Path
from typing import Any

SAMPLE_RATE = 16_000
CHANNELS = 1
SAMPLE_WIDTH = 2
ECAPA_MODEL = "speechbrain/spkrec-ecapa-voxceleb"
ECAPA_PREPROCESSING = "personalhub-ecapa-v1"
DIARIZATION_MODEL = "pyannote/speaker-diarization-community-1"
MATCH_THRESHOLD = 0.55
MATCH_MARGIN = 0.08
MIN_TURN_SECONDS = 1.5
MIN_SEGMENT_SECONDS = 0.25
MAX_SPEAKER_SECONDS = 30.0
MAX_AUDIO_STREAMS = 16
MAX_AUDIO_DURATION_SECONDS = 8 * 60 * 60


def _av_module():
    try:
        import av
        return av
    except ImportError as exc:
        raise RuntimeError(
            "Для чтения аудио требуется установленный пакет PyAV из окружения faster-whisper."
        ) from exc


def _container_start_seconds(container, av) -> float:
    return float(container.start_time * av.time_base) if container.start_time is not None else 0.0


def inspect_audio(source_path: str) -> dict:
    path = Path(source_path).expanduser().resolve()
    if not path.is_file():
        raise FileNotFoundError(f"Файл записи не найден: {path}")
    av = _av_module()
    streams = []
    with av.open(str(path), mode="r") as container:
        origin = _container_start_seconds(container, av)
        for stream in container.streams.audio:
            duration = (
                float(stream.duration * stream.time_base)
                if stream.duration is not None and stream.time_base is not None else None
            )
            start = (
                float(stream.start_time * stream.time_base) - origin
                if stream.start_time is not None and stream.time_base is not None else 0.0
            )
            metadata = stream.metadata or {}
            # PyAV disposition flags must be compared with the matching enum member,
            # not an integer literal (the enum implementation is version-dependent).
            disposition = getattr(stream, "disposition", None)
            default_flag = av.stream.Disposition.default
            is_default = bool(disposition & default_flag) if disposition is not None else False
            streams.append({
                "stream_index": int(stream.index),
                "codec": str(stream.codec_context.name or "unknown"),
                "sample_rate_hz": int(stream.codec_context.sample_rate or 0),
                "channels": int(stream.codec_context.channels or 0),
                "channel_layout": str(getattr(stream.codec_context.layout, "name", "") or ""),
                "duration_seconds": duration,
                "start_seconds": start,
                "language": metadata.get("language"),
                "title": metadata.get("title"),
                "default": is_default,
            })
    if not streams:
        raise ValueError("В файле не найдено аудиодорожек.")
    defaults = [item["stream_index"] for item in streams if item["default"]]
    return {
        "streams": streams,
        "default_stream_index": defaults[0] if defaults else streams[0]["stream_index"],
    }


def _selected_streams(source_path: str, stream_indices: list[int] | None) -> list[int]:
    inspection = inspect_audio(source_path)
    available = {item["stream_index"] for item in inspection["streams"]}
    if stream_indices is None or len(stream_indices) == 0:
        selected = [inspection["default_stream_index"]]
    else:
        selected = [int(index) for index in stream_indices]
    if len(selected) > MAX_AUDIO_STREAMS:
        raise ValueError(f"Можно объединить не более {MAX_AUDIO_STREAMS} аудиодорожек.")
    for stream in inspection["streams"]:
        if stream["stream_index"] in selected and stream.get("duration_seconds") is not None:
            if stream["duration_seconds"] > MAX_AUDIO_DURATION_SECONDS:
                raise ValueError("Длительность записи превышает допустимый предел 8 часов.")
    if len(selected) != len(set(selected)):
        raise ValueError("Список аудиодорожек содержит повторяющиеся индексы.")
    missing = [index for index in selected if index not in available]
    if missing:
        raise ValueError(f"Выбранные аудиодорожки не найдены: {missing}")
    return selected


def _extract_stream(source_path: str, stream_index: int, destination: Path) -> tuple[float, int]:
    av = _av_module()
    first_timestamp = None
    frame_count = 0
    with av.open(source_path, mode="r") as container:
        stream = next((item for item in container.streams.audio if item.index == stream_index), None)
        if stream is None:
            raise ValueError(f"Аудиодорожка {stream_index} не найдена.")
        container_origin = _container_start_seconds(container, av)
        fallback_timestamp = (
            float(stream.start_time * stream.time_base)
            if stream.start_time is not None and stream.time_base is not None
            else container_origin
        )
        resampler = av.AudioResampler(format="s16", layout="mono", rate=SAMPLE_RATE)
        with wave.open(str(destination), "wb") as output:
            output.setnchannels(CHANNELS)
            output.setsampwidth(SAMPLE_WIDTH)
            output.setframerate(SAMPLE_RATE)
            for frame in container.decode(stream):
                if first_timestamp is None:
                    if frame.pts is not None and frame.time_base is not None:
                        first_timestamp = float(frame.pts * frame.time_base)
                    else:
                        first_timestamp = fallback_timestamp
                for converted in resampler.resample(frame):
                    samples = converted.to_ndarray().reshape(-1)
                    if samples.dtype.name != "int16":
                        import numpy as np
                        samples = np.clip(samples, -32768, 32767).astype(np.int16)
                    output.writeframes(samples.astype("<i2", copy=False).tobytes())
                    frame_count += int(samples.size)
            for converted in resampler.resample(None):
                samples = converted.to_ndarray().reshape(-1)
                output.writeframes(samples.astype("<i2", copy=False).tobytes())
                frame_count += int(samples.size)
    if frame_count == 0:
        raise ValueError(f"Аудиодорожка {stream_index} не содержит декодируемого звука.")
    return max(0.0, float(first_timestamp if first_timestamp is not None else fallback_timestamp) - container_origin), frame_count


def _mix_wav_tracks(track_paths: list[Path], offsets: list[float], destination: Path) -> float:
    try:
        import numpy as np
    except ImportError:
        np = None
    readers = [wave.open(str(path), "rb") for path in track_paths]
    try:
        for reader in readers:
            if (reader.getnchannels(), reader.getsampwidth(), reader.getframerate()) != (1, 2, SAMPLE_RATE):
                raise ValueError("Внутренняя подготовка аудио вернула несовместимый WAV.")
        origin = min(offsets)
        starts = [max(0, int(round((offset - origin) * SAMPLE_RATE))) for offset in offsets]
        ends = [start + reader.getnframes() for start, reader in zip(starts, readers, strict=True)]
        total_frames = max(ends)
        if total_frames <= 0 or total_frames / SAMPLE_RATE > MAX_AUDIO_DURATION_SECONDS:
            raise ValueError("Длительность подготовленной записи превышает допустимый предел 8 часов.")
        chunk_size = SAMPLE_RATE * 10

        def sum_chunk(chunk_start: int, chunk_end: int):
            length = chunk_end - chunk_start
            accumulator = np.zeros(length, dtype=np.int32) if np is not None else [0] * length
            for reader, track_start, track_end in zip(readers, starts, ends, strict=True):
                overlap_start = max(chunk_start, track_start)
                overlap_end = min(chunk_end, track_end)
                if overlap_end <= overlap_start:
                    continue
                reader.setpos(overlap_start - track_start)
                raw = reader.readframes(overlap_end - overlap_start)
                target_start = overlap_start - chunk_start
                if np is not None:
                    samples = np.frombuffer(raw, dtype="<i2").astype(np.int32)
                    target_end = target_start + samples.size
                    accumulator[target_start:target_end] += samples
                else:
                    samples = array.array("h")
                    samples.frombytes(raw)
                    for sample_index, sample in enumerate(samples):
                        accumulator[target_start + sample_index] += sample
            return accumulator

        # Find a single gain for the whole recording. This keeps a lone active
        # track at its original level even when the other selected tracks are silent,
        # while preventing clipping when multiple sources speak simultaneously.
        peak = 0
        for chunk_start in range(0, total_frames, chunk_size):
            chunk_end = min(total_frames, chunk_start + chunk_size)
            accumulator = sum_chunk(chunk_start, chunk_end)
            chunk_peak = int(np.max(np.abs(accumulator))) if np is not None else max(
                (abs(sample) for sample in accumulator), default=0
            )
            peak = max(peak, chunk_peak)
        gain = min(1.0, 31_000.0 / peak) if peak else 1.0
        for reader in readers:
            reader.setpos(0)

        with wave.open(str(destination), "wb") as output:
            output.setnchannels(1)
            output.setsampwidth(2)
            output.setframerate(SAMPLE_RATE)
            for chunk_start in range(0, total_frames, chunk_size):
                chunk_end = min(total_frames, chunk_start + chunk_size)
                accumulator = sum_chunk(chunk_start, chunk_end)
                if np is not None:
                    mixed = np.clip(np.rint(accumulator.astype(np.float32) * gain),
                                    -32768, 32767).astype("<i2")
                    output.writeframes(mixed.tobytes())
                else:
                    mixed = array.array("h")
                    for sample in accumulator:
                        mixed.append(max(-32768, min(32767, int(round(sample * gain)))))
                    output.writeframes(mixed.tobytes())
        return origin
    finally:
        for reader in readers:
            reader.close()

def prepare_audio(source_path: str, stream_indices: list[int] | None, work_dir: Path) -> tuple[Path, float]:
    selected = _selected_streams(source_path, stream_indices)
    track_paths: list[Path] = []
    offsets: list[float] = []
    for index in selected:
        track_path = work_dir / f"track-{index}.wav"
        offset, _ = _extract_stream(source_path, index, track_path)
        track_paths.append(track_path)
        offsets.append(offset)
    output_path = work_dir / "prepared-mono-16khz.wav"
    timeline_offset = _mix_wav_tracks(track_paths, offsets, output_path)
    return output_path, timeline_offset


def _normalise(vector: list[float]) -> list[float]:
    norm = math.sqrt(sum(value * value for value in vector))
    if not norm:
        raise ValueError("Speaker embedding has zero norm")
    return [value / norm for value in vector]




def _load_diarization_pipeline(model_path: Path, token: str | None, device: str):
    import torch
    from pyannote.audio import Pipeline
    pipeline = (
        Pipeline.from_pretrained(str(model_path), token=token)
        if token else Pipeline.from_pretrained(str(model_path))
    )
    pipeline.to(torch.device(device))
    return pipeline


def _diarization_annotations(output):
    """Return full overlapping turns and the exclusive view used for ASR alignment."""
    if isinstance(output, dict):
        regular = output.get("speaker_diarization")
        exclusive = output.get("exclusive_speaker_diarization")
    else:
        regular = getattr(output, "speaker_diarization", None)
        exclusive = getattr(output, "exclusive_speaker_diarization", None)
    if regular is None and exclusive is None and hasattr(output, "itertracks"):
        regular = output
    if regular is None:
        regular = exclusive
    if exclusive is None:
        exclusive = regular
    if (regular is None or not hasattr(regular, "itertracks")
            or exclusive is None or not hasattr(exclusive, "itertracks")):
        raise RuntimeError("pyannote не вернул разметку говорящих.")
    return regular, exclusive


def _diarization_annotation(output):
    """Compatibility helper for callers that need the exclusive alignment view."""
    return _diarization_annotations(output)[1]


def _annotation_turns(annotation) -> list[dict]:
    turns = []
    for segment, _track, speaker in annotation.itertracks(yield_label=True):
        start, end = float(segment.start), float(segment.end)
        if end > start:
            turns.append({"speaker": str(speaker), "start": start, "end": end})
    return turns


def _run_diarization(audio_path: Path, model_path: Path, token: str | None, requested_device: str, allow_cpu_fallback: bool):
    import torch
    device = "cuda" if requested_device in ("auto", "cuda") and torch.cuda.is_available() else "cpu"
    if requested_device == "cuda" and device != "cuda" and not allow_cpu_fallback:
        raise RuntimeError("Для диаризации запрошена CUDA, но PyTorch не видит совместимый GPU.")
    try:
        pipeline = _load_diarization_pipeline(model_path, token, device)
        try:
            output = pipeline(str(audio_path))
        finally:
            del pipeline
        regular, exclusive = _diarization_annotations(output)
        return _annotation_turns(regular), _annotation_turns(exclusive), device
    except Exception:
        if device != "cuda" or not allow_cpu_fallback:
            raise
        if torch.cuda.is_available():
            torch.cuda.empty_cache()
        gc.collect()
        pipeline = _load_diarization_pipeline(model_path, token, "cpu")
        try:
            output = pipeline(str(audio_path))
        finally:
            del pipeline
        regular, exclusive = _diarization_annotations(output)
        return _annotation_turns(regular), _annotation_turns(exclusive), "cpu-fallback"


def _load_speaker_encoder(model_path: Path, savedir: Path, device: str):
    """Load ECAPA without symlinks: Windows commonly denies symlink creation."""
    import sys
    import torchaudio

    # audio_pipeline may be loaded as a top-level module by the worker.
    # In that case its sibling runtime modules are not on sys.path.
    runtime_dir = str(Path(__file__).resolve().parent)
    if runtime_dir not in sys.path:
        sys.path.insert(0, runtime_dir)

    from torchaudio_compat import apply_torchaudio_compat
    apply_torchaudio_compat(torchaudio)

    from speechbrain.inference.speaker import EncoderClassifier
    from speechbrain.utils.fetching import LocalStrategy

    return EncoderClassifier.from_hparams(
        source=str(model_path),
        savedir=str(savedir),
        overrides={"pretrained_path": str(model_path)},
        run_opts={"device": device},
        local_strategy=LocalStrategy.COPY,
    )


def _extract_embeddings(audio_path: Path, turns: list[dict], model_path: Path, requested_device: str, allow_cpu_fallback: bool) -> tuple[dict[str, list[float]], str]:
    import torch

    grouped: dict[str, list[tuple[int, int]]] = defaultdict(list)
    with wave.open(str(audio_path), "rb") as audio:
        if (audio.getnchannels(), audio.getframerate(), audio.getsampwidth()) != (1, SAMPLE_RATE, 2):
            raise ValueError("ECAPA input must be mono 16 kHz PCM16 WAV.")
        frame_count = audio.getnframes()
    for turn in turns:
        speaker = str(turn["speaker"])
        start = max(0, int(float(turn["start"]) * SAMPLE_RATE))
        end = min(frame_count, int(float(turn["end"]) * SAMPLE_RATE))
        if end - start >= int(MIN_SEGMENT_SECONDS * SAMPLE_RATE):
            grouped[speaker].append((start, end))
    device = "cuda" if requested_device in ("auto", "cuda") and torch.cuda.is_available() else "cpu"
    if requested_device == "cuda" and device != "cuda" and not allow_cpu_fallback:
        raise RuntimeError("Для ECAPA запрошена CUDA, но PyTorch не видит совместимый GPU.")
    if not grouped:
        return {}, device

    cache_root = Path(os.environ.get("HF_HOME", str(Path.home() / ".cache" / "huggingface")))
    savedir = cache_root / "speaker-embedding-ecapa"
    savedir.mkdir(parents=True, exist_ok=True)

    def encode_on(target_device: str) -> dict[str, list[float]]:
        encoder = _load_speaker_encoder(model_path, savedir, target_device)
        result: dict[str, list[float]] = {}
        try:
            with wave.open(str(audio_path), "rb") as audio:
                for speaker, intervals in grouped.items():
                    chunks = []
                    remaining = int(MAX_SPEAKER_SECONDS * SAMPLE_RATE)
                    for start, end in sorted(intervals, key=lambda pair: pair[1] - pair[0], reverse=True):
                        if remaining <= 0:
                            break
                        stop = min(end, start + remaining)
                        audio.setpos(start)
                        pcm = bytearray(audio.readframes(stop - start))
                        crop = torch.frombuffer(pcm, dtype=torch.int16).to(dtype=torch.float32).div_(32768.0)
                        if crop.numel() == 0:
                            continue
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
                        vector = encoded.detach().cpu().reshape(-1).tolist()
                        vectors.append(_normalise([float(value) for value in vector]))
                    if vectors:
                        width = len(vectors[0])
                        mean = [sum(vector[i] for vector in vectors) / len(vectors) for i in range(width)]
                        result[speaker] = _normalise(mean)
        finally:
            del encoder
        return result

    try:
        return encode_on(device), device
    except Exception:
        if device != "cuda" or not allow_cpu_fallback:
            raise
        torch.cuda.empty_cache()
        gc.collect()
        return encode_on("cpu"), "cpu-fallback"

def _assign_speakers(segments: list[dict], turns: list[dict]) -> None:
    for segment in segments:
        start, end = float(segment["start"]), float(segment["end"])
        duration = max(0.0, end - start)
        overlaps: dict[str, float] = defaultdict(float)
        for turn in turns:
            overlap = max(0.0, min(end, turn["end"]) - max(start, turn["start"]))
            if overlap > 0:
                overlaps[turn["speaker"]] += overlap
        if not overlaps:
            segment["speaker_key"] = None
            segment["speaker_overlap_ratio"] = None
            continue
        speaker, overlap = max(overlaps.items(), key=lambda item: item[1])
        segment["speaker_key"] = speaker
        segment["speaker_overlap_ratio"] = min(1.0, overlap / duration) if duration > 0 else None


def _normalise_speaker_labels(raw_turns: list[dict]) -> tuple[list[dict], dict[str, str]]:
    first_seen: dict[str, float] = {}
    for turn in raw_turns:
        first_seen[turn["speaker"]] = min(first_seen.get(turn["speaker"], float("inf")), turn["start"])
    ordered = sorted(first_seen, key=lambda speaker: (first_seen[speaker], speaker))
    mapping = {speaker: f"SPEAKER_{index:02d}" for index, speaker in enumerate(ordered)}
    turns = [
        {"speaker": mapping[item["speaker"]], "start": item["start"], "end": item["end"]}
        for item in raw_turns
    ]
    turns.sort(key=lambda item: (item["start"], item["end"], item["speaker"]))
    return turns, mapping


def _run_whisper(
    audio_path: Path, model_path: Path, requested_device: str, compute_type: str,
    cpu_threads: int, allow_cpu_fallback: bool, language: str, beam_size: int,
    word_timestamps: bool, batch_size: int, whisper_workers: int,
) -> tuple[list[dict], str, str, str]:
    from faster_whisper import WhisperModel

    batch_size = max(1, int(batch_size))
    beam_size = max(1, int(beam_size))
    whisper_workers = max(1, int(whisper_workers))
    try:
        import torch
        cuda_available = bool(torch.cuda.is_available())
    except Exception:
        cuda_available = False
    device = "cuda" if requested_device in ("auto", "cuda") and cuda_available else "cpu"
    if requested_device == "cuda" and not cuda_available and not allow_cpu_fallback:
        raise RuntimeError("Для Whisper запрошена CUDA, но PyTorch не видит совместимый GPU.")

    def run_on(target_device: str, target_compute: str, fallback: bool):
        model = WhisperModel(
            str(model_path), device=target_device, compute_type=target_compute,
            cpu_threads=max(1, int(cpu_threads)), num_workers=whisper_workers,
        )
        pipeline = None
        try:
            if batch_size > 1:
                from faster_whisper import BatchedInferencePipeline
                pipeline = BatchedInferencePipeline(model=model)
            transcriber = pipeline or model
            options = {
                "language": language or None,
                "beam_size": beam_size,
                "word_timestamps": bool(word_timestamps),
                "without_timestamps": False,
                "vad_filter": False,
            }
            if pipeline is not None:
                options["batch_size"] = batch_size
                # BatchedInferencePipeline does not implement previous-text conditioning.
                # It also requires each non-VAD input clip to fit in one 30-second window.
                # Split the prepared PCM WAV into contiguous, timestamp-preserving chunks.
                chunk_sources = []
                chunk_seconds = 29
                with wave.open(str(audio_path), "rb") as source:
                    params = source.getparams()
                    if (params.nchannels, params.sampwidth, params.framerate) != (1, 2, SAMPLE_RATE):
                        raise ValueError("Batched Whisper expects the prepared mono 16 kHz PCM16 WAV.")
                    chunk_frames = chunk_seconds * SAMPLE_RATE
                    offset_frames = 0
                    with tempfile.TemporaryDirectory(prefix="daybell-whisper-batch-") as temporary:
                        while True:
                            payload = source.readframes(chunk_frames)
                            if not payload:
                                break
                            chunk_path = Path(temporary) / f"chunk-{offset_frames:012d}.wav"
                            with wave.open(str(chunk_path), "wb") as chunk:
                                chunk.setparams(params)
                                chunk.writeframes(payload)
                            chunk_sources.append((chunk_path, offset_frames / SAMPLE_RATE))
                            offset_frames += len(payload) // (params.sampwidth * params.nchannels)
                        segments, text_parts, detected_language = [], [], language or "unknown"
                        for chunk_path, offset_seconds in chunk_sources:
                            iterator, info = transcriber.transcribe(str(chunk_path), **options)
                            detected_language = getattr(info, "language", None) or detected_language
                            for item in iterator:
                                segment_text = str(getattr(item, "text", "") or "")
                                if segment_text.strip():
                                    text_parts.append(segment_text)
                                words = getattr(item, "words", None) or []
                                if word_timestamps and words:
                                    for word in words:
                                        word_text = str(getattr(word, "word", "") or "")
                                        if word_text.strip():
                                            segments.append({
                                                "start": max(0.0, offset_seconds + float(word.start)),
                                                "end": max(0.0, offset_seconds + float(word.end)),
                                                "text": word_text,
                                            })
                                elif segment_text.strip():
                                    segments.append({
                                        "start": max(0.0, offset_seconds + float(item.start)),
                                        "end": max(0.0, offset_seconds + float(item.end)),
                                        "text": segment_text.strip(),
                                    })
                actual_device = "cpu-fallback" if fallback else target_device
                return segments, str(detected_language), actual_device, "".join(text_parts).strip()

            # Standard Whisper supports previous-text conditioning; keep it enabled
            # only on this path, where the option is actually honored.
            iterator, info = transcriber.transcribe(
                str(audio_path), condition_on_previous_text=True, **options
            )
            segments, text_parts = [], []
            for item in iterator:
                segment_text = str(getattr(item, "text", "") or "")
                if segment_text.strip():
                    text_parts.append(segment_text)
                words = getattr(item, "words", None) or []
                if word_timestamps and words:
                    for word in words:
                        word_text = str(getattr(word, "word", "") or "")
                        if word_text.strip():
                            segments.append({
                                "start": max(0.0, float(word.start)),
                                "end": max(0.0, float(word.end)),
                                "text": word_text,
                            })
                elif segment_text.strip():
                    segments.append({
                        "start": max(0.0, float(item.start)),
                        "end": max(0.0, float(item.end)),
                        "text": segment_text.strip(),
                    })
            detected_language = getattr(info, "language", None) or language or "unknown"
            actual_device = "cpu-fallback" if fallback else target_device
            return segments, str(detected_language), actual_device, "".join(text_parts).strip()
        finally:
            if pipeline is not None:
                del pipeline
            del model

    try:
        return run_on(device, compute_type if device == "cuda" else "int8", False)
    except Exception:
        if device != "cuda" or not allow_cpu_fallback:
            raise
        try:
            import torch
            if torch.cuda.is_available():
                torch.cuda.empty_cache()
        except Exception:
            pass
        gc.collect()
        return run_on("cpu", "int8", True)

def _transcribe_separate_source_wav(params: dict[str, Any]) -> dict | None:
    """Process explicitly marked stereo capture as two independent recordings.

    Channel identity is discarded after ASR/diarization. The merged result contains
    only globally unique speaker keys, timestamps and text.
    """
    source_path = Path(str(params.get("source_path") or "")).expanduser().resolve()
    if not source_path.name.lower().endswith("-sources.wav"):
        return None
    with wave.open(str(source_path), "rb") as source:
        if (source.getnchannels(), source.getsampwidth(), source.getframerate(), source.getcomptype()) != (2, 2, SAMPLE_RATE, "NONE"):
            raise ValueError("DayBell separate-source WAV must be stereo 16 kHz PCM16.")
        frame_count = source.getnframes()
        if frame_count <= 0 or frame_count / SAMPLE_RATE > MAX_AUDIO_DURATION_SECONDS:
            raise ValueError("Длительность записи отсутствует или превышает допустимый предел 8 часов.")
        import sys
        with tempfile.TemporaryDirectory(prefix="daybell-sources-") as temporary:
            channel_paths = [Path(temporary) / "channel-0.wav", Path(temporary) / "channel-1.wav"]
            with wave.open(str(channel_paths[0]), "wb") as microphone, wave.open(str(channel_paths[1]), "wb") as system_audio:
                for output in (microphone, system_audio):
                    output.setnchannels(1)
                    output.setsampwidth(2)
                    output.setframerate(SAMPLE_RATE)
                while raw := source.readframes(SAMPLE_RATE * 10):
                    interleaved = array.array("h")
                    interleaved.frombytes(raw)
                    if sys.byteorder != "little":
                        interleaved.byteswap()
                    microphone_samples = array.array("h", interleaved[0::2])
                    system_samples = array.array("h", interleaved[1::2])
                    if sys.byteorder != "little":
                        microphone_samples.byteswap()
                        system_samples.byteswap()
                    microphone.writeframesraw(microphone_samples.tobytes())
                    system_audio.writeframesraw(system_samples.tobytes())
            channel_results = []
            for channel_path in channel_paths:
                channel_params = dict(params)
                channel_params["source_path"] = str(channel_path)
                channel_params["stream_indices"] = None
                channel_results.append(transcribe(channel_params))

    speaker_rows = []
    for channel_index, result in enumerate(channel_results):
        for speaker in result.get("speakers", []):
            speaker_rows.append((float(speaker.get("first_seen_seconds", 0.0)), channel_index, speaker))
    speaker_rows.sort(key=lambda item: (item[0], item[1], str(item[2].get("speaker_key", ""))))
    speaker_key_map = {}
    speakers = []
    for index, (_first_seen, channel_index, speaker) in enumerate(speaker_rows, start=1):
        old_key = str(speaker["speaker_key"])
        new_key = f"speaker_{index}"
        speaker_key_map[(channel_index, old_key)] = new_key
        speakers.append({**speaker, "speaker_key": new_key})

    segments = []
    turns = []
    for channel_index, result in enumerate(channel_results):
        for segment in result.get("segments", []):
            item = dict(segment)
            old_key = item.get("speaker_key")
            item["speaker_key"] = speaker_key_map.get((channel_index, str(old_key))) if old_key is not None else None
            segments.append(item)
        for turn in result.get("turns", []):
            item = dict(turn)
            item["speaker"] = speaker_key_map.get((channel_index, str(item.get("speaker", ""))))
            if item["speaker"] is not None:
                turns.append(item)
    segments.sort(key=lambda item: (float(item.get("start", 0.0)), float(item.get("end", 0.0))))
    turns.sort(key=lambda item: (float(item["start"]), float(item["end"]), item["speaker"]))
    text = "\n".join(str(item.get("text", "")).strip() for item in segments if str(item.get("text", "")).strip())
    languages = [item.get("language") for item in channel_results if item.get("language")]
    processing = dict(channel_results[0].get("processing", {})) if channel_results else {}
    processing["channels"] = 1
    processing.pop("selected_stream_indices", None)
    return {
        "text": text,
        "language": languages[0] if languages else None,
        "segments": segments,
        "speakers": speakers,
        "turns": turns,
        "diarization_model": next((item.get("diarization_model") for item in channel_results if item.get("diarization_model")), None),
        "processing": processing,
    }


def transcribe(params: dict[str, Any]) -> dict:
    source_path = str(params.get("source_path") or "")
    if not source_path:
        raise ValueError("Не указан путь к записи.")
    path = Path(source_path).expanduser().resolve()
    if not path.is_file():
        raise FileNotFoundError(f"Файл записи не найден: {path}")
    separate_result = _transcribe_separate_source_wav(params)
    if separate_result is not None:
        return separate_result
    model_id = str(params.get("model_id") or "faster-whisper-small")
    if not model_id.startswith("faster-whisper-"):
        model_id = "faster-whisper-" + model_id
    run_diarization = bool(params.get("final_diarization_enabled", True))
    run_embeddings = bool(params.get("speaker_embedding_enabled", True))
    if run_embeddings and not run_diarization:
        raise ValueError("Извлечение ECAPA требует включённую финальную диаризацию.")
    import model_manager
    model_status = model_manager.model_status(model_id)
    if not model_status["installed"]:
        raise FileNotFoundError(f"Модель Whisper '{model_id}' не установлена.")

    diarization_status = None
    if run_diarization:
        diarization_id = str(params.get("diarization_model_id") or "pyannote-speaker-diarization-community-1")
        diarization_status = model_manager.model_status(diarization_id)
        if not diarization_status["installed"]:
            raise FileNotFoundError("Модель pyannote Community-1 не установлена.")

    embedding_status = None
    if run_embeddings:
        embedding_id = str(params.get("speaker_embedding_model_id") or "speechbrain-spkrec-ecapa-voxceleb")
        if embedding_id != "speechbrain-spkrec-ecapa-voxceleb":
            raise ValueError("Выбранная модель speaker embedding несовместима с контрактом профилей PersonalHub.")
        embedding_status = model_manager.model_status(embedding_id)
        if not embedding_status["installed"]:
            raise FileNotFoundError("Модель SpeechBrain ECAPA не установлена.")

    token = str(params.get("hf_token") or "").strip() or None
    stream_indices = params.get("stream_indices")
    if stream_indices is not None:
        if not isinstance(stream_indices, list) or any(not isinstance(item, int) for item in stream_indices):
            raise ValueError("stream_indices должен быть списком целых индексов аудиодорожек.")
    final_device = str(params.get("final_asr_device") or "auto").lower()
    diarization_device = str(params.get("diarization_device") or "auto").lower()
    embedding_device = str(params.get("speaker_embedding_device") or "cpu").lower()
    allow_cpu_fallback = bool(params.get("allow_cpu_fallback", True))
    gpu_memory_reserve_percent = max(0, min(100, int(params.get("gpu_memory_reserve_percent", 5))))
    if final_device == "auto":
        final_device = gpu_plan({
            "model_role": "whisper", "prefer_gpu": True,
            "allow_cpu_fallback": allow_cpu_fallback,
            "gpu_memory_reserve_percent": gpu_memory_reserve_percent,
        })["device"]
    if run_diarization and diarization_device == "auto":
        diarization_device = gpu_plan({
            "model_role": "diarization", "prefer_gpu": True,
            "allow_cpu_fallback": allow_cpu_fallback,
            "gpu_memory_reserve_percent": gpu_memory_reserve_percent,
        })["device"]
    if run_embeddings and embedding_device == "auto":
        embedding_device = gpu_plan({
            "model_role": "speaker-embedding", "prefer_gpu": True,
            "allow_cpu_fallback": allow_cpu_fallback,
            "gpu_memory_reserve_percent": gpu_memory_reserve_percent,
        })["device"]
    compute_type = str(params.get("compute_type") or model_status.get("compute_type") or "int8_float16")
    cpu_threads = int(params.get("cpu_threads") or max(1, (os.cpu_count() or 2) // 2))
    try:
        import torch
        torch.set_num_threads(max(1, cpu_threads))
    except Exception:
        pass
    language = str(params.get("language") or "ru")
    beam_size = max(1, int(params.get("beam_size") or 5))
    whisper_workers = max(1, int(params.get("whisper_workers") or 1))
    word_timestamps = bool(params.get("word_timestamps", True))

    with tempfile.TemporaryDirectory(prefix="daybell-audio-") as temporary:
        work_dir = Path(temporary)
        prepared_audio, timeline_offset = prepare_audio(str(path), stream_indices, work_dir)
        whisper_path = Path(model_status["path"])
        batch_size = max(1, int(params.get("batch_size") or 1))
        segments, detected_language, whisper_device, full_text = _run_whisper(
            prepared_audio, whisper_path, final_device, compute_type, cpu_threads,
            allow_cpu_fallback, language, beam_size, word_timestamps, batch_size, whisper_workers,
        )
        if len(segments) > 100_000:
            raise ValueError("Транскрипт содержит больше 100 000 сегментов — лимит PersonalHub.")
        if len(full_text) > 2_000_000:
            raise ValueError("Текст транскрипта превышает лимит PersonalHub в 2 000 000 символов.")

        gc.collect()
        try:
            import torch
            if torch.cuda.is_available():
                torch.cuda.empty_cache()
        except Exception:
            pass

        raw_turns = []
        turns = []
        speaker_mapping = {}
        diarization_device_used = None
        if run_diarization:
            raw_turns, exclusive_raw_turns, diarization_device_used = _run_diarization(
                prepared_audio, Path(diarization_status["path"]), token,
                diarization_device, allow_cpu_fallback,
            )
            turns, speaker_mapping = _normalise_speaker_labels(raw_turns)
            exclusive_turns = [
                {
                    "speaker": speaker_mapping[item["speaker"]],
                    "start": item["start"],
                    "end": item["end"],
                }
                for item in exclusive_raw_turns
                if item["speaker"] in speaker_mapping
            ]
            _assign_speakers(segments, exclusive_turns)
        for segment in segments:
            segment["start"] += timeline_offset
            segment["end"] += timeline_offset

        gc.collect()
        try:
            import torch
            if torch.cuda.is_available():
                torch.cuda.empty_cache()
        except Exception:
            pass

        embeddings = {}
        embedding_device_used = None
        if run_embeddings:
            embeddings, embedding_device_used = _extract_embeddings(
                prepared_audio, raw_turns, Path(embedding_status["path"]),
                embedding_device, allow_cpu_fallback,
            )

        speakers = []
        for raw_speaker, speaker_key in sorted(speaker_mapping.items(), key=lambda item: item[1]):
            own_turns = [turn for turn in turns if turn["speaker"] == speaker_key]
            first_seen = min((turn["start"] for turn in own_turns), default=0.0)
            last_seen = max((turn["end"] for turn in own_turns), default=first_seen)
            embedding = embeddings.get(raw_speaker)
            profile_id = None
            speakers.append({
                "speaker_key": speaker_key,
                "profile_id": profile_id,
                "embedding": embedding,
                "embedding_model": ECAPA_MODEL if embedding is not None else None,
                "embedding_model_version": ECAPA_MODEL if embedding is not None else None,
                "embedding_preprocessing": ECAPA_PREPROCESSING if embedding is not None else None,
                "first_seen_seconds": max(0.0, first_seen + timeline_offset),
                "last_seen_seconds": max(0.0, last_seen + timeline_offset),
                "turn_count": len(own_turns),
            })
        absolute_turns = [
            {"speaker": turn["speaker"], "start": max(0.0, turn["start"] + timeline_offset),
             "end": max(0.0, turn["end"] + timeline_offset)}
            for turn in turns
        ]
        if len(speakers) > 100 or len(absolute_turns) > 100_000:
            raise ValueError("Результат диаризации превышает лимиты PersonalHub.")
        return {
            "text": full_text,
            "language": detected_language,
            "segments": segments,
            "speakers": speakers,
            "turns": absolute_turns,
            "diarization_model": str(diarization_status["repository"]) if diarization_status else None,
            "processing": {
                "asr_model": model_id,
                "whisper_batch_size": batch_size,
                "asr_device": whisper_device,
                "diarization_device": diarization_device_used,
                "speaker_embedding_device": embedding_device_used,
                "sample_rate_hz": SAMPLE_RATE,
                "channels": CHANNELS,
                "selected_stream_indices": _selected_streams(str(path), stream_indices),
            },
        }

def gpu_status() -> dict:
    result = {
        "available": False, "name": None, "total_vram_mb": None,
        "free_vram_mb": None, "used_vram_mb": None, "cuda_version": None, "error": None,
    }
    executable = shutil.which("nvidia-smi")
    if executable:
        try:
            completed = subprocess.run(
                [executable, "--query-gpu=name,memory.total,memory.free,memory.used",
                 "--format=csv,noheader,nounits"],
                capture_output=True, text=True, timeout=5, check=False,
                creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0),
            )
            if completed.returncode == 0 and completed.stdout.strip():
                parts = [item.strip() for item in completed.stdout.strip().splitlines()[0].split(",")]
                if len(parts) >= 4:
                    result.update(name=parts[0], total_vram_mb=int(parts[1]),
                                   free_vram_mb=int(parts[2]), used_vram_mb=int(parts[3]))
        except Exception as exc:
            result["error"] = f"{type(exc).__name__}: {exc}"
    try:
        import torch
        result["cuda_version"] = torch.version.cuda
        result["available"] = bool(torch.cuda.is_available())
        if result["available"] and not result["name"]:
            result["name"] = torch.cuda.get_device_name(0)
            properties = torch.cuda.get_device_properties(0)
            result["total_vram_mb"] = int(properties.total_memory // (1024 * 1024))
            result["free_vram_mb"] = int(torch.cuda.mem_get_info(0)[0] // (1024 * 1024))
            result["used_vram_mb"] = result["total_vram_mb"] - result["free_vram_mb"]
    except ImportError:
        result["error"] = result["error"] or "PyTorch ещё не установлен."
    except Exception as exc:
        result["error"] = result["error"] or f"{type(exc).__name__}: {exc}"
    return result


def gpu_plan(params: dict[str, Any]) -> dict:
    status = gpu_status()
    allow_cpu_fallback = bool(params.get("allow_cpu_fallback", True))
    required = params.get("required_vram_mb")
    required_mb = max(0, int(required)) if required is not None else 0

    # New setting is a reserve, not a minimum-free-memory percentage. Keep a
    # compatibility path for older clients that still send the former limit.
    if "gpu_memory_reserve_percent" in params:
        reserve_percent = max(0, min(100, int(params["gpu_memory_reserve_percent"])))
    elif "gpu_memory_limit_percent" in params:
        legacy_limit = max(10, min(95, int(params["gpu_memory_limit_percent"])))
        reserve_percent = 100 - legacy_limit
    else:
        reserve_percent = 5

    total_value = status.get("total_vram_mb")
    free_value = status.get("free_vram_mb")
    total = int(total_value) if total_value is not None else 0
    free = int(free_value) if free_value is not None else None
    reserve_mb = math.ceil(total * reserve_percent / 100) if total else 0
    available_budget = max(0, free - reserve_mb) if free is not None else 0

    # If the driver does not report memory (common with Windows WDDM), do not
    # force CPU solely because telemetry is unavailable. Try CUDA and let the
    # model loader handle real allocation failures.
    enough = status["available"] and reserve_percent < 100 and (
        free is None or available_budget > 0 and available_budget >= required_mb
    )
    prefer_gpu = bool(params.get("prefer_gpu", True))
    if enough and prefer_gpu:
        device = "cuda"
        reason = (
            f"CUDA доступна; резерв для других приложений: {reserve_percent}% ({reserve_mb} MB)."
            if free is not None else
            f"CUDA доступна; драйвер не сообщил свободную VRAM, резерв {reserve_percent}% будет проверен при запуске."
        )
    elif not allow_cpu_fallback and status["available"]:
        device, reason = "cuda", "CPU fallback отключён; запуск на CUDA будет проверен самим обработчиком."
    elif allow_cpu_fallback:
        device, reason = "cpu", (
            f"Свободной VRAM недостаточно для резерва {reserve_percent}% и этапа модели; используется CPU."
            if status["available"] else "CUDA недоступна для PyTorch; используется CPU."
        )
    else:
        device, reason = "cuda", status.get("error") or "CUDA требуется, но её доступность не подтверждена."

    return {
        "device": device,
        "model_role": str(params.get("model_role") or "unknown"),
        "estimated_vram_mb": required_mb,
        "available_budget_mb": available_budget,
        "reason": reason,
    }
