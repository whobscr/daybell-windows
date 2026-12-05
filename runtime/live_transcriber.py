from __future__ import annotations

import base64
import math
import time
from dataclasses import dataclass, field
from pathlib import Path


@dataclass
class _SourceState:
    stream: object | None
    timeline_samples: int = 0
    utterance_start_samples: int = 0
    pending_finals: list[dict] = field(default_factory=list)


class LiveTranscriber:
    """Independent incremental T-one streams for microphone and system audio."""

    SOURCES = ("microphone", "system", "mixed")

    def __init__(self, model_directory: str | None, num_threads: int = 2,
                 diarizer=None, enable_asr: bool = True, enable_aec: bool = False,
                 initial_offset_seconds: float = 0.0):
        import numpy as np

        self._np = np
        self._recognizer = None
        self._aec = None
        self._enable_aec = bool(enable_aec)
        if enable_asr:
            import sherpa_onnx
            if not model_directory:
                raise ValueError("Streaming model directory is required when live ASR is enabled")
            root = Path(model_directory).resolve()
            model = root / "model.onnx"
            tokens = root / "tokens.txt"
            if not model.is_file() or not tokens.is_file():
                raise FileNotFoundError("Russian streaming model is not installed")
            self._recognizer = sherpa_onnx.OnlineRecognizer.from_t_one_ctc(
                model=str(model),
                tokens=str(tokens),
                num_threads=max(1, min(int(num_threads), 4)),
                enable_endpoint_detection=True,
                decoding_method="greedy_search",
                debug=False,
            )
        if self._enable_aec:
            from pywebrtc_audio import AudioProcessor
            self._aec = AudioProcessor(sample_rate=16000, num_channels=1,
                echo_cancellation=True, noise_suppression=False,
                auto_gain_control=False, stream_delay_ms=0)

        self._sample_rate = 16000
        self._initial_offset_samples = max(0, int(float(initial_offset_seconds) * self._sample_rate))
        self._diarizer = diarizer
        self._diarization_error = None
        self._turn_indexes = {}
        self._recent_speaker_updates: list[dict] = []
        self._states: dict[str, _SourceState] = {}
        # The legacy mixed stream is created only when an older protocol client
        # actually sends it; normal dual-source sessions allocate exactly two
        # independent streams and share the single loaded recognizer model.
        self._stream = None
        self._closed = False

    def _create_source_state(self) -> _SourceState:
        if self._recognizer is None:
            return _SourceState(
                None,
                timeline_samples=self._initial_offset_samples,
                utterance_start_samples=self._initial_offset_samples)
        stream = self._recognizer.create_stream()
        stream.accept_waveform(
            self._sample_rate,
            self._np.zeros(int(0.3 * self._sample_rate), dtype=self._np.float32),
        )
        return _SourceState(
            stream,
            timeline_samples=self._initial_offset_samples,
            utterance_start_samples=self._initial_offset_samples)

    @staticmethod
    def _extract_text(result) -> str:
        value = result if isinstance(result, str) else getattr(result, "text", "")
        return (value or "").strip()

    @staticmethod
    def _extract_timestamps(result) -> list[float]:
        if isinstance(result, str):
            return []
        values = getattr(result, "timestamps", None)
        if values is None:
            return []
        try:
            return [
                timestamp for value in values if value is not None
                for timestamp in [float(value)]
                if math.isfinite(timestamp) and timestamp >= 0
            ]
        except (TypeError, ValueError):
            return []

    def _decode_samples(self, encoded: str | None, sample_rate_hz: int):
        if encoded is None or encoded == "":
            return None
        if not isinstance(encoded, str) or len(encoded) > 2_000_000:
            raise ValueError("Audio frame is missing or too large")
        try:
            raw = base64.b64decode(encoded, validate=True)
        except Exception as exc:
            raise ValueError("Audio frame is not valid base64") from exc
        if not raw or len(raw) % 4:
            raise ValueError("Audio frame must contain float32 samples")
        samples = self._np.frombuffer(raw, dtype=self._np.float32)
        if samples.size > sample_rate_hz * 2:
            raise ValueError("Audio frame cannot exceed two seconds")
        if not self._np.isfinite(samples).all():
            raise ValueError("Audio frame contains non-finite samples")
        return samples

    def accept_sources_base64(self, microphone_base64: str | None,
                              system_base64: str | None, sample_rate_hz: int,
                              far_samples_base64: str | None = None,
                              start_sample: int | None = None) -> dict:
        microphone = self._decode_samples(microphone_base64, sample_rate_hz)
        system = self._decode_samples(system_base64, sample_rate_hz)
        far = self._decode_samples(far_samples_base64, sample_rate_hz)
        return self.accept_sources(
            microphone, system, sample_rate_hz, far_samples=far,
            start_sample=start_sample)

    def accept_base64(self, samples_base64: str, sample_rate_hz: int,
                      far_samples_base64: str | None = None) -> dict:
        """Compatibility entry point for the original mono/mixed live protocol."""
        if self._closed:
            raise RuntimeError("Live transcription session is closed")
        self._validate_rate(sample_rate_hz)
        samples = self._decode_samples(samples_base64, sample_rate_hz)
        if samples is None:
            raise ValueError("Audio frame is missing")
        if self._enable_aec:
            far = self._decode_samples(far_samples_base64, sample_rate_hz)
            if far is None:
                raise ValueError("AEC mode requires a synchronized system-audio reference")
            if len(far) != len(samples):
                raise ValueError("AEC microphone and reference frames must have identical sample counts")
            clean_mic = self._aec.process(samples, far)
            mic_active = float(self._np.sqrt(self._np.mean(clean_mic * clean_mic))) > 1e-5
            far_active = float(self._np.sqrt(self._np.mean(far * far))) > 1e-5
            if mic_active and far_active:
                samples = (clean_mic + far) * 0.5
            elif mic_active:
                samples = clean_mic
            else:
                samples = far
        updates = self.accept_sources(None, None, sample_rate_hz, mixed_samples=samples)
        return self._legacy_result(updates)

    @staticmethod
    def _validate_rate(sample_rate_hz: int) -> None:
        if not isinstance(sample_rate_hz, int) or sample_rate_hz != 16000:
            raise ValueError("Live source streams require synchronized 16 kHz audio")

    def _recognize(self, source_id: str, samples, sample_rate_hz: int) -> tuple[str, bool, list[float]]:
        state = self._states.get(source_id)
        if state is None:
            state = self._create_source_state()
            self._states[source_id] = state
            if source_id == "mixed":
                self._stream = state.stream
        if self._recognizer is None or state.stream is None:
            return "", False, []
        state.stream.accept_waveform(sample_rate_hz, samples)
        while self._recognizer.is_ready(state.stream):
            self._recognizer.decode_stream(state.stream)
        result = self._recognizer.get_result(state.stream)
        text = self._extract_text(result)
        endpoint = bool(self._recognizer.is_endpoint(state.stream))
        timestamps = self._extract_timestamps(result)
        if endpoint:
            self._recognizer.reset(state.stream)
        return text, endpoint, timestamps

    def _timestamp_span_samples(self, state: _SourceState, timestamps: list[float]) -> tuple[int, int]:
        """Return a padded word-timestamp span on the absolute capture timeline."""
        if not timestamps:
            return state.utterance_start_samples, state.timeline_samples
        padding_samples = int(0.12 * self._sample_rate)
        start = state.utterance_start_samples + int(min(timestamps) * self._sample_rate)
        end = state.utterance_start_samples + int(max(timestamps) * self._sample_rate)
        start = max(state.utterance_start_samples, start - padding_samples)
        end = min(state.timeline_samples, end + padding_samples)
        if end <= start:
            return state.utterance_start_samples, state.timeline_samples
        return start, end

    def _poll_diarizer(self) -> dict:
        self._recent_speaker_updates = []
        if self._diarizer is None:
            return {}
        updates = self._diarizer.poll()
        self._recent_speaker_updates = [dict(item) for item in updates]
        for item in updates:
            source_id = str(item.get("source_id") or "mixed")
            if item.get("speaker_id") and item.get("label") and not item.get("error"):
                index = self._turn_indexes.get(source_id)
                if index is None:
                    from live_timeline import SpeakerTurnIndex
                    index = SpeakerTurnIndex()
                    self._turn_indexes[source_id] = index
                index.add([item])
        return getattr(self._diarizer, "diagnostics", {}) or {}

    def _release_ready_finals(self, source_id: str, state: _SourceState,
                              diagnostics: dict, force: bool = False) -> list[dict]:
        ready = []
        pending = []
        has_watermark_contract = "processed_until_seconds" in diagnostics
        watermarks = diagnostics.get("processed_until_seconds") or {}
        watermark = watermarks.get(source_id)
        for item in state.pending_finals:
            end_seconds = item["end_sample"] / self._sample_rate
            elapsed_seconds = time.monotonic() - item["created_at"]
            # A real worker exposes the key even before its first full window.
            # In that case wait; only legacy test doubles without the key use
            # immediate attribution.
            watermark_ready = (
                float(watermark) >= end_seconds
                if watermark is not None
                else not has_watermark_contract
            )
            timed_out = elapsed_seconds >= 10.0
            worker_failed = self._diarizer is None or not diagnostics.get("worker_alive", True)
            if force or watermark_ready or timed_out or worker_failed:
                index = self._turn_indexes.get(source_id)
                match = index.attribute(
                    item["start_sample"] / self._sample_rate,
                    item["end_sample"] / self._sample_rate,
                ) if index is not None else None
                ready.append({
                    "text": item["text"],
                    "speaker_id": match.speaker_id if match is not None else None,
                    "speaker_label": match.label if match is not None else "",
                    "start_seconds": item["start_sample"] / self._sample_rate,
                    "end_seconds": end_seconds,
                    "speaker_overlap_ratio": match.overlap_ratio if match is not None else None,
                    "speaker_confidence": match.confidence if match is not None else None,
                })
            else:
                pending.append(item)
        state.pending_finals = pending
        return ready

    def _handle_source_gap(self, source_id: str, state: _SourceState,
                           source_start_sample: int, sample_rate_hz: int) -> None:
        gap_samples = source_start_sample - state.timeline_samples
        if gap_samples <= 0:
            return
        if self._recognizer is not None and state.stream is not None:
            if gap_samples > 2 * sample_rate_hz:
                # A long source outage should not enqueue minutes of synthetic
                # silence into sherpa. Preserve any pending text, reset the
                # recognizer context and resume on the absolute capture timeline.
                while self._recognizer.is_ready(state.stream):
                    self._recognizer.decode_stream(state.stream)
                partial = self._extract_text(self._recognizer.get_result(state.stream))
                if partial:
                    state.pending_finals.append({
                        "text": partial,
                        "start_sample": state.utterance_start_samples,
                        "end_sample": state.timeline_samples,
                        "created_at": time.monotonic(),
                    })
                self._recognizer.reset(state.stream)
                state.stream.accept_waveform(
                    sample_rate_hz,
                    self._np.zeros(int(0.3 * sample_rate_hz), dtype=self._np.float32))
                state.utterance_start_samples = source_start_sample
            else:
                state.stream.accept_waveform(
                    sample_rate_hz,
                    self._np.zeros(gap_samples, dtype=self._np.float32))
                while self._recognizer.is_ready(state.stream):
                    self._recognizer.decode_stream(state.stream)
                if self._recognizer.is_endpoint(state.stream):
                    partial = self._extract_text(self._recognizer.get_result(state.stream))
                    if partial:
                        state.pending_finals.append({
                            "text": partial,
                            "start_sample": state.utterance_start_samples,
                            "end_sample": source_start_sample,
                            "created_at": time.monotonic(),
                        })
                    self._recognizer.reset(state.stream)
                    state.utterance_start_samples = source_start_sample
        else:
            state.utterance_start_samples = source_start_sample
        state.timeline_samples = source_start_sample

    def accept_sources(self, microphone_samples=None, system_samples=None,
                       sample_rate_hz: int = 16000, far_samples=None,
                       mixed_samples=None, start_sample: int | None = None) -> dict:
        if self._closed:
            raise RuntimeError("Live transcription session is closed")
        self._validate_rate(sample_rate_hz)
        source_samples = {}
        if mixed_samples is not None:
            source_samples["mixed"] = mixed_samples
        else:
            if microphone_samples is not None:
                source_samples["microphone"] = microphone_samples
            if system_samples is not None:
                source_samples["system"] = system_samples
        if not source_samples:
            raise ValueError("At least one live audio source is required")
        if microphone_samples is not None and system_samples is not None and len(microphone_samples) != len(system_samples):
            raise ValueError("Microphone and system audio frames must share the same sample count")

        if self._enable_aec and mixed_samples is None:
            if microphone_samples is None or far_samples is None:
                raise ValueError("AEC mode requires microphone and synchronized system-audio reference")
            if len(microphone_samples) != len(far_samples):
                raise ValueError("AEC microphone and reference frames must have identical sample counts")
            source_samples["microphone"] = self._aec.process(microphone_samples, far_samples)

        # Keep diarization independent per capture source. Mixing the two
        # channels can phase-cancel voices and collapses separate multi-speaker
        # environments into one ambiguous mono stream.
        if self._diarizer is not None:
            try:
                for source_id, samples in source_samples.items():
                    if samples is not None and len(samples):
                        self._diarizer.submit(
                            samples, sample_rate_hz, source_id, start_sample)
            except Exception as exc:
                self._diarization_error = f"{type(exc).__name__}: {exc}"
                # Queue pressure is reported by the diarizer. Other failures disable
                # this best-effort stage without interrupting either ASR source.
                if "queue is full" not in str(exc).lower():
                    try:
                        self._diarizer.finish()
                    except Exception:
                        pass
                    self._diarizer = None

        source_updates = []
        partial_timestamp_spans = {}
        for source_id, samples in source_samples.items():
            if samples is None or len(samples) == 0:
                continue
            if not self._np.isfinite(samples).all():
                raise ValueError("Audio frame contains non-finite samples")
            state = self._states.get(source_id)
            if state is None:
                state = self._create_source_state()
                self._states[source_id] = state
            source_start_sample = state.timeline_samples if start_sample is None else int(start_sample)
            if source_start_sample < state.timeline_samples:
                raise ValueError("Live audio frame arrived out of capture order")
            self._handle_source_gap(source_id, state, source_start_sample, sample_rate_hz)
            end_sample = source_start_sample + int(len(samples))
            state.timeline_samples = end_sample

            text, endpoint, timestamps = self._recognize(source_id, samples, sample_rate_hz)
            if endpoint:
                if text:
                    final_start_sample, final_end_sample = self._timestamp_span_samples(
                        state, timestamps)
                    state.pending_finals.append({
                        "text": text,
                        "start_sample": final_start_sample,
                        "end_sample": final_end_sample,
                        "created_at": time.monotonic(),
                    })
                state.utterance_start_samples = state.timeline_samples

            partial_text = "" if endpoint else text
            if partial_text and timestamps:
                partial_timestamp_spans[source_id] = self._timestamp_span_samples(
                    state, timestamps)
            source_updates.append({
                "source_id": source_id,
                "partial_text": partial_text,
                "speaker_label": "",
                "finals": [],
            })

        diagnostics = {}
        if self._diarizer is not None:
            try:
                diagnostics = self._poll_diarizer()
            except Exception as exc:
                self._diarization_error = f"{type(exc).__name__}: {exc}"
                try:
                    self._diarizer.finish()
                except Exception:
                    pass
                self._diarizer = None
        updates_by_source = {item["source_id"]: item for item in source_updates}
        for source_id, state in self._states.items():
            update = updates_by_source.get(source_id)
            if update is None:
                update = {"source_id": source_id, "partial_text": "", "speaker_label": "", "finals": []}
                source_updates.append(update)
            finals = self._release_ready_finals(source_id, state, diagnostics)
            update["finals"] = finals
            if state.pending_finals and not update["partial_text"]:
                update["partial_text"] = state.pending_finals[-1]["text"]
            if update["partial_text"]:
                index = self._turn_indexes.get(source_id)
                if index is not None:
                    if state.pending_finals and update["partial_text"] == state.pending_finals[-1]["text"]:
                        start_seconds = state.pending_finals[-1]["start_sample"] / self._sample_rate
                        end_seconds = state.pending_finals[-1]["end_sample"] / self._sample_rate
                    elif source_id in partial_timestamp_spans:
                        start_sample, end_sample = partial_timestamp_spans[source_id]
                        start_seconds = start_sample / self._sample_rate
                        end_seconds = end_sample / self._sample_rate
                    else:
                        start_seconds = state.utterance_start_samples / self._sample_rate
                        end_seconds = state.timeline_samples / self._sample_rate
                    attribution = index.attribute(start_seconds, end_seconds)
                    if attribution is not None:
                        update["speaker_label"] = attribution.label

        return {
            "source_updates": source_updates,
            "speaker_updates": self._last_speaker_updates(diagnostics),
            "diarization_diagnostics": diagnostics or None,
            "diarization_error": self._diarization_error,
        }

    def _last_speaker_updates(self, diagnostics: dict) -> list[dict]:
        # Forward the timestamped DIART turns to the desktop client as they arrive.
        # They are also retained in the per-source timeline index for final ASR attribution.
        return list(self._recent_speaker_updates)

    @staticmethod
    def _legacy_result(result: dict) -> dict:
        updates = result.get("source_updates") or []
        source = updates[0] if updates else {}
        finals = source.get("finals") or []
        return {
            "partial_text": source.get("partial_text", ""),
            "final_text": "\n".join(item["text"] for item in finals),
            "endpoint": bool(finals),
            "speaker_updates": result.get("speaker_updates", []),
            "speaker_label": finals[0].get("speaker_label", "") if finals else "",
            "final_start_seconds": finals[0].get("start_seconds") if finals else None,
            "final_end_seconds": finals[0].get("end_seconds") if finals else None,
            "speaker_attribution": (
                {"speaker_id": finals[0].get("speaker_id"),
                 "label": finals[0].get("speaker_label"),
                 "overlap_ratio": finals[0].get("speaker_overlap_ratio"),
                 "confidence": finals[0].get("speaker_confidence")}
                if finals and finals[0].get("speaker_id") else None),
            "diarization_diagnostics": result.get("diarization_diagnostics"),
            "diarization_error": result.get("diarization_error"),
        }

    def finish(self) -> dict:
        if self._closed:
            return {"final_text": "", "source_updates": []}
        self._closed = True
        if not self._states and self._recognizer is not None:
            self._states["mixed"] = self._create_source_state()
            self._stream = self._states["mixed"].stream

        source_updates = []
        for source_id, state in self._states.items():
            result = ""
            if self._recognizer is not None and state.stream is not None:
                state.stream.accept_waveform(
                    self._sample_rate,
                    self._np.zeros(int(0.6 * self._sample_rate), dtype=self._np.float32),
                )
                state.stream.input_finished()
                while self._recognizer.is_ready(state.stream):
                    self._recognizer.decode_stream(state.stream)
                result = self._extract_text(self._recognizer.get_result(state.stream))
            if result:
                state.pending_finals.append({
                    "text": result,
                    "start_sample": state.utterance_start_samples,
                    "end_sample": state.timeline_samples,
                    "created_at": time.monotonic(),
                })
            source_updates.append({"source_id": source_id, "partial_text": "", "finals": []})

        diagnostics = {}
        if self._diarizer is not None:
            try:
                updates = self._diarizer.finish()
                for item in updates:
                    source_id = str(item.get("source_id") or "mixed")
                    if item.get("speaker_id") and item.get("label"):
                        from live_timeline import SpeakerTurnIndex
                        index = self._turn_indexes.setdefault(source_id, SpeakerTurnIndex())
                        index.add([item])
                diagnostics = getattr(self._diarizer, "diagnostics", {}) or {}
            except Exception as exc:
                self._diarization_error = f"{type(exc).__name__}: {exc}"
            self._diarizer = None

        for update in source_updates:
            state = self._states[update["source_id"]]
            update["finals"] = self._release_ready_finals(
                update["source_id"], state, diagnostics, force=True)
        all_text = [
            final["text"] for source in source_updates for final in source["finals"]
        ]
        return {
            "final_text": "\n".join(all_text),
            "source_updates": source_updates,
            "diarization_error": self._diarization_error,
        }
