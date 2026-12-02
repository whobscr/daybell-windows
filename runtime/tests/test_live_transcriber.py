import base64
import sys
import tempfile
import types
import unittest
from pathlib import Path
from unittest.mock import patch

import numpy as np

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from live_transcriber import LiveTranscriber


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
        self.recognizer_kwargs = {}
        def create_recognizer(**kwargs):
            self.recognizer_kwargs.update(kwargs)
            return self.recognizer
        self.sherpa = types.SimpleNamespace(
            OnlineRecognizer=types.SimpleNamespace(from_t_one_ctc=create_recognizer)
        )
        self.module_patch = patch.dict(sys.modules, {"sherpa_onnx": self.sherpa})
        self.module_patch.start()
        self.temp = tempfile.TemporaryDirectory()
        root = Path(self.temp.name)
        (root / "model.onnx").write_bytes(b"model")
        (root / "tokens.txt").write_text("x 1", encoding="utf-8")
        self.transcriber = LiveTranscriber(str(root), num_threads=6)
        self.assertEqual(self.recognizer_kwargs["num_threads"], 6)

    def tearDown(self):
        self.transcriber._speaker_tracker.close()
        self.module_patch.stop()
        self.temp.cleanup()

    def test_accepts_incremental_audio_and_returns_partial(self):
        samples = np.zeros(1600, dtype=np.float32)
        result = self.transcriber.accept_base64(
            base64.b64encode(samples.tobytes()).decode("ascii"), 16000
        )
        self.assertEqual(result["partial_text"], "тест")
        self.assertEqual(result["final_text"], "")
        self.assertFalse(result["endpoint"])
        self.assertAlmostEqual(result["audio_time_seconds"], 0.1)
        self.assertEqual(result["speaker_updates"], [])
        self.assertEqual(self.recognizer.stream.frames[-1], (16000, 1600))

    def test_endpoint_emits_final_text_and_resets_stream(self):
        self.recognizer.endpoint = True
        samples = np.zeros(1600, dtype=np.float32)
        result = self.transcriber.accept_base64(
            base64.b64encode(samples.tobytes()).decode("ascii"), 16000
        )
        self.assertEqual(result["final_text"], "тест")
        self.assertEqual(result["partial_text"], "")
        self.assertTrue(result["endpoint"])
        self.assertAlmostEqual(result["audio_time_seconds"], 0.1)
        self.assertFalse(self.recognizer.endpoint)

    def test_rejects_non_finite_samples(self):
        samples = np.array([float("nan")], dtype=np.float32)
        with self.assertRaises(ValueError):
            self.transcriber.accept_base64(
                base64.b64encode(samples.tobytes()).decode("ascii"), 16000
            )

    def test_finish_flushes_tail_and_closes_session(self):
        result = self.transcriber.finish()
        self.assertEqual(result["final_text"], "тест")
        self.assertAlmostEqual(result["audio_time_seconds"], 0.0)
        self.assertEqual(result["speaker_updates"], [])
        self.assertTrue(self.recognizer.stream.finished)
        with self.assertRaises(RuntimeError):
            self.transcriber.accept_base64(
                base64.b64encode(np.zeros(10, dtype=np.float32).tobytes()).decode("ascii"), 16000
            )


if __name__ == "__main__":
    unittest.main()
