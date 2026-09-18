using System.Globalization;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Threading.Channels;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;

namespace ZoomMeetingTranscriber;

public partial class MainWindow : Window
{
    private const string ManualPauseReason = "manual pause";
    private const string AutoPauseReason = "auto-pause";

    private readonly DispatcherTimer _timer = new();
    private readonly SemaphoreSlim _transcriptFileLock = new(1, 1);
    private readonly Dictionary<string, string> _lastTranscriptBySource = [];
    private readonly object _transcriptTextGate = new();
    private readonly object _pauseGate = new();
    private readonly ConcurrentQueue<string> _logMessages = new();
    private readonly Stopwatch _processingClock = new();

    private AppSettings _settings;
    private string _sessionPythonPath = "";
    private string _sessionModel = "";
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
    private bool _isPaused;
    private string _pauseReason = "";
    private DateTimeOffset _lastAudibleAt;
    private bool _isStarting;
    private bool _isFinishing;
    private bool _processingExistingMeeting;
    private Task? _stopTask;
    private string _processingStage = "";
    private AudioLevelEventArgs? _latestComputerLevel;
    private AudioLevelEventArgs? _latestMicrophoneLevel;
    private Task _pauseChangeTask = Task.CompletedTask;
    private int _historyRefreshVersion;
    private DateTimeOffset _lastFileRefresh;
    private int _chunkCount;
    private int _processedChunkCount;

    private void RefreshMicrophones(string selectedId)
    {
        IReadOnlyList<MicrophoneDeviceChoice> choices;
        try
        {
            choices = MicrophoneDevices.List();
        }
        catch (Exception ex)
        {
            AppendLog($"Could not list microphones: {ex.Message}");
            choices = [new("", "Automatic - Windows communications microphone")];
        }

        if (!choices.Any(choice => choice.Id == selectedId))
        {
            choices = choices.Append(new MicrophoneDeviceChoice(selectedId, "Selected microphone (currently disconnected)")).ToList();
        }

        MicrophoneDeviceComboBox.ItemsSource = choices;
        MicrophoneDeviceComboBox.SelectedValue = selectedId;
    }

    private void RefreshMicrophonesButton_Click(object sender, RoutedEventArgs e) =>
        RefreshMicrophones((MicrophoneDeviceComboBox.SelectedItem as MicrophoneDeviceChoice)?.Id ?? _settings.MicrophoneDeviceId);

    private void ShowMicrophoneStatus(MicrophoneStatus status)
    {
        MicrophoneStatusTextBlock.Text = status.Message;
        MicrophoneStatusTextBlock.Foreground = status.NeedsAttention ? Brushes.Firebrick : Brushes.DarkGreen;
        if (!status.IsCapturing)
        {
            MicrophoneLevelBar.Value = 0;
            Volatile.Write(ref _latestMicrophoneLevel, null);
        }
    }

    private void UpdateAudioLevels()
    {
        var computer = Interlocked.Exchange(ref _latestComputerLevel, null);
        var microphone = Interlocked.Exchange(ref _latestMicrophoneLevel, null);
        if (computer is not null)
        {
            ComputerLevelBar.Value = Math.Clamp(computer.Rms * 1200, 0, 100);
        }
        if (microphone is not null)
        {
            MicrophoneLevelBar.Value = Math.Clamp(microphone.Rms * 1200, 0, 100);
        }

        var audible = new[] { computer, microphone }.FirstOrDefault(level => level is not null && IsAudible(level));
        var observed = audible ?? computer ?? microphone;
        if (observed is not null)
        {
            HandleAutoPause(observed);
        }
    }

