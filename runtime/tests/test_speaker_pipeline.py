import sys
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))

from speaker_pipeline import build_speaker_annotations, _match_profile


class SpeakerPipelineTests(unittest.TestCase):
    def test_builds_recording_local_speakers_and_assigns_unambiguous_segments(self):
        turns = [
            {"speaker": "SPEAKER_00", "start": 0.0, "end": 5.0},
            {"speaker": "SPEAKER_01", "start": 5.0, "end": 9.0},
        ]
        segments = [
            {"start": 0.5, "end": 2.0, "text": "first"},
            {"start": 5.5, "end": 7.0, "text": "second"},
            {"start": 4.5, "end": 5.5, "text": "boundary"},
        ]
        result = build_speaker_annotations(turns, turns, segments)
        self.assertEqual([x["speaker_key"] for x in result["speakers"]],
                         ["SPEAKER_00", "SPEAKER_01"])
        self.assertEqual(result["assignments"][0]["speaker_key"], "SPEAKER_00")
        self.assertEqual(result["assignments"][1]["speaker_key"], "SPEAKER_01")
        self.assertIsNone(result["assignments"][2]["speaker_key"])

    def test_profile_match_requires_threshold_and_margin(self):
        base = [1.0] + [0.0] * 191
        profiles = [
            {"id": "a", "embedding": base, "embedding_model": "speechbrain/spkrec-ecapa-voxceleb",
             "embedding_model_version": "speechbrain/spkrec-ecapa-voxceleb",
             "embedding_preprocessing": "personalhub-ecapa-v1"},
            {"id": "b", "embedding": [0.0, 1.0] + [0.0] * 190,
             "embedding_model": "speechbrain/spkrec-ecapa-voxceleb",
             "embedding_model_version": "speechbrain/spkrec-ecapa-voxceleb",
             "embedding_preprocessing": "personalhub-ecapa-v1"},
        ]
        self.assertEqual(_match_profile(base, profiles), "a")
        profiles[1]["embedding"] = [0.999, 0.0447] + [0.0] * 190
        self.assertIsNone(_match_profile(base, profiles))

    def test_incompatible_profile_metadata_is_never_matched(self):
        profile = {"id": "a", "embedding": [1.0] + [0.0] * 191,
                   "embedding_model": "other", "embedding_model_version": "other",
                   "embedding_preprocessing": "other"}
        self.assertIsNone(_match_profile([1.0] + [0.0] * 191, [profile]))


if __name__ == "__main__":
    unittest.main()
