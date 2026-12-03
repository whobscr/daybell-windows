import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch

from runtime import model_manager


class ModelManagerTests(unittest.TestCase):
    def test_catalog_lists_whisper_diarization_and_speaker_models(self):
        with tempfile.TemporaryDirectory() as temporary, patch.object(
            model_manager, "models_root", return_value=Path(temporary) / "models"
        ):
            models = model_manager.list_models()
            ids = {model["id"] for model in models}
            self.assertIn("faster-whisper-small", ids)
            self.assertIn("faster-whisper-large-v3-turbo", ids)
            self.assertIn("pyannote-speaker-diarization-community-1", ids)
            self.assertIn("speechbrain-spkrec-ecapa-voxceleb", ids)
            self.assertTrue(all(not model["installed"] for model in models))

    def test_pyannote_requires_token_before_any_download(self):
        with self.assertRaisesRegex(ValueError, "Hugging Face token"):
            model_manager.install_model("pyannote-speaker-diarization-community-1")

    def test_unknown_model_cannot_be_removed(self):
        with self.assertRaises(ValueError):
            model_manager.remove_model("../outside")

    def test_installed_status_checks_required_files(self):
        with tempfile.TemporaryDirectory() as temporary, patch.object(
            model_manager, "models_root", return_value=Path(temporary) / "models"
        ):
            target = Path(temporary) / "models" / "faster-whisper-small"
            target.mkdir(parents=True)
            (target / "config.json").write_text("{}", encoding="utf-8")
            self.assertFalse(model_manager.model_status("faster-whisper-small")["installed"])
            (target / "model.bin").write_bytes(b"weights")
            self.assertTrue(model_manager.model_status("faster-whisper-small")["installed"])


if __name__ == "__main__":
    unittest.main()
