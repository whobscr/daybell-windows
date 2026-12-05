"""Asynchronous, source-separated streaming diarization with bounded backpressure."""
from __future__ import annotations

from dataclasses import dataclass
from pathlib import Path
from queue import Empty, Full, Queue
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
                 identity_registry=None, pipeline_factory=None):
        if numpy_module is None:
            import numpy as np
            numpy_module = np
        self._np = numpy_module
        self._pipeline = pipeline
        self._pipeline_factory = pipeline_factory
        self._pipelines: dict[str, object] = {}
        self._sliding_window_types = sliding_window_types
        if self._pipeline_factory is None and self._pipeline is not None:
            # Tests and custom integrations may inject a ready pipeline. Production
            # creates a distinct stateful DIART pipeline for each capture source.
            self._pipeline_factory = lambda _source_id: self._pipeline
        if self._pipeline_factory is None:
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
            # SpeakerDiarization owns mutable online-clustering and aggregation
            # state. Share lazy model wrappers, never the stateful pipeline itself.
            self._pipeline_factory = lambda _source_id: SpeakerDiarization(config)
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
        self._speaker_labels: dict[str, str] = {}
        # SpeakerDiarization uses online clustering: its output speaker labels
        # are stable for the lifetime of that source's pipeline, not window-local.
        self._diart_speaker_ids: dict[tuple[str, str], str] = {}
        self._next_display_speaker = 1
        self._speaker_turns_emitted = 0
        self._speaker_clusters_created = 0
        self._speaker_identity_matches = 0
        self._speaker_temporal_matches = 0
        self._speaker_diart_matches = 0
        self._active_identity_speaker: str | None = None
        self._speaker_identity_unresolved = 0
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
            "speaker_turns_emitted": self._speaker_turns_emitted,
            "speaker_clusters_created": self._speaker_clusters_created,
            "speaker_identity_matches": self._speaker_identity_matches,
            "speaker_temporal_matches": self._speaker_temporal_matches,
            "speaker_diart_matches": self._speaker_diart_matches,
            "speaker_identity_unresolved": self._speaker_identity_unresolved,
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

    def _pipeline_for(self, source_id: str):
        pipeline = self._pipelines.get(source_id)
        if pipeline is None:
            if self._pipeline_factory is None:
                raise RuntimeError("Live DIART pipeline factory is not configured")
            pipeline = self._pipeline_factory(source_id)
            self._pipelines[source_id] = pipeline
        return pipeline

    def _state(self, source_id: str) -> _StreamState:
        state = self._streams.get(source_id)
        if state is None:
            state = _StreamState(self._np.zeros(0, dtype=self._np.float32))
            self._streams[source_id] = state
        return state

    def _new_live_speaker(self, source_id: str) -> tuple[str, str]:
        """Create a source-scoped ID with a globally unique provisional label."""
        number = self._next_display_speaker
        self._next_display_speaker += 1
        speaker_id = f"live:{source_id}:{number:04d}"
        label = f"Говорящий {number}"
        self._speaker_labels[speaker_id] = label
        self._speaker_clusters_created += 1
        return speaker_id, label

    def _profile_label_for_new_cluster(self, source_id: str, start_seconds: float,
                                       chunk, spans: list[tuple[float, float]],
                                       spans_by_speaker: dict[str, list[tuple[float, float]]]) -> dict | None:
        """Optionally resolve a newly observed DIART cluster to a PersonalHub profile."""
        if self._identity_registry is None:
            return None
        clean_spans = list(spans)
        for other_speaker, other_spans in spans_by_speaker.items():
            if other_speaker == self._active_identity_speaker:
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
        eligible = [(left, right) for left, right in clean_spans if right - left >= 0.25]
        eligible.sort(key=lambda span: span[1] - span[0], reverse=True)
        crops = []
        remaining_samples = 30 * self.SAMPLE_RATE
        for left_seconds, right_seconds in eligible:
            if remaining_samples <= 0:
                break
            left = max(0, int((left_seconds - start_seconds) * self.SAMPLE_RATE))
            right = min(len(chunk), int((right_seconds - start_seconds) * self.SAMPLE_RATE))
            right = min(right, left + remaining_samples)
            if right > left:
                crops.append(chunk[left:right])
                remaining_samples -= right - left
        if not crops:
            return None
        result = self._identity_registry.resolve(self._np.concatenate(crops), source_id=source_id)
        self._identity_error = getattr(self._identity_registry, "error", None)
        if result and result.get("identity_kind") == "personalhub_profile":
            return result
        return None

    def _resolve_window_speakers(self, source_id: str, window_start_sample: int, chunk, annotation) -> list[dict]:
        start_seconds = window_start_sample / self.SAMPLE_RATE
        end_seconds = start_seconds + len(chunk) / self.SAMPLE_RATE
        spans_by_speaker: dict[str, list[tuple[float, float]]] = {}
        for segment, _track, speaker in annotation.itertracks(yield_label=True):
            start = max(start_seconds, float(segment.start))
            end = min(end_seconds, float(segment.end))
            if end > start:
                spans_by_speaker.setdefault(str(speaker), []).append((start, end))
        updates: list[dict] = []
        for diart_cluster, spans in sorted(spans_by_speaker.items()):
            diart_key = (source_id, diart_cluster)
            speaker_id = self._diart_speaker_ids.get(diart_key)
            identity = None
            if speaker_id is None:
                speaker_id, label = self._new_live_speaker(source_id)
                self._diart_speaker_ids[diart_key] = speaker_id
                self._speaker_identity_unresolved += 1
                self._active_identity_speaker = diart_cluster
                identity = self._profile_label_for_new_cluster(
                    source_id, start_seconds, chunk, spans, spans_by_speaker)
                self._active_identity_speaker = None
                if identity is not None:
                    label = str(identity.get("label") or "Известный говорящий")
                    self._speaker_identity_matches += 1
                self._speaker_labels[speaker_id] = label
            else:
                self._speaker_diart_matches += 1
                label = self._speaker_labels[speaker_id]
            for start, end in spans:
                updates.append({
                    "source_id": source_id, "speaker_id": speaker_id, "label": label,
                    "start_seconds": start, "end_seconds": end,
                    "similarity": identity.get("similarity") if identity else None,
                    "profile_id": identity.get("profile_id") if identity else None,
                    "identity_kind": "personalhub_profile" if identity else "diart_cluster",
                })
        self._speaker_turns_emitted += len(updates)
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

            for annotation, _waveform in self._pipeline_for(source_id)([wave]):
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
