import importlib.util
import sys
import tempfile
import types
import unittest
from pathlib import Path
from unittest.mock import patch

MODULE = Path(__file__).resolve().parents[1] / "whisper_transcriber.py"
SPEC = importlib.util.spec_from_file_location("daybell_whisper_transcriber", MODULE)
whisper = importlib.util.module_from_spec(SPEC)
assert SPEC.loader is not None
SPEC.loader.exec_module(whisper)


class WhisperTranscriberTests(unittest.TestCase):
    def test_only_allowlisted_models_are_resolved(self):
        with self.assertRaises(ValueError):
            whisper.model_root("../outside")

    def test_model_status_is_false_until_required_files_exist(self):
        with tempfile.TemporaryDirectory() as temporary, patch.object(
            whisper, "data_root", return_value=Path(temporary)
        ):
            self.assertFalse(whisper.model_status()["installed"])
            target = whisper.model_root()
            target.mkdir(parents=True)
            for name in ("config.json", "model.bin", "tokenizer.json"):
                (target / name).write_bytes(b"test")
            self.assertTrue(whisper.model_status()["installed"])

    def test_transcription_uses_cpu_int8_and_returns_timed_segments(self):
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            source = root / "meeting.mkv"
            source.write_bytes(b"media")
            target = root / "models" / "whisper-small"
            target.mkdir(parents=True)
            for name in ("config.json", "model.bin", "tokenizer.json"):
                (target / name).write_bytes(b"test")

            class Segment:
                start, end, text = 1.25, 2.5, " Привет "
                avg_logprob, no_speech_prob = -0.1, 0.02
                words = [types.SimpleNamespace(start=1.25, end=1.7, word=" Привет", probability=0.98)]

            info = types.SimpleNamespace(language="ru", language_probability=0.99,
                                         duration=10.0, duration_after_vad=10.0)

            class FakeModel:
                def __init__(self, path, **kwargs):
                    self.path, self.kwargs = path, kwargs
                    self.transcribe_kwargs = None

                def transcribe(self, path, **kwargs):
                    self.transcribe_kwargs = kwargs
                    return iter([Segment()]), info

            fake = types.ModuleType("faster_whisper")
            fake.WhisperModel = FakeModel
            with patch.dict(sys.modules, {"faster_whisper": fake}), patch.object(
                whisper, "data_root", return_value=root
            ):
                result = whisper.transcribe(str(source))

            self.assertEqual(result["text"], "Привет")
            self.assertEqual(result["segments"][0]["start"], 1.25)
            self.assertEqual(result["segments"][0]["words"][0]["probability"], 0.98)
            self.assertEqual(result["device"], "cpu")
            self.assertEqual(result["compute_type"], "int8")

    def test_transcription_rejects_missing_recording(self):
        with self.assertRaises(FileNotFoundError):
            whisper.transcribe("/path/that/does/not/exist.wav")


if __name__ == "__main__":
    unittest.main()
