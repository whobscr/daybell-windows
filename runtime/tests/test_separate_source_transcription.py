import array
import tempfile
import unittest
import wave
from pathlib import Path
from unittest.mock import patch

from runtime import audio_pipeline


class SeparateSourceTranscriptionTests(unittest.TestCase):
    def test_channels_are_diarized_independently_then_merged_without_source_metadata(self):
        with tempfile.TemporaryDirectory() as temporary:
            source = Path(temporary) / "meeting-sources.wav"
            with wave.open(str(source), "wb") as output:
                output.setnchannels(2)
                output.setsampwidth(2)
                output.setframerate(audio_pipeline.SAMPLE_RATE)
                output.writeframes(array.array("h", [100, 1000, 200, 2000, 300, 3000]).tobytes())

            results = [
                {
                    "text": "локальный голос", "language": "ru",
                    "segments": [{"start": 0.0, "end": 1.0, "text": "локальный голос", "speaker_key": "SPEAKER_00"}],
                    "speakers": [{"speaker_key": "SPEAKER_00", "first_seen_seconds": 0.0, "last_seen_seconds": 1.0, "turn_count": 1}],
                    "turns": [{"speaker": "SPEAKER_00", "start": 0.0, "end": 1.0}],
                    "processing": {"channels": 1, "selected_stream_indices": [0]},
                },
                {
                    "text": "удалённый голос", "language": "ru",
                    "segments": [{"start": 0.5, "end": 1.5, "text": "удалённый голос", "speaker_key": "SPEAKER_00"}],
                    "speakers": [{"speaker_key": "SPEAKER_00", "first_seen_seconds": 0.5, "last_seen_seconds": 1.5, "turn_count": 1}],
                    "turns": [{"speaker": "SPEAKER_00", "start": 0.5, "end": 1.5}],
                    "processing": {"channels": 1, "selected_stream_indices": [0]},
                },
            ]
            with patch.object(audio_pipeline, "transcribe", side_effect=results) as transcribe:
                merged = audio_pipeline._transcribe_separate_source_wav({"source_path": str(source)})

        self.assertEqual(transcribe.call_count, 2)
        self.assertEqual([item["speaker_key"] for item in merged["speakers"]], ["speaker_1", "speaker_2"])
        self.assertEqual([item["speaker_key"] for item in merged["segments"]], ["speaker_1", "speaker_2"])
        self.assertEqual([item["speaker"] for item in merged["turns"]], ["speaker_1", "speaker_2"])
        self.assertEqual([(item["start"], item["end"]) for item in merged["segments"]], [(0.0, 1.0), (0.5, 1.5)])
        self.assertEqual(merged["text"], "локальный голос\nудалённый голос")
        self.assertNotIn("source_id", merged["segments"][0])
        self.assertNotIn("selected_stream_indices", merged["processing"])


if __name__ == "__main__":
    unittest.main()