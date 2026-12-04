import time
import unittest

from runtime.live_diarizer import LiveDiarizer


class FakeArray(list):
    @property
    def size(self):
        return len(self)

    def reshape(self, *_shape):
        return self

    def copy(self):
        return FakeArray(self)


class FakeNumpy:
    float32 = "float32"

    @staticmethod
    def zeros(count, dtype=None):
        return FakeArray([0.0] * count)

    @staticmethod
    def asarray(values, dtype=None):
        return FakeArray(values)

    @staticmethod
    def concatenate(arrays):
        return FakeArray(value for array in arrays for value in array)


class FakeAnnotation:
    def itertracks(self, yield_label=False):
        segment = type("Segment", (), {"start": 1.0, "end": 2.0})()
        yield segment, "track-1", "speaker_0"


class FakePipeline:
    def __init__(self):
        self.calls = []

    def __call__(self, waveforms):
        self.calls.append(waveforms)
        return [(FakeAnnotation(), None)]


class LiveDiarizerTests(unittest.TestCase):
    def setUp(self):
        self.pipeline = FakePipeline()
        self.diarizer = LiveDiarizer(
            "unused", pipeline=self.pipeline, numpy_module=FakeNumpy)

    def test_community1_components_are_raw_checkpoints_without_config_yaml(self):
        import tempfile
        from pathlib import Path
        from runtime.live_diarizer import _validate_community_components

        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            for component in ("segmentation", "embedding"):
                component_dir = root / component
                component_dir.mkdir()
                (component_dir / "pytorch_model.bin").write_bytes(b"checkpoint")
                self.assertFalse((component_dir / "config.yaml").exists())

            _validate_community_components(root)

    def test_community1_validation_reports_missing_component_weights(self):
        import tempfile
        from pathlib import Path
        from runtime.live_diarizer import _validate_community_components

        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            (root / "segmentation").mkdir()
            (root / "embedding").mkdir()
            with self.assertRaisesRegex(FileNotFoundError, "segmentation weights"):
                _validate_community_components(root)

    def test_waits_for_full_five_second_window(self):
        self.assertEqual(self.diarizer.accept([0.1] * 64000, 16000), [])
        self.assertEqual(self.pipeline.calls, [])
        updates = self.diarizer.accept([0.1] * 16000, 16000)
        self.assertEqual(len(self.pipeline.calls), 1)
        self.assertEqual(updates[0]["speaker_id"], "speaker_0")
        self.assertEqual(updates[0]["label"], "Говорящий 1")
        self.assertEqual(updates[0]["start_seconds"], 1.0)
        self.assertEqual(updates[0]["end_seconds"], 2.0)

    def test_processes_rolling_windows_every_half_second(self):
        self.diarizer.accept([0.1] * 80000, 16000)
        self.diarizer.accept([0.1] * 8000, 16000)
        self.assertEqual(len(self.pipeline.calls), 2)

    def test_submit_runs_pipeline_off_the_calling_thread(self):
        self.diarizer.submit([0.1] * 80000, 16000)
        deadline = time.monotonic() + 2.0
        updates = []
        while time.monotonic() < deadline and not updates:
            updates = self.diarizer.poll()
            if not updates:
                time.sleep(0.01)
        self.assertEqual(len(self.pipeline.calls), 1)
        self.assertEqual(updates[0]["label"], "Говорящий 1")

    def test_rejects_unexpected_sample_rate(self):
        with self.assertRaises(ValueError):
            self.diarizer.accept([0.1] * 100, 44100)

    def test_finish_does_not_fabricate_short_tail_turns(self):
        self.assertEqual(self.diarizer.finish(), [])


if __name__ == "__main__":
    unittest.main()
