using System.IO;
using System.Text.Json;

namespace ZoomMeetingTranscriber;

public sealed class AppSettings
{
    public string ParakeetPythonPath { get; set; } = ParakeetRuntimeLocator.FindDefaultPython() ?? "";

    public string ParakeetModel { get; set; } = "nvidia/parakeet-tdt-0.6b-v3";

    public double ChunkSeconds { get; set; } = 15;

    public double ChunkOverlapSeconds { get; set; } = 1.5;

    public bool IncludeMicrophone { get; set; }

    public double SilenceRmsThreshold { get; set; } = 0.0035;

    public string OutputFolder { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
        "Zoom Meeting Transcripts");
}

public static class SettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    public static string SettingsPath =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "ZoomMeetingTranscriber",
            "settings.json");

    public static AppSettings Load()
    {
        try
        {
            if (!File.Exists(SettingsPath))
            {
                return new AppSettings();
            }

            var json = File.ReadAllText(SettingsPath);
            var settings = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions) ?? new AppSettings();
            if (string.IsNullOrWhiteSpace(settings.ParakeetPythonPath))
            {
                settings.ParakeetPythonPath = ParakeetRuntimeLocator.FindDefaultPython() ?? "";
            }

            if (string.IsNullOrWhiteSpace(settings.OutputFolder))
            {
                settings.OutputFolder = new AppSettings().OutputFolder;
            }

            if (string.IsNullOrWhiteSpace(settings.ParakeetModel))
            {
                settings.ParakeetModel = "nvidia/parakeet-tdt-0.6b-v3";
            }

            if (settings.ChunkSeconds < 5)
            {
                settings.ChunkSeconds = 15;
            }

            if (settings.ChunkOverlapSeconds < 0)
            {
                settings.ChunkOverlapSeconds = 1.5;
            }

            return settings;
        }
        catch
        {
            return new AppSettings();
        }
    }

    public static void Save(AppSettings settings)
    {
        var directory = Path.GetDirectoryName(SettingsPath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        File.WriteAllText(SettingsPath, JsonSerializer.Serialize(settings, JsonOptions));
    }
}
