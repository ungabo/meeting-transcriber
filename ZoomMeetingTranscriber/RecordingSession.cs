using System.Diagnostics;
using System.IO;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace ZoomMeetingTranscriber;

public sealed class RecordingSession : IDisposable
{
    private readonly List<AudioChunkRecorder> _recorders = [];
    private readonly object _gate = new();
    private readonly Stopwatch _clock = new();
    private readonly CancellationTokenSource _monitorCancellation = new();
    private Task? _monitorTask;
    private AudioChunkRecorder? _microphoneRecorder;
    private MMDevice? _microphoneDevice;
    private MicrophoneStatus? _lastMicrophoneStatus;
    private DateTimeOffset _retryAfter;
    private bool _stopping;

    public RecordingSession(string sessionDirectory, double chunkSeconds, double chunkOverlapSeconds,
        bool includeMicrophone, string microphoneDeviceId = "")
    {
        SessionDirectory = sessionDirectory;
        ChunkSeconds = chunkSeconds;
        ChunkOverlapSeconds = chunkOverlapSeconds;
        IncludeMicrophone = includeMicrophone;
        MicrophoneDeviceId = microphoneDeviceId;
    }

    public event EventHandler<AudioChunk>? ChunkReady;
    public event EventHandler<AudioLevelEventArgs>? LevelChanged;
    public event EventHandler<string>? Message;
    public event EventHandler<MicrophoneStatus>? MicrophoneStatusChanged;

    public string SessionDirectory { get; }
    public double ChunkSeconds { get; private set; }
    public double ChunkOverlapSeconds { get; private set; }
    public bool IncludeMicrophone { get; private set; }
    public string MicrophoneDeviceId { get; private set; }
    public bool IsPaused { get; private set; }

    public void Start()
    {
        lock (_gate)
        {
            Directory.CreateDirectory(SessionDirectory);
            _clock.Start();
            var computer = new AudioChunkRecorder("Computer audio", "computer",
                () => new WasapiLoopbackCapture(), SessionDirectory, ChunkSeconds, ChunkOverlapSeconds);
            AddRecorder(computer);
            computer.Start();
            ReconcileMicrophone();
            _monitorTask = Task.Run(MonitorMicrophoneAsync);
        }
    }

    public void Stop()
    {
        _monitorCancellation.Cancel();
        lock (_gate)
        {
            _stopping = true;
            _clock.Stop();
            foreach (var recorder in _recorders)
            {
                recorder.Stop();
            }
        }
    }

    public void UpdateSettings(double chunkSeconds, double chunkOverlapSeconds, bool includeMicrophone,
        string microphoneDeviceId = "")
    {
        lock (_gate)
        {
            if (_stopping)
            {
                return;
            }

            ChunkSeconds = Math.Max(5, chunkSeconds);
            ChunkOverlapSeconds = Math.Clamp(chunkOverlapSeconds, 0, ChunkSeconds - 1);
            foreach (var recorder in _recorders)
            {
                recorder.UpdateChunkSettings(ChunkSeconds, ChunkOverlapSeconds);
            }

            IncludeMicrophone = includeMicrophone;
            MicrophoneDeviceId = microphoneDeviceId;
            _retryAfter = default;
            ReconcileMicrophone();
        }
    }

    public void SetPaused(bool paused)
    {
        lock (_gate)
        {
            if (_stopping || IsPaused == paused)
            {
                return;
            }

            IsPaused = paused;
            if (paused)
            {
                _clock.Stop();
            }
            else
            {
                _clock.Start();
            }

            foreach (var recorder in _recorders)
            {
                recorder.SetPaused(paused);
            }
        }
    }

    public void Dispose()
    {
        Stop();
        _monitorTask?.GetAwaiter().GetResult();
        lock (_gate)
        {
            foreach (var recorder in _recorders)
            {
                recorder.Dispose();
            }

            _recorders.Clear();
            _microphoneRecorder = null;
            _microphoneDevice?.Dispose();
            _microphoneDevice = null;
        }
    }

    private async Task MonitorMicrophoneAsync()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
        try
        {
            while (await timer.WaitForNextTickAsync(_monitorCancellation.Token).ConfigureAwait(false))
            {
                lock (_gate)
                {
                    if (!_stopping)
                    {
                        ReconcileMicrophone();
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void ReconcileMicrophone()
    {
        if (!IncludeMicrophone)
        {
            RemoveMicrophone();
            ReportMicrophone(new("Your microphone is off", false, true));
            return;
        }

        if (DateTimeOffset.UtcNow < _retryAfter)
        {
            return;
        }

        MMDevice? selectedDevice = null;
        try
        {
            selectedDevice = MicrophoneDevices.Resolve(MicrophoneDeviceId);
            if (_microphoneRecorder?.IsRunning == true && _microphoneDevice?.ID == selectedDevice.ID)
            {
                ReportActiveMicrophone(selectedDevice);
                return;
            }

            RemoveMicrophone();
            _microphoneDevice = selectedDevice;
            selectedDevice = null;
            var endpoint = _microphoneDevice;
            _microphoneRecorder = new AudioChunkRecorder("You / Microphone", "microphone",
                () => new WasapiCapture(endpoint), SessionDirectory, ChunkSeconds, ChunkOverlapSeconds, _clock.Elapsed);
            _microphoneRecorder.SetPaused(IsPaused);
            AddRecorder(_microphoneRecorder);
            _microphoneRecorder.Start();
            ReportActiveMicrophone(endpoint);
        }
        catch (Exception ex)
        {
            RemoveMicrophone();
            _retryAfter = DateTimeOffset.UtcNow.AddSeconds(5);
            ReportMicrophone(new($"Your microphone is unavailable; retrying. {ex.Message}", false, true));
        }
        finally
        {
            selectedDevice?.Dispose();
        }
    }

    private void ReportActiveMicrophone(MMDevice device)
    {
        var muted = device.AudioEndpointVolume.Mute || device.AudioEndpointVolume.MasterVolumeLevelScalar <= 0;
        ReportMicrophone(new($"Your microphone: {device.FriendlyName}{(muted ? " (muted in Windows)" : "")}", true, muted));
    }

    private void ReportMicrophone(MicrophoneStatus status)
    {
        if (status == _lastMicrophoneStatus)
        {
            return;
        }

        _lastMicrophoneStatus = status;
        Message?.Invoke(this, status.Message);
        MicrophoneStatusChanged?.Invoke(this, status);
    }

    private void RemoveMicrophone()
    {
        if (_microphoneRecorder is not null)
        {
            _microphoneRecorder.Dispose();
            _recorders.Remove(_microphoneRecorder);
            _microphoneRecorder = null;
        }

        _microphoneDevice?.Dispose();
        _microphoneDevice = null;
    }

    private void AddRecorder(AudioChunkRecorder recorder)
    {
        recorder.ChunkReady += (_, chunk) => ChunkReady?.Invoke(this, chunk);
        recorder.LevelChanged += (_, level) => LevelChanged?.Invoke(this, level);
        _recorders.Add(recorder);
    }
}
