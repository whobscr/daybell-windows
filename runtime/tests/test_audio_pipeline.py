import array
import tempfile
import unittest
import wave
from pathlib import Path
from unittest.mock import patch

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

    def test_mix_tracks_aligns_and_averages_overlapping_audio(self):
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
            self.assertEqual(self._read_wav(mixed), [1000, 1000, 2000, 3000])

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

    def test_profile_matching_requires_compatible_contract_and_margin(self):
        embedding = [1.0, 0.0]
        profiles = [
            {"id": "known", "embedding": [1.0, 0.0],
             "embedding_model": audio_pipeline.ECAPA_MODEL,
             "embedding_model_version": audio_pipeline.ECAPA_MODEL,
             "embedding_preprocessing": audio_pipeline.ECAPA_PREPROCESSING},
            {"id": "incompatible", "embedding": [1.0, 0.0],
             "embedding_model": "other", "embedding_model_version": "other",
             "embedding_preprocessing": audio_pipeline.ECAPA_PREPROCESSING},
        ]
        self.assertEqual(audio_pipeline._match_profile(embedding, profiles), "known")

    def test_profile_matching_rejects_ambiguous_best_matches(self):
        profiles = []
        for profile_id in ("first", "second"):
            profiles.append({
                "id": profile_id, "embedding": [1.0, 0.0],
                "embedding_model": audio_pipeline.ECAPA_MODEL,
                "embedding_model_version": audio_pipeline.ECAPA_MODEL,
                "embedding_preprocessing": audio_pipeline.ECAPA_PREPROCESSING,
            })
        self.assertIsNone(audio_pipeline._match_profile([1.0, 0.0], profiles))

    def test_stream_selection_uses_default_and_rejects_duplicates(self):
        inspection = {
            "streams": [{"stream_index": 1, "duration_seconds": None}, {"stream_index": 4, "duration_seconds": None}],
            "default_stream_index": 4,
        }
        with patch.object(audio_pipeline, "inspect_audio", return_value=inspection):
            self.assertEqual(audio_pipeline._selected_streams("recording.mkv", None), [4])
            with self.assertRaisesRegex(ValueError, "повторяющиеся"):
                audio_pipeline._selected_streams("recording.mkv", [1, 1])
            with self.assertRaisesRegex(ValueError, "не найдены"):
                audio_pipeline._selected_streams("recording.mkv", [99])


if __name__ == "__main__":
    unittest.main()
