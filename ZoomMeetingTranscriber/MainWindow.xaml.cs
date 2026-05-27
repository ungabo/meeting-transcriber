using System.Globalization;
using System.Diagnostics;
using System.IO;
using System.Threading.Channels;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Win32;

namespace ZoomMeetingTranscriber;

public partial class MainWindow : Window
{
    private readonly DispatcherTimer _timer = new();
    private readonly SemaphoreSlim _transcriptFileLock = new(1, 1);
    private readonly Dictionary<string, string> _lastTranscriptBySource = [];
    private readonly object _transcriptTextGate = new();

    private AppSettings _settings;
    private RecordingSession? _session;
    private ParakeetTranscriber? _transcriber;
    private CancellationTokenSource? _recordingCancellation;
    private DateTimeOffset _startedAt;
    private string? _sessionDirectory;
    private string? _transcriptPath;
    private string? _segmentsPath;
    private Channel<AudioChunk>? _chunkChannel;
    private Task? _transcriptionWorkerTask;
    private bool _isRecording;

    public MainWindow()
    {
        InitializeComponent();

        _settings = SettingsStore.Load();
        PythonPathTextBox.Text = _settings.ParakeetPythonPath;
        ModelTextBox.Text = _settings.ParakeetModel;
        ChunkSecondsTextBox.Text = _settings.ChunkSeconds.ToString(CultureInfo.InvariantCulture);
        OverlapSecondsTextBox.Text = _settings.ChunkOverlapSeconds.ToString(CultureInfo.InvariantCulture);
        MicrophoneCheckBox.IsChecked = _settings.IncludeMicrophone;
        OutputFolderTextBox.Text = _settings.OutputFolder;

        _timer.Interval = TimeSpan.FromSeconds(1);
        _timer.Tick += (_, _) => UpdateElapsedStatus();
    }

