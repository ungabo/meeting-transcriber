import importlib.util
from pathlib import Path
import tempfile
import unittest


spec = importlib.util.spec_from_file_location(
    "diarization", Path(__file__).resolve().parents[1] / "ZoomMeetingTranscriber" / "NeMoDiarizeMeeting.py"
)
diarization = importlib.util.module_from_spec(spec)
spec.loader.exec_module(diarization)


class DiarizationTests(unittest.TestCase):
    def test_overlap_is_trimmed_only_within_the_same_source(self):
        segments = [
            {"start": 0, "end": 2, "source": "computer", "text": "We should meet next week"},
            {"start": 1, "end": 3, "source": "microphone", "text": "next week sounds good"},
            {"start": 2, "end": 4, "source": "computer", "text": "next week on Tuesday"},
        ]
        result = diarization.dedupe_segments(segments)
        self.assertEqual([item["text"] for item in result], [
            "We should meet next week", "next week sounds good", "on Tuesday"
        ])

    def test_microphone_has_its_own_label_and_no_text_is_lost(self):
        segments = [
            {"start": 0, "end": 2, "source": "computer", "text": "The opening paragraph."},
            {"start": 2, "end": 3, "source": "microphone", "text": "My Bluetooth reply."},
            {"start": 3, "end": 4, "source": "computer", "text": "The closing paragraph."},
        ]
        turns = [{"start": 0, "end": 4, "speaker": "remote"}]
        with tempfile.TemporaryDirectory() as directory:
            output = Path(directory) / "transcript-diarized.txt"
            blocks, speakers = diarization.write_diarized_transcript(segments, turns, output)
            self.assertEqual((blocks, speakers), (3, 2))
            self.assertEqual(output.read_text(encoding="utf-8"),
                "Speaker 1: The opening paragraph.\n\n"
                "You / Microphone: My Bluetooth reply.\n\n"
                "Speaker 1: The closing paragraph.\n\n")
            self.assertFalse(output.with_suffix(".tmp").exists())

    def test_microphone_only_does_not_need_remote_speaker_turns(self):
        with tempfile.TemporaryDirectory() as directory:
            output = Path(directory) / "transcript-diarized.txt"
            result = diarization.write_diarized_transcript(
                [{"start": 0, "end": 1, "source": "microphone", "text": "Local speech."}], [], output
            )
            self.assertEqual(result, (1, 1))
            self.assertTrue(output.read_text(encoding="utf-8").startswith("You / Microphone:"))

    def test_live_transcript_fallback_retains_the_microphone_source(self):
        with tempfile.TemporaryDirectory() as directory:
            transcript = Path(directory) / "transcript.txt"
            transcript.write_text(
                "00:00  Computer audio: Meet next week.\n"
                "00:01  You / Microphone: Next week works.\n"
                "00:15  Computer audio: On Tuesday.\n", encoding="utf-8"
            )
            result = diarization.load_live_transcript(transcript, 15)
            self.assertEqual([segment["source"] for segment in result], ["computer", "microphone", "computer"])
            self.assertEqual(result[0]["end"], 15)
            self.assertEqual(result[1]["text"], "Next week works.")


if __name__ == "__main__":
    unittest.main()
