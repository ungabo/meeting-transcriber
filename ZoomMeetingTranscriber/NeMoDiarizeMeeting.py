import argparse
import json
import math
import os
import re
import subprocess
import sys
import tempfile
import traceback
from pathlib import Path


def status(message):
    print(message, flush=True)


def progress(stage):
    print("MEETING_PROGRESS " + json.dumps({"stage": stage}), flush=True)


def ffmpeg_convert(ffmpeg, source, target):
    command = [
        ffmpeg,
        "-hide_banner",
        "-loglevel",
        "error",
        "-y",
        "-i",
        str(source),
        "-vn",
        "-ac",
        "1",
        "-ar",
        "16000",
        "-sample_fmt",
        "s16",
        str(target),
    ]
    subprocess.run(command, check=True)


def pick(mapping, *names):
    for name in names:
        if isinstance(mapping, dict) and name in mapping:
            return mapping[name]
        if hasattr(mapping, name):
            return getattr(mapping, name)
    return None


def item_text(item):
    text = getattr(item, "text", None)
    if text is None and isinstance(item, dict):
        text = item.get("text")
    return "" if text is None else str(text)


def item_timestamps(item):
    timestamps = getattr(item, "timestamp", None)
    if timestamps is None and isinstance(item, dict):
        timestamps = item.get("timestamp")
    if timestamps is None:
        timestep = getattr(item, "timestep", None)
        if timestep is not None:
            timestamps = timestep
    return timestamps or {}


def clean_text(text):
    text = str(text or "").replace("\ufeff", " ")
    text = re.sub(r"\s+", " ", text)
    return text.strip()


def segments_from_item(item, offset, fallback_end):
    text = clean_text(item_text(item))
    timestamps = item_timestamps(item)
    raw_segments = timestamps.get("segment") or timestamps.get("segments") or []
    raw_words = timestamps.get("word") or timestamps.get("words") or []

    out = []
    for seg in raw_segments:
        start = pick(seg, "start", "start_time", "start_offset")
        end = pick(seg, "end", "end_time", "end_offset")
        seg_text = pick(seg, "segment", "text", "word")
        if start is None or end is None:
            continue
        out.append(
            {
                "start": offset + float(start),
                "end": offset + float(end),
                "text": clean_text(seg_text),
            }
        )

    if not out and raw_words:
        current = []
        start = None
        end = None
        for word in raw_words:
            word_start = pick(word, "start", "start_time", "start_offset")
            word_end = pick(word, "end", "end_time", "end_offset")
            word_text = clean_text(pick(word, "word", "text"))
            if word_start is None or word_end is None:
                continue
            if start is None:
                start = offset + float(word_start)
            end = offset + float(word_end)
            if word_text:
                current.append(word_text)
            joined = " ".join(current)
            if len(joined) >= 220 or joined.endswith((".", "?", "!")):
                out.append({"start": start, "end": end, "text": joined})
                current = []
                start = None
                end = None
        if current and start is not None and end is not None:
            out.append({"start": start, "end": end, "text": " ".join(current)})

    if not out and text:
        out.append({"start": offset, "end": fallback_end, "text": text})
    return out


def transcribe_with_parakeet(wav_path, model_name, chunk_seconds, ffmpeg, cache_path):
    import torch
    import nemo.collections.asr as nemo_asr
    import soundfile as sf

    torch.set_num_threads(4)

    status(f"Loading Parakeet model: {model_name}")
    model = nemo_asr.models.ASRModel.from_pretrained(model_name=model_name)
    if torch.cuda.is_available():
        model = model.to("cuda")
    model.eval()

    info = sf.info(str(wav_path))
    duration = info.frames / float(info.samplerate)
    segments = []
    ranges = []
    cursor = 0.0
    while cursor < duration:
        end = min(duration, cursor + chunk_seconds)
        ranges.append([cursor, end])
        cursor = end

    if len(ranges) > 1 and ranges[-1][1] - ranges[-1][0] < 10.0:
        ranges[-2][1] = ranges[-1][1]
        ranges.pop()

    with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as temp_dir:
        for chunk_index, (cursor, end) in enumerate(ranges, start=1):
            chunk_path = Path(temp_dir) / f"asr-{chunk_index:04d}.wav"
            subprocess.run(
                [
                    ffmpeg,
                    "-hide_banner",
                    "-loglevel",
                    "error",
                    "-y",
                    "-ss",
                    f"{cursor:.3f}",
                    "-to",
                    f"{end:.3f}",
                    "-i",
                    str(wav_path),
                    "-vn",
                    "-ac",
                    "1",
                    "-ar",
                    "16000",
                    "-sample_fmt",
                    "s16",
                    str(chunk_path),
                ],
                check=True,
            )
            status(f"Parakeet ASR chunk {chunk_index}: {cursor:.1f}-{end:.1f}s")
            outputs = model.transcribe([str(chunk_path)], timestamps=True)
            if outputs:
                segments.extend(segments_from_item(outputs[0], cursor, end))
                if cache_path:
                    with open(cache_path, "w", encoding="utf-8") as handle:
                        for segment in segments:
                            handle.write(json.dumps(segment, ensure_ascii=False) + "\n")
            if torch.cuda.is_available():
                torch.cuda.empty_cache()

    return [segment for segment in segments if segment.get("text")]


