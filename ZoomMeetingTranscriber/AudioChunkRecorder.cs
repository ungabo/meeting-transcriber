using System.IO;
using NAudio.Wave;

namespace ZoomMeetingTranscriber;

public sealed class AudioChunkRecorder : IDisposable
{
    private readonly string _sourceName;
    private readonly string _sourceKind;
    private readonly Func<IWaveIn> _captureFactory;
    private readonly string _sessionDirectory;
    private readonly string _filePrefix;
    private readonly TimeSpan _startOffset;
    private readonly object _gate = new();

    private double _chunkSeconds;
    private double _overlapSeconds;
    private IWaveIn? _capture;
    private Mp3ArchiveWriter? _archiveWriter;
    private WaveFileWriter? _chunkWriter;
    private string? _currentChunkPath;
    private long _bytesWrittenInChunk;
    private long _newBytesWrittenInChunk;
    private long _bytesWrittenTotal;
    private long _chunkStartByteOffset;
    private long _chunkSampleCount;
    private double _chunkSumSquares;
    private double _chunkPeak;
    private int _chunkIndex;
    private bool _isStopping;
    private bool _isPaused;
    private volatile bool _isRunning;
    private byte[] _overlapBuffer = [];
    private int _overlapBufferBytes;

    public AudioChunkRecorder(
        string sourceName,
        string sourceKind,
        Func<IWaveIn> captureFactory,
        string sessionDirectory,
        double chunkSeconds,
        double overlapSeconds,
        TimeSpan startOffset = default)
    {
        _sourceName = sourceName;
        _sourceKind = sourceKind;
        _captureFactory = captureFactory;
        _sessionDirectory = sessionDirectory;
        _filePrefix = $"{_sourceKind}-{Guid.NewGuid():N}";
        _startOffset = startOffset;
        _chunkSeconds = Math.Max(5, chunkSeconds);
        _overlapSeconds = Math.Max(0, Math.Min(overlapSeconds, Math.Max(0, _chunkSeconds - 1)));
    }

    public event EventHandler<AudioChunk>? ChunkReady;

    public event EventHandler<AudioLevelEventArgs>? LevelChanged;

    public string SourceKind => _sourceKind;

    public bool IsRunning => _isRunning;

    public void Start()
    {
        lock (_gate)
        {
            Directory.CreateDirectory(_sessionDirectory);
            Directory.CreateDirectory(ChunksDirectory);

            _capture = _captureFactory();
            _capture.DataAvailable += OnDataAvailable;
            _capture.RecordingStopped += OnRecordingStopped;

            var ffmpegPath = FfmpegLocator.FindFfmpeg();
            if (string.IsNullOrWhiteSpace(ffmpegPath))
            {
                throw new InvalidOperationException("FFmpeg was not found. MP3 recording needs ffmpeg.exe.");
            }

            var archivePath = CreateUniqueArchivePath();
            _archiveWriter = new Mp3ArchiveWriter(ffmpegPath, archivePath, _capture.WaveFormat);
            StartNextChunk();
            _isRunning = true;
            try
            {
                _capture.StartRecording();
            }
            catch
            {
                _isRunning = false;
                throw;
            }
        }
    }

    public void Stop()
    {
        IWaveIn? capture;
        lock (_gate)
        {
            if (_isStopping)
            {
                return;
            }

            _isStopping = true;
            capture = _capture;
        }

        try
        {
            capture?.StopRecording();
        }
        catch
        {
            // Dispose still joins the capture thread before finalizing files.
        }
    }

    public void UpdateChunkSettings(double chunkSeconds, double overlapSeconds)
    {
        lock (_gate)
        {
            _chunkSeconds = Math.Max(5, chunkSeconds);
            _overlapSeconds = Math.Max(0, Math.Min(overlapSeconds, Math.Max(0, _chunkSeconds - 1)));

            if (_capture is not null)
            {
                TrimOverlapBufferToLimit(_capture.WaveFormat);
                if (!_isPaused && _chunkWriter is not null && _newBytesWrittenInChunk >= ChunkByteLimit(_capture.WaveFormat))
                {
                    FinishCurrentChunk();
                }
            }
        }
    }

    public void SetPaused(bool paused)
    {
        lock (_gate)
        {
            if (_isPaused == paused)
            {
                return;
            }

            if (paused)
            {
                if (_chunkWriter is not null && _bytesWrittenInChunk > 0)
                {
                    FinishCurrentChunk();
                }
                else
                {
                    DiscardCurrentChunk();
                }

                _overlapBuffer = [];
                _overlapBufferBytes = 0;
            }

            _isPaused = paused;
        }
    }

