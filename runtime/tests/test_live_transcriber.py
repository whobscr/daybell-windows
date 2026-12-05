import base64
import math
import struct
import sys
import tempfile
import types
import unittest
from pathlib import Path
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from live_transcriber import LiveTranscriber


class FakeArray(list):
    @property
    def size(self):
        return len(self)

    def tobytes(self):
        return struct.pack(f"{len(self)}f", *self)

    def __mul__(self, other):
        if isinstance(other, (int, float)):
            return FakeArray(value * other for value in self)
        return FakeArray(a * b for a, b in zip(self, other))

    def __add__(self, other):
        return FakeArray(a + b for a, b in zip(self, other))


class FakeNumpy:
    float32 = "float32"

    @staticmethod
    def zeros(count, dtype=None):
        return FakeArray([0.0] * count)

    @staticmethod
    def frombuffer(raw, dtype=None):
        return FakeArray(struct.unpack(f"{len(raw) // 4}f", raw))

    @staticmethod
    def array(values, dtype=None):
        return FakeArray(values)

    @staticmethod
    def isfinite(values):
        return types.SimpleNamespace(all=lambda: all(math.isfinite(value) for value in values))

    @staticmethod
    def mean(values):
        return sum(values) / max(1, len(values))

    @staticmethod
    def sqrt(value):
        return math.sqrt(value)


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
        self.stream = None
        self.streams = []
        self.endpoint = False
        self.text = "тест"

    def create_stream(self):
        stream = FakeStream()
        self.streams.append(stream)
        if self.stream is None:
            self.stream = stream
        return stream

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
        self.sherpa = types.SimpleNamespace(
            OnlineRecognizer=types.SimpleNamespace(
                from_t_one_ctc=lambda **kwargs: self.recognizer
            )
        )
        self.module_patch = patch.dict(sys.modules, {
            "sherpa_onnx": self.sherpa,
            "numpy": FakeNumpy,
        })
        self.module_patch.start()
        self.temp = tempfile.TemporaryDirectory()
        root = Path(self.temp.name)
        self.model_directory = root
        (root / "model.onnx").write_bytes(b"model")
        (root / "tokens.txt").write_text("x 1", encoding="utf-8")
        self.transcriber = LiveTranscriber(str(root))

    def tearDown(self):
        self.module_patch.stop()
        self.temp.cleanup()

    def test_accepts_incremental_audio_and_returns_partial(self):
        samples = FakeNumpy.zeros(1600, dtype=FakeNumpy.float32)
        result = self.transcriber.accept_base64(
            base64.b64encode(samples.tobytes()).decode("ascii"), 16000
        )
        self.assertEqual(result["partial_text"], "тест")
        self.assertEqual(result["final_text"], "")
        self.assertFalse(result["endpoint"])
        self.assertEqual(result["speaker_updates"], [])
        self.assertIsNone(result["diarization_error"])
        self.assertEqual(self.recognizer.stream.frames[-1], (16000, 1600))


    def test_aec_requires_reference_and_processes_aligned_far_audio(self):
        class FakeAec:
            def __init__(self, **kwargs):
                self.options = kwargs
                self.calls = []

            def process(self, near, far):
                self.calls.append((len(near), len(far)))
                return FakeArray(near)

        fake_aec_instances = []

        def create_aec(**kwargs):
            instance = FakeAec(**kwargs)
            fake_aec_instances.append(instance)
            return instance

        with patch.dict(sys.modules, {"pywebrtc_audio": types.SimpleNamespace(
            AudioProcessor=create_aec
        )}):
            transcriber = LiveTranscriber(
                str(self.model_directory), enable_aec=True)
            samples = FakeNumpy.zeros(1600, dtype=FakeNumpy.float32)
            encoded = base64.b64encode(samples.tobytes()).decode("ascii")
            with self.assertRaisesRegex(ValueError, "requires a synchronized"):
                transcriber.accept_base64(encoded, 16000)
            result = transcriber.accept_base64(encoded, 16000, encoded)

        self.assertEqual(fake_aec_instances[0].options["sample_rate"], 16000)
        self.assertTrue(fake_aec_instances[0].options["echo_cancellation"])
        self.assertFalse(fake_aec_instances[0].options["noise_suppression"])
        self.assertFalse(fake_aec_instances[0].options["auto_gain_control"])
        self.assertEqual(fake_aec_instances[0].calls, [(1600, 1600)])
        self.assertEqual(result["partial_text"], "тест")

    def test_diarization_failure_does_not_stop_cpu_asr(self):
        class FailingDiarizer:
            def submit(self, samples, sample_rate_hz, source_id="mixed", start_sample=None):
                raise RuntimeError("CUDA inference failed")

            def poll(self):
                return []

            def finish(self):
                return []

        self.transcriber = LiveTranscriber(str(self.model_directory), diarizer=FailingDiarizer())
        samples = FakeNumpy.zeros(1600, dtype=FakeNumpy.float32)
        result = self.transcriber.accept_base64(
            base64.b64encode(samples.tobytes()).decode("ascii"), 16000
        )
        self.assertEqual(result["partial_text"], "тест")
        self.assertIn("CUDA inference failed", result["diarization_error"])
        self.assertEqual(result["speaker_updates"], [])

    def test_endpoint_emits_final_text_and_resets_stream(self):
        self.recognizer.endpoint = True
        samples = FakeNumpy.zeros(1600, dtype=FakeNumpy.float32)
        result = self.transcriber.accept_base64(
            base64.b64encode(samples.tobytes()).decode("ascii"), 16000
        )
        self.assertEqual(result["final_text"], "тест")
        self.assertEqual(result["partial_text"], "")
        self.assertTrue(result["endpoint"])
        self.assertFalse(self.recognizer.endpoint)

    def test_accepts_string_result_from_sherpa(self):
        self.recognizer.get_result = lambda stream: "распознанная строка"
        samples = FakeNumpy.zeros(1600, dtype=FakeNumpy.float32)
        result = self.transcriber.accept_base64(
            base64.b64encode(samples.tobytes()).decode("ascii"), 16000
        )
        self.assertEqual(result["partial_text"], "распознанная строка")

    def test_finish_accepts_string_result_from_sherpa(self):
        self.recognizer.get_result = lambda stream: "финальный текст"
        result = self.transcriber.finish()
        self.assertEqual(result["final_text"], "финальный текст")

    def test_can_run_without_live_asr(self):
        transcriber = LiveTranscriber(None, enable_asr=False)
        samples = FakeNumpy.zeros(1600, dtype=FakeNumpy.float32)
        result = transcriber.accept_base64(
            base64.b64encode(samples.tobytes()).decode("ascii"), 16000
        )
        self.assertEqual(result["partial_text"], "")
        self.assertEqual(result["final_text"], "")
        self.assertFalse(result["endpoint"])
        self.assertEqual(result["speaker_updates"], [])
        self.assertEqual(transcriber.finish()["final_text"], "")

    def test_rejects_non_finite_samples(self):
        samples = FakeNumpy.array([float("nan")], dtype=FakeNumpy.float32)
        with self.assertRaises(ValueError):
            self.transcriber.accept_base64(
                base64.b64encode(samples.tobytes()).decode("ascii"), 16000
            )

    def test_finish_flushes_tail_and_closes_session(self):
        result = self.transcriber.finish()
        self.assertEqual(result["final_text"], "тест")
        self.assertTrue(self.recognizer.stream.finished)
        with self.assertRaises(RuntimeError):
            self.transcriber.accept_base64(
                base64.b64encode(FakeNumpy.zeros(10).tobytes()).decode("ascii"), 16000
            )


    def test_live_diarization_updates_reach_partial_transcript(self):
        class FakeDiarizer:
            diagnostics = {"worker_alive": True}
            def submit(self, samples, sample_rate_hz, source_id="mixed", start_sample=None):
                pass
            def poll(self):
                return [{
                    "source_id": "mixed", "speaker_id": "speaker-1",
                    "label": "Говорящий 1", "start_seconds": 0.0,
                    "end_seconds": 0.1,
                }]
            def finish(self):
                return []

        transcriber = LiveTranscriber(
            str(self.model_directory), diarizer=FakeDiarizer())
        samples = FakeNumpy.zeros(1600, dtype=FakeNumpy.float32)
        result = transcriber.accept_sources(mixed_samples=samples)

        self.assertEqual(result["speaker_updates"][0]["speaker_id"], "speaker-1")
        self.assertEqual(result["source_updates"][0]["partial_text"], "тест")
        self.assertEqual(result["source_updates"][0]["speaker_label"], "Говорящий 1")
        transcriber.finish()


    def test_partial_speaker_attribution_uses_word_timestamps(self):
        class FakeDiarizer:
            diagnostics = {"worker_alive": True}
            def submit(self, samples, sample_rate_hz, source_id="mixed", start_sample=None):
                pass
            def poll(self):
                return [{"source_id": "mixed", "speaker_id": "speaker-1",
                         "label": "Говорящий 1", "start_seconds": 1.0,
                         "end_seconds": 1.5}]
            def finish(self):
                return []

        self.recognizer.get_result = lambda stream: types.SimpleNamespace(
            text="фраза", timestamps=[1.0, 1.4])
        transcriber = LiveTranscriber(
            str(self.model_directory), diarizer=FakeDiarizer())
        samples = FakeNumpy.zeros(32000, dtype=FakeNumpy.float32)
        result = transcriber.accept_sources(mixed_samples=samples)
        self.assertEqual(result["source_updates"][0]["partial_text"], "фраза")
        self.assertEqual(result["source_updates"][0]["speaker_label"], "Говорящий 1")
        transcriber.finish()


    def test_final_text_uses_timestamp_overlap_for_speaker_attribution(self):
        class FakeDiarizer:
            diagnostics = {"submitted_frames": 1, "processed_frames": 1, "queue_depth": 0}
            def submit(self, samples, sample_rate_hz, source_id="mixed", start_sample=None):
                self.submitted = len(samples)
            def poll(self):
                return [{"speaker_id": "SPEAKER_00", "label": "Говорящий 1",
                         "start_seconds": 0.0, "end_seconds": 0.1}]
            def finish(self):
                return []

        diarizer = FakeDiarizer()
        transcriber = LiveTranscriber(str(self.model_directory), diarizer=diarizer)
        self.recognizer.endpoint = True
        samples = FakeNumpy.zeros(1600, dtype=FakeNumpy.float32)
        result = transcriber.accept_base64(
            base64.b64encode(samples.tobytes()).decode("ascii"), 16000
        )
        self.assertEqual(result["speaker_attribution"]["speaker_id"], "SPEAKER_00")
        self.assertEqual(result["speaker_attribution"]["label"], "Говорящий 1")
        self.assertEqual(result["final_start_seconds"], 0.0)
        self.assertAlmostEqual(result["final_end_seconds"], 0.1)
        self.assertEqual(result["diarization_diagnostics"]["processed_frames"], 1)
        transcriber.finish()


    def test_microphone_and_system_audio_use_independent_asr_streams(self):
        microphone = FakeNumpy.zeros(1600, dtype=FakeNumpy.float32)
        system = FakeNumpy.zeros(1600, dtype=FakeNumpy.float32)
        result = self.transcriber.accept_sources(
            microphone_samples=microphone,
            system_samples=system,
            sample_rate_hz=16000,
        )
        self.assertEqual(
            {item["source_id"] for item in result["source_updates"]},
            {"microphone", "system"},
        )
        self.assertEqual(len(self.recognizer.streams), 2)
        self.assertEqual(self.recognizer.streams[0].frames[-1], (16000, 1600))
        self.assertEqual(self.recognizer.streams[1].frames[-1], (16000, 1600))


    def test_dual_source_asr_diarizes_microphone_and_system_independently(self):
        class EndpointRecognizer(FakeRecognizer):
            def is_endpoint(self, stream):
                return True
            def reset(self, stream):
                pass

        class FakeDiarizer:
            diagnostics = {
                "worker_alive": True,
                "processed_until_seconds": {"microphone": 0.1, "system": 0.1},
            }
            def __init__(self):
                self.submissions = []
            def submit(self, samples, sample_rate_hz, source_id="mixed", start_sample=None):
                self.submissions.append((list(samples), sample_rate_hz, source_id, start_sample))
            def poll(self):
                return [
                    {"source_id": "microphone", "speaker_id": "mic-speaker",
                     "label": "Говорящий 1", "start_seconds": 0.0, "end_seconds": 0.1},
                    {"source_id": "system", "speaker_id": "system-speaker",
                     "label": "Говорящий 2", "start_seconds": 0.0, "end_seconds": 0.1},
                ]
            def finish(self):
                return []

        self.recognizer = EndpointRecognizer()
        diarizer = FakeDiarizer()
        transcriber = LiveTranscriber(str(self.model_directory), diarizer=diarizer)
        microphone = FakeArray([0.2] * 1600)
        system = FakeArray([0.4] * 1600)
        result = transcriber.accept_sources(
            microphone_samples=microphone,
            system_samples=system,
            sample_rate_hz=16000,
            start_sample=0,
        )

        self.assertEqual(len(self.recognizer.streams), 2)
        self.assertEqual(len(diarizer.submissions), 2)
        self.assertEqual(
            [(source_id, rate, start_sample) for _, rate, source_id, start_sample in diarizer.submissions],
            [("microphone", 16000, 0), ("system", 16000, 0)],
        )
        self.assertEqual(diarizer.submissions[0][0], list(microphone))
        self.assertEqual(diarizer.submissions[1][0], list(system))
        finals = [final for source in result["source_updates"] for final in source["finals"]]
        self.assertEqual(len(finals), 2)
        labels_by_source = {
            source["source_id"]: source["finals"][0]["speaker_label"]
            for source in result["source_updates"]
        }
        self.assertEqual(labels_by_source, {
            "microphone": "Говорящий 1",
            "system": "Говорящий 2",
        })
        transcriber.finish()

    def test_final_text_waits_for_late_diarization_watermark(self):
        class DelayedDiarizer:
            diagnostics = {"worker_alive": True, "processed_until_seconds": {}}
            def submit(self, samples, sample_rate_hz, source_id="mixed", start_sample=None):
                pass
            def poll(self):
                return []
            def finish(self):
                return []

        diarizer = DelayedDiarizer()
        transcriber = LiveTranscriber(str(self.model_directory), diarizer=diarizer)
        self.recognizer.endpoint = True
        samples = FakeNumpy.zeros(1600, dtype=FakeNumpy.float32)
        encoded = base64.b64encode(samples.tobytes()).decode("ascii")
        first = transcriber.accept_base64(encoded, 16000)
        self.assertEqual(first["final_text"], "")
        self.assertEqual(first["partial_text"], "тест")

        diarizer.diagnostics = {
            "worker_alive": True,
            "processed_until_seconds": {"mixed": 0.1},
        }
        second = transcriber.accept_base64(encoded, 16000)
        self.assertEqual(second["final_text"], "тест")
        transcriber.finish()


    def test_capture_sample_gap_is_inserted_into_asr_timeline(self):
        samples = FakeNumpy.zeros(1600, dtype=FakeNumpy.float32)
        self.transcriber.accept_sources(microphone_samples=samples, start_sample=0)
        self.transcriber.accept_sources(microphone_samples=samples, start_sample=3200)
        stream = self.transcriber._states["microphone"].stream
        self.assertEqual([frame[1] for frame in stream.frames[-3:]], [1600, 1600, 1600])
        self.assertEqual(self.transcriber._states["microphone"].timeline_samples, 4800)

    def test_long_capture_gap_resets_asr_context_without_unbounded_silence(self):
        samples = FakeNumpy.zeros(1600, dtype=FakeNumpy.float32)
        self.transcriber.accept_sources(microphone_samples=samples, start_sample=0)
        self.transcriber.accept_sources(microphone_samples=samples, start_sample=160000)
        stream = self.transcriber._states["microphone"].stream
        self.assertEqual([frame[1] for frame in stream.frames[-3:]], [1600, 4800, 1600])
        self.assertEqual(self.transcriber._states["microphone"].timeline_samples, 161600)


if __name__ == "__main__":
    unittest.main()
