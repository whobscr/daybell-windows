import sys
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from live_timeline import SpeakerTurnIndex


class SpeakerTurnIndexTests(unittest.TestCase):
    def test_attributes_by_temporal_overlap_not_latest_turn(self):
        index = SpeakerTurnIndex()
        index.add([
            {"speaker_id": "A", "label": "Говорящий 1", "start_seconds": 0.0, "end_seconds": 3.0},
            {"speaker_id": "B", "label": "Говорящий 2", "start_seconds": 3.0, "end_seconds": 8.0},
        ])
        result = index.attribute(1.0, 2.5)
        self.assertEqual(result.speaker_id, "A")
        self.assertEqual(result.label, "Говорящий 1")

    def test_coalesces_duplicate_overlapping_window_turns(self):
        index = SpeakerTurnIndex()
        index.add([
            {"speaker_id": "A", "label": "Говорящий 1", "start_seconds": 1.0, "end_seconds": 3.0},
            {"speaker_id": "A", "label": "Говорящий 1", "start_seconds": 2.5, "end_seconds": 4.0},
        ])
        result = index.attribute(1.0, 4.0)
        self.assertAlmostEqual(result.overlap_ratio, 1.0)

    def test_ambiguous_overlap_remains_unassigned(self):
        index = SpeakerTurnIndex()
        index.add([
            {"speaker_id": "A", "label": "Говорящий 1", "start_seconds": 0.0, "end_seconds": 2.0},
            {"speaker_id": "B", "label": "Говорящий 2", "start_seconds": 1.0, "end_seconds": 3.0},
        ])
        self.assertIsNone(index.attribute(0.0, 3.0))

    def test_attributes_when_speaker_covers_part_of_a_wide_asr_span(self):
        index = SpeakerTurnIndex()
        index.add([{"speaker_id": "A", "label": "Говорящий 1",
                    "start_seconds": 1.0, "end_seconds": 2.2}])
        result = index.attribute(0.0, 2.5)
        self.assertEqual(result.speaker_id, "A")
        self.assertGreaterEqual(result.overlap_ratio, 0.35)

    def test_insufficient_coverage_remains_unassigned(self):
        index = SpeakerTurnIndex()
        index.add([{"speaker_id": "A", "label": "Говорящий 1",
                    "start_seconds": 0.0, "end_seconds": 0.5}])
        self.assertIsNone(index.attribute(0.0, 2.0))


if __name__ == "__main__":
    unittest.main()