def load_segments(path):
    segments = []
    if not path or not Path(path).exists():
        return segments
    with open(path, "r", encoding="utf-8") as handle:
        for line in handle:
            line = line.strip()
            if not line:
                continue
            item = json.loads(line)
            if "segments" in item:
                for segment in item["segments"]:
                    text = clean_text(segment.get("text"))
                    if text:
                        segments.append(
                            {
                                "start": float(segment.get("start", 0)),
                                "end": float(segment.get("end", 0)),
                                "text": text,
                                "source": item.get("source") or segment.get("source", ""),
                                "sourceName": item.get("sourceName") or item.get("source_name") or segment.get("sourceName", ""),
                            }
                        )
            else:
                text = clean_text(item.get("text"))
                if text:
                    segments.append(
                        {
                            "start": float(item.get("start", 0)),
                            "end": float(item.get("end", 0)),
                            "text": text,
                            "source": item.get("source", ""),
                            "sourceName": item.get("sourceName") or item.get("source_name") or "",
                        }
                    )
    segments.sort(key=lambda item: (item["start"], item["end"]))
    return dedupe_segments(segments)


def parse_timestamp(value):
    parts = [int(part) for part in value.split(":")]
    if len(parts) == 2:
        return parts[0] * 60 + parts[1]
    if len(parts) == 3:
        return parts[0] * 3600 + parts[1] * 60 + parts[2]
    return 0


def load_live_transcript(path, default_chunk_seconds):
    transcript_path = Path(path) if path else None
    if transcript_path is None or not transcript_path.exists():
        return []

    pattern = re.compile(r"^(\d{1,2}(?::\d{2}){1,2})\s+([^:]+):\s+(.*)$")
    segments = []
    with open(transcript_path, "r", encoding="utf-8") as handle:
        for line in handle:
            line = line.strip()
            if not line:
                continue
            match = pattern.match(line)
            if not match:
                continue
            start = float(parse_timestamp(match.group(1)))
            source_name = clean_text(match.group(2))
            source = "microphone" if "microphone" in source_name.lower() else "computer"
            text = clean_text(match.group(3))
            if not text:
                continue
            segments.append({"start": start, "end": start + default_chunk_seconds,
                             "text": text, "source": source, "sourceName": source_name})

    segments.sort(key=lambda item: (item["start"], item["end"]))
    next_start_by_source = {}
    for segment in reversed(segments):
        next_start = next_start_by_source.get(segment["source"])
        if next_start is not None:
            segment["end"] = max(segment["start"] + 0.5, min(segment["end"], next_start))
        next_start_by_source[segment["source"]] = segment["start"]
    return dedupe_segments(segments)


def normalize_word(word):
    return re.sub(r"[^A-Za-z0-9]", "", word).lower()


def trim_repeated_prefix(previous_text, current_text):
    previous_words = clean_text(previous_text).split()
    current_words = clean_text(current_text).split()
    previous_cmp = [normalize_word(word) for word in previous_words]
    current_cmp = [normalize_word(word) for word in current_words]
    max_overlap = min(12, len(previous_cmp), len(current_cmp))
    for count in range(max_overlap, 1, -1):
        if previous_cmp[-count:] == current_cmp[:count]:
            return " ".join(current_words[count:]).strip()
    return current_text


def dedupe_segments(segments):
    deduped = []
    previous_by_source = {}
    for segment in segments:
        source = segment.get("source", "computer")
        previous_text = previous_by_source.get(source, "")
        text = trim_repeated_prefix(previous_text, clean_text(segment.get("text")))
        if not text:
            continue
        clean_segment = dict(segment)
        clean_segment["text"] = text
        deduped.append(clean_segment)
        previous_text = clean_text(f"{previous_text} {text}")
        previous_words = previous_text.split()
        if len(previous_words) > 24:
            previous_text = " ".join(previous_words[-24:])
        previous_by_source[source] = previous_text
    return deduped


