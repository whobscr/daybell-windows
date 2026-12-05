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
    def __init__(self, start=1.0, duration=1.0, speakers=("speaker_0",)):
        self.start = start
        self.duration = duration
        self.speakers = speakers

    def itertracks(self, yield_label=False):
        for index, speaker in enumerate(self.speakers):
            segment = type("Segment", (), {
                "start": self.start, "end": self.start + self.duration
            })()
            yield segment, f"track-{index + 1}", speaker


class FakePipeline:
    def __init__(self):
        self.calls = []
        self.annotation_start = 1.0

    def __call__(self, waveforms):
        self.calls.append(waveforms)
        # The real timestamped SlidingWindowFeature makes DIART annotations
        # absolute. Keep the fake annotation on that same timeline.
        return [(FakeAnnotation(self.annotation_start), None)]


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
        self.assertEqual(updates[0]["speaker_id"], "live:mixed:0001")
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


    def test_submit_drops_stale_frames_and_keeps_worker_alive(self):
        class SlowPipeline(FakePipeline):
            def __call__(self, waveforms):
                time.sleep(0.03)
                return super().__call__(waveforms)

        pipeline = SlowPipeline()
        diarizer = LiveDiarizer(
            "unused", pipeline=pipeline, numpy_module=FakeNumpy, queue_size=1)
        frame = [0.1] * 80000
        for _ in range(20):
            diarizer.submit(frame, 16000, "microphone")
        diagnostics = diarizer.diagnostics
        self.assertGreater(diagnostics["dropped_frames"], 0)
        self.assertEqual(diagnostics["worker_error"], None)
        diarizer.finish()


    def test_microphone_and_system_have_independent_absolute_timelines(self):
        microphone = self.diarizer.accept(
            [0.1] * 80000, 16000, source_id="microphone", start_sample=0)
        system = self.diarizer.accept(
            [0.1] * 80000, 16000, source_id="system", start_sample=0)
        self.assertEqual(microphone[0]["source_id"], "microphone")
        self.assertEqual(system[0]["source_id"], "system")
        self.assertEqual(microphone[0]["start_seconds"], system[0]["start_seconds"])
        self.assertEqual(self.diarizer.diagnostics["processed_until_seconds"], {
            "microphone": 5.0, "system": 5.0
        })

    def test_ecapa_profile_enriches_label_without_replacing_diart_identity(self):
        class FakeIdentityRegistry:
            error = None
            calls = 0
            def resolve(self, samples, source_id="mixed"):
                self.calls += 1
                return {"speaker_id": "profile:owner-profile", "label": "Кирилл",
                        "similarity": 0.81, "profile_id": "owner-profile",
                        "identity_kind": "personalhub_profile"}
        registry = FakeIdentityRegistry()
        diarizer = LiveDiarizer("unused", pipeline=FakePipeline(), numpy_module=FakeNumpy,
                                identity_registry=registry)
        updates = diarizer._resolve_window_speakers(
            "system", 0, [0.1] * 80000, FakeAnnotation(start=1.0, duration=2.0))
        self.assertEqual(updates[0]["speaker_id"], "live:system:0001")
        self.assertEqual(updates[0]["label"], "Кирилл")
        self.assertEqual(updates[0]["similarity"], 0.81)
        self.assertEqual(updates[0]["identity_kind"], "personalhub_profile")
        self.assertEqual(registry.calls, 1)

    def test_known_diart_cluster_does_not_call_ecapa_again(self):
        class FakeIdentityRegistry:
            error = None
            calls = 0
            def resolve(self, samples, source_id="mixed"):
                self.calls += 1
                return None
        registry = FakeIdentityRegistry()
        diarizer = LiveDiarizer("unused", pipeline=FakePipeline(), numpy_module=FakeNumpy,
                                identity_registry=registry)
        annotation = FakeAnnotation(start=1.0, duration=1.0)
        first = diarizer._resolve_window_speakers("microphone", 0, [0.1] * 80000, annotation)
        second = diarizer._resolve_window_speakers("microphone", 8000, [0.1] * 80000, annotation)
        self.assertEqual(first[0]["speaker_id"], second[0]["speaker_id"])
        self.assertEqual(registry.calls, 1)
        self.assertEqual(diarizer.diagnostics["speaker_diart_matches"], 1)

    def test_changed_diart_cluster_label_is_not_temporally_merged(self):
        first = self.diarizer._resolve_window_speakers(
            "microphone", 0, [0.1] * 80000, FakeAnnotation(start=1.0, speakers=("speaker_0",)))
        second = self.diarizer._resolve_window_speakers(
            "microphone", 8000, [0.1] * 80000, FakeAnnotation(start=1.0, speakers=("speaker_1",)))
        self.assertNotEqual(first[0]["speaker_id"], second[0]["speaker_id"])
        self.assertEqual(self.diarizer.diagnostics["speaker_temporal_matches"], 0)

    def test_overlapping_short_speakers_are_not_collapsed_into_one_track(self):
        annotation = FakeAnnotation(
            start=1.0, duration=1.0, speakers=("speaker_0", "speaker_1"))
        updates = self.diarizer._resolve_window_speakers(
            "system", 0, [0.1] * 80000, annotation)
        self.assertEqual(len(updates), 2)
        self.assertNotEqual(updates[0]["speaker_id"], updates[1]["speaker_id"])

    def test_same_profile_name_does_not_merge_clusters_across_sources(self):
        class ProfileIdentityRegistry:
            error = None
            profile_count = 1

            def resolve(self, samples, source_id="mixed"):
                return {
                    "speaker_id": "profile:owner-profile",
                    "label": "Кирилл",
                    "similarity": 0.81,
                    "profile_id": "owner-profile",
                    "identity_kind": "personalhub_profile",
                }

        diarizer = LiveDiarizer(
            "unused", pipeline=FakePipeline(), numpy_module=FakeNumpy,
            identity_registry=ProfileIdentityRegistry())
        annotation = FakeAnnotation(start=1.0, duration=2.0)
        microphone = diarizer._resolve_window_speakers(
            "microphone", 0, [0.1] * 80000, annotation)
        system = diarizer._resolve_window_speakers(
            "system", 0, [0.1] * 80000, annotation)
        self.assertEqual(microphone[0]["label"], "Кирилл")
        self.assertEqual(system[0]["label"], "Кирилл")
        self.assertNotEqual(microphone[0]["speaker_id"], system[0]["speaker_id"])


    def test_non_overlapping_turns_reuse_diart_online_cluster_identity(self):
        first = self.diarizer._resolve_window_speakers(
            "microphone", 0, [0.1] * 80000,
            FakeAnnotation(start=1.0, duration=0.8, speakers=("speaker_0",)))
        second = self.diarizer._resolve_window_speakers(
            "microphone", 80000, [0.1] * 80000,
            FakeAnnotation(start=7.0, duration=0.8, speakers=("speaker_0",)))
        self.assertEqual(first[0]["speaker_id"], second[0]["speaker_id"])
        self.assertEqual(first[0]["label"], second[0]["label"])
        self.assertEqual(self.diarizer.diagnostics["speaker_diart_matches"], 1)

    def test_diart_cluster_labels_are_scoped_to_capture_source(self):
        microphone = self.diarizer._resolve_window_speakers(
            "microphone", 0, [0.1] * 80000,
            FakeAnnotation(start=1.0, speakers=("speaker_0",)))
        system = self.diarizer._resolve_window_speakers(
            "system", 0, [0.1] * 80000,
            FakeAnnotation(start=1.0, speakers=("speaker_0",)))
        self.assertNotEqual(microphone[0]["speaker_id"], system[0]["speaker_id"])

    def test_each_capture_source_gets_its_own_stateful_diart_pipeline(self):
        pipelines = {}

        def pipeline_factory(source_id):
            pipelines[source_id] = FakePipeline()
            return pipelines[source_id]

        diarizer = LiveDiarizer(
            "unused", pipeline_factory=pipeline_factory, numpy_module=FakeNumpy)
        diarizer.accept([0.1] * 80000, 16000, "microphone", 0)
        diarizer.accept([0.1] * 80000, 16000, "system", 0)
        self.assertIsNot(pipelines["microphone"], pipelines["system"])
        self.assertEqual(len(pipelines["microphone"].calls), 1)
        self.assertEqual(len(pipelines["system"].calls), 1)
        diarizer.finish()

    def test_timestamp_gap_resets_rolling_window_instead_of_joining_missing_audio(self):
        first = self.diarizer.accept(
            [0.1] * 80000, 16000, source_id="microphone", start_sample=0)
        # The second window begins at 10s; DIART's annotation is therefore
        # expected on the absolute stream timeline, not relative to the window.
        self.pipeline.annotation_start = 11.0
        second = self.diarizer.accept(
            [0.1] * 80000, 16000, source_id="microphone", start_sample=160000)
        self.assertEqual(first[0]["start_seconds"], 1.0)
        self.assertEqual(second[0]["start_seconds"], 11.0)
        self.assertEqual(second[0]["end_seconds"], 12.0)
        self.assertEqual(first[0]["speaker_id"], second[0]["speaker_id"])
        self.assertEqual(self.diarizer.diagnostics["speaker_diart_matches"], 1)


if __name__ == "__main__":
    unittest.main()
