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
            required = model_manager.CATALOG["faster-whisper-small"]["required_files"]
            for filename in required[:-1]:
                path = target / filename
                path.parent.mkdir(parents=True, exist_ok=True)
                path.write_bytes(b"present")
            self.assertFalse(model_manager.model_status("faster-whisper-small")["installed"])
            final_file = target / required[-1]
            final_file.parent.mkdir(parents=True, exist_ok=True)
            final_file.write_bytes(b"present")
            self.assertTrue(model_manager.model_status("faster-whisper-small")["installed"])

    def test_pyannote_status_requires_all_pipeline_submodels(self):
        with tempfile.TemporaryDirectory() as temporary, patch.object(
            model_manager, "models_root", return_value=Path(temporary) / "models"
        ):
            target = Path(temporary) / "models" / "pyannote-speaker-diarization-community-1"
            target.mkdir(parents=True)
            required = model_manager.CATALOG["pyannote-speaker-diarization-community-1"]["required_files"]
            for filename in required[:-1]:
                path = target / filename
                path.parent.mkdir(parents=True, exist_ok=True)
                path.write_bytes(b"present")
            self.assertFalse(model_manager.model_status("pyannote-speaker-diarization-community-1")["installed"])
            final_file = target / required[-1]
            final_file.parent.mkdir(parents=True, exist_ok=True)
            final_file.write_bytes(b"present")
            self.assertTrue(model_manager.model_status("pyannote-speaker-diarization-community-1")["installed"])

    def test_ecapa_status_requires_every_speechbrain_checkpoint(self):
        with tempfile.TemporaryDirectory() as temporary, patch.object(
            model_manager, "models_root", return_value=Path(temporary) / "models"
        ):
            target = Path(temporary) / "models" / "speechbrain-spkrec-ecapa-voxceleb"
            target.mkdir(parents=True)
            required = model_manager.CATALOG["speechbrain-spkrec-ecapa-voxceleb"]["required_files"]
            for filename in required:
                path = target / filename
                path.parent.mkdir(parents=True, exist_ok=True)
                path.write_bytes(b"present")
            self.assertTrue(model_manager.model_status("speechbrain-spkrec-ecapa-voxceleb")["installed"])


if __name__ == "__main__":
    unittest.main()
