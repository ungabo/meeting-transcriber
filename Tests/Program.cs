using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using ZoomMeetingTranscriber;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args) => args.Contains("--ui")
        ? WpfVerification.Run(args)
        : RunAsync(args).GetAwaiter().GetResult();

    private static async Task<int> RunAsync(string[] args)
    {
        try
        {
            var timer = Stopwatch.StartNew();
            var ffmpeg = FfmpegLocator.FindFfmpeg();
            Require(ffmpeg is not null, "FFmpeg discovery failed");
            Require(timer.Elapsed < TimeSpan.FromSeconds(3), "FFmpeg discovery is scanning too slowly");
            Console.WriteLine($"PASS: FFmpeg discovery in {timer.ElapsedMilliseconds}ms");

            var directory = Path.Combine(Path.GetTempPath(), "meeting-transcriber-tests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            try
            {
                await TestRecorder(directory);
                if (args.Contains("--hardware"))
                {
                    await TestHardware(directory);
                }
            }
            finally
            {
                Directory.Delete(directory, recursive: true);
            }
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            return 1;
        }
    }

    private static async Task TestRecorder(string directory)
    {
        var chunks = new List<AudioChunk>();
        var levels = 0;
        var first = new AudioChunkRecorder("You / Microphone", "microphone", () => new FakeCapture(),
            directory, 5, 1, TimeSpan.FromSeconds(12));
        first.ChunkReady += (_, chunk) => chunks.Add(chunk);
        first.LevelChanged += (_, _) => Interlocked.Increment(ref levels);
        first.Start();
        await Task.Delay(200);
        await Task.Run(() => first.SetPaused(true)).WaitAsync(TimeSpan.FromSeconds(3));
        var levelCount = levels;
        await Task.Delay(150);
        Require(levels > levelCount, "Paused capture stopped monitoring levels");
        await Task.Run(() => first.SetPaused(false)).WaitAsync(TimeSpan.FromSeconds(3));
        first.UpdateChunkSettings(8, 1.5);
        await Task.Delay(200);
        await Task.Run(first.Dispose).WaitAsync(TimeSpan.FromSeconds(8));
        Require(!first.IsRunning, "Disposed recorder still marked running");
        Require(chunks.Count > 0 && chunks[0].StartOffset >= TimeSpan.FromSeconds(12), "Input switch lost its time offset");

        using var second = new AudioChunkRecorder("You / Microphone", "microphone", () => new FakeCapture(),
            directory, 5, 1, TimeSpan.FromSeconds(30));
        second.ChunkReady += (_, chunk) => chunks.Add(chunk);
        second.Start();
        await Task.Delay(200);
        await Task.Run(second.Dispose).WaitAsync(TimeSpan.FromSeconds(8));
        Require(chunks.Select(chunk => chunk.Id).Distinct().Count() == chunks.Count, "Input switch reused a chunk ID");
        Require(Directory.GetFiles(directory, "microphone-audio*.mp3").Length == 2, "Input switch overwrote an archive");
        Console.WriteLine("PASS: live settings, pause monitoring, joined shutdown, unique chunk IDs and offsets");
    }

    private static async Task TestHardware(string directory)
    {
        var choices = MicrophoneDevices.List();
        foreach (var choice in choices)
        {
            Console.WriteLine("INPUT: " + choice.Name);
        }
        using var defaultDevice = MicrophoneDevices.Resolve("");
        Console.WriteLine("AUTOMATIC: " + defaultDevice.FriendlyName);
        var chunks = new ConcurrentQueue<AudioChunk>();
        var micLevels = 0;
        using var session = new RecordingSession(directory, 5, 1, true);
        session.ChunkReady += (_, chunk) => chunks.Enqueue(chunk);
        session.LevelChanged += (_, level) =>
        {
            if (level.SourceKind == "microphone") Interlocked.Increment(ref micLevels);
        };
        session.Message += (_, message) => Console.WriteLine("STATUS: " + message);
        await Task.Run(session.Start).WaitAsync(TimeSpan.FromSeconds(10));
        await Task.Delay(1600);
        Require(micLevels > 0, "Real WASAPI microphone supplied no audio buffers");
        await Task.Run(() => session.UpdateSettings(5, 1, true, "missing-device-test"));
        await Task.Delay(300);
        Require(session.IncludeMicrophone, "Disconnected input permanently disabled microphone preference");
        await Task.Run(() => session.UpdateSettings(5, 1, true, defaultDevice.ID));
        await Task.Delay(1600);
        await Task.Run(() => session.SetPaused(true)).WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(200);
        await Task.Run(() => session.SetPaused(false)).WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(1200);
        await Task.Run(session.Dispose).WaitAsync(TimeSpan.FromSeconds(10));
        Require(chunks.Any(chunk => chunk.SourceKind == "microphone" && chunk.SourceName == "You / Microphone"),
            "Microphone chunk is missing or incorrectly labeled");
        Require(chunks.Select(chunk => chunk.Id).Distinct().Count() == chunks.Count, "Recovery reused chunk IDs");
        Require(Directory.GetFiles(directory, "computer-audio*.mp3").Length == 1, "Input recovery restarted computer recording");
        Console.WriteLine($"PASS: hardware buffers ({micLevels}), unavailable input and recovery without restarting computer capture");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class FakeCapture : IWaveIn
    {
        private readonly CancellationTokenSource _cancellation = new();
        private Task? _task;
        public WaveFormat WaveFormat { get; set; } = new WaveFormat(16000, 1);
        public event EventHandler<WaveInEventArgs>? DataAvailable;
        public event EventHandler<StoppedEventArgs>? RecordingStopped;

        public void StartRecording()
        {
            _task = Task.Run(async () =>
            {
                try
                {
                    var buffer = new byte[16000 * 2];
                    while (!_cancellation.IsCancellationRequested)
                    {
                        DataAvailable?.Invoke(this, new WaveInEventArgs(buffer, buffer.Length));
                        await Task.Delay(25, _cancellation.Token);
                    }
                }
                catch (OperationCanceledException) { }
                finally
                {
                    RecordingStopped?.Invoke(this, new StoppedEventArgs());
                }
            });
        }

        public void StopRecording() => _cancellation.Cancel();

        public void Dispose()
        {
            StopRecording();
            _task?.GetAwaiter().GetResult();
        }
    }
}
