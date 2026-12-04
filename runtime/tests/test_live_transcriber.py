import base64
import math
import struct
import sys
import tempfile
import types
import unittest
from pathlib import Path
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from live_transcriber import LiveTranscriber


class FakeArray(list):
    @property
    def size(self):
        return len(self)

    def tobytes(self):
        return struct.pack(f"{len(self)}f", *self)


class FakeNumpy:
    float32 = "float32"

    @staticmethod
    def zeros(count, dtype=None):
        return FakeArray([0.0] * count)

    @staticmethod
    def frombuffer(raw, dtype=None):
        return FakeArray(struct.unpack(f"{len(raw) // 4}f", raw))

    @staticmethod
    def array(values, dtype=None):
        return FakeArray(values)

    @staticmethod
    def isfinite(values):
        return types.SimpleNamespace(all=lambda: all(math.isfinite(value) for value in values))


class FakeStream:
    def __init__(self):
        self.frames = []
        self.finished = False

    def accept_waveform(self, sample_rate, samples):
        self.frames.append((sample_rate, len(samples)))

    def input_finished(self):
        self.finished = True


class FakeRecognizer:
    def __init__(self):
        self.stream = FakeStream()
        self.endpoint = False
        self.text = "тест"

    def create_stream(self):
        return self.stream

    def is_ready(self, stream):
        return False

    def decode_stream(self, stream):
        pass

    def get_result(self, stream):
        return types.SimpleNamespace(text=self.text)

    def is_endpoint(self, stream):
        return self.endpoint

    def reset(self, stream):
        self.endpoint = False


class LiveTranscriberTests(unittest.TestCase):
    def setUp(self):
        self.recognizer = FakeRecognizer()
        self.sherpa = types.SimpleNamespace(
            OnlineRecognizer=types.SimpleNamespace(
                from_t_one_ctc=lambda **kwargs: self.recognizer
            )
        )
        self.module_patch = patch.dict(sys.modules, {
            "sherpa_onnx": self.sherpa,
            "numpy": FakeNumpy,
        })
        self.module_patch.start()
        self.temp = tempfile.TemporaryDirectory()
        root = Path(self.temp.name)
        self.model_directory = root
        (root / "model.onnx").write_bytes(b"model")
        (root / "tokens.txt").write_text("x 1", encoding="utf-8")
        self.transcriber = LiveTranscriber(str(root))

    def tearDown(self):
        self.module_patch.stop()
        self.temp.cleanup()

    def test_accepts_incremental_audio_and_returns_partial(self):
        samples = FakeNumpy.zeros(1600, dtype=FakeNumpy.float32)
        result = self.transcriber.accept_base64(
            base64.b64encode(samples.tobytes()).decode("ascii"), 16000
        )
        self.assertEqual(result["partial_text"], "тест")
        self.assertEqual(result["final_text"], "")
        self.assertFalse(result["endpoint"])
        self.assertEqual(result["speaker_updates"], [])
        self.assertIsNone(result["diarization_error"])
        self.assertEqual(self.recognizer.stream.frames[-1], (16000, 1600))

    def test_diarization_failure_does_not_stop_cpu_asr(self):
        class FailingDiarizer:
            def submit(self, samples, sample_rate_hz):
                raise RuntimeError("CUDA inference failed")

            def poll(self):
                return []

            def finish(self):
                return []

        self.transcriber = LiveTranscriber(str(self.model_directory), diarizer=FailingDiarizer())
        samples = FakeNumpy.zeros(1600, dtype=FakeNumpy.float32)
        result = self.transcriber.accept_base64(
            base64.b64encode(samples.tobytes()).decode("ascii"), 16000
        )
        self.assertEqual(result["partial_text"], "тест")
        self.assertIn("CUDA inference failed", result["diarization_error"])
        self.assertIn("CUDA inference failed", result["speaker_updates"][0]["error"])

    def test_endpoint_emits_final_text_and_resets_stream(self):
        self.recognizer.endpoint = True
        samples = FakeNumpy.zeros(1600, dtype=FakeNumpy.float32)
        result = self.transcriber.accept_base64(
            base64.b64encode(samples.tobytes()).decode("ascii"), 16000
        )
        self.assertEqual(result["final_text"], "тест")
        self.assertEqual(result["partial_text"], "")
        self.assertTrue(result["endpoint"])
        self.assertFalse(self.recognizer.endpoint)

    def test_accepts_string_result_from_sherpa(self):
        self.recognizer.get_result = lambda stream: "распознанная строка"
        samples = FakeNumpy.zeros(1600, dtype=FakeNumpy.float32)
        result = self.transcriber.accept_base64(
            base64.b64encode(samples.tobytes()).decode("ascii"), 16000
        )
        self.assertEqual(result["partial_text"], "распознанная строка")

    def test_finish_accepts_string_result_from_sherpa(self):
        self.recognizer.get_result = lambda stream: "финальный текст"
        result = self.transcriber.finish()
        self.assertEqual(result["final_text"], "финальный текст")

    def test_can_run_without_live_asr(self):
        transcriber = LiveTranscriber(None, enable_asr=False)
        samples = FakeNumpy.zeros(1600, dtype=FakeNumpy.float32)
        result = transcriber.accept_base64(
            base64.b64encode(samples.tobytes()).decode("ascii"), 16000
        )
        self.assertEqual(result["partial_text"], "")
        self.assertEqual(result["final_text"], "")
        self.assertFalse(result["endpoint"])
        self.assertEqual(result["speaker_updates"], [])
        self.assertEqual(transcriber.finish()["final_text"], "")

    def test_rejects_non_finite_samples(self):
        samples = FakeNumpy.array([float("nan")], dtype=FakeNumpy.float32)
        with self.assertRaises(ValueError):
            self.transcriber.accept_base64(
                base64.b64encode(samples.tobytes()).decode("ascii"), 16000
            )

    def test_finish_flushes_tail_and_closes_session(self):
        result = self.transcriber.finish()
        self.assertEqual(result["final_text"], "тест")
        self.assertTrue(self.recognizer.stream.finished)
        with self.assertRaises(RuntimeError):
            self.transcriber.accept_base64(
                base64.b64encode(FakeNumpy.zeros(10).tobytes()).decode("ascii"), 16000
            )


if __name__ == "__main__":
    unittest.main()
