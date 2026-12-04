"""Best-effort streaming speaker diarization using DIART and Community-1 components."""
from __future__ import annotations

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

class LiveDiarizer:
    SAMPLE_RATE = 16000
    WINDOW_SECONDS = 5.0
    STEP_SECONDS = 0.5
    LATENCY_SECONDS = 1.0

    def __init__(self, community_model_directory: str, device: str = "cuda",
                 pipeline=None, numpy_module=None, sliding_window_types=None):
        if numpy_module is None:
            import numpy as np
            numpy_module = np
        self._np = numpy_module
        self._pipeline = pipeline
        self._sliding_window_types = sliding_window_types
        if self._pipeline is None:
            import torch
            from speechbrain_compat import apply_speechbrain_compat

            # Patch SpeechBrain before Lightning/pyannote inspect module stacks.
            apply_speechbrain_compat()
            import diart.models as diart_models
            from diart import SpeakerDiarization, SpeakerDiarizationConfig
            from pyannote.audio import Model
            from pyannote.audio.pipelines.speaker_verification import PretrainedSpeakerEmbedding
            from pyannote.core import SlidingWindow, SlidingWindowFeature

            root = Path(community_model_directory).resolve()
            segmentation_path = root / "segmentation"
            embedding_path = root / "embedding"
            # Community-1 stores each component as a raw pyannote checkpoint:
            # segmentation/pytorch_model.bin and embedding/pytorch_model.bin.
            # These component folders do not contain config.yaml files.
            # Model.from_pretrained accepts a local directory containing pytorch_model.bin.
            _validate_community_components(root)
            if device != "cuda" or not torch.cuda.is_available():
                raise RuntimeError("Live DIART requires an available CUDA device")

            # Reuse Community-1 component weights; do not download another model set.
            # DIART 0.9.x's built-in loader passes the removed use_auth_token
            # keyword to Model.from_pretrained. Build its lazy wrappers explicitly
            # with pyannote.audio 4's token= API instead of relying on that loader.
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
        self._audio = self._np.zeros(0, dtype=self._np.float32)
        self._base_sample = 0
        self._total_samples = 0
        self._next_window_start = 0
        self._speaker_labels: dict[str, str] = {}
        # GPU inference runs on its own daemon thread. T-one must not wait for
        # CUDA work before it can consume the next CPU ASR frame.
        self._input_queue = Queue(maxsize=50)
        self._updates_lock = Lock()
        self._pending_updates: list[dict] = []
        self._submitted_frames = 0
        self._processed_frames = 0
        self._queue_rejections = 0
        self._worker_error: str | None = None
        self._stop_event = Event()
        self._worker = Thread(target=self._run, name="DayBell-DIART", daemon=True)
        self._worker.start()

    def submit(self, samples, sample_rate_hz: int) -> None:
        if self._stop_event.is_set():
            raise RuntimeError("Live DIART worker is stopping")
        if sample_rate_hz != self.SAMPLE_RATE:
            raise ValueError("Live DIART expects 16 kHz mono audio")
        incoming = self._np.asarray(samples, dtype=self._np.float32).reshape(-1).copy()
        if incoming.size == 0:
            return
        try:
            self._input_queue.put_nowait((incoming, sample_rate_hz))
            self._submitted_frames += 1
        except Full as exc:
            self._queue_rejections += 1
            raise RuntimeError("Live DIART is falling behind the audio stream; its queue is full") from exc

    @property
    def diagnostics(self) -> dict:
        return {"submitted_frames": self._submitted_frames,
                "processed_frames": self._processed_frames,
                "queue_rejections": self._queue_rejections,
                "queue_depth": self._input_queue.qsize(),
                "worker_alive": self._worker.is_alive(),
                "worker_error": self._worker_error}

    def poll(self) -> list[dict]:
        with self._updates_lock:
            if self._worker_error:
                raise RuntimeError(self._worker_error)
            updates = self._pending_updates
            self._pending_updates = []
            return updates

    def _run(self) -> None:
        while not self._stop_event.is_set():
            try:
                samples, sample_rate_hz = self._input_queue.get(timeout=0.1)
            except Empty:
                continue
            try:
                updates = self.accept(samples, sample_rate_hz)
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

    def _label(self, speaker: str) -> str:
        if speaker not in self._speaker_labels:
            match = re.search(r"(\d+)$", speaker)
            index = int(match.group(1)) if match else len(self._speaker_labels)
            self._speaker_labels[speaker] = f"Говорящий {index + 1}"
        return self._speaker_labels[speaker]

    def accept(self, samples, sample_rate_hz: int) -> list[dict]:
        if sample_rate_hz != self.SAMPLE_RATE:
            raise ValueError("Live DIART expects 16 kHz mono audio")
        incoming = self._np.asarray(samples, dtype=self._np.float32).reshape(-1)
        if incoming.size == 0:
            return []
        self._audio = self._np.concatenate((self._audio, incoming))
        self._total_samples += int(incoming.size)
        updates: list[dict] = []

        while self._next_window_start + self._window_samples <= self._total_samples:
            offset = self._next_window_start - self._base_sample
            chunk = self._audio[offset:offset + self._window_samples]
            if len(chunk) != self._window_samples:
                break
            if self._sliding_window_types is None:
                wave = chunk
            else:
                SlidingWindow, SlidingWindowFeature = self._sliding_window_types
                start_seconds = self._next_window_start / self.SAMPLE_RATE
                # Each row represents one PCM sample. The sliding-window
                # resolution must therefore be one sample, not the five-second
                # inference chunk duration (which belongs to DIART's config).
                sample_period = 1.0 / self.SAMPLE_RATE
                window = SlidingWindow(start=start_seconds,
                    duration=sample_period, step=sample_period)
                wave = SlidingWindowFeature(chunk.reshape(-1, 1), window)

            for annotation, _waveform in self._pipeline([wave]):
                for segment, _track, speaker in annotation.itertracks(yield_label=True):
                    speaker_id = str(speaker)
                    start = max(0.0, float(segment.start))
                    end = max(start, float(segment.end))
                    if end > start:
                        updates.append({"speaker_id": speaker_id,
                            "label": self._label(speaker_id),
                            "start_seconds": start, "end_seconds": end})

            self._next_window_start += self._step_samples
            trim_count = max(0, self._next_window_start - self._base_sample)
            if trim_count:
                self._audio = self._audio[trim_count:]
                self._base_sample += trim_count
        return updates

    def finish(self) -> list[dict]:
        # Do not fabricate speaker turns by padding a short tail. The final
        # Community-1 pass over the complete WAV remains authoritative. Stop the
        # best-effort worker without making WAV finalization wait indefinitely.
        self._stop_event.set()
        if self._worker.is_alive():
            self._worker.join(timeout=1.0)
        return self.poll() if not self._worker.is_alive() else []
