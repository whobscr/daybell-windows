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
        # Temporal tracks are isolated by capture source. A confirmed profile
        # may retain the same display name across sources, but its local cluster
        # identity is always source-scoped.
        self._speaker_tracks: dict[str, list[dict]] = {}
        self._speaker_labels: dict[str, str] = {}
        # SpeakerDiarization uses online clustering: its output speaker labels
        # are stable for the lifetime of that source's pipeline, not window-local.
        self._diart_speaker_ids: dict[tuple[str, str], str] = {}
        self._identity_aliases: dict[tuple[str, str], str] = {}
        self._next_display_speaker = 1
        self._speaker_turns_emitted = 0
        self._speaker_clusters_created = 0
        self._speaker_identity_matches = 0
        self._speaker_temporal_matches = 0
        self._speaker_diart_matches = 0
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

    @staticmethod
    def _merge_intervals(spans: list[tuple[float, float]],
                         gap_seconds: float = 0.15) -> list[tuple[float, float]]:
        merged: list[list[float]] = []
        for start, end in sorted(spans):
            if end <= start:
                continue
            if merged and start <= merged[-1][1] + gap_seconds:
                merged[-1][1] = max(merged[-1][1], end)
            else:
                merged.append([start, end])
        return [(start, end) for start, end in merged]

    def _find_temporal_speaker_track(
        self, source_id: str, spans: list[tuple[float, float]],
        excluded_speaker_ids: set[str],
    ) -> dict | None:
        """Reuse identity when adjacent overlapping DIART windows see the same turn."""
        current = self._merge_intervals(spans)
        current_duration = sum(end - start for start, end in current)
        if current_duration <= 0:
            return None

        ranked: list[tuple[float, float, dict]] = []
        for track in self._speaker_tracks.get(source_id, []):
            if track["speaker_id"] in excluded_speaker_ids:
                continue
            overlap = 0.0
            for left, right in current:
                for old_left, old_right in track["intervals"]:
                    overlap += max(0.0, min(right, old_right) - max(left, old_left))
            track_duration = sum(end - start for start, end in track["intervals"])
            denominator = min(current_duration, track_duration)
            ratio = overlap / denominator if denominator > 0 else 0.0
            if overlap >= 0.25 and ratio >= 0.35:
                ranked.append((overlap, ratio, track))

        ranked.sort(key=lambda item: (item[0], item[1]), reverse=True)
        if not ranked:
            return None
        if len(ranked) > 1:
            best_overlap, best_ratio, _ = ranked[0]
            second_overlap, second_ratio, _ = ranked[1]
            if best_overlap - second_overlap < 0.15 or best_ratio - second_ratio < 0.2:
                return None
        return ranked[0][2]

    def _new_live_speaker(self, source_id: str) -> tuple[str, str]:
        number = self._next_display_speaker
        self._next_display_speaker += 1
        speaker_id = f"live:{source_id}:{number:04d}"
        label = f"Говорящий {number}"
        self._speaker_labels[speaker_id] = label
        return speaker_id, label

    def _record_speaker_track(self, source_id: str, speaker_id: str,
                              label: str, spans: list[tuple[float, float]]) -> None:
        tracks = self._speaker_tracks.setdefault(source_id, [])
        track = next((item for item in tracks if item["speaker_id"] == speaker_id), None)
        if track is None:
            track = {"speaker_id": speaker_id, "label": label, "intervals": []}
            tracks.append(track)
            self._speaker_clusters_created += 1
        track["label"] = label
        track["intervals"] = self._merge_intervals(track["intervals"] + spans)
        self._speaker_labels[speaker_id] = label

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
        used_speaker_ids: set[str] = set()
        for local_speaker, spans in sorted(spans_by_speaker.items()):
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
                # Prefer the longest clean turns, cap total speech at 30 seconds,
                # then let ECAPA apply its shared 1.5s minimum and 8s chunking.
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
                        crops.append(chunk[left:right])
                        remaining_samples -= right - left
                if crops:
                    speech = self._np.concatenate(crops)
                    identity = self._identity_registry.resolve(speech, source_id=source_id)
                    self._identity_error = getattr(self._identity_registry, "error", None)

            temporal_track = self._find_temporal_speaker_track(
                source_id, spans, used_speaker_ids)
            diart_key = (source_id, local_speaker)
            diart_speaker_id = self._diart_speaker_ids.get(diart_key)
            if identity is not None:
                self._speaker_identity_matches += 1
                identity_key = str(identity["speaker_id"])
                alias_key = (source_id, identity_key)
                speaker_id = self._identity_aliases.get(alias_key)
                if speaker_id is None and temporal_track is not None:
                    # Preserve a provisional ID when ECAPA becomes available later.
                    speaker_id = temporal_track["speaker_id"]
                    self._identity_aliases[alias_key] = speaker_id
                if speaker_id is None and diart_speaker_id is not None:
                    speaker_id = diart_speaker_id
                    self._identity_aliases[alias_key] = speaker_id
                if speaker_id is None:
                    if identity.get("identity_kind") == "personalhub_profile":
                        # Profile matches share a display name, not a cluster ID.
                        profile_id = str(identity.get("profile_id") or identity_key)
                        speaker_id = f"profile:{source_id}:{profile_id}"
                    else:
                        speaker_id = identity_key
                    self._identity_aliases[alias_key] = speaker_id

                if identity.get("identity_kind") == "personalhub_profile":
                    label = str(identity.get("label") or "Известный говорящий")
                else:
                    label = self._speaker_labels.get(speaker_id)
                    if not label and temporal_track is not None:
                        label = temporal_track["label"]
                    if not label:
                        label = f"Говорящий {self._next_display_speaker}"
                        self._next_display_speaker += 1
                    self._speaker_labels[speaker_id] = label
            elif diart_speaker_id is not None:
                # Prefer DIART's own online-cluster assignment. Temporal matching
                # is only a fallback if a cluster label changes at a window edge.
                self._speaker_diart_matches += 1
                speaker_id = diart_speaker_id
                label = self._speaker_labels.get(speaker_id)
                if not label:
                    label = f"Говорящий {self._next_display_speaker}"
                    self._next_display_speaker += 1
            elif temporal_track is not None:
                self._speaker_temporal_matches += 1
                speaker_id = temporal_track["speaker_id"]
                label = temporal_track["label"]
            else:
                self._speaker_identity_unresolved += 1
                speaker_id, label = self._new_live_speaker(source_id)

            self._diart_speaker_ids[diart_key] = speaker_id
            used_speaker_ids.add(speaker_id)
            self._record_speaker_track(source_id, speaker_id, label, spans)
            for start, end in spans:
                updates.append({
                    "source_id": source_id,
                    "speaker_id": speaker_id,
                    "label": label,
                    "start_seconds": start,
                    "end_seconds": end,
                    "similarity": identity.get("similarity") if identity else None,
                    "profile_id": identity.get("profile_id") if identity else None,
                    "identity_kind": identity.get("identity_kind") if identity else "temporal_track",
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
