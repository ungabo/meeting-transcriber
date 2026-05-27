using System.IO;
using System.Text.Json;
using NAudio.Wave;

namespace ZoomMeetingTranscriber;

public static class AudioProbe
{
    public static async Task RunLoopbackProbeAsync(TimeSpan duration, string outputDirectory, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(outputDirectory);
        var wavPath = Path.Combine(outputDirectory, "loopback-probe.wav");
        var jsonPath = Path.Combine(outputDirectory, "loopback-probe.json");

        using var capture = new WasapiLoopbackCapture();
        await using var writer = new WaveFileWriter(wavPath, capture.WaveFormat);
        var stopCompletion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sumSquares = 0.0;
        var sampleCount = 0L;
        var peak = 0.0;
        var bytes = 0L;

        capture.DataAvailable += (_, args) =>
        {
            writer.Write(args.Buffer, 0, args.BytesRecorded);
            writer.Flush();

            var stats = AudioSampleStats.FromBuffer(args.Buffer, 0, args.BytesRecorded, capture.WaveFormat);
            sumSquares += stats.SumSquares;
            sampleCount += stats.SampleCount;
            peak = Math.Max(peak, stats.Peak);
            bytes += args.BytesRecorded;
        };

        capture.RecordingStopped += (_, _) => stopCompletion.TrySetResult();
        capture.StartRecording();
        await Task.Delay(duration, cancellationToken).ConfigureAwait(false);
        capture.StopRecording();
        await stopCompletion.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);

        var rms = sampleCount == 0 ? 0 : Math.Sqrt(sumSquares / sampleCount);
        var result = new
        {
            wavPath,
            durationSeconds = duration.TotalSeconds,
            bytes,
            format = new
            {
                capture.WaveFormat.Encoding,
                capture.WaveFormat.SampleRate,
                capture.WaveFormat.Channels,
                capture.WaveFormat.BitsPerSample,
                capture.WaveFormat.AverageBytesPerSecond
            },
            rms,
            peak,
            likelyConversationDetected = rms >= 0.0035 || peak >= 0.04
        };

        await File.WriteAllTextAsync(jsonPath, JsonSerializer.Serialize(result, new JsonSerializerOptions
        {
            WriteIndented = true
        }), cancellationToken).ConfigureAwait(false);
    }
}
