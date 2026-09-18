using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using ZoomMeetingTranscriber;

internal static class WpfVerification
{
    public static int Run(string[] args)
    {
        var app = new Application();
        var window = new MainWindow();
        var outcome = 1;
        window.Loaded += async (_, _) =>
        {
            var heartbeat = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
            var ticks = 0;
            var lastTick = Stopwatch.GetTimestamp();
            var worstDelay = TimeSpan.Zero;
            heartbeat.Tick += (_, _) =>
            {
                var delay = Stopwatch.GetElapsedTime(lastTick);
                if (delay > worstDelay) worstDelay = delay;
                lastTick = Stopwatch.GetTimestamp();
                ticks++;
            };
            heartbeat.Start();
            try
            {
                var list = (ListBox)window.FindName("PreviousMeetingsListBox");
                var requestedDirectory = args[Array.IndexOf(args, "--ui") + 1];
                var timer = Stopwatch.StartNew();
                object? meeting = null;
                while (timer.Elapsed < TimeSpan.FromSeconds(10))
                {
                    meeting = list.Items.Cast<object>().FirstOrDefault(item =>
                        string.Equals(item.GetType().GetProperty("DirectoryPath")?.GetValue(item) as string,
                            requestedDirectory, StringComparison.OrdinalIgnoreCase));
                    if (meeting is not null) break;
                    await Task.Delay(100);
                }
                if (meeting is null) throw new InvalidOperationException("Test meeting is missing from history");
                list.SelectedItem = meeting;
                var process = (Button)window.FindName("ProcessSelectedMeetingButton");
                if (!process.IsEnabled) throw new InvalidOperationException("Process speakers command is disabled while idle");
                var transcriptPath = Path.Combine(requestedDirectory, "transcript-diarized.txt");
                var previousWrite = File.Exists(transcriptPath) ? File.GetLastWriteTimeUtc(transcriptPath) : DateTime.MinValue;
                process.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                var panel = (Grid)window.FindName("ProcessingPanel");
                if (panel.Visibility != Visibility.Visible) throw new InvalidOperationException("Processing has no visible progress panel");
                await Task.Delay(1500);
                var text = (TextBlock)window.FindName("ProcessingTextBlock");
                Console.WriteLine("PROGRESS: " + text.Text);
                var outputFolder = Path.Combine(Environment.CurrentDirectory, "probe");
                Directory.CreateDirectory(outputFolder);
                SaveScreenshot(window, Path.Combine(outputFolder, args.Contains("--cancel") ? "progress-cancel-proof.png" : "progress-proof.png"));
                var settings = (Expander)window.FindName("SettingsExpander");
                settings.IsExpanded = true;
                window.UpdateLayout();
                SaveScreenshot(window, Path.Combine(outputFolder, "input-settings-proof.png"));
                settings.IsExpanded = false;
                if (args.Contains("--cancel"))
                {
                    ((Button)window.FindName("CancelProcessingButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                }
                timer.Restart();
                var lastStage = text.Text;
                while (panel.Visibility == Visibility.Visible && timer.Elapsed < TimeSpan.FromMinutes(10))
                {
                    await Task.Delay(100);
                    var stage = text.Text.Split(" (")[0];
                    if (stage != lastStage)
                    {
                        Console.WriteLine("PROGRESS: " + text.Text);
                        lastStage = stage;
                    }
                }
                if (panel.Visibility == Visibility.Visible) throw new TimeoutException("Processing never finished");
                if (ticks < 15 || worstDelay > TimeSpan.FromSeconds(1))
                    throw new InvalidOperationException($"UI stalled: {ticks} ticks, worst delay {worstDelay.TotalMilliseconds:0}ms");
                var log = ((TextBox)window.FindName("LogTextBox")).Text;
                if (!args.Contains("--cancel") && (!File.Exists(transcriptPath) || File.GetLastWriteTimeUtc(transcriptPath) <= previousWrite))
                    throw new InvalidOperationException("Processing did not produce a diarized transcript: " + log);
                if (Directory.Exists(Path.Combine(requestedDirectory, "diarization-work")))
                    throw new InvalidOperationException("Temporary diarization WAV was not cleaned up");
                Console.WriteLine($"PASS: progress panel, history access, {ticks} UI heartbeats; longest delay {worstDelay.TotalMilliseconds:0}ms; cancellation={args.Contains("--cancel")}");
                outcome = 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(ex);
            }
            finally
            {
                heartbeat.Stop();
                window.Close();
            }
        };
        app.Run(window);
        return outcome;
    }

    private static void SaveScreenshot(Window window, string path)
    {
        var bitmap = new RenderTargetBitmap((int)window.ActualWidth, (int)window.ActualHeight, 96, 96,
            System.Windows.Media.PixelFormats.Pbgra32);
        bitmap.Render(window);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(path);
        encoder.Save(stream);
    }
}
