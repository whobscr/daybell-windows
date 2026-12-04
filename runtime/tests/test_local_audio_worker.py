import types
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
    def test_streaming_model_status_reports_the_live_audio_rate(self):
        with tempfile.TemporaryDirectory() as temporary, patch.object(
            worker, "safe_model_path", return_value=Path(temporary)
        ):
            for name in worker.REQUIRED_MODEL_FILES:
                (Path(temporary) / name).write_bytes(b"x")
            status = worker.model_status()
        self.assertEqual(status["sample_rate_hz"], 16000)

    def test_health_probe_skips_heavy_torch_initialization(self):
        expected = {"nvidia_smi": False, "gpu_name": None, "driver_version": None,
                    "torch_cuda_available": None, "torch_version": None, "cuda_runtime_version": None}
        with patch.object(worker, "gpu_diagnostics", return_value=expected) as diagnostics:
            status = worker.health()
        diagnostics.assert_called_once_with(include_torch=False)
        self.assertIsNone(status["cuda_available"])
        self.assertEqual(status["gpu"], expected)

    def test_gpu_diagnostics_protocol_keeps_full_torch_probe_separate(self):
        expected = {"nvidia_smi": True, "gpu_name": "Test GPU", "driver_version": "1",
                    "torch_cuda_available": True, "torch_version": "2", "cuda_runtime_version": "12"}
        with patch.object(worker, "gpu_diagnostics", return_value=expected) as diagnostics:
            response = worker.dispatch({"id": "test", "protocol_version": worker.PROTOCOL_VERSION,
                                        "method": "gpu.diagnostics"})
        diagnostics.assert_called_once_with()
        self.assertEqual(response["result"], expected)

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

    def test_live_start_is_exposed_through_protocol(self):
        with patch.object(worker.dependency_manager, "configure_dll_search"), \
             patch.object(worker.dependency_manager, "status", return_value={"installed": True}) as profile_status, \
             patch.object(worker, "model_status", return_value={"installed": True}), \
             patch.object(worker, "safe_model_path", return_value=Path("model")), \
             patch.object(worker, "LiveTranscriber") as transcriber:
            transcriber.return_value = object()
            response = worker.dispatch({
                "id": "test", "protocol_version": worker.PROTOCOL_VERSION,
                "method": "live.start", "params": {"enable_asr": True, "enable_diarization": False},
            })
        self.assertNotIn("error", response)
        self.assertTrue(response["result"]["session_id"])
        self.assertIn(response["result"]["session_id"], worker.LIVE_SESSIONS)
        self.assertEqual([call.args[0] for call in profile_status.call_args_list], ["live"])

    def test_live_start_applies_torchaudio_compat_before_loading_diart(self):
        events = []
        torchaudio = types.ModuleType("torchaudio")
        compat = types.ModuleType("torchaudio_compat")
        def apply_compat(module):
            self.assertIs(module, torchaudio)
            events.append("compat")
        compat.apply_torchaudio_compat = apply_compat
        torch = types.ModuleType("torch")
        torch.cuda = types.SimpleNamespace(is_available=lambda: True, get_device_name=lambda index: "Test GPU")
        def create_diarizer(*args, **kwargs):
            events.append("diarizer")
            return object()
        with patch.object(worker.dependency_manager, "configure_dll_search"), \
             patch.object(worker.dependency_manager, "status", return_value={"installed": True, "diart_available": True}), \
             patch.object(worker, "model_status", return_value={"installed": True, "path": "model"}), \
             patch.object(worker.model_manager, "model_status", return_value={"installed": True, "path": "model"}), \
             patch.object(worker, "safe_model_path", return_value=Path("model")), \
             patch.object(worker, "LiveDiarizer", side_effect=create_diarizer), \
             patch.object(worker, "LiveTranscriber", return_value=object()), \
             patch.dict(sys.modules, {"torchaudio": torchaudio, "torchaudio_compat": compat, "torch": torch}):
            response = worker.dispatch({
                "id": "test", "protocol_version": worker.PROTOCOL_VERSION,
                "method": "live.start", "params": {"enable_asr": True, "enable_diarization": True},
            })
        self.assertNotIn("error", response)
        self.assertEqual(events, ["compat", "diarizer"])
        worker.LIVE_SESSIONS.pop(response["result"]["session_id"], None)

    def test_live_start_includes_traceback_when_diart_initialization_fails(self):
        with (
            patch.object(worker.dependency_manager, "configure_dll_search"),
            patch.object(worker.dependency_manager, "status", return_value={"installed": True, "diart_available": True}),
            patch.object(worker, "model_status", return_value={"installed": True, "path": "model"}),
            patch.object(worker.model_manager, "model_status", return_value={"installed": True, "path": "model"}),
            patch.object(worker, "safe_model_path", return_value=Path("model")),
            patch.object(worker, "LiveDiarizer", side_effect=RecursionError("recursive import")),
            patch.object(worker, "LiveTranscriber", return_value=object()),
            patch.dict(sys.modules, {
                "torchaudio": types.ModuleType("torchaudio"),
                "torchaudio_compat": types.ModuleType("torchaudio_compat"),
                "torch": types.SimpleNamespace(cuda=types.SimpleNamespace(
                    is_available=lambda: True, get_device_name=lambda index: "Test GPU")),
            }),
        ):
            sys.modules["torchaudio_compat"].apply_torchaudio_compat = lambda module: None
            response = worker.dispatch({
                "id": "test", "protocol_version": worker.PROTOCOL_VERSION,
                "method": "live.start", "params": {"enable_asr": True, "enable_diarization": True},
            })
        self.assertNotIn("error", response)
        details = response["result"]["diarization_error"]
        self.assertIn("RecursionError: recursive import", details)
        self.assertIn("Traceback (most recent call last)", details)
        self.assertIn("dispatch", details)
        worker.LIVE_SESSIONS.pop(response["result"]["session_id"], None)

    def test_live_audio_and_stop_are_exposed_through_protocol(self):
        received_frames = []
        session = types.SimpleNamespace(
            accept_base64=lambda encoded, rate, far=None: (
                received_frames.append((encoded, rate, far)) or
                {"partial_text": "тест", "final_text": "", "endpoint": False}
            ),
            finish=lambda: {"final_text": "готово"},
        )
        worker.LIVE_SESSIONS["session-test"] = session
        audio = worker.dispatch({
            "id": "audio", "protocol_version": worker.PROTOCOL_VERSION,
            "method": "live.audio",
            "params": {"session_id": "session-test", "samples_base64": "AAAA", "sample_rate_hz": 16000},
        })
        self.assertEqual(audio["result"]["partial_text"], "тест")
        self.assertEqual(received_frames, [("AAAA", 16000, None)])
        stopped = worker.dispatch({
            "id": "stop", "protocol_version": worker.PROTOCOL_VERSION,
            "method": "live.stop", "params": {"session_id": "session-test"},
        })
        self.assertEqual(stopped["result"]["final_text"], "готово")
        self.assertNotIn("session-test", worker.LIVE_SESSIONS)

    def test_audio_inspection_is_exposed_through_protocol(self):
        expected = {"streams": [], "default_stream_index": 0}
        with patch.object(worker.dependency_manager, "configure_dll_search"), \
             patch.object(worker.dependency_manager, "status", return_value={"installed": True}) as profile_status, \
             patch.object(worker.audio_pipeline, "inspect_audio", return_value=expected) as inspect:
            response = worker.dispatch({
                "id": "test", "protocol_version": worker.PROTOCOL_VERSION,
                "method": "audio.inspect", "params": {"source_path": "recording.mkv"},
            })
        self.assertNotIn("error", response)
        self.assertEqual(response["result"], expected)
        inspect.assert_called_once_with("recording.mkv")
        profile_status.assert_called_once_with("asr")

    def test_local_transcription_handler_is_exposed_through_protocol(self):
        expected = {"text": "hello", "segments": [], "speakers": [], "turns": []}
        with patch.object(worker.dependency_manager, "configure_dll_search"), \
             patch.object(worker.dependency_manager, "status", return_value={"installed": True}) as profile_status, \
             patch.object(worker.audio_pipeline, "transcribe", return_value=expected) as transcribe:
            response = worker.dispatch({
                "id": "test", "protocol_version": worker.PROTOCOL_VERSION,
                "method": "audio.transcribe", "params": {"source_path": "recording.wav"},
            })
        self.assertNotIn("error", response)
        self.assertEqual(response["result"], expected)
        transcribe.assert_called_once_with({"source_path": "recording.wav"})
        self.assertEqual([call.args[0] for call in profile_status.call_args_list], ["asr", "speaker"])

    def test_gpu_handlers_are_exposed_through_protocol(self):
        status = {"available": False, "name": None, "total_vram_mb": None,
                  "free_vram_mb": None, "used_vram_mb": None, "cuda_version": None, "error": None}
        with patch.object(worker.audio_pipeline, "gpu_status", return_value=status):
            response = worker.dispatch({
                "id": "test", "protocol_version": worker.PROTOCOL_VERSION, "method": "gpu.status",
            })
        self.assertEqual(response["result"], status)
        with patch.object(worker.audio_pipeline, "gpu_plan", return_value={"device": "cpu"}):
            plan = worker.dispatch({
                "id": "test", "protocol_version": worker.PROTOCOL_VERSION,
                "method": "gpu.plan", "params": {"model_role": "whisper"},
            })
        self.assertEqual(plan["result"]["device"], "cpu")

    def test_single_dependency_profile_status_is_exposed(self):
        with patch.object(worker.dependency_manager, "status", return_value={"profile": "live", "installed": True}) as status:
            response = worker.dispatch({
                "id": "test", "protocol_version": worker.PROTOCOL_VERSION,
                "method": "dependencies.profile.status", "params": {"profile": "live"},
            })
        self.assertNotIn("error", response)
        self.assertTrue(response["result"]["installed"])
        status.assert_called_once_with("live")

    def test_dependency_profiles_are_reported_independently(self):
        with tempfile.TemporaryDirectory() as temporary, patch.object(
            worker.dependency_manager, "runtime_root", return_value=Path(temporary) / "runtime"
        ):
            response = worker.dispatch({"id": "test", "protocol_version": worker.PROTOCOL_VERSION,
                                        "method": "dependencies.status"})
            self.assertNotIn("error", response)
            self.assertEqual(set(response["result"]["profiles"]), {"live", "asr", "speaker"})
            self.assertFalse(response["result"]["profiles"]["live"]["installed"])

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
            profiles = root / "dependency-profiles"
            profiles.mkdir(parents=True)
            live = profiles / "live"
            live.mkdir()
            base_runtime = root / "python311"
            base_runtime.mkdir()
            response = worker.dispatch({"id": "test", "protocol_version": worker.PROTOCOL_VERSION,
                                        "method": "dependencies.remove", "params": {"profile": "live"}})
            self.assertNotIn("error", response)
            self.assertFalse(live.exists())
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


    def test_live_audio_forwards_independent_sources_and_capture_offset(self):
        received = []
        session = types.SimpleNamespace(
            accept_sources_base64=lambda mic, system, rate, far=None, start_sample=None: (
                received.append((mic, system, rate, far, start_sample)) or
                {"source_updates": [], "speaker_updates": []}
            ),
        )
        worker.LIVE_SESSIONS["session-sources"] = session
        response = worker.dispatch({
            "id": "audio-sources", "protocol_version": worker.PROTOCOL_VERSION,
            "method": "live.audio",
            "params": {
                "session_id": "session-sources",
                "sample_rate_hz": 16000,
                "microphone_samples_base64": "AAAA",
                "system_samples_base64": "BBBB",
                "far_samples_base64": "BBBB",
                "start_sample": 32000,
            },
        })
        self.assertNotIn("error", response)
        self.assertEqual(received, [("AAAA", "BBBB", 16000, "BBBB", 32000)])
        worker.LIVE_SESSIONS.pop("session-sources", None)


if __name__ == "__main__":
    unittest.main()
