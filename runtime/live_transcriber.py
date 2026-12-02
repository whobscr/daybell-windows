from __future__ import annotations

import base64
from pathlib import Path


class LiveTranscriber:
    """One incremental sherpa-onnx T-one stream. Audio input is mono float32."""

    def __init__(self, model_directory: str, num_threads: int = 2):
        import numpy as np
        import sherpa_onnx

        root = Path(model_directory).resolve()
        model = root / "model.onnx"
        tokens = root / "tokens.txt"
        if not model.is_file() or not tokens.is_file():
            raise FileNotFoundError("Russian streaming model is not installed")
        self._np = np
        self._recognizer = sherpa_onnx.OnlineRecognizer.from_t_one_ctc(
            model=str(model),
            tokens=str(tokens),
            num_threads=max(1, min(int(num_threads), 4)),
            enable_endpoint_detection=True,
            decoding_method="greedy_search",
            debug=False,
        )
        self._stream = self._recognizer.create_stream()
        self._sample_rate = 16000
        self._stream.accept_waveform(
            self._sample_rate,
            np.zeros(int(0.3 * self._sample_rate), dtype=np.float32),
        )
        self._closed = False
        self._audio_samples = 0
        from live_speaker_tracker import LiveSpeakerTracker
        self._speaker_tracker = LiveSpeakerTracker()

    def accept_base64(self, samples_base64: str, sample_rate_hz: int) -> dict:
        if self._closed:
            raise RuntimeError("Live transcription session is closed")
        if not isinstance(sample_rate_hz, int) or sample_rate_hz < 8000 or sample_rate_hz > 48000:
            raise ValueError("sample_rate_hz must be between 8000 and 48000")
        if not isinstance(samples_base64, str) or len(samples_base64) > 2_000_000:
            raise ValueError("Audio frame is missing or too large")
        try:
            raw = base64.b64decode(samples_base64, validate=True)
        except Exception as exc:
            raise ValueError("Audio frame is not valid base64") from exc
        if not raw or len(raw) % 4:
            raise ValueError("Audio frame must contain float32 samples")
        samples = self._np.frombuffer(raw, dtype=self._np.float32)
        if samples.size > sample_rate_hz * 2:
            raise ValueError("Audio frame cannot exceed two seconds")
        if not self._np.isfinite(samples).all():
            raise ValueError("Audio frame contains non-finite samples")

        self._speaker_tracker.accept_samples(samples)
        self._audio_samples += samples.size
        audio_time_seconds = self._audio_samples / sample_rate_hz
        self._stream.accept_waveform(sample_rate_hz, samples)
        while self._recognizer.is_ready(self._stream):
            self._recognizer.decode_stream(self._stream)
        result = self._recognizer.get_result(self._stream)
        text = (result.text or "").strip()
        endpoint = bool(self._recognizer.is_endpoint(self._stream))
        final_text = text if endpoint else ""
        if endpoint:
            self._recognizer.reset(self._stream)
        return {"partial_text": "" if endpoint else text, "final_text": final_text,
                "endpoint": endpoint, "audio_time_seconds": audio_time_seconds,\n                "speaker_updates": self._speaker_tracker.poll_updates()}

    def finish(self) -> dict:
        if self._closed:
            return {"final_text": ""}
        self._closed = True
        self._stream.accept_waveform(
            self._sample_rate,
            self._np.zeros(int(0.6 * self._sample_rate), dtype=self._np.float32),
        )
        self._stream.input_finished()
        while self._recognizer.is_ready(self._stream):
            self._recognizer.decode_stream(self._stream)
        result = self._recognizer.get_result(self._stream)
        speaker_updates = self._speaker_tracker.finish()
        return {"final_text": (result.text or "").strip(),\n                "audio_time_seconds": self._audio_samples / self._sample_rate,\n                "speaker_updates": speaker_updates}
