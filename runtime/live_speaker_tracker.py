"""Provisional online speaker labels for live audio, using CPU ECAPA embeddings.

This is intentionally separate from final pyannote diarization. Labels are local,
session-scoped hints and never replace the authoritative final recording pass.
"""
from __future__ import annotations

import threading
import math
import os
import queue
import threading
from pathlib import Path

SAMPLE_RATE = 16_000
FRAME_SAMPLES = 320  # 20 ms
ENERGY_THRESHOLD = 0.012
SILENCE_FRAMES = 28   # 560 ms
MIN_SPEECH_FRAMES = 60  # 1.2 s
MAX_UTTERANCE_FRAMES = 600  # 12 s
MATCH_THRESHOLD = 0.55
MATCH_MARGIN = 0.08
EMBEDDING_MODEL = "speechbrain/spkrec-ecapa-voxceleb"


class LiveSpeakerTracker:
    """Energy-gated utterance collector with asynchronous, persistent ECAPA inference."""

    def __init__(self, hf_home: str | None = None):
        self._hf_home = Path(hf_home or os.environ.get("HF_HOME") or (Path.home() / ".cache" / "huggingface"))
        self._tasks: queue.Queue = queue.Queue()
        self._completed: queue.SimpleQueue = queue.SimpleQueue()
        self._idle = threading.Event()
        self._idle.set()
        self._worker = threading.Thread(target=self._worker_loop, name="daybell-live-ecapa", daemon=True)
        self._worker.start()
        self._utterance: list = []
        self._speech_started = False
        self._silence_frames = 0
        self._speech_frames = 0
        self._audio_frames = 0
        self._speaker_centroids: list[list[float]] = []
        self._speaker_counts: list[int] = []
        self._closed = False
        self._model = None

    def accept_samples(self, samples) -> None:
        import numpy as np

        if self._closed:
            return
        values = np.asarray(samples, dtype=np.float32).reshape(-1)
        if not np.isfinite(values).all():
            raise ValueError("Live speaker audio contains non-finite samples")
        for offset in range(0, len(values), FRAME_SAMPLES):
            frame = values[offset:offset + FRAME_SAMPLES]
            if len(frame) < FRAME_SAMPLES:
                break
            self._audio_frames += FRAME_SAMPLES
            rms = float(np.sqrt(np.mean(frame * frame)))
            active = rms >= ENERGY_THRESHOLD
            if active:
                if not self._speech_started:
                    self._speech_started = True
                    self._utterance = []
                    self._speech_frames = 0
                    self._silence_frames = 0
                self._utterance.extend(frame.tolist())
                self._speech_frames += 1
                self._silence_frames = 0
            elif self._speech_started:
                self._utterance.extend(frame.tolist())
                self._silence_frames += 1

            if self._speech_started and (
                self._silence_frames >= SILENCE_FRAMES
                or len(self._utterance) >= MAX_UTTERANCE_FRAMES * FRAME_SAMPLES
            ):
                self._submit_utterance()

    def _submit_utterance(self) -> None:
        samples = self._utterance
        speech_frames = self._speech_frames
        end_seconds = self._audio_frames / SAMPLE_RATE
        self._utterance = []
        self._speech_started = False
        self._silence_frames = 0
        self._speech_frames = 0
        if speech_frames < MIN_SPEECH_FRAMES:
            return
        start_seconds = max(0.0, end_seconds - len(samples) / SAMPLE_RATE)
        self._idle.clear()
        self._tasks.put((samples, start_seconds, end_seconds))

    def _worker_loop(self) -> None:
        while True:
            task = self._tasks.get()
            try:
                if task is None:
                    return
                self._embed_and_cluster(*task)
            finally:
                self._tasks.task_done()
                if self._tasks.empty():
                    self._idle.set()

    def _load_encoder(self):
        if self._model is not None:
            return self._model
        import torch
        from speechbrain.inference.speaker import EncoderClassifier

        torch.set_num_threads(1)
        savedir = self._hf_home / "speaker-embedding-ecapa"
        savedir.mkdir(parents=True, exist_ok=True)
        self._model = EncoderClassifier.from_hparams(
            source=EMBEDDING_MODEL,
            savedir=str(savedir),
            run_opts={"device": "cpu"},
        )
        return self._model

    @staticmethod
    def _normalize(vector: list[float]) -> list[float]:
        norm = math.sqrt(sum(value * value for value in vector))
        if norm <= 1e-12:
            raise ValueError("ECAPA returned a zero embedding")
        return [value / norm for value in vector]

    def _embed_and_cluster(self, samples: list[float], start: float, end: float) -> None:
        try:
            import torch
            model = self._load_encoder()
            waveform = torch.tensor(samples, dtype=torch.float32).unsqueeze(0)
            with torch.inference_mode():
                encoded = model.encode_batch(waveform)
            vector = self._normalize([float(x) for x in encoded.detach().cpu().reshape(-1).tolist()])
            ranked = sorted(
                ((sum(a * b for a, b in zip(vector, centroid, strict=True)), index)
                 for index, centroid in enumerate(self._speaker_centroids)),
                reverse=True,
            )
            speaker_index = None
            if ranked and ranked[0][0] >= MATCH_THRESHOLD:
                if len(ranked) == 1 or ranked[0][0] - ranked[1][0] >= MATCH_MARGIN:
                    speaker_index = ranked[0][1]
            if speaker_index is None:
                speaker_index = len(self._speaker_centroids)
                self._speaker_centroids.append(vector)
                self._speaker_counts.append(1)
                created = True
            else:
                created = False
                count = self._speaker_counts[speaker_index]
                centroid = self._speaker_centroids[speaker_index]
                self._speaker_centroids[speaker_index] = self._normalize(
                    [(centroid[i] * count + vector[i]) / (count + 1) for i in range(len(vector))]
                )
                self._speaker_counts[speaker_index] = count + 1
            self._completed.put({
                "speaker_id": f"speaker-{speaker_index + 1}",
                "label": f"Спикер {speaker_index + 1}",
                "start_seconds": start,
                "end_seconds": end,
                "similarity": ranked[0][0] if ranked and not created else None,
                "created": created,
            })
        except Exception as exc:
            self._completed.put({"error": f"{type(exc).__name__}: {exc}", "start_seconds": start, "end_seconds": end})

    def poll_updates(self) -> list[dict]:
        updates = []
        while True:
            try:
                updates.append(self._completed.get_nowait())
            except queue.Empty:
                break
        return updates

    def finish(self) -> list[dict]:
        if not self._closed:
            self._closed = True
            if self._speech_started:
                self._submit_utterance()
        # Drain queued ECAPA work before the sidecar exits; otherwise the final
        # speaker updates can be lost when the daemon worker is terminated.
        # Model loading can require network access. Never let Stop hang forever;
        # wait briefly for inference, then let the daemon worker exit with the process.
        drained = self._idle.wait(timeout=15)
        self._tasks.put(None)
        if drained:
            self._tasks.join()
            self._worker.join(timeout=2)
        return self.poll_updates()

    def close(self) -> None:
        if not self._closed:
            self._closed = True
            if self._speech_started:
                self._submit_utterance()
            drained = self._idle.wait(timeout=15)
            self._tasks.put(None)
            if drained:
                self._tasks.join()
                self._worker.join(timeout=2)
