using System.IO;
using NAudio.Wave;

namespace ZoomMeetingTranscriber;

public sealed class RecordingSession : IDisposable
{
    private readonly List<AudioChunkRecorder> _recorders = [];
    private readonly object _gate = new();

    public RecordingSession(string sessionDirectory, double chunkSeconds, double chunkOverlapSeconds, bool includeMicrophone)
    {
        SessionDirectory = sessionDirectory;
        ChunkSeconds = chunkSeconds;
        ChunkOverlapSeconds = chunkOverlapSeconds;
        IncludeMicrophone = includeMicrophone;
    }

    public event EventHandler<AudioChunk>? ChunkReady;

    public event EventHandler<AudioLevelEventArgs>? LevelChanged;

    public event EventHandler<string>? Message;

    public string SessionDirectory { get; }

    public double ChunkSeconds { get; private set; }

    public double ChunkOverlapSeconds { get; private set; }

    public bool IncludeMicrophone { get; private set; }

    public bool IsPaused { get; private set; }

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

        if (IncludeMicrophone && WaveIn.DeviceCount > 0)
        {
            AddMicrophoneRecorder();
        }
        else if (IncludeMicrophone)
        {
            IncludeMicrophone = false;
            Message?.Invoke(this, "Microphone capture is enabled in settings, but Windows did not report an input device.");
        }

        foreach (var recorder in _recorders.ToArray())
        {
            StartRecorder(recorder);
        }
    }

    public void Stop()
    {
        foreach (var recorder in _recorders.ToArray())
        {
            recorder.Stop();
        }
    }

    public void UpdateSettings(double chunkSeconds, double chunkOverlapSeconds, bool includeMicrophone)
    {
        lock (_gate)
        {
            ChunkSeconds = Math.Max(5, chunkSeconds);
            ChunkOverlapSeconds = Math.Max(0, Math.Min(chunkOverlapSeconds, Math.Max(0, ChunkSeconds - 1)));

            foreach (var recorder in _recorders.ToArray())
            {
                recorder.UpdateChunkSettings(ChunkSeconds, ChunkOverlapSeconds);
            }

            if (includeMicrophone && !_recorders.Any(recorder => recorder.SourceKind == "microphone"))
            {
                if (WaveIn.DeviceCount <= 0)
                {
                    IncludeMicrophone = false;
                    Message?.Invoke(this, "Could not enable microphone because Windows did not report an input device.");
                }
                else
                {
                    IncludeMicrophone = true;
                    var recorder = AddMicrophoneRecorder();
                    recorder.SetPaused(IsPaused);
                    StartRecorder(recorder);
                }
            }
            else if (!includeMicrophone)
            {
                IncludeMicrophone = false;
                foreach (var recorder in _recorders.Where(recorder => recorder.SourceKind == "microphone").ToArray())
                {
                    recorder.Stop();
                    recorder.Dispose();
                    _recorders.Remove(recorder);
                }
            }
            else
            {
                IncludeMicrophone = includeMicrophone;
            }
        }
    }

    public void SetPaused(bool paused)
    {
        lock (_gate)
        {
            if (IsPaused == paused)
            {
                return;
            }

            IsPaused = paused;
            foreach (var recorder in _recorders.ToArray())
            {
                recorder.SetPaused(paused);
            }
        }
    }

    public void Dispose()
    {
        foreach (var recorder in _recorders.ToArray())
        {
            recorder.Dispose();
        }

        _recorders.Clear();
    }

    private AudioChunkRecorder AddMicrophoneRecorder()
    {
        var recorder = new AudioChunkRecorder(
            "Microphone",
            "microphone",
            () => new WaveInEvent { WaveFormat = new WaveFormat(16000, 1) },
            SessionDirectory,
            ChunkSeconds,
            ChunkOverlapSeconds);
        AddRecorder(recorder);
        return recorder;
    }

    private void StartRecorder(AudioChunkRecorder recorder)
    {
        try
        {
            recorder.Start();
        }
        catch (Exception ex) when (recorder.SourceKind == "microphone")
        {
            IncludeMicrophone = false;
            recorder.Dispose();
            _recorders.Remove(recorder);
            Message?.Invoke(this, $"Microphone capture could not start: {ex.Message}");
        }
    }

    private void AddRecorder(AudioChunkRecorder recorder)
    {
        recorder.ChunkReady += (_, chunk) => ChunkReady?.Invoke(this, chunk);
        recorder.LevelChanged += (_, level) => LevelChanged?.Invoke(this, level);
        _recorders.Add(recorder);
    }
}
