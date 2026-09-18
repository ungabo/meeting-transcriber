import json
import math
import os
import sys
import tempfile
import traceback


os.environ.setdefault("PYTORCH_CUDA_ALLOC_CONF", "expandable_segments:True")


def emit(payload):
    print(json.dumps(payload, ensure_ascii=False), flush=True)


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


def segments_from_item(item, offset, fallback_end):
    text = item_text(item).strip()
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
                "text": str(seg_text or "").strip(),
            }
        )

    if not out and raw_words:
        current = []
        start = None
        end = None
        for word in raw_words:
            word_start = pick(word, "start", "start_time", "start_offset")
            word_end = pick(word, "end", "end_time", "end_offset")
            word_text = pick(word, "word", "text")
            if word_start is None or word_end is None:
                continue
            if start is None:
                start = offset + float(word_start)
            end = offset + float(word_end)
            current.append(str(word_text or "").strip())
            joined = " ".join(part for part in current if part)
            if len(joined) >= 220 or joined.endswith((".", "?", "!")):
                out.append({"start": start, "end": end, "text": joined})
                current = []
                start = None
                end = None
        if current and start is not None and end is not None:
            out.append({"start": start, "end": end, "text": " ".join(current)})

    if not out and text:
        out.append({"start": offset, "end": fallback_end, "text": text})
    return out, text


def clean_text(text):
    return " ".join(str(text or "").replace("\ufeff", " ").split()).strip()


def prepare_audio_for_parakeet(path, temp_dir):
    import numpy as np
    import soundfile as sf
    from scipy.signal import resample_poly

    data, sample_rate = sf.read(path, dtype="float32", always_2d=False)
    if data.ndim > 1:
        data = data.mean(axis=1)

    if sample_rate != 16000:
        divisor = math.gcd(int(sample_rate), 16000)
        data = resample_poly(data, 16000 // divisor, int(sample_rate) // divisor).astype(np.float32)

    data = np.nan_to_num(data, copy=False)
    output_path = os.path.join(temp_dir, "parakeet-input-16k.wav")
    sf.write(output_path, data, 16000, subtype="PCM_16")
    return output_path


def main():
    model_name = sys.argv[1] if len(sys.argv) > 1 else "nvidia/parakeet-tdt-0.6b-v3"

    try:
        emit({"type": "status", "message": "Importing PyTorch and NeMo..."})
        import torch
        import nemo.collections.asr as nemo_asr
        torch.set_num_threads(4)
    except Exception as exc:
        emit(
            {
                "type": "error",
                "message": (
                    "Parakeet backend needs PyTorch and NVIDIA NeMo in this Python environment. "
                    f"Import error: {exc}"
                ),
            }
        )
        return 2

    try:
        emit({"type": "status", "message": f"Loading Parakeet model: {model_name}"})
        model = nemo_asr.models.ASRModel.from_pretrained(model_name=model_name)
        if torch.cuda.is_available():
            model = model.to("cuda")
        model.eval()
        emit(
            {
                "type": "ready",
                "message": f"Parakeet ready ({'CUDA' if torch.cuda.is_available() else 'CPU'}).",
                "cuda": bool(torch.cuda.is_available()),
            }
        )
    except Exception as exc:
        emit({"type": "error", "message": f"Could not load Parakeet model: {exc}"})
        return 3

    for raw_line in sys.stdin:
        raw_line = raw_line.strip()
        if not raw_line:
            continue

        try:
            request = json.loads(raw_line)
        except json.JSONDecodeError:
            emit({"type": "status", "message": f"Ignoring malformed request: {raw_line[:120]}"})
            continue

        if request.get("type") == "shutdown":
            return 0

        if request.get("type") != "transcribe":
            emit({"type": "status", "message": f"Ignoring unknown request type: {request.get('type')}"})
            continue

        request_id = str(request.get("id") or "")
        path = str(request.get("path") or "")
        offset = float(request.get("offset_seconds") or 0.0)
        duration = float(request.get("duration_seconds") or 0.0)
        source = str(request.get("source") or "")
        source_name = str(request.get("source_name") or "")

        try:
            if not os.path.exists(path):
                raise FileNotFoundError(path)

            with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as temp_dir:
                prepared_path = prepare_audio_for_parakeet(path, temp_dir)
                outputs = model.transcribe([prepared_path], timestamps=True)
            item = outputs[0] if outputs else None
            if item is None:
                segments = []
                text = ""
            else:
                segments, text = segments_from_item(item, offset, offset + duration)

            text = clean_text(text)
            for segment in segments:
                segment["text"] = clean_text(segment.get("text"))

            emit(
                {
                    "type": "result",
                    "id": request_id,
                    "source": source,
                    "source_name": source_name,
                    "text": text,
                    "segments": segments,
                }
            )

            if torch.cuda.is_available():
                torch.cuda.empty_cache()
        except torch.OutOfMemoryError as exc:
            if torch.cuda.is_available():
                torch.cuda.empty_cache()
            emit({"type": "error", "id": request_id, "message": f"Parakeet ran out of GPU memory: {exc}"})
        except Exception:
            emit({"type": "error", "id": request_id, "message": traceback.format_exc()})

    return 0


if __name__ == "__main__":
    raise SystemExit(main())
