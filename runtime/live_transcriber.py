from __future__ import annotations

import base64
from pathlib import Path

from live_timeline import SpeakerTurnIndex


class LiveTranscriber:
    """One incremental sherpa-onnx T-one stream. Audio input is mono float32."""

    def __init__(self, model_directory: str | None, num_threads: int = 2,
                 diarizer=None, enable_asr: bool = True, enable_aec: bool = False):
        import numpy as np

        self._np = np
        self._recognizer = None
        self._stream = None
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
            self._stream = self._recognizer.create_stream()
        self._sample_rate = 16000
        self._timeline_samples = 0
        self._utterance_start_sample = 0
        self._speaker_turn_index = SpeakerTurnIndex()
        self._diarizer = diarizer
        self._aec = None
        self._enable_aec = bool(enable_aec)
        if self._enable_aec:
            from pywebrtc_audio import AudioProcessor
            # Keep noise suppression and AGC off in the first experiment to isolate AEC.
            self._aec = AudioProcessor(sample_rate=16000, num_channels=1,
                echo_cancellation=True, noise_suppression=False,
                auto_gain_control=False, stream_delay_ms=0)
        self._diarization_error = None
        if self._stream is not None:
            self._stream.accept_waveform(
                self._sample_rate,
                np.zeros(int(0.3 * self._sample_rate), dtype=np.float32),
            )
        self._closed = False

    @staticmethod
    def _extract_text(result) -> str:
        """Support sherpa-onnx versions returning either str or a result object."""
        value = result if isinstance(result, str) else getattr(result, "text", "")
        return (value or "").strip()

    def accept_base64(self, samples_base64: str, sample_rate_hz: int, far_samples_base64: str | None = None) -> dict:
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
        frame_start_sample = self._timeline_samples
        frame_end_sample = frame_start_sample + int(samples.size)
        self._timeline_samples = frame_end_sample
        if samples.size > sample_rate_hz * 2:
            raise ValueError("Audio frame cannot exceed two seconds")
        if not self._np.isfinite(samples).all():
            raise ValueError("Audio frame contains non-finite samples")

        if self._enable_aec:
            if not far_samples_base64:
                raise ValueError("AEC mode requires a synchronized system-audio reference")
            try:
                far_raw = base64.b64decode(far_samples_base64, validate=True)
            except Exception as exc:
                raise ValueError("AEC reference is not valid base64") from exc
            if len(far_raw) != len(raw):
                raise ValueError("AEC microphone and reference frames must have identical sample counts")
            far = self._np.frombuffer(far_raw, dtype=self._np.float32)
            if not self._np.isfinite(far).all():
                raise ValueError("AEC reference contains non-finite samples")
            clean_mic = self._aec.process(samples, far)
            mic_active = float(self._np.sqrt(self._np.mean(clean_mic * clean_mic))) > 1e-5
            far_active = float(self._np.sqrt(self._np.mean(far * far))) > 1e-5
            if mic_active and far_active:
                samples = (clean_mic + far) * 0.5
            elif mic_active:
                samples = clean_mic
            else:
                samples = far

        text = ""
        endpoint = False
        final_text = ""
        if self._recognizer is not None and self._stream is not None:
            self._stream.accept_waveform(sample_rate_hz, samples)
            while self._recognizer.is_ready(self._stream):
                self._recognizer.decode_stream(self._stream)
            result = self._recognizer.get_result(self._stream)
            text = self._extract_text(result)
            endpoint = bool(self._recognizer.is_endpoint(self._stream))
            final_text = text if endpoint else ""
            if endpoint:
                self._recognizer.reset(self._stream)
        
        speaker_updates = []
        if self._diarizer is not None:
            try:
                # Submit GPU work asynchronously and only collect completed results.
                # This keeps the CPU T-one decode loop independent of DIART latency.
                self._diarizer.submit(samples, sample_rate_hz)
                speaker_updates = self._diarizer.poll()
                self._speaker_turn_index.add(speaker_updates)
            except Exception as exc:
                # Live diarization is best-effort: never interrupt CPU ASR or WAV capture.
                self._diarization_error = f"{type(exc).__name__}: {exc}"
                speaker_updates = [{"speaker_id": "", "label": "", "start_seconds": 0.0,
                                    "end_seconds": 0.0, "error": self._diarization_error}]
                try:
                    self._diarizer.finish()
                except Exception:
                    pass
                self._diarizer = None
        final_start_seconds = self._utterance_start_sample / self._sample_rate
        final_end_seconds = frame_end_sample / self._sample_rate
        attribution = None
        if endpoint and final_text:
            match = self._speaker_turn_index.attribute(final_start_seconds, final_end_seconds)
            if match is not None:
                attribution = {"speaker_id": match.speaker_id, "label": match.label,
                               "overlap_ratio": match.overlap_ratio, "confidence": match.confidence}
            self._utterance_start_sample = frame_end_sample
        diagnostics = getattr(self._diarizer, "diagnostics", None) if self._diarizer is not None else None
        return {"partial_text": "" if endpoint else text, "final_text": final_text,
                "endpoint": endpoint, "speaker_updates": speaker_updates,
                "final_start_seconds": final_start_seconds if endpoint else None,
                "final_end_seconds": final_end_seconds if endpoint else None,
                "speaker_attribution": attribution,
                "diarization_diagnostics": diagnostics,
                "diarization_error": self._diarization_error}

    def finish(self) -> dict:
        if self._closed:
            return {"final_text": ""}
        self._closed = True
        result = ""
        if self._recognizer is not None and self._stream is not None:
            self._stream.accept_waveform(
                self._sample_rate,
                self._np.zeros(int(0.6 * self._sample_rate), dtype=self._np.float32),
            )
            self._stream.input_finished()
            while self._recognizer.is_ready(self._stream):
                self._recognizer.decode_stream(self._stream)
            result = self._recognizer.get_result(self._stream)
        if self._diarizer is not None:
            try:
                self._diarizer.finish()
            except Exception as exc:
                self._diarization_error = f"{type(exc).__name__}: {exc}"
            self._diarizer = None
        return {"final_text": self._extract_text(result),
                "diarization_error": self._diarization_error}
