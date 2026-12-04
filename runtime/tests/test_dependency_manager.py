import json
import tempfile
from types import SimpleNamespace
import unittest
from pathlib import Path
from unittest.mock import patch

from runtime import dependency_manager


class DependencyManagerTests(unittest.TestCase):

    def test_probe_passes_profile_as_plain_string(self):
        completed = SimpleNamespace(
            returncode=0,
            stdout='{"versions": {}, "imports_ok": true, "cuda_available": null, "torch_version": null}',
            stderr="",
        )
        with patch.object(dependency_manager.subprocess, "run", return_value=completed) as run:
            result = dependency_manager._probe("live", Path("profile-root"))

        self.assertTrue(result["imports_ok"])
        command = run.call_args.args[0]
        self.assertEqual(command[-3], "live")
        self.assertEqual(command[-2], json.dumps(dependency_manager.PROFILES["live"]["modules"]))
        self.assertEqual(command[-1], str(Path(dependency_manager.__file__).resolve().parent))
        self.assertIn("profile = sys.argv[2]", command[2])
        self.assertIn("json.loads(sys.argv[3])", command[2])
        self.assertIn("runtime_path = Path(sys.argv[4])", command[2])
        self.assertNotIn("json.loads(sys.argv[2])", command[2])

    def test_profiles_are_split_by_pipeline_stage(self):
        self.assertEqual(set(dependency_manager.PROFILES), {"live", "asr", "speaker"})
        self.assertEqual(set(dependency_manager.PROFILES["live"]["packages"]), {"numpy", "sherpa-onnx", "pywebrtc-audio"})
        self.assertIn("faster-whisper", dependency_manager.PROFILES["asr"]["packages"])
        self.assertNotIn("torch", dependency_manager.PROFILES["asr"]["packages"])
        self.assertIn("torch", dependency_manager.PROFILES["speaker"]["packages"])
        self.assertNotIn("diart", dependency_manager.PROFILES["speaker"]["packages"])
        self.assertEqual(dependency_manager.PROFILES["live"]["packages"]["pywebrtc-audio"], "0.2.0")
        self.assertEqual(dependency_manager.PROFILES["live"]["modules"]["pywebrtc-audio"], "pywebrtc_audio")
        self.assertEqual(dependency_manager.DIART_OPTIONAL_PACKAGES["diart"], "0.9.2")
        self.assertIn("rx", dependency_manager.DIART_OPTIONAL_PACKAGES)
        self.assertNotIn("sherpa-onnx", dependency_manager.PROFILES["speaker"]["packages"])

    def test_profile_paths_are_separate_and_daybell_owned(self):
        with tempfile.TemporaryDirectory() as temporary, patch.object(
            dependency_manager, "runtime_root", return_value=Path(temporary) / "runtime"
        ):
            self.assertEqual(
                dependency_manager.profile_root("live"),
                Path(temporary) / "runtime" / "dependency-profiles" / "live",
            )
            self.assertNotEqual(dependency_manager.profile_root("live"), dependency_manager.profile_root("asr"))

    def test_status_reports_each_profile_missing_without_creating_directories(self):
        with tempfile.TemporaryDirectory() as temporary, patch.object(
            dependency_manager, "runtime_root", return_value=Path(temporary) / "runtime"
        ):
            result = dependency_manager.status_all()
            self.assertFalse(result["installed"])
            self.assertEqual(set(result["profiles"]), {"live", "asr", "speaker"})
            self.assertFalse(result["profiles"]["live"]["installed"])
            self.assertFalse((Path(temporary) / "runtime").exists())

    def test_status_reports_installing_without_probing_partial_packages(self):
        with tempfile.TemporaryDirectory() as temporary, patch.object(
            dependency_manager, "runtime_root", return_value=Path(temporary) / "runtime"
        ), patch.object(dependency_manager, "_probe", side_effect=AssertionError("partial profile must not be probed")):
            marker = dependency_manager.profile_install_marker("live")
            marker.parent.mkdir(parents=True)
            marker.write_text('{"profile":"live"}', encoding="utf-8")

            result = dependency_manager.status("live")

            self.assertTrue(result["installing"])
            self.assertFalse(result["installed"])
            self.assertIsNone(result["error"])
            self.assertEqual(result["versions"], {})

    def test_remove_profile_only_deletes_that_profile(self):
        with tempfile.TemporaryDirectory() as temporary, patch.object(
            dependency_manager, "runtime_root", return_value=Path(temporary) / "runtime"
        ):
            live = dependency_manager.profile_root("live")
            speaker = dependency_manager.profile_root("speaker")
            live.mkdir(parents=True)
            speaker.mkdir(parents=True)
            (live / "marker.txt").write_text("live", encoding="utf-8")
            (speaker / "marker.txt").write_text("speaker", encoding="utf-8")
            result = dependency_manager.remove("live")
            self.assertTrue(result["removed"])
            self.assertFalse(live.exists())
            self.assertTrue(speaker.exists())

    def test_installs_diart_extension_into_an_existing_speaker_profile(self):
        with tempfile.TemporaryDirectory() as temporary, patch.object(
            dependency_manager, "status",
            return_value={"installed": True, "diart_installed": False,
                          "path": temporary, "source": "profile"},
        ), patch.object(dependency_manager, "_install_diart_optional") as install_diart, patch.object(
            dependency_manager, "profile_install_marker",
            return_value=Path(temporary) / "speaker.installing.json",
        ), patch.object(
            dependency_manager, "_status_from_path",
            return_value={"installed": True, "diart_installed": True},
        ) as refresh:
            result = dependency_manager.install("speaker")
        install_diart.assert_called_once_with(Path(temporary))
        refresh.assert_called_once_with("speaker", Path(temporary), "profile")
        self.assertTrue(result["diart_installed"])

    def test_does_not_reinstall_an_already_installed_diart_extension(self):
        with patch.object(dependency_manager, "status", return_value={
            "installed": True, "diart_installed": True,
        }), patch.object(dependency_manager, "_install_diart_optional") as install_diart:
            result = dependency_manager.install("speaker")
        install_diart.assert_not_called()
        self.assertTrue(result["diart_installed"])

    def test_unknown_profile_is_rejected(self):
        with self.assertRaises(ValueError):
            dependency_manager.install("../outside")

    def test_version_matching_keeps_cuda_build_suffix_significant(self):
        self.assertTrue(dependency_manager._matches_expected_version("2.11.0+cu126", "2.11.0+cu126"))
        self.assertFalse(dependency_manager._matches_expected_version("2.11.0+cpu", "2.11.0+cu126"))
        self.assertTrue(dependency_manager._matches_expected_version("0.17.0+cu126", "0.17.0"))


if __name__ == "__main__":
    unittest.main()