    private async void StartButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isRecording)
        {
            return;
        }

        try
        {
            _settings = ReadSettingsFromUi();
            ValidateSettings(_settings);
            SettingsStore.Save(_settings);

            _sessionDirectory = CreateSessionDirectory(_settings.OutputFolder);
            _transcriptPath = Path.Combine(_sessionDirectory, "transcript.txt");
            _segmentsPath = Path.Combine(_sessionDirectory, "transcript-segments.jsonl");
            await File.WriteAllTextAsync(
                _transcriptPath,
                $"Zoom Meeting Transcriber session started {DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}{Environment.NewLine}{Environment.NewLine}");
            await File.WriteAllTextAsync(_segmentsPath, "");

            TranscriptTextBox.Clear();
            LogTextBox.Clear();
            _recordingCancellation = new CancellationTokenSource();
            _transcriber = new ParakeetTranscriber(_settings.ParakeetPythonPath, _settings.ParakeetModel);
            _transcriber.Log += AppendLog;

            _ = Task.Run(async () =>
            {
                try
                {
                    await _transcriber.StartAsync(_recordingCancellation.Token).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    AppendLog($"Parakeet failed to start: {ex.Message}");
                }
            });

            lock (_transcriptTextGate)
            {
                _lastTranscriptBySource.Clear();
            }

            _chunkChannel = Channel.CreateUnbounded<AudioChunk>(new UnboundedChannelOptions
            {
                SingleReader = true,
                SingleWriter = false
            });
            _transcriptionWorkerTask = Task.Run(ProcessChunkQueueAsync);

            _session = new RecordingSession(
                _sessionDirectory,
                _settings.ChunkSeconds,
                _settings.ChunkOverlapSeconds,
                _settings.IncludeMicrophone);
            _session.ChunkReady += Session_ChunkReady;
            _session.LevelChanged += Session_LevelChanged;
            _session.Start();

            _isRecording = true;
            _startedAt = DateTimeOffset.Now;
            _timer.Start();
            StartButton.IsEnabled = false;
            StopButton.IsEnabled = true;
            StatusTextBlock.Text = $"Recording to {_sessionDirectory}";
            AppendLog("Recording started. Computer audio is captured from the default Windows playback device.");
            if (_settings.IncludeMicrophone)
            {
                AppendLog("Microphone capture is enabled.");
            }
        }
        catch (Exception ex)
        {
            await StopRecordingAsync();
            MessageBox.Show(this, ex.Message, "Could not start recording", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void StopButton_Click(object sender, RoutedEventArgs e)
    {
        await StopRecordingAsync();
    }

    private void BrowsePythonButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Choose Python executable with Parakeet installed",
            Filter = "Python executable (python.exe)|python.exe|Executable (*.exe)|*.exe|All files (*.*)|*.*",
            FileName = string.IsNullOrWhiteSpace(PythonPathTextBox.Text) ? "python.exe" : PythonPathTextBox.Text
        };

        if (dialog.ShowDialog(this) == true)
        {
            PythonPathTextBox.Text = dialog.FileName;
        }
    }

    private async void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (!_isRecording)
        {
            return;
        }

        e.Cancel = true;
        await StopRecordingAsync();
        Close();
    }

    private void Session_ChunkReady(object? sender, AudioChunk chunk)
    {
        if (_settings.SilenceRmsThreshold > 0 && chunk.Rms < _settings.SilenceRmsThreshold)
        {
            AppendLog($"{FormatTime(chunk.StartOffset)} {chunk.SourceName}: skipped quiet chunk (rms {chunk.Rms:0.0000}).");
            TryDeleteFile(chunk.FilePath);
            return;
        }

        var channel = _chunkChannel;
        if (channel is null || !channel.Writer.TryWrite(chunk))
        {
            AppendLog($"{FormatTime(chunk.StartOffset)} {chunk.SourceName}: could not queue chunk because recording is stopping.");
            TryDeleteFile(chunk.FilePath);
            return;
        }
    }

    private async Task ProcessChunkQueueAsync()
    {
        var channel = _chunkChannel;
        if (channel is null)
        {
            return;
        }

        try
        {
            await foreach (var chunk in channel.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                await HandleChunkAsync(chunk).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            AppendLog($"Transcription queue stopped unexpectedly: {ex.Message}");
        }
    }

    private void Session_LevelChanged(object? sender, AudioLevelEventArgs e)
    {
        Dispatcher.BeginInvoke(() =>
        {
            var value = Math.Clamp(e.Rms * 1200, 0, 100);
            if (e.SourceKind == "computer")
            {
                ComputerLevelBar.Value = value;
            }
            else if (e.SourceKind == "microphone")
            {
                MicrophoneLevelBar.Value = value;
            }
        });
    }

    private async Task HandleChunkAsync(AudioChunk chunk)
    {
        var transcriber = _transcriber;
        if (transcriber is null)
        {
            return;
        }

        AppendLog($"{FormatTime(chunk.StartOffset)} {chunk.SourceName}: queued {chunk.Duration.TotalSeconds:0}s chunk.");

        try
        {
            var result = await transcriber.TranscribeAsync(chunk, _recordingCancellation?.Token ?? CancellationToken.None).ConfigureAwait(false);
            await AppendSegmentsFileAsync(result, chunk).ConfigureAwait(false);
            var text = TrimOverlapDuplicate(chunk.SourceKind, result.Text.Trim());
            if (string.IsNullOrWhiteSpace(text))
            {
                AppendLog($"{FormatTime(chunk.StartOffset)} {chunk.SourceName}: Parakeet returned no new words.");
                return;
            }

            var line = $"{FormatTime(chunk.StartOffset)}  {chunk.SourceName}: {text}";
            AppendTranscriptLine(line);
            await AppendTranscriptFileAsync(line).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            AppendLog($"{FormatTime(chunk.StartOffset)} {chunk.SourceName}: transcription failed: {ex.Message}");
        }
        finally
        {
            TryDeleteFile(chunk.FilePath);
        }
    }

    private async Task StopRecordingAsync()
    {
        if (!_isRecording && _session is null && _transcriber is null)
        {
            return;
        }

        _isRecording = false;
        _timer.Stop();
        StartButton.IsEnabled = false;
        StopButton.IsEnabled = false;
        StatusTextBlock.Text = "Stopping recording...";

        _session?.Stop();
        _session?.Dispose();
        _session = null;

        _chunkChannel?.Writer.TryComplete();
        if (_transcriptionWorkerTask is not null)
        {
            StatusTextBlock.Text = "Finishing queued transcription chunks...";
            try
            {
                await _transcriptionWorkerTask.ConfigureAwait(true);
            }
            catch
            {
                // Individual chunk failures are logged by HandleChunkAsync.
            }
        }
        _chunkChannel = null;
        _transcriptionWorkerTask = null;

        if (_transcriber is not null)
        {
            await _transcriber.DisposeAsync();
            _transcriber = null;
        }

        DeleteChunksFolder();
        await RunPostMeetingDiarizationAsync();

        _recordingCancellation?.Dispose();
        _recordingCancellation = null;

        StartButton.IsEnabled = true;
        StopButton.IsEnabled = false;
        ComputerLevelBar.Value = 0;
        MicrophoneLevelBar.Value = 0;

        var finished = _sessionDirectory is null ? "Stopped." : $"Stopped. Files saved in {_sessionDirectory}";
        StatusTextBlock.Text = finished;
        AppendLog(finished);
    }

    private AppSettings ReadSettingsFromUi()
    {
        var chunkSeconds = 15.0;
        if (double.TryParse(ChunkSecondsTextBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
        {
            chunkSeconds = Math.Clamp(parsed, 5, 60);
        }

        var overlapSeconds = 1.5;
        if (double.TryParse(OverlapSecondsTextBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsedOverlap))
        {
            overlapSeconds = Math.Clamp(parsedOverlap, 0, Math.Max(0, chunkSeconds - 1));
        }

        return new AppSettings
        {
            ParakeetPythonPath = PythonPathTextBox.Text.Trim(),
            ParakeetModel = string.IsNullOrWhiteSpace(ModelTextBox.Text) ? "nvidia/parakeet-tdt-0.6b-v3" : ModelTextBox.Text.Trim(),
            ChunkSeconds = chunkSeconds,
            ChunkOverlapSeconds = overlapSeconds,
            IncludeMicrophone = MicrophoneCheckBox.IsChecked == true,
            OutputFolder = string.IsNullOrWhiteSpace(OutputFolderTextBox.Text) ? new AppSettings().OutputFolder : OutputFolderTextBox.Text.Trim(),
            SilenceRmsThreshold = _settings.SilenceRmsThreshold
        };
    }

    private static void ValidateSettings(AppSettings settings)
    {
        if (string.IsNullOrWhiteSpace(settings.ParakeetPythonPath) || !File.Exists(settings.ParakeetPythonPath))
        {
            throw new InvalidOperationException("Choose a Python executable that has PyTorch, NeMo, and the Parakeet model available.");
        }

        Directory.CreateDirectory(settings.OutputFolder);
    }

    private static string CreateSessionDirectory(string outputRoot)
    {
        var directory = Path.Combine(outputRoot, DateTimeOffset.Now.ToString("yyyy-MM-dd_HH-mm-ss", CultureInfo.InvariantCulture));
        Directory.CreateDirectory(directory);
        return directory;
    }

    private void UpdateElapsedStatus()
    {
        if (!_isRecording)
        {
            return;
        }

        var elapsed = DateTimeOffset.Now - _startedAt;
        StatusTextBlock.Text = $"Recording {elapsed:hh\\:mm\\:ss} to {_sessionDirectory}";
    }

    private void AppendTranscriptLine(string line)
    {
        Dispatcher.BeginInvoke(() =>
        {
            TranscriptTextBox.AppendText(line + Environment.NewLine + Environment.NewLine);
            TranscriptTextBox.ScrollToEnd();
        });
    }

    private async Task AppendTranscriptFileAsync(string line)
    {
        if (string.IsNullOrWhiteSpace(_transcriptPath))
        {
            return;
        }

        await _transcriptFileLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await File.AppendAllTextAsync(_transcriptPath, line + Environment.NewLine + Environment.NewLine).ConfigureAwait(false);
        }
        finally
        {
            _transcriptFileLock.Release();
        }
    }

    private async Task AppendSegmentsFileAsync(ParakeetResult result, AudioChunk chunk)
    {
        if (string.IsNullOrWhiteSpace(_segmentsPath))
        {
            return;
        }

        var segments = result.Segments.Count > 0
            ? result.Segments.Select(segment => new
            {
                source = chunk.SourceKind,
                sourceName = chunk.SourceName,
                start = segment.Start,
                end = segment.End,
                text = segment.Text
            })
            : [new
            {
                source = chunk.SourceKind,
                sourceName = chunk.SourceName,
                start = chunk.StartOffset.TotalSeconds,
                end = (chunk.StartOffset + chunk.Duration).TotalSeconds,
                text = result.Text
            }];

        await _transcriptFileLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await using var stream = new FileStream(_segmentsPath, FileMode.Append, FileAccess.Write, FileShare.Read);
            await using var writer = new StreamWriter(stream);
            foreach (var segment in segments.Where(segment => !string.IsNullOrWhiteSpace(segment.text)))
            {
                await writer.WriteLineAsync(JsonSerializer.Serialize(segment)).ConfigureAwait(false);
            }
        }
        finally
        {
            _transcriptFileLock.Release();
        }
    }

    private async Task RunPostMeetingDiarizationAsync()
    {
        if (string.IsNullOrWhiteSpace(_sessionDirectory))
        {
            return;
        }

        var audioPath = Path.Combine(_sessionDirectory, "computer-audio.mp3");
        if (!File.Exists(audioPath))
        {
            AppendLog("Skipped diarization because computer-audio.mp3 was not found.");
            return;
        }

        var scriptPath = Path.Combine(AppContext.BaseDirectory, "NeMoDiarizeMeeting.py");
        if (!File.Exists(scriptPath))
        {
            AppendLog("Skipped diarization because NeMoDiarizeMeeting.py was not found.");
            return;
        }

        var ffmpegPath = FfmpegLocator.FindFfmpeg();
        if (string.IsNullOrWhiteSpace(ffmpegPath))
        {
            AppendLog("Skipped diarization because ffmpeg.exe was not found.");
            return;
        }

        var outputPath = Path.Combine(_sessionDirectory, "transcript-diarized.txt");
        var workDir = Path.Combine(_sessionDirectory, "diarization-work");
        StatusTextBlock.Text = "Running post-meeting speaker diarization...";
        AppendLog("Running local NeMo speaker diarization. This may take a minute after longer meetings.");

        var startInfo = new ProcessStartInfo
        {
            FileName = _settings.ParakeetPythonPath,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        startInfo.ArgumentList.Add(scriptPath);
        startInfo.ArgumentList.Add("--audio");
        startInfo.ArgumentList.Add(audioPath);
        startInfo.ArgumentList.Add("--segments-jsonl");
        startInfo.ArgumentList.Add(_segmentsPath ?? "");
        startInfo.ArgumentList.Add("--transcript-text");
        startInfo.ArgumentList.Add(_transcriptPath ?? "");
        startInfo.ArgumentList.Add("--output");
        startInfo.ArgumentList.Add(outputPath);
        startInfo.ArgumentList.Add("--work-dir");
        startInfo.ArgumentList.Add(workDir);
        startInfo.ArgumentList.Add("--ffmpeg");
        startInfo.ArgumentList.Add(ffmpegPath);
        startInfo.ArgumentList.Add("--parakeet-model");
        startInfo.ArgumentList.Add(_settings.ParakeetModel);
        startInfo.ArgumentList.Add("--asr-chunk-seconds");
        startInfo.ArgumentList.Add(Math.Max(30, _settings.ChunkSeconds).ToString(CultureInfo.InvariantCulture));
        startInfo.ArgumentList.Add("--max-speakers");
        startInfo.ArgumentList.Add("8");

        var cacheRoot = ParakeetRuntimeLocator.ModelCacheRootForPython(_settings.ParakeetPythonPath);
        if (!string.IsNullOrWhiteSpace(cacheRoot))
        {
            Directory.CreateDirectory(cacheRoot);
            startInfo.Environment["HF_HOME"] = Path.Combine(cacheRoot, "huggingface");
            startInfo.Environment["NEMO_HOME"] = Path.Combine(cacheRoot, "nemo");
        }
        startInfo.Environment["PYTHONUNBUFFERED"] = "1";
        startInfo.Environment["PYTORCH_CUDA_ALLOC_CONF"] = "expandable_segments:True";

        try
        {
            using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("Could not start diarization process.");
            var stdoutTask = ReadProcessLinesAsync(process.StandardOutput, AppendLog);
            var stderrTask = ReadProcessLinesAsync(process.StandardError, AppendLog);
            await process.WaitForExitAsync().ConfigureAwait(false);
            await Task.WhenAll(stdoutTask, stderrTask).ConfigureAwait(false);

            if (process.ExitCode == 0 && File.Exists(outputPath))
            {
                AppendLog($"Diarized transcript saved to {outputPath}");
            }
            else
            {
                AppendLog($"Diarization finished with exit code {process.ExitCode}.");
            }
        }
        catch (Exception ex)
        {
            AppendLog($"Diarization failed: {ex.Message}");
        }
    }

    private static async Task ReadProcessLinesAsync(StreamReader reader, Action<string> log)
    {
        while (!reader.EndOfStream)
        {
            var line = await reader.ReadLineAsync().ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(line))
            {
                log(line);
            }
        }
    }

    private void AppendLog(string message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return;
        }

        Dispatcher.BeginInvoke(() =>
        {
            LogTextBox.AppendText($"[{DateTimeOffset.Now:HH:mm:ss}] {message}{Environment.NewLine}");
            LogTextBox.ScrollToEnd();
        });
    }

    private static string FormatTime(TimeSpan value)
    {
        return value.TotalHours >= 1
            ? value.ToString(@"h\:mm\:ss", CultureInfo.InvariantCulture)
            : value.ToString(@"mm\:ss", CultureInfo.InvariantCulture);
    }

    private string TrimOverlapDuplicate(string sourceKind, string text)
    {
        var normalized = NormalizeText(text);
        if (string.IsNullOrWhiteSpace(normalized))
        {
            return "";
        }

        lock (_transcriptTextGate)
        {
            if (!_lastTranscriptBySource.TryGetValue(sourceKind, out var previous) || string.IsNullOrWhiteSpace(previous))
            {
                _lastTranscriptBySource[sourceKind] = normalized;
                return normalized;
            }

            var previousWords = SplitWords(previous);
            var currentWords = SplitWords(normalized);
            var comparisonPrevious = previousWords.Select(NormalizeWord).ToArray();
            var comparisonCurrent = currentWords.Select(NormalizeWord).ToArray();
            var maxOverlap = Math.Min(12, Math.Min(comparisonPrevious.Length, comparisonCurrent.Length));
            var overlapWords = 0;

            for (var candidate = maxOverlap; candidate >= 2; candidate--)
            {
                var matches = true;
                for (var index = 0; index < candidate; index++)
                {
                    if (!string.Equals(
                            comparisonPrevious[comparisonPrevious.Length - candidate + index],
                            comparisonCurrent[index],
                            StringComparison.OrdinalIgnoreCase))
                    {
                        matches = false;
                        break;
                    }
                }

                if (matches)
                {
                    overlapWords = candidate;
                    break;
                }
            }

            _lastTranscriptBySource[sourceKind] = normalized;
            return overlapWords == 0
                ? normalized
                : string.Join(" ", currentWords.Skip(overlapWords)).Trim();
        }
    }

    private static string NormalizeText(string text) =>
        string.Join(" ", text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).Trim();

    private static string[] SplitWords(string text) =>
        NormalizeText(text).Split(' ', StringSplitOptions.RemoveEmptyEntries);

    private static string NormalizeWord(string word)
    {
        var cleaned = new string(word.Where(char.IsLetterOrDigit).ToArray());
        return cleaned.ToLowerInvariant();
    }

    private void DeleteChunksFolder()
    {
        if (string.IsNullOrWhiteSpace(_sessionDirectory))
        {
            return;
        }

        var chunksPath = Path.Combine(_sessionDirectory, "chunks");
        if (!Directory.Exists(chunksPath))
        {
            return;
        }

        try
        {
            Directory.Delete(chunksPath, recursive: true);
            AppendLog("Deleted temporary audio chunks.");
        }
        catch (Exception ex)
        {
            AppendLog($"Could not delete temporary chunks folder: {ex.Message}");
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Scratch chunks are cleaned up again when the session ends.
        }
    }
}