def run_diarization(wav_path, work_dir, max_speakers, asr_segments):
    progress("Loading local NeMo libraries")
    import torch
    from omegaconf import OmegaConf
    from nemo.collections.asr.models import ClusteringDiarizer
    from nemo.collections.asr.models.configs.diarizer_config import NeuralDiarizerInferenceConfig

    torch.set_num_threads(4)

    manifest_path = work_dir / "diarization_manifest.json"
    oracle_rttm_path = work_dir / "oracle-asr-vad.rttm"
    uniq_id = wav_path.stem
    write_oracle_vad_rttm(asr_segments, oracle_rttm_path, uniq_id)
    with open(manifest_path, "w", encoding="utf-8") as handle:
        handle.write(
            json.dumps(
                {
                    "audio_filepath": str(wav_path),
                    "offset": 0,
                    "duration": None,
                    "uniq_id": uniq_id,
                    "rttm_filepath": str(oracle_rttm_path),
                }
            )
            + "\n"
        )

    cfg = OmegaConf.structured(NeuralDiarizerInferenceConfig())
    cfg.device = "cuda" if torch.cuda.is_available() else "cpu"
    cfg.verbose = False
    cfg.batch_size = 32
    cfg.num_workers = 0
    cfg.diarizer.manifest_filepath = str(manifest_path)
    cfg.diarizer.out_dir = str(work_dir / "nemo")
    cfg.diarizer.oracle_vad = True
    cfg.diarizer.speaker_embeddings.model_path = "titanet_large"
    cfg.diarizer.speaker_embeddings.parameters.save_embeddings = False
    cfg.diarizer.clustering.parameters.max_num_speakers = max_speakers
    cfg.diarizer.clustering.parameters.maj_vote_spk_count = True

    progress("Loading NeMo speaker model")
    diarizer = ClusteringDiarizer(cfg=cfg)
    progress("Analysing speakers with NeMo")
    diarizer.diarize()

    rttm_path = Path(cfg.diarizer.out_dir) / "pred_rttms" / f"{uniq_id}.rttm"
    if not rttm_path.exists():
        raise FileNotFoundError(f"NeMo did not create RTTM output: {rttm_path}")
    return parse_rttm(rttm_path)


def write_oracle_vad_rttm(segments, output_path, uniq_id):
    regions = []
    for segment in sorted(segments, key=lambda item: (float(item.get("start", 0)), float(item.get("end", 0)))):
        start = max(0.0, float(segment.get("start", 0)) - 0.08)
        end = max(start, float(segment.get("end", start)) + 0.08)
        if end <= start:
            continue
        if regions and start - regions[-1][1] <= 0.75:
            regions[-1][1] = max(regions[-1][1], end)
        else:
            regions.append([start, end])

    expanded = []
    for start, end in regions:
        if end - start < 0.6:
            midpoint = (start + end) / 2.0
            start = max(0.0, midpoint - 0.3)
            end = midpoint + 0.3
        expanded.append([start, end])

    with open(output_path, "w", encoding="utf-8") as handle:
        for start, end in expanded:
            duration = max(0.05, end - start)
            handle.write(f"SPEAKER {uniq_id} 1 {start:.3f} {duration:.3f} <NA> <NA> speech <NA> <NA>\n")


def parse_rttm(path):
    turns = []
    with open(path, "r", encoding="utf-8") as handle:
        for line in handle:
            parts = line.strip().split()
            if len(parts) < 8 or parts[0] != "SPEAKER":
                continue
            start = float(parts[3])
            duration = float(parts[4])
            raw_speaker = parts[7]
            turns.append({"start": start, "end": start + duration, "speaker": raw_speaker})
    turns.sort(key=lambda item: (item["start"], item["end"]))
    return turns


def speaker_for_segment(segment, turns):
    if not turns:
        return "Speaker 1"
    start = float(segment["start"])
    end = float(segment["end"])
    midpoint = (start + end) / 2.0

    for turn in turns:
        if turn["start"] <= midpoint <= turn["end"]:
            return turn["speaker"]

    best_turn = None
    best_overlap = -1.0
    for turn in turns:
        overlap = max(0.0, min(end, turn["end"]) - max(start, turn["start"]))
        if overlap > best_overlap:
            best_overlap = overlap
            best_turn = turn
    return best_turn["speaker"] if best_turn else turns[0]["speaker"]


