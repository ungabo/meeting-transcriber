using NAudio.Wave;

namespace ZoomMeetingTranscriber;

public readonly struct AudioSampleStats
{
    public AudioSampleStats(double sumSquares, long sampleCount, double peak)
    {
        SumSquares = sumSquares;
        SampleCount = sampleCount;
        Peak = peak;
    }

    public double SumSquares { get; }

    public long SampleCount { get; }

    public double Peak { get; }

    public double Rms => SampleCount == 0 ? 0 : Math.Sqrt(SumSquares / SampleCount);

    public static AudioSampleStats FromBuffer(byte[] buffer, int offset, int count, WaveFormat format)
    {
        if (count <= 0)
        {
            return new AudioSampleStats(0, 0, 0);
        }

        if (format.Encoding == WaveFormatEncoding.IeeeFloat && format.BitsPerSample == 32)
        {
            return FromFloat32(buffer, offset, count);
        }

        if (format.Encoding == WaveFormatEncoding.Pcm)
        {
            return format.BitsPerSample switch
            {
                16 => FromPcm16(buffer, offset, count),
                24 => FromPcm24(buffer, offset, count),
                32 => FromPcm32(buffer, offset, count),
                _ => new AudioSampleStats(0, 0, 0)
            };
        }

        return new AudioSampleStats(0, 0, 0);
    }

    private static AudioSampleStats FromFloat32(byte[] buffer, int offset, int count)
    {
        var end = offset + count - (count % sizeof(float));
        var sumSquares = 0.0;
        var samples = 0L;
        var peak = 0.0;

        for (var i = offset; i < end; i += sizeof(float))
        {
            var sample = BitConverter.ToSingle(buffer, i);
            var abs = Math.Abs(sample);
            peak = Math.Max(peak, abs);
            sumSquares += sample * sample;
            samples++;
        }

        return new AudioSampleStats(sumSquares, samples, Math.Min(1.0, peak));
    }

    private static AudioSampleStats FromPcm16(byte[] buffer, int offset, int count)
    {
        var end = offset + count - (count % 2);
        var sumSquares = 0.0;
        var samples = 0L;
        var peak = 0.0;

        for (var i = offset; i < end; i += 2)
        {
            var sample = BitConverter.ToInt16(buffer, i) / 32768.0;
            var abs = Math.Abs(sample);
            peak = Math.Max(peak, abs);
            sumSquares += sample * sample;
            samples++;
        }

        return new AudioSampleStats(sumSquares, samples, peak);
    }

    private static AudioSampleStats FromPcm24(byte[] buffer, int offset, int count)
    {
        var end = offset + count - (count % 3);
        var sumSquares = 0.0;
        var samples = 0L;
        var peak = 0.0;

        for (var i = offset; i < end; i += 3)
        {
            var raw = buffer[i] | (buffer[i + 1] << 8) | (buffer[i + 2] << 16);
            if ((raw & 0x800000) != 0)
            {
                raw |= unchecked((int)0xFF000000);
            }

            var sample = raw / 8388608.0;
            var abs = Math.Abs(sample);
            peak = Math.Max(peak, abs);
            sumSquares += sample * sample;
            samples++;
        }

        return new AudioSampleStats(sumSquares, samples, peak);
    }

    private static AudioSampleStats FromPcm32(byte[] buffer, int offset, int count)
    {
        var end = offset + count - (count % 4);
        var sumSquares = 0.0;
        var samples = 0L;
        var peak = 0.0;

        for (var i = offset; i < end; i += 4)
        {
            var sample = BitConverter.ToInt32(buffer, i) / 2147483648.0;
            var abs = Math.Abs(sample);
            peak = Math.Max(peak, abs);
            sumSquares += sample * sample;
            samples++;
        }

        return new AudioSampleStats(sumSquares, samples, peak);
    }
}
