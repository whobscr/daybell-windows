import array
import tempfile
import unittest
import wave
from pathlib import Path
from unittest.mock import patch
from fractions import Fraction
from enum import Flag, auto
from types import ModuleType, SimpleNamespace
import sys

from runtime import audio_pipeline


class AudioPipelineTests(unittest.TestCase):
    def _write_wav(self, path: Path, samples: list[int]) -> None:
        with wave.open(str(path), "wb") as output:
            output.setnchannels(1)
            output.setsampwidth(2)
            output.setframerate(audio_pipeline.SAMPLE_RATE)
            values = array.array("h", samples)
            output.writeframes(values.tobytes())

    def _read_wav(self, path: Path) -> list[int]:
        with wave.open(str(path), "rb") as source:
            return list(array.array("h", source.readframes(source.getnframes())))

    def test_container_start_time_uses_av_time_base_multiplication(self):
        container = SimpleNamespace(start_time=2_500_000)
        av = SimpleNamespace(time_base=Fraction(1, 1_000_000))
        self.assertEqual(audio_pipeline._container_start_seconds(container, av), 2.5)

    def test_inspect_audio_uses_pyav_default_disposition_enum(self):
        # PyAV 16 exposes lowercase members on a stdlib enum.Flag subclass.
        class FakeDisposition(Flag):
            default = auto()

        stream = SimpleNamespace(
            index=0,
            disposition=FakeDisposition.default,
            duration=16000,
            time_base=Fraction(1, 16000),
            start_time=0,
            metadata={},
            codec_context=SimpleNamespace(
                name="pcm_s16le", sample_rate=16000, channels=1,
                layout=SimpleNamespace(name="mono"),
            ),
        )

        class FakeContainer:
            start_time = 0
            streams = SimpleNamespace(audio=[stream])

            def __enter__(self):
                return self

            def __exit__(self, *_args):
                return False

        fake_av = SimpleNamespace(
            open=lambda *_args, **_kwargs: FakeContainer(),
            time_base=Fraction(1, 1_000_000),
            stream=SimpleNamespace(
                Disposition=FakeDisposition,
            ),
        )
        with tempfile.TemporaryDirectory() as temporary:
            source = Path(temporary) / "recording.wav"
            source.touch()
            with patch.dict(sys.modules, {"av": fake_av}):
                result = audio_pipeline.inspect_audio(str(source))

        self.assertEqual(result["default_stream_index"], 0)
        self.assertTrue(result["streams"][0]["default"])

    def test_speaker_encoder_uses_copy_strategy_on_windows(self):
        from enum import Enum

        class LocalStrategy(Enum):
            COPY = 2

        calls = {}

        class FakeEncoderClassifier:
            @classmethod
            def from_hparams(cls, **kwargs):
                calls.update(kwargs)
                return object()

        fake_speechbrain = ModuleType("speechbrain")
        fake_inference = ModuleType("speechbrain.inference")
        fake_speaker = ModuleType("speechbrain.inference.speaker")
        fake_speaker.EncoderClassifier = FakeEncoderClassifier
        fake_utils = ModuleType("speechbrain.utils")
        fake_utils.__path__ = []
        fake_fetching = ModuleType("speechbrain.utils.fetching")
        fake_fetching.LocalStrategy = LocalStrategy
        fake_torchaudio = ModuleType("torchaudio")
        fake_torchaudio_compat = ModuleType("torchaudio_compat")
        fake_torchaudio_compat.apply_torchaudio_compat = lambda _module: None
        with tempfile.TemporaryDirectory() as temporary:
            model_path = Path(temporary) / "model"
            savedir = Path(temporary) / "cache"
            with patch.dict(sys.modules, {
                "torchaudio": fake_torchaudio,
                "torchaudio_compat": fake_torchaudio_compat,
                "speechbrain": fake_speechbrain,
                "speechbrain.inference": fake_inference,
                "speechbrain.inference.speaker": fake_speaker,
                "speechbrain.utils": fake_utils,
                "speechbrain.utils.fetching": fake_fetching,
            }):
                audio_pipeline._load_speaker_encoder(model_path, savedir, "cpu")

        self.assertIs(calls["local_strategy"], LocalStrategy.COPY)
        self.assertEqual(calls["source"], str(model_path))
        self.assertEqual(calls["savedir"], str(savedir))

    def test_batched_whisper_splits_long_recordings_and_offsets_timestamps(self):
        class FakeModel:
            def __init__(self, *args, **kwargs):
                pass

        class FakeBatchPipeline:
            calls = []

            def __init__(self, model):
                pass

            def transcribe(self, path, **options):
                with wave.open(path, "rb") as source:
                    duration = source.getnframes() / source.getframerate()
                self.calls.append((duration, options.copy()))
                item = SimpleNamespace(text=" hello", start=0.1, end=0.2, words=None)
                return iter([item]), SimpleNamespace(language="en")

        fake_module = SimpleNamespace(
            WhisperModel=FakeModel,
            BatchedInferencePipeline=FakeBatchPipeline,
        )
        with tempfile.TemporaryDirectory() as temporary:
            audio = Path(temporary) / "long.wav"
            self._write_wav(audio, [0] * (65 * audio_pipeline.SAMPLE_RATE))
            with patch.dict(sys.modules, {"faster_whisper": fake_module}):
                segments, language, device, text = audio_pipeline._run_whisper(
                    audio, Path(temporary), "cpu", "int8", 2, True,
                    "en", 1, False, 4, 1,
                )
        self.assertEqual(len(FakeBatchPipeline.calls), 3)
        self.assertTrue(all(duration <= 29.0 for duration, _ in FakeBatchPipeline.calls))
        self.assertTrue(all("condition_on_previous_text" not in options for _, options in FakeBatchPipeline.calls))
        self.assertEqual([round(item["start"], 1) for item in segments], [0.1, 29.1, 58.1])
        self.assertEqual(language, "en")
        self.assertEqual(device, "cpu")
        self.assertEqual(text, "hello hello hello")

    def test_mix_tracks_aligns_and_combines_overlapping_audio(self):
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            first = root / "first.wav"
            second = root / "second.wav"
            mixed = root / "mixed.wav"
            self._write_wav(first, [1000, 1000, 1000])
            self._write_wav(second, [3000, 3000])
            origin = audio_pipeline._mix_wav_tracks(
                [first, second], [0.0, 2 / audio_pipeline.SAMPLE_RATE], mixed
            )
            self.assertEqual(origin, 0.0)
            self.assertEqual(self._read_wav(mixed), [1000, 1000, 4000, 3000])

    def test_mix_does_not_attenuate_one_track_when_another_is_silent(self):
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            first = root / "first.wav"
            second = root / "second.wav"
            mixed = root / "mixed.wav"
            self._write_wav(first, [1000, 1000])
            self._write_wav(second, [0, 0])
            audio_pipeline._mix_wav_tracks([first, second], [0.0, 0.0], mixed)
            self.assertEqual(self._read_wav(mixed), [1000, 1000])

    def test_mix_uses_one_peak_gain_to_prevent_clipping(self):
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            first = root / "first.wav"
            second = root / "second.wav"
            mixed = root / "mixed.wav"
            self._write_wav(first, [30000, 30000])
            self._write_wav(second, [30000, 30000])
            audio_pipeline._mix_wav_tracks([first, second], [0.0, 0.0], mixed)
            samples = self._read_wav(mixed)
            self.assertEqual(samples[0], samples[1])
            self.assertLessEqual(max(abs(sample) for sample in samples), 31000)

    def test_mix_tracks_preserves_delayed_track_start(self):
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            first = root / "first.wav"
            second = root / "second.wav"
            mixed = root / "mixed.wav"
            self._write_wav(first, [100, 100])
            self._write_wav(second, [500])
            origin = audio_pipeline._mix_wav_tracks([first, second], [0.0, 2 / 16000], mixed)
            self.assertEqual(origin, 0.0)
            self.assertEqual(self._read_wav(mixed), [100, 100, 500])

    def test_diarization_prefers_exclusive_annotation_for_transcript_alignment(self):
        class Annotation:
            def __init__(self, label):
                self.label = label

            def itertracks(self, yield_label=False):
                return iter(())

        exclusive = Annotation("exclusive")
        regular = Annotation("regular")

        class Output:
            speaker_diarization = regular
            exclusive_speaker_diarization = exclusive

        self.assertIs(audio_pipeline._diarization_annotation(Output()), exclusive)
        self.assertIs(
            audio_pipeline._diarization_annotation({"speaker_diarization": regular}),
            regular,
        )

    def test_speaker_turns_are_normalized_by_first_occurrence(self):
        turns, mapping = audio_pipeline._normalise_speaker_labels([
            {"speaker": "B", "start": 4.0, "end": 5.0},
            {"speaker": "A", "start": 1.0, "end": 2.0},
            {"speaker": "B", "start": 2.5, "end": 3.0},
        ])
        self.assertEqual(mapping, {"A": "SPEAKER_00", "B": "SPEAKER_01"})
        self.assertEqual(turns[0]["speaker"], "SPEAKER_00")

    def test_segment_assignment_uses_largest_temporal_overlap(self):
        segments = [{"start": 1.0, "end": 2.0, "text": "hello"}]
        turns = [
            {"speaker": "SPEAKER_00", "start": 1.0, "end": 1.4},
            {"speaker": "SPEAKER_01", "start": 1.3, "end": 2.0},
        ]
        audio_pipeline._assign_speakers(segments, turns)
        self.assertEqual(segments[0]["speaker_key"], "SPEAKER_01")
        self.assertAlmostEqual(segments[0]["speaker_overlap_ratio"], 0.7)

    def test_segment_without_speaker_turn_remains_unassigned(self):
        segments = [{"start": 10.0, "end": 11.0, "text": "hello"}]
        audio_pipeline._assign_speakers(segments, [])
        self.assertIsNone(segments[0]["speaker_key"])
        self.assertIsNone(segments[0]["speaker_overlap_ratio"])

    def test_transcribe_can_skip_final_diarization_and_embeddings(self):
        with tempfile.TemporaryDirectory() as temporary:
            source = Path(temporary) / "recording.wav"
            source.touch()
            fake_models = SimpleNamespace(model_status=lambda _model_id: {
                "installed": True, "path": str(Path(temporary) / "model"),
                "compute_type": "int8", "repository": "unused",
            })
            segments = [{"start": 0.1, "end": 0.8, "text": "тест"}]
            with patch.dict(sys.modules, {"model_manager": fake_models}):
                with patch.object(audio_pipeline, "prepare_audio", return_value=(source, 0.0)):
                    with patch.object(audio_pipeline, "_run_whisper",
                                      return_value=(segments, "ru", "cpu", "тест")):
                        with patch.object(audio_pipeline, "_selected_streams", return_value=[0]):
                            with patch.object(audio_pipeline, "_run_diarization",
                                              side_effect=AssertionError("diarization must be skipped")):
                                result = audio_pipeline.transcribe({
                                    "source_path": str(source),
                                    "model_id": "faster-whisper-small",
                                    "final_diarization_enabled": False,
                                    "speaker_embedding_enabled": False,
                                    "final_asr_device": "cpu",
                                })
            self.assertEqual(result["text"], "тест")
            self.assertEqual(result["segments"], segments)
            self.assertEqual(result["speakers"], [])
            self.assertEqual(result["turns"], [])
            self.assertIsNone(result["diarization_model"])
            self.assertIsNone(result["processing"]["diarization_device"])
            self.assertIsNone(result["processing"]["speaker_embedding_device"])

    def test_gpu_plan_reserves_only_configured_percentage_and_prefers_cuda(self):
        status = {
            "available": True, "name": "GTX 1650", "total_vram_mb": 4096,
            "free_vram_mb": 1000, "used_vram_mb": 3096, "cuda_version": "12.1", "error": None,
        }
        with patch.object(audio_pipeline, "gpu_status", return_value=status):
            plan = audio_pipeline.gpu_plan({"gpu_memory_reserve_percent": 5})
        self.assertEqual(plan["device"], "cuda")
        self.assertEqual(plan["available_budget_mb"], 795)
        self.assertIn("5%", plan["reason"])

    def test_gpu_plan_uses_cpu_only_when_configured_reserve_cannot_be_kept(self):
        status = {
            "available": True, "name": "GTX 1650", "total_vram_mb": 4096,
            "free_vram_mb": 100, "used_vram_mb": 3996, "cuda_version": "12.1", "error": None,
        }
        with patch.object(audio_pipeline, "gpu_status", return_value=status):
            plan = audio_pipeline.gpu_plan({"gpu_memory_reserve_percent": 5})
        self.assertEqual(plan["device"], "cpu")
        self.assertIn("резерва 5%", plan["reason"])

    def test_gpu_plan_accepts_zero_and_full_vram_reserve(self):
        status = {
            "available": True, "name": "GPU", "total_vram_mb": 8192,
            "free_vram_mb": 8192, "used_vram_mb": 0, "cuda_version": "12.6", "error": None,
        }
        with patch.object(audio_pipeline, "gpu_status", return_value=status):
            no_reserve = audio_pipeline.gpu_plan({"gpu_memory_reserve_percent": 0})
            full_reserve = audio_pipeline.gpu_plan({"gpu_memory_reserve_percent": 100, "required_vram_mb": 1})
        self.assertEqual(no_reserve["available_budget_mb"], 8192)
        self.assertEqual(full_reserve["available_budget_mb"], 0)
        self.assertEqual(full_reserve["device"], "cpu")

    def test_gpu_plan_does_not_reject_cuda_when_wddm_hides_free_memory(self):
        status = {
            "available": True, "name": "GTX 1650", "total_vram_mb": None,
            "free_vram_mb": None, "used_vram_mb": None, "cuda_version": "12.1", "error": None,
        }
        with patch.object(audio_pipeline, "gpu_status", return_value=status):
            plan = audio_pipeline.gpu_plan({"gpu_memory_reserve_percent": 5})
        self.assertEqual(plan["device"], "cuda")
        self.assertIn("не сообщил свободную VRAM", plan["reason"])

    def test_gpu_plan_converts_legacy_limit_to_reserve(self):
        status = {
            "available": True, "name": "GTX 1650", "total_vram_mb": 4096,
            "free_vram_mb": 1000, "used_vram_mb": 3096, "cuda_version": "12.1", "error": None,
        }
        with patch.object(audio_pipeline, "gpu_status", return_value=status):
            plan = audio_pipeline.gpu_plan({"gpu_memory_limit_percent": 95})
        self.assertEqual(plan["device"], "cuda")
        self.assertEqual(plan["available_budget_mb"], 795)


if __name__ == "__main__":
    unittest.main()


    def test_diarization_keeps_regular_overlapping_turns_and_exclusive_alignment(self):
        class Annotation:
            def __init__(self, label):
                self.label = label

            def itertracks(self, yield_label=False):
                return iter(())

        regular = Annotation("regular")
        exclusive = Annotation("exclusive")

        class Output:
            speaker_diarization = regular
            exclusive_speaker_diarization = exclusive

        actual_regular, actual_exclusive = audio_pipeline._diarization_annotations(Output())

        self.assertIs(actual_regular, regular)
        self.assertIs(actual_exclusive, exclusive)
