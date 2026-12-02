import sys
import time
import types
import unittest
from pathlib import Path
from unittest.mock import patch

import numpy as np

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from live_speaker_tracker import LiveSpeakerTracker


class FakeTensor:
    def unsqueeze(self, _dimension):
        return self


class FakeEncoded:
    def detach(self):
        return self

    def cpu(self):
        return self

    def reshape(self, *_):
        return self

    def tolist(self):
        return [1.0] + [0.0] * 191


class FakeModel:
    def encode_batch(self, _waveform):
        return FakeEncoded()


class LiveSpeakerTrackerTests(unittest.TestCase):
    def test_detects_speech_and_emits_editable_local_speaker_label(self):
        fake_torch = types.SimpleNamespace(
            set_num_threads=lambda _count: None,
            tensor=lambda *_args, **_kwargs: FakeTensor(),
            float32=object(),
            inference_mode=lambda: __import__("contextlib").nullcontext(),
        )
        fake_speechbrain = types.ModuleType("speechbrain")
        fake_inference = types.ModuleType("speechbrain.inference")
        fake_speaker = types.ModuleType("speechbrain.inference.speaker")
        fake_speaker.EncoderClassifier = types.SimpleNamespace(
            from_hparams=lambda **_kwargs: FakeModel()
        )
        fake_speechbrain.inference = fake_inference
        fake_inference.speaker = fake_speaker

        with patch.dict(sys.modules, {
            "torch": fake_torch,
            "speechbrain": fake_speechbrain,
            "speechbrain.inference": fake_inference,
            "speechbrain.inference.speaker": fake_speaker,
        }):
            tracker = LiveSpeakerTracker()
            try:
                speech = np.full(16000 * 2, 0.08, dtype=np.float32)
                silence = np.zeros(16000, dtype=np.float32)
                tracker.accept_samples(speech)
                tracker.accept_samples(silence)
                deadline = time.monotonic() + 3
                updates = []
                while time.monotonic() < deadline and not updates:
                    time.sleep(0.02)
                    updates = tracker.poll_updates()
                self.assertEqual(len(updates), 1)
                self.assertEqual(updates[0]["speaker_id"], "speaker-1")
                self.assertEqual(updates[0]["label"], "Спикер 1")
                self.assertTrue(updates[0]["created"])
                self.assertGreater(updates[0]["end_seconds"], updates[0]["start_seconds"])
            finally:
                tracker.close()

    def test_ignores_short_noise_bursts(self):
        tracker = LiveSpeakerTracker()
        try:
            tracker.accept_samples(np.full(16000 // 2, 0.2, dtype=np.float32))
            tracker.accept_samples(np.zeros(16000, dtype=np.float32))
            self.assertEqual(tracker.poll_updates(), [])
        finally:
            tracker.close()


if __name__ == "__main__":
    unittest.main()