    public MainWindow()
    {
        InitializeComponent();

        _settings = SettingsStore.Load();
        PythonPathTextBox.Text = _settings.ParakeetPythonPath;
        ModelTextBox.Text = _settings.ParakeetModel;
        ChunkSecondsTextBox.Text = _settings.ChunkSeconds.ToString(CultureInfo.InvariantCulture);
        OverlapSecondsTextBox.Text = _settings.ChunkOverlapSeconds.ToString(CultureInfo.InvariantCulture);
        MicrophoneCheckBox.IsChecked = _settings.IncludeMicrophone;
        RefreshMicrophones(_settings.MicrophoneDeviceId);
        AutoPauseCheckBox.IsChecked = _settings.AutoPauseEnabled;
        AutoPauseSecondsTextBox.Text = _settings.AutoPauseSilenceSeconds.ToString(CultureInfo.InvariantCulture);
        MeetingNameTextBox.Text = _settings.MeetingName;
        OutputFolderTextBox.Text = _settings.OutputFolder;

        _timer.Interval = TimeSpan.FromMilliseconds(250);
        _timer.Tick += (_, _) =>
        {
            DrainLogMessages();
            UpdateAudioLevels();
            UpdateElapsedStatus();
            if (_isFinishing)
            {
                ProcessingTextBlock.Text = $"{_processingStage} ({_processingClock.Elapsed:mm\\:ss})";
                if (_processingStage == "Finishing live transcript chunks")
                {
                    var total = Volatile.Read(ref _chunkCount);
                    var completed = Volatile.Read(ref _processedChunkCount);
                    ProcessingProgressBar.IsIndeterminate = false;
                    ProcessingProgressBar.Maximum = Math.Max(1, total);
                    ProcessingProgressBar.Value = completed;
                    ProcessingTextBlock.Text += $" - {completed}/{total} chunks";
                }
            }
        };
        _timer.Start();
        UpdatePauseUi();
        UpdateCurrentFileButtons();
        RefreshMeetingsList();
    }

