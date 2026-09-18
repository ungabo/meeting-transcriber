using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Text.Json;

namespace ZoomMeetingTranscriber;

public sealed class ParakeetTranscriber : IAsyncDisposable
{
    private readonly string _pythonPath;
    private readonly string _modelName;
    private readonly SemaphoreSlim _startLock = new(1, 1);
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<ParakeetResult>> _pending = new();
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private Process? _process;
    private bool _started;
    private bool _disposed;

    public ParakeetTranscriber(string pythonPath, string modelName)
    {
        _pythonPath = pythonPath;
        _modelName = string.IsNullOrWhiteSpace(modelName) ? "nvidia/parakeet-tdt-0.6b-v3" : modelName;
    }

    public event Action<string>? Log;

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        if (_ready.Task.IsCompletedSuccessfully)
        {
            return;
        }

        await _startLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_started)
            {
                await _ready.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                return;
            }

            var workerPath = Path.Combine(AppContext.BaseDirectory, "ParakeetLiveWorker.py");
            if (!File.Exists(workerPath))
            {
                workerPath = Path.Combine(Environment.CurrentDirectory, "ParakeetLiveWorker.py");
            }

            if (!File.Exists(workerPath))
            {
                throw new FileNotFoundException("Parakeet worker script was not found.", workerPath);
            }

            var startInfo = new ProcessStartInfo
            {
                FileName = _pythonPath,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            startInfo.ArgumentList.Add(workerPath);
            startInfo.ArgumentList.Add(_modelName);
            startInfo.Environment["PYTHONUNBUFFERED"] = "1";
            startInfo.Environment["PYTORCH_CUDA_ALLOC_CONF"] = "expandable_segments:True";
            startInfo.Environment["OMP_NUM_THREADS"] = "4";
            startInfo.Environment["MKL_NUM_THREADS"] = "4";
            startInfo.Environment["OPENBLAS_NUM_THREADS"] = "4";

            var cacheRoot = ParakeetRuntimeLocator.ModelCacheRootForPython(_pythonPath);
            if (!string.IsNullOrWhiteSpace(cacheRoot))
            {
                Directory.CreateDirectory(cacheRoot);
                startInfo.Environment["HF_HOME"] = Path.Combine(cacheRoot, "huggingface");
                startInfo.Environment["NEMO_HOME"] = Path.Combine(cacheRoot, "nemo");
                if (Directory.Exists(Path.Combine(cacheRoot, "huggingface")))
                {
                    startInfo.Environment["HF_HUB_OFFLINE"] = "1";
                }
            }

            _process = Process.Start(startInfo) ?? throw new InvalidOperationException("Could not start Parakeet Python process.");
            _process.EnableRaisingEvents = true;
            _process.Exited += (_, _) => FailPending(new InvalidOperationException("Parakeet worker exited."));

            _ = Task.Run(() => ReadStdoutAsync(_process));
            _ = Task.Run(() => ReadStderrAsync(_process));

            _started = true;
        }
        finally
        {
            _startLock.Release();
        }

        await _ready.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<ParakeetResult> TranscribeAsync(AudioChunk chunk, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        await StartAsync(cancellationToken).ConfigureAwait(false);

        var request = new
        {
            type = "transcribe",
            id = chunk.Id,
            source = chunk.SourceKind,
            source_name = chunk.SourceName,
            path = chunk.FilePath,
            offset_seconds = chunk.StartOffset.TotalSeconds,
            duration_seconds = chunk.Duration.TotalSeconds
        };

        var completion = new TaskCompletionSource<ParakeetResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[chunk.Id] = completion;

        try
        {
            await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (_process?.HasExited != false)
                {
                    throw new InvalidOperationException("Parakeet worker is not running.");
                }

                await _process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(request)).ConfigureAwait(false);
                await _process.StandardInput.FlushAsync().ConfigureAwait(false);
            }
            finally
            {
                _writeLock.Release();
            }
        }
        catch (Exception ex)
        {
            if (_pending.TryRemove(chunk.Id, out var pending))
            {
                pending.TrySetException(ex);
            }

            throw;
        }

        await using var registration = cancellationToken.Register(() =>
        {
            if (_pending.TryRemove(chunk.Id, out var pending))
            {
                pending.TrySetCanceled(cancellationToken);
            }
        });

        return await completion.Task.ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        try
        {
            if (_process?.HasExited == false)
            {
                try
                {
                    await _process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new { type = "shutdown" })).ConfigureAwait(false);
                    await _process.StandardInput.FlushAsync().ConfigureAwait(false);
                    await _process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                }
                catch
                {
                    _process.Kill(entireProcessTree: true);
                }
            }
        }
        finally
        {
            _process?.Dispose();
            _writeLock.Dispose();
            _startLock.Dispose();
        }
    }

    private async Task ReadStdoutAsync(Process process)
    {
        try
        {
            while (await process.StandardOutput.ReadLineAsync().ConfigureAwait(false) is { } line)
            {
                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                HandleWorkerLine(line);
            }
        }
        catch (Exception ex)
        {
            FailPending(ex);
        }
    }

    private async Task ReadStderrAsync(Process process)
    {
        try
        {
            while (await process.StandardError.ReadLineAsync().ConfigureAwait(false) is { } line)
            {
                if (!string.IsNullOrWhiteSpace(line))
                {
                    Log?.Invoke(line);
                }
            }
        }
        catch (Exception ex)
        {
            Log?.Invoke(ex.Message);
        }
    }

    private void HandleWorkerLine(string line)
    {
        var trimmed = line.Trim();
        if (!trimmed.StartsWith('{'))
        {
            Log?.Invoke(trimmed);
            return;
        }

        try
        {
            using var document = JsonDocument.Parse(trimmed);
            var root = document.RootElement;
            var type = root.TryGetProperty("type", out var typeElement) ? typeElement.GetString() : "";

            switch (type)
            {
                case "ready":
                    Log?.Invoke(root.TryGetProperty("message", out var readyMessage) ? readyMessage.GetString() ?? "Parakeet ready." : "Parakeet ready.");
                    _ready.TrySetResult();
                    break;

                case "status":
                    if (root.TryGetProperty("message", out var statusMessage))
                    {
                        Log?.Invoke(statusMessage.GetString() ?? "");
                    }
                    break;

                case "result":
                    CompleteResult(root);
                    break;

                case "error":
                    CompleteError(root);
                    break;

                default:
                    Log?.Invoke(trimmed);
                    break;
            }
        }
        catch (Exception ex)
        {
            Log?.Invoke($"Could not parse Parakeet output: {ex.Message}");
            Log?.Invoke(trimmed);
        }
    }

    private void CompleteResult(JsonElement root)
    {
        var id = root.GetProperty("id").GetString() ?? "";
        if (!_pending.TryRemove(id, out var completion))
        {
            return;
        }

        var result = new ParakeetResult
        {
            Id = id,
            Source = root.TryGetProperty("source", out var source) ? source.GetString() ?? "" : "",
            SourceName = root.TryGetProperty("source_name", out var sourceName) ? sourceName.GetString() ?? "" : "",
            Text = root.TryGetProperty("text", out var text) ? text.GetString() ?? "" : "",
            Segments = []
        };

        if (root.TryGetProperty("segments", out var segments) && segments.ValueKind == JsonValueKind.Array)
        {
            foreach (var segment in segments.EnumerateArray())
            {
                result.Segments.Add(new TranscriptSegment
                {
                    Start = segment.TryGetProperty("start", out var start) ? start.GetDouble() : 0,
                    End = segment.TryGetProperty("end", out var end) ? end.GetDouble() : 0,
                    Text = segment.TryGetProperty("text", out var segmentText) ? segmentText.GetString() ?? "" : ""
                });
            }
        }

        completion.TrySetResult(result);
    }

    private void CompleteError(JsonElement root)
    {
        var id = root.TryGetProperty("id", out var idElement) ? idElement.GetString() ?? "" : "";
        var message = root.TryGetProperty("message", out var messageElement) ? messageElement.GetString() ?? "Parakeet transcription failed." : "Parakeet transcription failed.";

        if (!string.IsNullOrWhiteSpace(id) && _pending.TryRemove(id, out var completion))
        {
            completion.TrySetException(new InvalidOperationException(message));
        }
        else
        {
            Log?.Invoke(message);
        }
    }

    private void FailPending(Exception exception)
    {
        if (!_ready.Task.IsCompleted)
        {
            _ready.TrySetException(exception);
        }

        foreach (var item in _pending)
        {
            if (_pending.TryRemove(item.Key, out var pending))
            {
                pending.TrySetException(exception);
            }
        }
    }

    private void ThrowIfDisposed()
    {
        if (_disposed)
        {
            throw new ObjectDisposedException(nameof(ParakeetTranscriber));
        }
    }
}

public sealed class ParakeetResult
{
    public string Id { get; set; } = "";

    public string Source { get; set; } = "";

    public string SourceName { get; set; } = "";

    public string Text { get; set; } = "";

    public List<TranscriptSegment> Segments { get; set; } = [];
}

public sealed class TranscriptSegment
{
    public double Start { get; set; }

    public double End { get; set; }

    public string Text { get; set; } = "";
}
