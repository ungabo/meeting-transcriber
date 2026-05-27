# Meeting Transcriber

A Windows desktop app that listens to Zoom/system audio, records compressed meeting audio, and live-transcribes chunks with a local NVIDIA Parakeet runtime. After recording stops, it can run local NeMo speaker diarization and create a second speaker-labeled transcript.

## Requirements

- Windows
- .NET 8 Desktop Runtime, unless you publish a self-contained build
- FFmpeg, either beside the app as `ffmpeg.exe`, available on `PATH`, or under a local `Documents\Codex` tools folder
- A local Python environment with PyTorch, NVIDIA NeMo, and the Parakeet model available

Set `PARAKEET_PYTHON` to the Python executable for the Parakeet environment, or choose it in the app settings. You can also set `FFMPEG_PATH` if FFmpeg is not beside the app or on `PATH`.

## Build And Run

```powershell
dotnet build .\ZoomMeetingTranscriber\ZoomMeetingTranscriber.csproj
dotnet publish .\ZoomMeetingTranscriber\ZoomMeetingTranscriber.csproj -c Release -r win-x64 --self-contained false -o .\dist\ZoomMeetingTranscriber
.\dist\ZoomMeetingTranscriber\ZoomMeetingTranscriber.exe
```

Click **Start** while Zoom meeting audio is playing. The **Computer audio** meter should move immediately. Transcripts and recordings are saved by default under your Documents folder:

```text
Documents\Zoom Meeting Transcripts
```

Each session contains:

```text
meeting-info.json          meeting name/status metadata for the app history list
transcript.txt
computer-audio.mp3
microphone-audio.mp3       if microphone capture is enabled
transcript-segments.jsonl   timestamped ASR segments used for local diarization
transcript-diarized.txt     created after Stop with Speaker 1 / Speaker 2 labels
```

## Notes

- The app captures Windows loopback audio, so it transcribes what Zoom plays through the default speaker/headset device.
- Microphone capture is enabled by default, and can be turned off in settings.
- Click **Apply** to save settings during a recording. Chunk length and overlap apply to the current session; Python/model/output folder changes are saved for the next session.
- **Pause** stops writing audio and chunks while leaving level monitoring active. **Resume** starts writing again.
- Optional **Auto-pause** pauses after the selected number of quiet seconds and resumes automatically when audio returns. A red banner stays visible while recording is paused.
- The **Current files** buttons open the active session folder, transcript, diarized transcript, and MP3 files as soon as they exist.
- The **Previous meetings** panel lists saved meetings by date and optional meeting name, with buttons to open their files.
- Parakeet loads once per recording session, then incoming chunks are normalized to 16 kHz mono and transcribed live.
- The live transcript and timestamped ASR segment file are appended as chunks finish, and the MP3 is streamed to disk while recording.
- Chunks are processed through a single ordered queue so a slower chunk cannot appear after a later one in the transcript.
- Temporary WAV chunks are deleted after they are processed, and the `chunks` folder is removed at the end of the meeting.
- Long-form meeting audio is saved as mono 16 kHz, 32 kbps MP3 to keep storage use low.
- **Chunk sec** controls caption latency and context size. Smaller chunks update faster but give Parakeet less context.
- **Overlap sec** repeats a little audio across chunk boundaries. The app trims repeated words at the join so mid-word boundaries are less likely to lose text.
- ASR means automatic speech recognition: the speech-to-text pass.
- After recording stops, the app runs a local NeMo speaker diarization pass and writes a second transcript without timestamps. It uses the saved live ASR segments first, falls back to the live transcript if needed, and only re-transcribes the MP3 as a last resort. Intermediate diarization files are removed after success.
- Local Zoom start/end detection is possible, but process detection alone is not reliable because Zoom can stay open outside a meeting. The practical local path is to combine Zoom process/window checks with Zoom/system audio activity; pulling Zoom participant names reliably would require Zoom SDK/API support, an approved integration, or fragile UI/accessibility scraping.