    private async void StartButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isRecording || _isStarting || _isFinishing)
        {
            return;
        }

        _isStarting = true;
        _stopTask = null;
        StartButton.IsEnabled = false;
        ApplySettingsButton.IsEnabled = false;
        try
        {
            _settings = ReadSettingsFromUi();
            ValidateSettings(_settings);
            SettingsStore.Save(_settings);
            _sessionPythonPath = _settings.ParakeetPythonPath;
            _sessionModel = _settings.ParakeetModel;

            _startedAt = DateTimeOffset.Now;
            _sessionDirectory = CreateSessionDirectory(_settings.OutputFolder);
            _transcriptPath = Path.Combine(_sessionDirectory, "transcript.txt");
            _segmentsPath = Path.Combine(_sessionDirectory, "transcript-segments.jsonl");
            await File.WriteAllTextAsync(
                _transcriptPath,
                $"Zoom Meeting Transcriber session started {DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}{Environment.NewLine}{Environment.NewLine}");
            await File.WriteAllTextAsync(_segmentsPath, "");
            WriteMeetingInfo("recording");

            TranscriptTextBox.Clear();
            LogTextBox.Clear();
            _chunkCount = 0;
            _processedChunkCount = 0;
            Volatile.Write(ref _latestComputerLevel, null);
            Volatile.Write(ref _latestMicrophoneLevel, null);
            lock (_pauseGate)
            {
                _isPaused = false;
                _pauseReason = "";
                _lastAudibleAt = DateTimeOffset.Now;
            }
            _recordingCancellation = new CancellationTokenSource();
            _transcriber = new ParakeetTranscriber(_settings.ParakeetPythonPath, _settings.ParakeetModel);
            _transcriber.Log += AppendLog;
            var transcriber = _transcriber;
            var recordingToken = _recordingCancellation.Token;

            _ = Task.Run(async () =>
            {
                try
                {
                    await transcriber.StartAsync(recordingToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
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
                _settings.IncludeMicrophone,
                _settings.MicrophoneDeviceId);
            _session.ChunkReady += Session_ChunkReady;
            _session.LevelChanged += Session_LevelChanged;
            _session.Message += (_, message) => AppendLog(message);
            _session.MicrophoneStatusChanged += (source, status) =>
                Dispatcher.BeginInvoke(() =>
                {
                    if (ReferenceEquals(source, _session)) ShowMicrophoneStatus(status);
                });
            await Task.Run(_session.Start);

            _isRecording = true;
            _timer.Start();
            StartButton.IsEnabled = false;
            PauseButton.IsEnabled = true;
            StopButton.IsEnabled = true;
            StatusTextBlock.Text = $"Recording to {_sessionDirectory}";
            UpdatePauseUi();
            UpdateCurrentFileButtons();
            RefreshMeetingsList();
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
        finally
        {
            _isStarting = false;
            ApplySettingsButton.IsEnabled = !_isFinishing;
            StartButton.IsEnabled = !_isRecording && !_isFinishing;
        }
    }

    private async void StopButton_Click(object sender, RoutedEventArgs e)
    {
        await StopRecordingAsync();
    }

    private void PauseButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_isRecording)
        {
            return;
        }

        SetRecordingPaused(!_isPaused, _isPaused ? "manual resume" : ManualPauseReason);
    }

    private async void ApplySettingsButton_Click(object sender, RoutedEventArgs e)
    {
        await ApplySettingsFromUiAsync();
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
        if (!_isRecording && !_isFinishing && !_isStarting)
        {
            return;
        }

        e.Cancel = true;
        if (_isStarting)
        {
            return;
        }
        _recordingCancellation?.Cancel();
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
        Interlocked.Increment(ref _chunkCount);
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
                Interlocked.Increment(ref _processedChunkCount);
            }
        }
        catch (Exception ex)
        {
            AppendLog($"Transcription queue stopped unexpectedly: {ex.Message}");
        }
    }

    private void Session_LevelChanged(object? sender, AudioLevelEventArgs e)
    {
        if (e.SourceKind == "computer")
        {
            Volatile.Write(ref _latestComputerLevel, e);
        }
        else if (e.SourceKind == "microphone")
        {
            Volatile.Write(ref _latestMicrophoneLevel, e);
        }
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

    private Task StopRecordingAsync()
    {
        if (_stopTask is not null)
        {
            return _stopTask;
        }

        if (!_isRecording && _session is null && _transcriber is null)
        {
            return Task.CompletedTask;
        }

        _stopTask = FinishRecordingAsync();
        return _stopTask;
    }

    private async Task FinishRecordingAsync()
    {
        _isRecording = false;
        _isFinishing = true;
        StartButton.IsEnabled = false;
        PauseButton.IsEnabled = false;
        StopButton.IsEnabled = false;
        ApplySettingsButton.IsEnabled = false;
        ProcessingPanel.Visibility = Visibility.Visible;
        UpdateSelectedMeetingButtons();
        ProcessingProgressBar.IsIndeterminate = true;
        CancelProcessingButton.IsEnabled = true;
        _processingClock.Restart();
        SetProcessingStage("Saving final audio");
        lock (_pauseGate)
        {
            _isPaused = false;
            _pauseReason = "";
        }
        UpdatePauseUi();

        try
        {
            await _pauseChangeTask;
            var session = _session;
            await Task.Run(() => session?.Dispose());
            _session = null;
            UpdateCurrentFileButtons();

            _chunkChannel?.Writer.TryComplete();
            SetProcessingStage("Finishing live transcript chunks");
            if (_transcriptionWorkerTask is not null)
            {
                await _transcriptionWorkerTask;
            }
            _chunkChannel = null;
            _transcriptionWorkerTask = null;

            if (_transcriber is not null)
            {
                await _transcriber.DisposeAsync();
                _transcriber = null;
            }

            await Task.Run(DeleteChunksFolder);
            if (_recordingCancellation?.IsCancellationRequested != true)
            {
                await RunPostMeetingDiarizationAsync();
            }
            if (!_processingExistingMeeting)
            {
                WriteMeetingInfo(_recordingCancellation?.IsCancellationRequested == true ? "processing-cancelled" : "finished");
            }
        }
        catch (Exception ex)
        {
            AppendLog($"Finishing meeting failed: {ex.Message}. Saved audio and transcript remain in the session folder.");
        }
        finally
        {
            _recordingCancellation?.Dispose();
            _recordingCancellation = null;
            _isFinishing = false;
            _processingClock.Stop();
            ProcessingPanel.Visibility = Visibility.Collapsed;
            ApplySettingsButton.IsEnabled = true;
            StartButton.IsEnabled = true;
            ComputerLevelBar.Value = 0;
            MicrophoneLevelBar.Value = 0;
            MicrophoneStatusTextBlock.Text = "Recording stopped";
            MicrophoneStatusTextBlock.Foreground = Brushes.DimGray;
            UpdateCurrentFileButtons();
            RefreshMeetingsList();
            var finished = _sessionDirectory is null ? "Stopped." : $"Stopped. Files saved in {_sessionDirectory}";
            StatusTextBlock.Text = finished;
            AppendLog(finished);
        }
    }

    private void SetProcessingStage(string stage)
    {
        _processingStage = stage;
        ProcessingProgressBar.IsIndeterminate = true;
        StatusTextBlock.Text = stage;
        ProcessingTextBlock.Text = $"{stage} ({_processingClock.Elapsed:mm\\:ss})";
    }

    private void CancelProcessingButton_Click(object sender, RoutedEventArgs e)
    {
        _recordingCancellation?.Cancel();
        CancelProcessingButton.IsEnabled = false;
        SetProcessingStage("Cancelling processing; saved audio and transcript are retained");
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

        var autoPauseSeconds = 10.0;
        if (double.TryParse(AutoPauseSecondsTextBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsedAutoPause))
        {
            autoPauseSeconds = Math.Clamp(parsedAutoPause, 2, 600);
        }

        return new AppSettings
        {
            ParakeetPythonPath = PythonPathTextBox.Text.Trim(),
            ParakeetModel = string.IsNullOrWhiteSpace(ModelTextBox.Text) ? "nvidia/parakeet-tdt-0.6b-v3" : ModelTextBox.Text.Trim(),
            ChunkSeconds = chunkSeconds,
            ChunkOverlapSeconds = overlapSeconds,
            IncludeMicrophone = MicrophoneCheckBox.IsChecked == true,
            MicrophoneDeviceId = (MicrophoneDeviceComboBox.SelectedItem as MicrophoneDeviceChoice)?.Id ?? "",
            AutoPauseEnabled = AutoPauseCheckBox.IsChecked == true,
            AutoPauseSilenceSeconds = autoPauseSeconds,
            MeetingName = MeetingNameTextBox.Text.Trim(),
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
            UpdateCurrentFileButtons();
            return;
        }

        UpdateCurrentFileButtons();
        var elapsed = DateTimeOffset.Now - _startedAt;
        if (_isPaused)
        {
            StatusTextBlock.Text = $"PAUSED ({_pauseReason}). Recording time {elapsed:hh\\:mm\\:ss}. Click Resume to continue writing audio.";
            return;
        }

        StatusTextBlock.Text = $"Recording {elapsed:hh\\:mm\\:ss} to {_sessionDirectory}";
    }

    private async Task ApplySettingsFromUiAsync()
    {
        ApplySettingsButton.IsEnabled = false;
        try
        {
            var updated = ReadSettingsFromUi();
            ValidateSettings(updated);
            SettingsStore.Save(updated);
            _settings = updated;
            NormalizeSettingsControls();

            if (_session is not null)
            {
                var session = _session;
                await Task.Run(() => session.UpdateSettings(updated.ChunkSeconds, updated.ChunkOverlapSeconds,
                    updated.IncludeMicrophone, updated.MicrophoneDeviceId));

                AppendLog(
                    $"Applied settings: {_settings.ChunkSeconds:0.#}s chunks, {_settings.ChunkOverlapSeconds:0.#}s overlap, microphone {(_settings.IncludeMicrophone ? "on" : "off")}.");
            }
            else
            {
                AppendLog("Saved settings for the next recording.");
            }

            WriteMeetingInfo(_isRecording ? "recording" : "ready");
            UpdateCurrentFileButtons();
            RefreshMeetingsList();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Could not apply settings", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            ApplySettingsButton.IsEnabled = !_isFinishing;
        }
    }

    private void NormalizeSettingsControls()
    {
        ChunkSecondsTextBox.Text = _settings.ChunkSeconds.ToString(CultureInfo.InvariantCulture);
        OverlapSecondsTextBox.Text = _settings.ChunkOverlapSeconds.ToString(CultureInfo.InvariantCulture);
        AutoPauseSecondsTextBox.Text = _settings.AutoPauseSilenceSeconds.ToString(CultureInfo.InvariantCulture);
        MicrophoneCheckBox.IsChecked = _settings.IncludeMicrophone;
        AutoPauseCheckBox.IsChecked = _settings.AutoPauseEnabled;
        MeetingNameTextBox.Text = _settings.MeetingName;
        OutputFolderTextBox.Text = _settings.OutputFolder;
    }

    private void HandleAutoPause(AudioLevelEventArgs e)
    {
        if (!_isRecording || !_settings.AutoPauseEnabled)
        {
            return;
        }

        var now = DateTimeOffset.Now;
        var audible = IsAudible(e);
        bool? targetPause = null;
        var reason = "";

        lock (_pauseGate)
        {
            if (audible)
            {
                _lastAudibleAt = now;
                if (_isPaused && string.Equals(_pauseReason, AutoPauseReason, StringComparison.OrdinalIgnoreCase))
                {
                    targetPause = false;
                    reason = "audio resumed";
                }
            }
            else if (!_isPaused && now - _lastAudibleAt >= TimeSpan.FromSeconds(_settings.AutoPauseSilenceSeconds))
            {
                targetPause = true;
                reason = AutoPauseReason;
            }
        }

        if (targetPause.HasValue)
        {
            SetRecordingPaused(targetPause.Value, reason);
        }
    }

    private bool IsAudible(AudioLevelEventArgs e)
    {
        var rmsThreshold = Math.Max(0.0001, _settings.SilenceRmsThreshold);
        return e.Rms >= rmsThreshold || e.Peak >= rmsThreshold * 10;
    }

    private void SetRecordingPaused(bool paused, string reason)
    {
        if (!_isRecording && !string.Equals(reason, "stopping", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var changed = false;
        lock (_pauseGate)
        {
            if (_isPaused != paused)
            {
                _isPaused = paused;
                changed = true;
            }

            _pauseReason = paused ? reason : "";
            if (!paused)
            {
                _lastAudibleAt = DateTimeOffset.Now;
            }
        }

        var session = _session;
        var previousChange = _pauseChangeTask;
        _pauseChangeTask = Task.Run(async () =>
        {
            await previousChange.ConfigureAwait(false);
            session?.SetPaused(paused);
        });

        Dispatcher.BeginInvoke(UpdatePauseUi);
        if (changed && !string.Equals(reason, "stopping", StringComparison.OrdinalIgnoreCase))
        {
            AppendLog(paused
                ? $"Recording paused ({reason}). Audio is being monitored but not saved."
                : "Recording resumed.");
        }
    }

    private void UpdatePauseUi()
    {
        if (_isPaused)
        {
            PauseBanner.Visibility = Visibility.Visible;
            PauseBannerText.Text = $"PAUSED: {_pauseReason}. Click Resume before continuing anything you want captured.";
            PauseButton.Content = "Resume";
            PauseButton.Background = new SolidColorBrush(Color.FromRgb(180, 35, 24));
            PauseButton.Foreground = Brushes.White;
            StatusTextBlock.Foreground = new SolidColorBrush(Color.FromRgb(180, 35, 24));
        }
        else
        {
            PauseBanner.Visibility = Visibility.Collapsed;
            PauseButton.Content = "Pause";
            PauseButton.ClearValue(Control.BackgroundProperty);
            PauseButton.ClearValue(Control.ForegroundProperty);
            StatusTextBlock.Foreground = new SolidColorBrush(Color.FromRgb(90, 102, 117));
        }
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

        var ffmpegPath = await Task.Run(FfmpegLocator.FindFfmpeg);
        if (string.IsNullOrWhiteSpace(ffmpegPath))
        {
            AppendLog("Skipped diarization because ffmpeg.exe was not found.");
            return;
        }

        var outputPath = Path.Combine(_sessionDirectory, "transcript-diarized.txt");
        var workDir = Path.Combine(_sessionDirectory, "diarization-work");
        SetProcessingStage("Preparing local speaker diarization");
        AppendLog("Running local NeMo speaker diarization. This may take a minute after longer meetings.");

        var startInfo = new ProcessStartInfo
        {
            FileName = _sessionPythonPath,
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
        startInfo.ArgumentList.Add(_sessionModel);
        startInfo.ArgumentList.Add("--asr-chunk-seconds");
        startInfo.ArgumentList.Add(Math.Max(30, _settings.ChunkSeconds).ToString(CultureInfo.InvariantCulture));
        startInfo.ArgumentList.Add("--max-speakers");
        startInfo.ArgumentList.Add("8");

        var cacheRoot = ParakeetRuntimeLocator.ModelCacheRootForPython(_sessionPythonPath);
        if (!string.IsNullOrWhiteSpace(cacheRoot))
        {
            Directory.CreateDirectory(cacheRoot);
            startInfo.Environment["HF_HOME"] = Path.Combine(cacheRoot, "huggingface");
            startInfo.Environment["NEMO_HOME"] = Path.Combine(cacheRoot, "nemo");
        }
        startInfo.Environment["PYTHONUNBUFFERED"] = "1";
        startInfo.Environment["PYTORCH_CUDA_ALLOC_CONF"] = "expandable_segments:True";
        startInfo.Environment["OMP_NUM_THREADS"] = "4";
        startInfo.Environment["MKL_NUM_THREADS"] = "4";
        startInfo.Environment["OPENBLAS_NUM_THREADS"] = "4";

        var cancellationToken = _recordingCancellation?.Token ?? CancellationToken.None;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("Could not start diarization process.");
            process.PriorityClass = ProcessPriorityClass.BelowNormal;
            var stdoutTask = ReadProcessLinesAsync(process.StandardOutput, HandleDiarizationOutput);
            var stderrTask = ReadProcessLinesAsync(process.StandardError, AppendLog);
            try
            {
                await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
                await process.WaitForExitAsync().ConfigureAwait(false);
                await Task.WhenAll(stdoutTask, stderrTask).ConfigureAwait(false);
                await Task.Run(() =>
                {
                    if (Directory.Exists(workDir))
                    {
                        Directory.Delete(workDir, recursive: true);
                    }
                }).ConfigureAwait(false);
                throw;
            }
            await Task.WhenAll(stdoutTask, stderrTask).ConfigureAwait(false);

            if (process.ExitCode == 0 && File.Exists(outputPath))
            {
                AppendLog($"Diarized transcript saved to {outputPath}");
                _ = Dispatcher.BeginInvoke(UpdateCurrentFileButtons);
            }
            else
            {
                AppendLog($"Diarization finished with exit code {process.ExitCode}.");
            }
        }
        catch (OperationCanceledException)
        {
            AppendLog("Speaker diarization cancelled. Meeting audio and the live transcript are saved.");
        }
        catch (Exception ex)
        {
            AppendLog($"Diarization failed: {ex.Message}");
        }
    }

    private void HandleDiarizationOutput(string line)
    {
        const string prefix = "MEETING_PROGRESS ";
        if (!line.StartsWith(prefix, StringComparison.Ordinal))
        {
            AppendLog(line);
            return;
        }

        string stage;
        try
        {
            using var document = JsonDocument.Parse(line[prefix.Length..]);
            stage = document.RootElement.GetProperty("stage").GetString() ?? "Speaker diarization";
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException)
        {
            AppendLog(line);
            return;
        }
        _ = Dispatcher.BeginInvoke(() =>
        {
            if (_isFinishing && _recordingCancellation?.IsCancellationRequested != true)
            {
                SetProcessingStage(stage);
            }
        });
    }

    private void OpenCurrentFolderButton_Click(object sender, RoutedEventArgs e) =>
        OpenPath(_sessionDirectory);

    private void OpenCurrentTranscriptButton_Click(object sender, RoutedEventArgs e) =>
        OpenPath(_transcriptPath);

    private void OpenCurrentDiarizedButton_Click(object sender, RoutedEventArgs e) =>
        OpenPath(string.IsNullOrWhiteSpace(_sessionDirectory) ? null : Path.Combine(_sessionDirectory, "transcript-diarized.txt"));

    private void OpenCurrentComputerAudioButton_Click(object sender, RoutedEventArgs e) =>
        OpenPath(FindNewestFile(_sessionDirectory, "computer-audio*.mp3"));

    private void OpenCurrentMicAudioButton_Click(object sender, RoutedEventArgs e) =>
        OpenPath(FindNewestFile(_sessionDirectory, "microphone-audio*.mp3"));

    private void RefreshMeetingsButton_Click(object sender, RoutedEventArgs e) =>
        RefreshMeetingsList();

    private void PreviousMeetingsListBox_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
        UpdateSelectedMeetingButtons();

    private void OpenSelectedFolderButton_Click(object sender, RoutedEventArgs e) =>
        OpenPath(SelectedMeeting?.DirectoryPath);

    private void OpenSelectedTranscriptButton_Click(object sender, RoutedEventArgs e) =>
        OpenPath(SelectedMeeting?.TranscriptPath);

    private void OpenSelectedDiarizedButton_Click(object sender, RoutedEventArgs e) =>
        OpenPath(SelectedMeeting?.DiarizedTranscriptPath);

    private void OpenSelectedAudioButton_Click(object sender, RoutedEventArgs e) =>
        OpenPath(SelectedMeeting?.PrimaryAudioPath);

    private async void ProcessSelectedMeetingButton_Click(object sender, RoutedEventArgs e)
    {
        var item = SelectedMeeting;
        if (item is null || _isRecording || _isStarting || _isFinishing)
        {
            return;
        }

        _processingExistingMeeting = true;
        _sessionPythonPath = _settings.ParakeetPythonPath;
        _sessionModel = _settings.ParakeetModel;
        _sessionDirectory = item.DirectoryPath;
        _transcriptPath = item.TranscriptPath;
        _segmentsPath = Path.Combine(item.DirectoryPath, "transcript-segments.jsonl");
        _recordingCancellation = new CancellationTokenSource();
        _stopTask = FinishRecordingAsync();
        try
        {
            await _stopTask;
        }
        finally
        {
            _processingExistingMeeting = false;
        }
    }

    private MeetingListItem? SelectedMeeting => PreviousMeetingsListBox.SelectedItem as MeetingListItem;

    private void UpdateCurrentFileButtons()
    {
        if (DateTimeOffset.Now - _lastFileRefresh < TimeSpan.FromSeconds(1))
        {
            return;
        }
        _lastFileRefresh = DateTimeOffset.Now;
        var sessionExists = !string.IsNullOrWhiteSpace(_sessionDirectory) && Directory.Exists(_sessionDirectory);
        OpenCurrentFolderButton.IsEnabled = sessionExists;
        OpenCurrentTranscriptButton.IsEnabled = File.Exists(_transcriptPath);
        OpenCurrentDiarizedButton.IsEnabled = File.Exists(sessionExists ? Path.Combine(_sessionDirectory!, "transcript-diarized.txt") : "");
        OpenCurrentComputerAudioButton.IsEnabled = !string.IsNullOrWhiteSpace(FindNewestFile(_sessionDirectory, "computer-audio*.mp3"));
        OpenCurrentMicAudioButton.IsEnabled = !string.IsNullOrWhiteSpace(FindNewestFile(_sessionDirectory, "microphone-audio*.mp3"));
    }

    private async void RefreshMeetingsList()
    {
        var version = ++_historyRefreshVersion;
        var selectedPath = SelectedMeeting?.DirectoryPath;
        var outputRoot = string.IsNullOrWhiteSpace(OutputFolderTextBox.Text) ? _settings.OutputFolder : OutputFolderTextBox.Text.Trim();
        var meetings = new List<MeetingListItem>();

        try
        {
            meetings = await Task.Run(() =>
            {
                if (!Directory.Exists(outputRoot))
                {
                    return new List<MeetingListItem>();
                }

                return Directory.EnumerateDirectories(outputRoot)
                    .Select(ReadMeetingListItem)
                    .OfType<MeetingListItem>()
                    .OrderByDescending(item => item.StartedAt)
                    .Take(100)
                    .ToList();
            });
        }
        catch (Exception ex)
        {
            AppendLog($"Could not refresh meeting history: {ex.Message}");
            return;
        }
        await Dispatcher.InvokeAsync(() =>
        {
            if (version != _historyRefreshVersion)
            {
                return;
            }

            PreviousMeetingsListBox.ItemsSource = meetings;
            if (!string.IsNullOrWhiteSpace(selectedPath))
            {
                PreviousMeetingsListBox.SelectedItem = PreviousMeetingsListBox.Items
                    .OfType<MeetingListItem>()
                    .FirstOrDefault(item => string.Equals(item.DirectoryPath, selectedPath, StringComparison.OrdinalIgnoreCase));
            }
            UpdateSelectedMeetingButtons();
        });
    }

    private MeetingListItem? ReadMeetingListItem(string directory)
    {
        var transcriptPath = ExistingPath(Path.Combine(directory, "transcript.txt"));
        var diarizedPath = ExistingPath(Path.Combine(directory, "transcript-diarized.txt"));
        var primaryAudio = FindNewestFile(directory, "computer-audio*.mp3") ?? FindNewestFile(directory, "microphone-audio*.mp3");
        if (transcriptPath is null && diarizedPath is null && primaryAudio is null)
        {
            return null;
        }

        var name = "";
        var startedAt = Directory.GetCreationTime(directory);
        var infoPath = Path.Combine(directory, "meeting-info.json");
        if (File.Exists(infoPath))
        {
            try
            {
                using var document = JsonDocument.Parse(File.ReadAllText(infoPath));
                var root = document.RootElement;
                if (root.TryGetProperty("name", out var nameElement))
                {
                    name = nameElement.GetString() ?? "";
                }

                if (root.TryGetProperty("startedAt", out var startedElement) &&
                    DateTimeOffset.TryParse(startedElement.GetString(), out var parsedStarted))
                {
                    startedAt = parsedStarted.LocalDateTime;
                }
            }
            catch
            {
                // A corrupt metadata file should not hide the meeting outputs.
            }
        }
        else
        {
            var folderName = Path.GetFileName(directory);
            if (DateTime.TryParseExact(
                    folderName.Length >= 19 ? folderName[..19] : folderName,
                    "yyyy-MM-dd_HH-mm-ss",
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeLocal,
                    out var parsedFolderTime))
            {
                startedAt = parsedFolderTime;
            }
        }

        var label = string.IsNullOrWhiteSpace(name)
            ? Path.GetFileName(directory)
            : $"{startedAt:MMM d, h:mm tt} - {name}";

        return new MeetingListItem(label, directory, startedAt, transcriptPath, diarizedPath, primaryAudio);
    }

    private void UpdateSelectedMeetingButtons()
    {
        var item = SelectedMeeting;
        OpenSelectedFolderButton.IsEnabled = Directory.Exists(item?.DirectoryPath ?? "");
        OpenSelectedTranscriptButton.IsEnabled = File.Exists(item?.TranscriptPath ?? "");
        OpenSelectedDiarizedButton.IsEnabled = File.Exists(item?.DiarizedTranscriptPath ?? "");
        OpenSelectedAudioButton.IsEnabled = File.Exists(item?.PrimaryAudioPath ?? "");
        ProcessSelectedMeetingButton.IsEnabled = !_isRecording && !_isStarting && !_isFinishing &&
            File.Exists(item is null ? "" : Path.Combine(item.DirectoryPath, "computer-audio.mp3"));
    }

    private void OpenPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            AppendLog("Nothing to open yet.");
            return;
        }

        if (!File.Exists(path) && !Directory.Exists(path))
        {
            AppendLog($"File is not available yet: {path}");
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = path,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            AppendLog($"Could not open {path}: {ex.Message}");
        }
    }

    private void WriteMeetingInfo(string status)
    {
        if (string.IsNullOrWhiteSpace(_sessionDirectory) || !Directory.Exists(_sessionDirectory))
        {
            return;
        }

        try
        {
            var info = new
            {
                name = _settings.MeetingName,
                startedAt = _startedAt,
                updatedAt = DateTimeOffset.Now,
                status,
                chunkSeconds = _settings.ChunkSeconds,
                overlapSeconds = _settings.ChunkOverlapSeconds,
                microphone = _settings.IncludeMicrophone
            };
            File.WriteAllText(
                Path.Combine(_sessionDirectory, "meeting-info.json"),
                JsonSerializer.Serialize(info, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex)
        {
            AppendLog($"Could not write meeting metadata: {ex.Message}");
        }
    }

    private static string? ExistingPath(string path) =>
        File.Exists(path) || Directory.Exists(path) ? path : null;

    private static string? FindNewestFile(string? directory, string pattern)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
        {
            return null;
        }

        return Directory
            .EnumerateFiles(directory, pattern)
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .FirstOrDefault();
    }

    private static async Task ReadProcessLinesAsync(StreamReader reader, Action<string> log)
    {
        while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
        {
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

        _logMessages.Enqueue($"[{DateTimeOffset.Now:HH:mm:ss}] {message}");
    }

    private void DrainLogMessages()
    {
        var lines = new List<string>();
        while (lines.Count < 200 && _logMessages.TryDequeue(out var message))
        {
            lines.Add(message);
        }
        if (lines.Count == 0)
        {
            return;
        }
        LogTextBox.AppendText(string.Join(Environment.NewLine, lines) + Environment.NewLine);
        if (LogTextBox.LineCount > 300)
        {
            var cutAt = LogTextBox.GetCharacterIndexFromLineIndex(LogTextBox.LineCount - 200);
            LogTextBox.Text = LogTextBox.Text[cutAt..];
        }
        LogTextBox.ScrollToEnd();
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

    private sealed class MeetingListItem(
        string displayName,
        string directoryPath,
        DateTime startedAt,
        string? transcriptPath,
        string? diarizedTranscriptPath,
        string? primaryAudioPath)
    {
        public string DisplayName { get; } = displayName;

        public string DirectoryPath { get; } = directoryPath;

        public DateTime StartedAt { get; } = startedAt;

        public string? TranscriptPath { get; } = transcriptPath;

        public string? DiarizedTranscriptPath { get; } = diarizedTranscriptPath;

        public string? PrimaryAudioPath { get; } = primaryAudioPath;

        public override string ToString() => DisplayName;
    }
}
