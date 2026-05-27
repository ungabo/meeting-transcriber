using System.IO;
using System.Windows;

namespace ZoomMeetingTranscriber;

/// <summary>
/// Interaction logic for App.xaml
/// </summary>
public partial class App : Application
{
    protected override async void OnStartup(StartupEventArgs e)
    {
        if (e.Args.Length > 0 && string.Equals(e.Args[0], "--probe-audio", StringComparison.OrdinalIgnoreCase))
        {
            var seconds = 8.0;
            if (e.Args.Length > 1 && double.TryParse(e.Args[1], out var parsed))
            {
                seconds = Math.Clamp(parsed, 1, 60);
            }

            var outputDirectory = e.Args.Length > 2
                ? e.Args[2]
                : Path.Combine(Environment.CurrentDirectory, "audio-probe");

            try
            {
                await AudioProbe.RunLoopbackProbeAsync(TimeSpan.FromSeconds(seconds), outputDirectory, CancellationToken.None);
                Shutdown(0);
            }
            catch
            {
                Shutdown(1);
            }

            return;
        }

        base.OnStartup(e);
    }
}