def readable_speaker_map(turns):
    mapping = {}
    next_index = 1
    for turn in turns:
        speaker = turn["speaker"]
        if speaker not in mapping:
            mapping[speaker] = f"Speaker {next_index}"
            next_index += 1
    return mapping


def write_diarized_transcript(segments, turns, output_path):
    mapping = readable_speaker_map(turns)
    paragraphs = []
    current_speaker = None
    current_text = []

    for segment in segments:
        text = clean_text(segment.get("text"))
        if not text:
            continue
        if str(segment.get("source", "")).lower() == "microphone":
            speaker = "You / Microphone"
        else:
            raw_speaker = speaker_for_segment(segment, turns)
            speaker = mapping.get(raw_speaker, "Speaker 1")
        if speaker != current_speaker:
            if current_speaker and current_text:
                paragraphs.append((current_speaker, clean_text(" ".join(current_text))))
            current_speaker = speaker
            current_text = [text]
        else:
            current_text.append(text)

    if current_speaker and current_text:
        paragraphs.append((current_speaker, clean_text(" ".join(current_text))))

    temporary_output = Path(output_path).with_suffix(".tmp")
    with open(temporary_output, "w", encoding="utf-8") as handle:
        for speaker, text in paragraphs:
            handle.write(f"{speaker}: {text}\n\n")
    temporary_output.replace(output_path)

    speaker_count = len({speaker for speaker, _ in paragraphs})
    return len(paragraphs), speaker_count


def parse_args():
    parser = argparse.ArgumentParser(description="Create a local NeMo speaker-diarized transcript.")
    parser.add_argument("--audio", required=True)
    parser.add_argument("--segments-jsonl", default="")
    parser.add_argument("--transcript-text", default="")
    parser.add_argument("--output", required=True)
    parser.add_argument("--work-dir", default="")
    parser.add_argument("--ffmpeg", required=True)
    parser.add_argument("--parakeet-model", default="nvidia/parakeet-tdt-0.6b-v3")
    parser.add_argument("--asr-chunk-seconds", type=float, default=30.0)
    parser.add_argument("--max-speakers", type=int, default=8)
    parser.add_argument("--keep-work-dir", action="store_true")
    return parser.parse_args()


if __name__ == "__main__":
    args = parse_args()
    try:
        audio_path = Path(args.audio)
        output_path = Path(args.output)
        output_path.parent.mkdir(parents=True, exist_ok=True)
        work_root = Path(args.work_dir) if args.work_dir else output_path.parent / "diarization-work"
        work_root.mkdir(parents=True, exist_ok=True)
        wav_path = work_root / "meeting-16k-mono.wav"

        progress("Preparing audio for speaker analysis")
        ffmpeg_convert(args.ffmpeg, audio_path, wav_path)

        progress("Loading saved transcript segments")
        segments = load_segments(args.segments_jsonl)
        if segments:
            status(f"Loaded {len(segments)} saved ASR segments.")
        else:
            segments = load_live_transcript(args.transcript_text, max(10.0, args.asr_chunk_seconds))
            if segments:
                status(f"Loaded {len(segments)} chunks from original live transcript.")

        if not segments:
            asr_cache = work_root / "asr-segments.jsonl"
            segments = load_segments(str(asr_cache))
            if segments:
                status(f"Loaded {len(segments)} cached fallback ASR segments.")
            else:
                status("No saved ASR segments found; transcribing audio locally with Parakeet.")
                segments = transcribe_with_parakeet(
                    wav_path,
                    args.parakeet_model,
                    max(10.0, args.asr_chunk_seconds),
                    args.ffmpeg,
                    asr_cache,
                )

        if not segments:
            output_path.write_text("", encoding="utf-8")
            status(f"No speech text found; wrote empty diarized transcript to {output_path}.")
            sys.exit(0)

        diarization_segments = [segment for segment in segments if str(segment.get("source", "")).lower() != "microphone"]

        turns = run_diarization(wav_path, work_root, max(1, args.max_speakers), diarization_segments) if diarization_segments else []
        progress("Writing speaker transcript")
        paragraph_count, speaker_count = write_diarized_transcript(segments, turns, output_path)
        status(f"Wrote {output_path} with {paragraph_count} speaker blocks across {speaker_count} detected speaker(s).")
    except Exception:
        traceback.print_exc()
        sys.exit(1)
    finally:
        if not args.keep_work_dir and "work_root" in locals():
            import shutil

            shutil.rmtree(work_root, ignore_errors=True)