    public void Dispose()
    {
        Stop();
        IWaveIn? capture;
        lock (_gate)
        {
            capture = _capture;
        }

        // WASAPI joins its capture thread on dispose; that thread needs _gate to drain audio.
        capture?.Dispose();
        _isRunning = false;
        FinishRecording();
    }

    private string ChunksDirectory => Path.Combine(_sessionDirectory, "chunks");

    private void OnDataAvailable(object? sender, WaveInEventArgs e)
    {
        AudioLevelEventArgs? levelEvent = null;
        var skipRecording = false;

        lock (_gate)
        {
            if (_archiveWriter is null || _capture is null)
            {
                return;
            }

            var stats = AudioSampleStats.FromBuffer(e.Buffer, 0, e.BytesRecorded, _capture.WaveFormat);
            levelEvent = new AudioLevelEventArgs(_sourceKind, stats.Rms, stats.Peak);

            if (_isPaused)
            {
                skipRecording = true;
            }

            if (!skipRecording)
            {
                _archiveWriter.Write(e.Buffer, 0, e.BytesRecorded);

                var offset = 0;
                var remaining = e.BytesRecorded;
                while (remaining > 0)
                {
                    if (_chunkWriter is null)
                    {
                        StartNextChunk();
                    }

                    var chunkLimit = ChunkByteLimit(_capture.WaveFormat);
                    var space = chunkLimit - _newBytesWrittenInChunk;
                    if (space <= 0)
                    {
                        FinishCurrentChunk();
                        continue;
                    }

                    var toWrite = (int)Math.Min(remaining, space);
                    var blockAlign = Math.Max(1, _capture.WaveFormat.BlockAlign);
                    toWrite -= toWrite % blockAlign;
                    if (toWrite <= 0)
                    {
                        break;
                    }

                    _chunkWriter!.Write(e.Buffer, offset, toWrite);
                    _chunkWriter.Flush();

                    var chunkStats = AudioSampleStats.FromBuffer(e.Buffer, offset, toWrite, _capture.WaveFormat);
                    _chunkSumSquares += chunkStats.SumSquares;
                    _chunkSampleCount += chunkStats.SampleCount;
                    _chunkPeak = Math.Max(_chunkPeak, chunkStats.Peak);

                    _bytesWrittenInChunk += toWrite;
                    _newBytesWrittenInChunk += toWrite;
                    _bytesWrittenTotal += toWrite;
                    UpdateOverlapBuffer(e.Buffer, offset, toWrite, _capture.WaveFormat);
                    offset += toWrite;
                    remaining -= toWrite;

                    if (_newBytesWrittenInChunk >= chunkLimit)
                    {
                        FinishCurrentChunk();
                    }
                }
            }
        }

        if (levelEvent is not null)
        {
            LevelChanged?.Invoke(this, levelEvent);
        }
    }

    private void OnRecordingStopped(object? sender, StoppedEventArgs e)
    {
        _isRunning = false;
    }

    private void StartNextChunk()
    {
        if (_capture is null || _isPaused)
        {
            return;
        }

        _chunkIndex++;
        var overlapBytes = _overlapBufferBytes;
        _chunkStartByteOffset = Math.Max(0, _bytesWrittenTotal - overlapBytes);
        _bytesWrittenInChunk = 0;
        _newBytesWrittenInChunk = 0;
        _chunkSumSquares = 0;
        _chunkSampleCount = 0;
        _chunkPeak = 0;
        _currentChunkPath = Path.Combine(ChunksDirectory, $"{_filePrefix}-{_chunkIndex:0000}.wav");
        _chunkWriter = new WaveFileWriter(_currentChunkPath, _capture.WaveFormat);

        if (overlapBytes > 0)
        {
            _chunkWriter.Write(_overlapBuffer, 0, overlapBytes);
            var stats = AudioSampleStats.FromBuffer(_overlapBuffer, 0, overlapBytes, _capture.WaveFormat);
            _chunkSumSquares += stats.SumSquares;
            _chunkSampleCount += stats.SampleCount;
            _chunkPeak = Math.Max(_chunkPeak, stats.Peak);
            _bytesWrittenInChunk += overlapBytes;
        }
    }

    private void FinishCurrentChunk()
    {
        if (_capture is null || _chunkWriter is null || string.IsNullOrWhiteSpace(_currentChunkPath))
        {
            return;
        }

        _chunkWriter.Dispose();
        _chunkWriter = null;

        var duration = BytesToDuration(_bytesWrittenInChunk, _capture.WaveFormat);
        var start = _startOffset + BytesToDuration(_chunkStartByteOffset, _capture.WaveFormat);
        var rms = _chunkSampleCount == 0 ? 0 : Math.Sqrt(_chunkSumSquares / _chunkSampleCount);
        var path = _currentChunkPath;

        if (duration.TotalSeconds >= 1)
        {
            ChunkReady?.Invoke(
                this,
                new AudioChunk(
                    $"{_filePrefix}-{_chunkIndex:0000}",
                    _sourceName,
                    _sourceKind,
                    path,
                    start,
                    duration,
                    rms,
                    _chunkPeak));
        }
        else
        {
            TryDelete(path);
        }

        _currentChunkPath = null;
    }

