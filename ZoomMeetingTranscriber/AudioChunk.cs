namespace ZoomMeetingTranscriber;

public sealed record AudioChunk(
    string Id,
    string SourceName,
    string SourceKind,
    string FilePath,
    TimeSpan StartOffset,
    TimeSpan Duration,
    double Rms,
    double Peak);

public sealed class AudioLevelEventArgs : EventArgs
{
    public AudioLevelEventArgs(string sourceKind, double rms, double peak)
    {
        SourceKind = sourceKind;
        Rms = rms;
        Peak = peak;
    }

    public string SourceKind { get; }

    public double Rms { get; }

    public double Peak { get; }
}
