using System.Diagnostics;
using System.IO;
using NAudio.Wave;

namespace ZoomMeetingTranscriber;

public sealed class Mp3ArchiveWriter : IDisposable
{
    private readonly Process _process;
    private readonly Stream _input;
    private bool _disposed;

    public Mp3ArchiveWriter(string ffmpegPath, string outputPath, WaveFormat inputFormat)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(outputPath) ?? ".");

        var startInfo = new ProcessStartInfo
        {
            FileName = ffmpegPath,
            RedirectStandardInput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        startInfo.ArgumentList.Add("-hide_banner");
        startInfo.ArgumentList.Add("-loglevel");
        startInfo.ArgumentList.Add("error");
        startInfo.ArgumentList.Add("-f");
        startInfo.ArgumentList.Add(FfmpegInputFormat(inputFormat));
        startInfo.ArgumentList.Add("-ar");
        startInfo.ArgumentList.Add(inputFormat.SampleRate.ToString());
        startInfo.ArgumentList.Add("-ac");
        startInfo.ArgumentList.Add(inputFormat.Channels.ToString());
        startInfo.ArgumentList.Add("-i");
        startInfo.ArgumentList.Add("pipe:0");
        startInfo.ArgumentList.Add("-vn");
        startInfo.ArgumentList.Add("-ac");
        startInfo.ArgumentList.Add("1");
        startInfo.ArgumentList.Add("-ar");
        startInfo.ArgumentList.Add("16000");
        startInfo.ArgumentList.Add("-b:a");
        startInfo.ArgumentList.Add("32k");
        startInfo.ArgumentList.Add("-y");
        startInfo.ArgumentList.Add(outputPath);

        _process = Process.Start(startInfo) ?? throw new InvalidOperationException("Could not start FFmpeg for MP3 recording.");
        _ = Task.Run(() => DrainErrorsAsync(_process));
        _input = _process.StandardInput.BaseStream;
    }

    public void Write(byte[] buffer, int offset, int count)
    {
        if (_disposed || count <= 0)
        {
            return;
        }

        _input.Write(buffer, offset, count);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        try
        {
            _input.Flush();
            _input.Dispose();
        }
        catch
        {
            // FFmpeg may already be gone if recording was interrupted.
        }

        try
        {
            if (!_process.WaitForExit(15000))
            {
                _process.Kill(entireProcessTree: true);
            }
        }
        finally
        {
            _process.Dispose();
        }
    }

    private static string FfmpegInputFormat(WaveFormat format)
    {
        if (format.Encoding == WaveFormatEncoding.IeeeFloat && format.BitsPerSample == 32)
        {
            return "f32le";
        }

        if (format.Encoding == WaveFormatEncoding.Pcm)
        {
            return format.BitsPerSample switch
            {
                16 => "s16le",
                24 => "s24le",
                32 => "s32le",
                _ => throw new NotSupportedException($"Unsupported PCM bit depth: {format.BitsPerSample}.")
            };
        }

        throw new NotSupportedException($"Unsupported capture format for MP3 recording: {format.Encoding} {format.BitsPerSample}-bit.");
    }

    private static async Task DrainErrorsAsync(Process process)
    {
        try
        {
            while (!process.StandardError.EndOfStream)
            {
                await process.StandardError.ReadLineAsync().ConfigureAwait(false);
            }
        }
        catch
        {
            // FFmpeg diagnostics are intentionally drained to avoid blocking the process.
        }
    }
}
