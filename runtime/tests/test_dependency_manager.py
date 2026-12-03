import os
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch

from runtime import dependency_manager


class DependencyManagerTests(unittest.TestCase):
    def test_status_is_not_installed_without_private_environment(self):
        with tempfile.TemporaryDirectory() as temporary, patch.object(
            dependency_manager, "runtime_root", return_value=Path(temporary) / "runtime"
        ):
            result = dependency_manager.status()
            self.assertFalse(result["installed"])
            self.assertEqual(result["versions"], {})

    def test_packages_are_owned_by_daybell_runtime(self):
        with tempfile.TemporaryDirectory() as temporary, patch.object(
            dependency_manager, "runtime_root", return_value=Path(temporary) / "runtime"
        ):
            expected = Path(temporary) / "runtime" / "inference-packages"
            self.assertEqual(dependency_manager.packages_root(), expected)

    def test_cuda_and_media_dependency_versions_are_pinned(self):
        self.assertEqual(dependency_manager.ENVIRONMENT_PACKAGES["torch"], "2.11.0+cu126")
        self.assertEqual(dependency_manager.ENVIRONMENT_PACKAGES["torchcodec"], "0.17.0")
        self.assertEqual(dependency_manager.ENVIRONMENT_PACKAGES["torchcodec-ffmpeg"], "8.1.3")
        self.assertEqual(dependency_manager.ENVIRONMENT_PACKAGES["av"], "16.0.1")
        self.assertEqual(dependency_manager.ENVIRONMENT_PACKAGES["numpy"], "2.2.6")
        self.assertEqual(dependency_manager.ENVIRONMENT_PACKAGES["sherpa-onnx"], "1.12.28")
        self.assertEqual(dependency_manager.ENVIRONMENT_PACKAGES["faster-whisper"], "1.2.1")
        self.assertEqual(dependency_manager.ENVIRONMENT_PACKAGES["pyannote-audio"], "4.1.1")
        self.assertEqual(dependency_manager.ENVIRONMENT_PACKAGES["speechbrain"], "1.1.2")

    def test_local_build_suffix_is_accepted_for_plain_release_pin(self):
        self.assertTrue(dependency_manager._matches_expected_version("0.17.0+cu126", "0.17.0"))
        self.assertTrue(dependency_manager._matches_expected_version("0.17.0", "0.17.0"))
        self.assertFalse(dependency_manager._matches_expected_version("0.17.1+cu126", "0.17.0"))
        self.assertFalse(dependency_manager._matches_expected_version("0.16.0+cu126", "0.17.0"))

    def test_pinned_cuda_build_suffix_must_match_exactly(self):
        self.assertTrue(dependency_manager._matches_expected_version("2.11.0+cu126", "2.11.0+cu126"))
        self.assertFalse(dependency_manager._matches_expected_version("2.11.0+cpu", "2.11.0+cu126"))
        self.assertFalse(dependency_manager._matches_expected_version("2.11.0", "2.11.0+cu126"))

    def test_missing_package_version_is_not_accepted(self):
        self.assertFalse(dependency_manager._matches_expected_version(None, "0.17.0"))

    def test_remove_only_deletes_managed_environment(self):
        with tempfile.TemporaryDirectory() as temporary, patch.object(
            dependency_manager, "runtime_root", return_value=Path(temporary) / "runtime"
        ):
            root = Path(temporary) / "runtime"
            env = root / "inference-packages"
            env.mkdir(parents=True)
            marker = env / "marker.txt"
            marker.write_text("managed", encoding="utf-8")
            unrelated = root / "python311"
            unrelated.mkdir()
            (unrelated / "python.exe").write_text("private base runtime", encoding="utf-8")
            result = dependency_manager.remove()
            self.assertTrue(result["removed"])
            self.assertFalse(env.exists())
            self.assertTrue(unrelated.exists())


if __name__ == "__main__":
    unittest.main()
