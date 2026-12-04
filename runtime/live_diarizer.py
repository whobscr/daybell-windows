"""Asynchronous, source-separated streaming diarization with bounded backpressure."""
from __future__ import annotations

from dataclasses import dataclass, field
from pathlib import Path
from queue import Empty, Full, Queue
import re
from threading import Event, Lock, Thread


def _validate_community_components(root: Path) -> None:
    """Validate Community-1 component checkpoint files."""
    for component in ("segmentation", "embedding"):
        checkpoint = root / component / "pytorch_model.bin"
        if not checkpoint.is_file():
            raise FileNotFoundError(f"Community-1 {component} weights are missing")


@dataclass
class _StreamState:
    audio: object
    base_sample: int = 0
    total_samples: int = 0
    next_window_start: int = 0


class LiveDiarizer:
    SAMPLE_RATE = 16000
    WINDOW_SECONDS = 5.0
    STEP_SECONDS = 0.5
    LATENCY_SECONDS = 1.0

    def __init__(self, community_model_directory: str, device: str = "cuda",
                 pipeline=None, numpy_module=None, sliding_window_types=None,
                 embedding_model_directory: str | None = None,
                 speaker_profiles: dict | None = None, queue_size: int = 50,
                 identity_registry=None):
        if numpy_module is None:
            import numpy as np
            numpy_module = np
        self._np = numpy_module
        self._pipeline = pipeline
        self._sliding_window_types = sliding_window_types
        if self._pipeline is None:
            import torch
            from speechbrain_compat import apply_speechbrain_compat

            apply_speechbrain_compat()
            import diart.models as diart_models
            from diart import SpeakerDiarization, SpeakerDiarizationConfig
            from pyannote.audio import Model
            from pyannote.audio.pipelines.speaker_verification import PretrainedSpeakerEmbedding
            from pyannote.core import SlidingWindow, SlidingWindowFeature

            root = Path(community_model_directory).resolve()
            segmentation_path = root / "segmentation"
            embedding_path = root / "embedding"
            _validate_community_components(root)
            if device != "cuda" or not torch.cuda.is_available():
                raise RuntimeError("Live DIART requires an available CUDA device")

            def load_segmentation():
                model = Model.from_pretrained(str(segmentation_path), token=None)
                if model.specifications.powerset:
                    model = diart_models.PowersetAdapter(model)
                return model

            def load_embedding():
                return PretrainedSpeakerEmbedding(
                    str(embedding_path), device=torch.device("cuda"), token=None)

            segmentation = diart_models.SegmentationModel(load_segmentation)
            embedding = diart_models.EmbeddingModel(load_embedding)
            config = SpeakerDiarizationConfig(
                segmentation=segmentation, embedding=embedding,
                duration=self.WINDOW_SECONDS, step=self.STEP_SECONDS,
                latency=self.LATENCY_SECONDS, max_speakers=8,
                device=torch.device("cuda"), sample_rate=self.SAMPLE_RATE)
            self._pipeline = SpeakerDiarization(config)
            self._sliding_window_types = (SlidingWindow, SlidingWindowFeature)

        self._window_samples = int(self.WINDOW_SECONDS * self.SAMPLE_RATE)
        self._step_samples = int(self.STEP_SECONDS * self.SAMPLE_RATE)
        self._streams: dict[str, _StreamState] = {}
        self._processed_until_samples: dict[str, int] = {}
        self._submitted_until_samples: dict[str, int] = {}
        self._queue_size = max(1, int(queue_size))
        self._input_queue = Queue(maxsize=self._queue_size)
        self._updates_lock = Lock()
        self._pending_updates: list[dict] = []
        self._submitted_frames = 0
        self._processed_frames = 0
        self._dropped_frames = 0
        self._dropped_by_source: dict[str, int] = {}
        self._worker_error: str | None = None
        self._identity_registry = identity_registry
        self._identity_error: str | None = None
        if self._identity_registry is None and embedding_model_directory:
            from live_speaker_identity import LiveSpeakerIdentityRegistry
            self._identity_registry = LiveSpeakerIdentityRegistry(
                embedding_model_directory, speaker_profiles)
        self._stop_event = Event()
        self._abort_event = Event()
        self._worker = Thread(target=self._run, name="DayBell-DIART", daemon=True)
        self._worker.start()

    def submit(self, samples, sample_rate_hz: int, source_id: str = "mixed",
               start_sample: int | None = None) -> None:
        if self._stop_event.is_set():
            raise RuntimeError("Live DIART worker is stopping")
        if sample_rate_hz != self.SAMPLE_RATE:
            raise ValueError("Live DIART expects 16 kHz mono audio")
        incoming = self._np.asarray(samples, dtype=self._np.float32).reshape(-1).copy()
        if incoming.size == 0:
            return
        if source_id not in {"microphone", "system", "mixed"}:
            raise ValueError("Unsupported live audio source")
        if start_sample is None:
            start_sample = self._submitted_until_samples.get(source_id, 0)
        item = (source_id, int(start_sample), incoming, sample_rate_hz)
        try:
            self._input_queue.put_nowait(item)
        except Full:
            # Keep the newest audio instead of letting DIART fall further behind.
            # The worker detects the resulting timestamp gap and starts a fresh
            # rolling window; the dropped interval is always visible in diagnostics.
            try:
                dropped = self._input_queue.get_nowait()
                self._input_queue.task_done()
                dropped_source = dropped[0]
                self._dropped_frames += 1
                self._dropped_by_source[dropped_source] = self._dropped_by_source.get(dropped_source, 0) + 1
            except Empty:
                pass
            try:
                self._input_queue.put_nowait(item)
            except Full:
                self._dropped_frames += 1
                self._dropped_by_source[source_id] = self._dropped_by_source.get(source_id, 0) + 1
                return
        self._submitted_until_samples[source_id] = int(start_sample) + int(incoming.size)
        self._submitted_frames += 1

    @property
    def diagnostics(self) -> dict:
        return {
            "submitted_frames": self._submitted_frames,
            "processed_frames": self._processed_frames,
            "queue_rejections": self._dropped_frames,
            "dropped_frames": self._dropped_frames,
            "dropped_by_source": dict(self._dropped_by_source),
            "queue_depth": self._input_queue.qsize(),
            "worker_alive": self._worker.is_alive(),
            "worker_error": self._worker_error,
            "processed_until_seconds": {
                source: sample / self.SAMPLE_RATE
                for source, sample in self._processed_until_samples.items()
            },
            "speaker_identity_error": self._identity_error or (
                getattr(self._identity_registry, "error", None)
                if self._identity_registry is not None else None),
            "speaker_identity_enabled": self._identity_registry is not None,
            "speaker_profiles_loaded": getattr(self._identity_registry, "profile_count", 0),
        }

    def poll(self) -> list[dict]:
        with self._updates_lock:
            if self._worker_error:
                raise RuntimeError(self._worker_error)
            updates = self._pending_updates
            self._pending_updates = []
            return updates

    def _run(self) -> None:
        while not self._abort_event.is_set():
            if self._stop_event.is_set() and self._input_queue.empty():
                return
            try:
                source_id, start_sample, samples, sample_rate_hz = self._input_queue.get(timeout=0.1)
            except Empty:
                continue
            try:
                updates = self.accept(samples, sample_rate_hz, source_id, start_sample)
                self._processed_frames += 1
                if updates:
                    with self._updates_lock:
                        self._pending_updates.extend(updates)
            except Exception as exc:
                with self._updates_lock:
                    self._worker_error = f"{type(exc).__name__}: {exc}"
                self._stop_event.set()
                return
            finally:
                self._input_queue.task_done()

    def _state(self, source_id: str) -> _StreamState:
        state = self._streams.get(source_id)
        if state is None:
            state = _StreamState(self._np.zeros(0, dtype=self._np.float32))
            self._streams[source_id] = state
        return state

    def _resolve_window_speakers(self, source_id: str, window_start_sample: int,
                                 chunk, annotation) -> list[dict]:
        start_seconds = window_start_sample / self.SAMPLE_RATE
        end_seconds = start_seconds + len(chunk) / self.SAMPLE_RATE
        spans_by_speaker: dict[str, list[tuple[float, float]]] = {}
        for segment, _track, speaker in annotation.itertracks(yield_label=True):
            start = max(start_seconds, float(segment.start))
            end = min(end_seconds, float(segment.end))
            if end > start:
                spans_by_speaker.setdefault(str(speaker), []).append((start, end))

        updates: list[dict] = []
        for index, (local_speaker, spans) in enumerate(sorted(spans_by_speaker.items())):
            identity = None
            if self._identity_registry is not None:
                # Do not feed overlapped speech to ECAPA: another active voice in
                # the same crop can pull the embedding toward the wrong identity.
                clean_spans = list(spans)
                for other_speaker, other_spans in spans_by_speaker.items():
                    if other_speaker == local_speaker:
                        continue
                    for other_start, other_end in other_spans:
                        remaining = []
                        for clean_start, clean_end in clean_spans:
                            if other_end <= clean_start or other_start >= clean_end:
                                remaining.append((clean_start, clean_end))
                                continue
                            if other_start > clean_start:
                                remaining.append((clean_start, other_start))
                            if other_end < clean_end:
                                remaining.append((other_end, clean_end))
                        clean_spans = remaining
                eligible_spans = [
                    (start, end) for start, end in clean_spans
                    if end - start >= 0.25
                ]
                # Match PersonalHub's embedding crop policy: prefer the longest
                # clean turns, cap total speech at 30 seconds, then let the
                # registry apply the shared 1.5s minimum and 8s chunking.
                eligible_spans.sort(key=lambda span: span[1] - span[0], reverse=True)
                crops = []
                remaining_samples = 30 * self.SAMPLE_RATE
                for start, end in eligible_spans:
                    if remaining_samples <= 0:
                        break
                    left = max(0, int((start - start_seconds) * self.SAMPLE_RATE))
                    right = min(len(chunk), int((end - start_seconds) * self.SAMPLE_RATE))
                    right = min(right, left + remaining_samples)
                    if right > left:
                        crop = chunk[left:right]
                        crops.append(crop)
                        remaining_samples -= len(crop)
                if crops:
                    speech = self._np.concatenate(crops)
                    identity = self._identity_registry.resolve(speech)
                    self._identity_error = getattr(self._identity_registry, "error", None)

            if identity is None:
                # A raw DIART label is only local to this inference window. Never
                # reuse it as a stable identity across windows or source channels.
                speaker_id = f"unknown:{source_id}:{window_start_sample}:{local_speaker}"
                label = "Неизвестный спикер"
                similarity = None
                profile_id = None
                identity_kind = "unresolved_window"
            else:
                speaker_id = identity["speaker_id"]
                label = identity["label"]
                similarity = identity.get("similarity")
                profile_id = identity.get("profile_id")
                identity_kind = identity.get("identity_kind")

            for start, end in spans:
                updates.append({
                    "source_id": source_id,
                    "speaker_id": speaker_id,
                    "label": label,
                    "start_seconds": start,
                    "end_seconds": end,
                    "similarity": similarity,
                    "profile_id": profile_id,
                    "identity_kind": identity_kind,
                })
        return updates

    def accept(self, samples, sample_rate_hz: int, source_id: str = "mixed",
               start_sample: int | None = None) -> list[dict]:
        if sample_rate_hz != self.SAMPLE_RATE:
            raise ValueError("Live DIART expects 16 kHz mono audio")
        incoming = self._np.asarray(samples, dtype=self._np.float32).reshape(-1)
        if incoming.size == 0:
            return []
        state = self._state(source_id)
        if start_sample is None:
            start_sample = state.total_samples
        start_sample = int(start_sample)
        if start_sample < state.total_samples:
            raise ValueError("Live DIART received out-of-order audio")
        if start_sample > state.total_samples:
            # A bounded-queue drop created a gap. Do not concatenate samples
            # across missing audio or let the rolling window's timebase drift.
            state.audio = self._np.zeros(0, dtype=self._np.float32)
            state.base_sample = start_sample
            state.total_samples = start_sample
            state.next_window_start = start_sample
            self._processed_until_samples[source_id] = max(
                self._processed_until_samples.get(source_id, 0), start_sample)

        state.audio = self._np.concatenate((state.audio, incoming))
        state.total_samples = start_sample + int(incoming.size)
        updates: list[dict] = []

        while state.next_window_start + self._window_samples <= state.total_samples:
            offset = state.next_window_start - state.base_sample
            chunk = state.audio[offset:offset + self._window_samples]
            if len(chunk) != self._window_samples:
                break
            window_start_sample = state.next_window_start
            if self._sliding_window_types is None:
                wave = chunk
            else:
                SlidingWindow, SlidingWindowFeature = self._sliding_window_types
                start_seconds = window_start_sample / self.SAMPLE_RATE
                sample_period = 1.0 / self.SAMPLE_RATE
                window = SlidingWindow(start=start_seconds,
                    duration=sample_period, step=sample_period)
                wave = SlidingWindowFeature(chunk.reshape(-1, 1), window)

            for annotation, _waveform in self._pipeline([wave]):
                updates.extend(self._resolve_window_speakers(
                    source_id, window_start_sample, chunk, annotation))

            window_end = window_start_sample + self._window_samples
            self._processed_until_samples[source_id] = max(
                self._processed_until_samples.get(source_id, 0), window_end)
            state.next_window_start += self._step_samples
            trim_count = max(0, state.next_window_start - state.base_sample)
            if trim_count:
                state.audio = state.audio[trim_count:]
                state.base_sample += trim_count
        return updates

    def finish(self) -> list[dict]:
        self._stop_event.set()
        if self._worker.is_alive():
            self._worker.join(timeout=3.0)
        if self._worker.is_alive():
            self._abort_event.set()
            self._worker.join(timeout=0.2)
        return self.poll() if not self._worker.is_alive() else []
