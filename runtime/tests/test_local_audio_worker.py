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
sys.path.insert(0, str(WORKER.parent))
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

    def test_unknown_model_cannot_be_removed(self):
        response = worker.dispatch({"id": "test", "protocol_version": worker.PROTOCOL_VERSION,
                                    "method": "models.remove", "params": {"model_id": "../outside"}})
        self.assertIn("error", response)

    def test_ml_environment_path_is_confined_to_daybell_runtime(self):
        with tempfile.TemporaryDirectory() as temporary, patch.dict(
            os.environ, {"LOCALAPPDATA": temporary}
        ):
            target = worker.safe_ml_environment_path()
            self.assertEqual(target.parent, (Path(temporary) / "DayBell" / "runtime").resolve())
            self.assertEqual(target.name, "ml-env")

    def test_ml_requirements_are_pinned(self):
        requirements = Path(worker.__file__).with_name("requirements-ml.txt")
        self.assertTrue(requirements.is_file())
        lines = [line.strip() for line in requirements.read_text(encoding="utf-8").splitlines()
                 if line.strip() and not line.startswith("#")]
        self.assertTrue(lines)
        self.assertTrue(all("==" in line for line in lines))
        self.assertIn("av==18.1.1", lines)
        self.assertIn("pyannote-audio==4.1.1", lines)
        self.assertIn("speechbrain==1.1.2", lines)
        self.assertIn("sherpa-onnx==2.0.3", lines)

    def test_gpu_status_endpoint_returns_snapshot(self):
        with patch.object(worker.GPU_MANAGER, "status", return_value={"available": False}):
            response = worker.dispatch({"id": "gpu", "protocol_version": worker.PROTOCOL_VERSION,
                                        "method": "gpu.status"})
        self.assertEqual(response["result"]["available"], False)

    def test_gpu_plan_endpoint_rejects_unknown_role(self):
        response = worker.dispatch({"id": "gpu", "protocol_version": worker.PROTOCOL_VERSION,
                                    "method": "gpu.plan", "params": {"model_role": "invalid"}})
        self.assertIn("error", response)

    def test_whisper_status_endpoint_is_allowlisted(self):
        with patch.object(worker, "whisper_model_status", return_value={"id": "small", "installed": False}):
            response = worker.dispatch({"id": "whisper", "protocol_version": worker.PROTOCOL_VERSION,
                                        "method": "whisper.status", "params": {"model_id": "small"}})
        self.assertEqual(response["result"]["id"], "small")

    def test_live_session_dispatches_incremental_audio_and_stops(self):
        class FakeLiveSession:
            def accept_base64(self, samples, sample_rate):
                return {"partial_text": "привет", "final_text": "", "endpoint": False}
            def finish(self):
                return {"final_text": "готово"}

        worker.LIVE_SESSIONS.clear()
        with patch.object(worker, "model_status", return_value={"installed": True}), \
             patch.object(worker, "safe_model_path", return_value=Path("unused")), \
             patch.object(worker, "LiveTranscriber", return_value=FakeLiveSession()):
            started = worker.dispatch({"id": "start", "protocol_version": worker.PROTOCOL_VERSION,
                                       "method": "live.start"})
            session_id = started["result"]["session_id"]
            self.assertEqual(started["result"]["sample_rate_hz"], 16000)
            update = worker.dispatch({"id": "audio", "protocol_version": worker.PROTOCOL_VERSION,
                "method": "live.audio", "params": {"session_id": session_id,
                "samples_base64": "AAAAAA==", "sample_rate_hz": 16000}})
            self.assertEqual(update["result"]["partial_text"], "привет")
            stopped = worker.dispatch({"id": "stop", "protocol_version": worker.PROTOCOL_VERSION,
                "method": "live.stop", "params": {"session_id": session_id}})
            self.assertEqual(stopped["result"]["final_text"], "готово")
            self.assertNotIn(session_id, worker.LIVE_SESSIONS)

    def test_live_start_applies_configured_cpu_threads(self):
        class FakeLiveSession:
            pass

        worker.LIVE_SESSIONS.clear()
        with patch.object(worker, "model_status", return_value={"installed": True}), patch.object(worker, "safe_model_path", return_value=Path("unused")), patch.object(worker, "LiveTranscriber", return_value=FakeLiveSession()) as create:
            response = worker.dispatch({"id": "start", "protocol_version": worker.PROTOCOL_VERSION,
                "method": "live.start", "params": {"model_id": worker.MODEL_ID,
                "device": "cpu", "num_threads": 6}})
        self.assertIn("result", response)
        self.assertEqual(create.call_args.kwargs["num_threads"], 6)
        worker.LIVE_SESSIONS.clear()

    def test_live_start_rejects_unsupported_model_or_device(self):
        for params in ({"model_id": "other-model", "device": "cpu"},
                       {"model_id": worker.MODEL_ID, "device": "cuda"}):
            response = worker.dispatch({"id": "start", "protocol_version": worker.PROTOCOL_VERSION,
                "method": "live.start", "params": params})
            self.assertIn("error", response)

    def test_live_audio_rejects_unknown_session(self):
        response = worker.dispatch({"id": "audio", "protocol_version": worker.PROTOCOL_VERSION,
            "method": "live.audio", "params": {"session_id": "missing",
            "samples_base64": "AAAAAA==", "sample_rate_hz": 16000}})
        self.assertIn("error", response)

    def test_audio_transcribe_endpoint_runs_asr_then_local_speaker_pipeline(self):
        expected = {"text": "Привет", "segments": []}
        speakers = {"diarization_model": "pyannote/speaker-diarization-community-1",
                    "speakers": [], "turns": [], "segments": []}
        with tempfile.TemporaryDirectory() as temporary, \
             patch.object(worker, "data_root", return_value=Path(temporary)), \
             patch.object(worker, "prepare_audio_streams", return_value={"path": "unused"}) as prepare, \
             patch.object(worker, "transcribe_whisper", return_value=expected) as transcribe, \
             patch.object(worker, "diarize_and_embed", return_value=speakers) as diarize:
            response = worker.dispatch({"id": "audio", "protocol_version": worker.PROTOCOL_VERSION,
                "method": "audio.transcribe",
                "params": {"source_path": "meeting.mkv", "model_id": "small", "language": "ru",
                           "hf_token": "hf-test-token", "profiles": [], "stream_indices": [1, 2]}})
        self.assertEqual(response["result"]["text"], "Привет")
        self.assertEqual(response["result"]["diarization_model"], "pyannote/speaker-diarization-community-1")
        transcribe.assert_called_once()
        prepared_path = Path(transcribe.call_args.args[0])
        self.assertEqual(prepared_path.name, "prepared.wav")
        self.assertIn("local-audio-work", prepared_path.parts)
        self.assertEqual(transcribe.call_args.args[1:], ("small", "ru", 5, True))
        prepare.assert_called_once_with("meeting.mkv", str(prepared_path), [1, 2])
        diarize.assert_called_once()
        self.assertEqual(diarize.call_args.args[1], "hf-test-token")


    def test_audio_inspect_endpoint_returns_stream_metadata(self):
        expected = {"streams": [{"stream_index": 1, "codec": "aac"}], "default_stream_index": 1}
        with patch.object(worker, "inspect_audio_streams", return_value=expected):
            response = worker.dispatch({"id": "inspect", "protocol_version": worker.PROTOCOL_VERSION,
                "method": "audio.inspect", "params": {"source_path": "meeting.mkv"}})
        self.assertEqual(response["result"], expected)

    def test_audio_prepare_rejects_empty_stream_selection(self):
        response = worker.dispatch({"id": "prepare", "protocol_version": worker.PROTOCOL_VERSION,
            "method": "audio.prepare", "params": {"source_path": "meeting.mkv",
            "output_path": "prepared.wav", "stream_indices": []}})
        self.assertIn("stream_indices must be a non-empty list", response["error"])

    def test_audio_transcribe_requires_huggingface_token(self):
        response = worker.dispatch({"id": "audio", "protocol_version": worker.PROTOCOL_VERSION,
            "method": "audio.transcribe",
            "params": {"source_path": "meeting.mkv", "model_id": "small", "language": "ru"}})
        self.assertIn("Hugging Face token is required", response["error"])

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
