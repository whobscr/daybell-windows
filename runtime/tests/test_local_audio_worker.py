import importlib.util
import io
import os
import sys
import tarfile
import tempfile
import unittest
from unittest.mock import patch
from pathlib import Path

WORKER = Path(__file__).resolve().parents[1] / "local_audio_worker.py"
SPEC = importlib.util.spec_from_file_location("daybell_local_audio_worker", WORKER)
worker = importlib.util.module_from_spec(SPEC)
assert SPEC.loader is not None
SPEC.loader.exec_module(worker)


class LocalAudioWorkerTests(unittest.TestCase):
    def test_protocol_rejects_unknown_version(self):
        response = worker.dispatch({"id": "test", "protocol_version": "999", "method": "health"})
        self.assertEqual(response["id"], "test")
        self.assertIn("error", response)

    def test_protocol_lists_model_without_installing_it(self):
        with tempfile.TemporaryDirectory() as temporary, patch.object(
            worker, "model_directory", return_value=Path(temporary) / "models"
        ):
            response = worker.dispatch({"id": "test", "protocol_version": worker.PROTOCOL_VERSION,
                                        "method": "models.list"})
            self.assertFalse(response["result"]["models"][0]["installed"])

    def test_model_catalog_lists_additional_models_without_downloading(self):
        with tempfile.TemporaryDirectory() as temporary, patch.object(
            worker.model_manager, "models_root", return_value=Path(temporary) / "models"
        ):
            response = worker.dispatch({"id": "test", "protocol_version": worker.PROTOCOL_VERSION,
                                        "method": "models.catalog"})
            self.assertNotIn("error", response)
            ids = {item["id"] for item in response["result"]["models"]}
            self.assertIn("faster-whisper-large-v3-turbo", ids)
            self.assertIn("pyannote-speaker-diarization-community-1", ids)
            self.assertIn("speechbrain-spkrec-ecapa-voxceleb", ids)

    def test_unknown_model_cannot_be_removed(self):
        response = worker.dispatch({"id": "test", "protocol_version": worker.PROTOCOL_VERSION,
                                    "method": "models.remove", "params": {"model_id": "../outside"}})
        self.assertIn("error", response)

    def test_environment_status_reports_not_installed_without_creating_environment(self):
        with tempfile.TemporaryDirectory() as temporary, patch.object(
            worker.dependency_manager, "runtime_root", return_value=Path(temporary) / "runtime"
        ):
            response = worker.dispatch({"id": "test", "protocol_version": worker.PROTOCOL_VERSION,
                                        "method": "environment.status"})
            self.assertNotIn("error", response)
            self.assertFalse(response["result"]["installed"])

    def test_environment_remove_is_scoped_to_ml_environment(self):
        with tempfile.TemporaryDirectory() as temporary, patch.object(
            worker.dependency_manager, "runtime_root", return_value=Path(temporary) / "runtime"
        ):
            root = Path(temporary) / "runtime"
            env = root / "inference-packages"
            env.mkdir(parents=True)
            base_runtime = root / "python311"
            base_runtime.mkdir()
            response = worker.dispatch({"id": "test", "protocol_version": worker.PROTOCOL_VERSION,
                                        "method": "environment.remove"})
            self.assertNotIn("error", response)
            self.assertFalse(env.exists())
            self.assertTrue(base_runtime.exists())

    def test_archive_extraction_rejects_parent_traversal(self):
        with tempfile.TemporaryDirectory() as temporary:
            archive_path = Path(temporary) / "bad.tar"
            with tarfile.open(archive_path, "w") as archive:
                payload = b"bad"
                info = tarfile.TarInfo("../outside.txt")
                info.size = len(payload)
                archive.addfile(info, io.BytesIO(payload))
            destination = Path(temporary) / "extract"
            destination.mkdir()
            with tarfile.open(archive_path, "r") as archive:
                with self.assertRaises(ValueError):
                    worker.safe_extract(archive, destination)
            self.assertFalse((Path(temporary) / "outside.txt").exists())


if __name__ == "__main__":
    unittest.main()