    private void FinishRecording()
    {
        lock (_gate)
        {
            if (_chunkWriter is not null && _bytesWrittenInChunk > 0)
            {
                FinishCurrentChunk();
            }
            else
            {
                DiscardCurrentChunk();
            }

            _archiveWriter?.Dispose();
            _archiveWriter = null;

            if (_capture is not null)
            {
                _capture.DataAvailable -= OnDataAvailable;
                _capture.RecordingStopped -= OnRecordingStopped;
                _capture = null;
            }
        }
    }

    private string CreateUniqueArchivePath()
    {
        var basePath = Path.Combine(_sessionDirectory, $"{_sourceKind}-audio.mp3");
        if (!File.Exists(basePath))
        {
            return basePath;
        }

        for (var index = 2; index < 1000; index++)
        {
            var candidate = Path.Combine(_sessionDirectory, $"{_sourceKind}-audio-{index}.mp3");
            if (!File.Exists(candidate))
            {
                return candidate;
            }
        }

        return Path.Combine(_sessionDirectory, $"{_sourceKind}-audio-{DateTimeOffset.Now:HHmmssfff}.mp3");
    }

    private void DiscardCurrentChunk()
    {
        var path = _currentChunkPath;
        _chunkWriter?.Dispose();
        _chunkWriter = null;
        _currentChunkPath = null;
        _bytesWrittenInChunk = 0;
        _newBytesWrittenInChunk = 0;
        _chunkSumSquares = 0;
        _chunkSampleCount = 0;
        _chunkPeak = 0;

        if (!string.IsNullOrWhiteSpace(path))
        {
            TryDelete(path);
        }
    }

    private long ChunkByteLimit(WaveFormat format)
    {
        var bytes = (long)(format.AverageBytesPerSecond * _chunkSeconds);
        var blockAlign = Math.Max(1, format.BlockAlign);
        bytes -= bytes % blockAlign;
        return Math.Max(blockAlign, bytes);
    }

    private long OverlapByteLimit(WaveFormat format)
    {
        var bytes = (long)(format.AverageBytesPerSecond * _overlapSeconds);
        var blockAlign = Math.Max(1, format.BlockAlign);
        bytes -= bytes % blockAlign;
        return Math.Max(0, bytes);
    }

    private void UpdateOverlapBuffer(byte[] buffer, int offset, int count, WaveFormat format)
    {
        var limit = (int)Math.Min(int.MaxValue, OverlapByteLimit(format));
        if (limit <= 0 || count <= 0)
        {
            _overlapBuffer = [];
            _overlapBufferBytes = 0;
            return;
        }

        if (_overlapBuffer.Length != limit)
        {
            _overlapBuffer = new byte[limit];
            _overlapBufferBytes = 0;
        }

        if (count >= limit)
        {
            Buffer.BlockCopy(buffer, offset + count - limit, _overlapBuffer, 0, limit);
            _overlapBufferBytes = limit;
            return;
        }

        var overflow = Math.Max(0, _overlapBufferBytes + count - limit);
        if (overflow > 0)
        {
            Buffer.BlockCopy(_overlapBuffer, overflow, _overlapBuffer, 0, _overlapBufferBytes - overflow);
            _overlapBufferBytes -= overflow;
        }

        Buffer.BlockCopy(buffer, offset, _overlapBuffer, _overlapBufferBytes, count);
        _overlapBufferBytes += count;
    }

    private void TrimOverlapBufferToLimit(WaveFormat format)
    {
        var limit = (int)Math.Min(int.MaxValue, OverlapByteLimit(format));
        if (limit <= 0)
        {
            _overlapBuffer = [];
            _overlapBufferBytes = 0;
            return;
        }

        if (_overlapBufferBytes <= limit)
        {
            return;
        }

        var trimmed = new byte[limit];
        Buffer.BlockCopy(_overlapBuffer, _overlapBufferBytes - limit, trimmed, 0, limit);
        _overlapBuffer = trimmed;
        _overlapBufferBytes = limit;
    }

    private static TimeSpan BytesToDuration(long bytes, WaveFormat format)
    {
        if (format.AverageBytesPerSecond <= 0)
        {
            return TimeSpan.Zero;
        }

        return TimeSpan.FromSeconds(bytes / (double)format.AverageBytesPerSecond);
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch
        {
            // Best effort cleanup for very short tail chunks.
        }
    }
}
