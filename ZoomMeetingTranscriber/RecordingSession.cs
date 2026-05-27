using System.IO;
using NAudio.Wave;

namespace ZoomMeetingTranscriber;

public sealed class RecordingSession : IDisposable
{
    private readonly List<AudioChunkRecorder> _recorders = [];

    public RecordingSession(string sessionDirectory, double chunkSeconds, double chunkOverlapSeconds, bool includeMicrophone)
    {
        SessionDirectory = sessionDirectory;
        ChunkSeconds = chunkSeconds;
        ChunkOverlapSeconds = chunkOverlapSeconds;
        IncludeMicrophone = includeMicrophone;
    }

    public event EventHandler<AudioChunk>? ChunkReady;

    public event EventHandler<AudioLevelEventArgs>? LevelChanged;

    public string SessionDirectory { get; }

    public double ChunkSeconds { get; }

    public double ChunkOverlapSeconds { get; }

    public bool IncludeMicrophone { get; }

    public void Start()
    {
        Directory.CreateDirectory(SessionDirectory);

        AddRecorder(new AudioChunkRecorder(
            "Computer audio",
            "computer",
            () => new WasapiLoopbackCapture(),
            SessionDirectory,
            ChunkSeconds,
            ChunkOverlapSeconds));

        if (IncludeMicrophone)
        {
            AddRecorder(new AudioChunkRecorder(
                "Microphone",
                "microphone",
                () => new WaveInEvent { WaveFormat = new WaveFormat(16000, 1) },
                SessionDirectory,
                ChunkSeconds,
                ChunkOverlapSeconds));
        }

        foreach (var recorder in _recorders)
        {
            recorder.Start();
        }
    }

    public void Stop()
    {
        foreach (var recorder in _recorders)
        {
            recorder.Stop();
        }
    }

    public void Dispose()
    {
        foreach (var recorder in _recorders)
        {
            recorder.Dispose();
        }

        _recorders.Clear();
    }

    private void AddRecorder(AudioChunkRecorder recorder)
    {
        recorder.ChunkReady += (_, chunk) => ChunkReady?.Invoke(this, chunk);
        recorder.LevelChanged += (_, level) => LevelChanged?.Invoke(this, level);
        _recorders.Add(recorder);
    }
}
