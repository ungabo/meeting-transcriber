using System.IO;

namespace ZoomMeetingTranscriber;

public static class FfmpegLocator
{
    public static string? FindFfmpeg()
    {
        var configured = Environment.GetEnvironmentVariable("FFMPEG_PATH");
        if (IsUsable(configured))
        {
            return configured;
        }

        var besideApp = Path.Combine(AppContext.BaseDirectory, "ffmpeg.exe");
        if (IsUsable(besideApp))
        {
            return besideApp;
        }

        var onPath = FindOnPath();
        if (IsUsable(onPath))
        {
            return onPath;
        }

        return FindUnderCodex();
    }

    private static string? FindUnderCodex()
    {
        var documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        var codexRoot = Path.Combine(documents, "Codex");
        if (!Directory.Exists(codexRoot))
        {
            return null;
        }

        try
        {
            foreach (var project in ParakeetRuntimeLocator.LocalProjectDirectories(codexRoot))
            {
                var candidate = Path.Combine(project, "tools", "ffmpeg.exe");
                if (IsUsable(candidate))
                {
                    return candidate;
                }
            }

            return null;
        }
        catch
        {
            return null;
        }
    }

    private static string? FindOnPath()
    {
        var pathValue = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var directory in pathValue.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var candidate = Path.Combine(directory, "ffmpeg.exe");
            if (IsUsable(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    private static bool IsUsable(string? path) =>
        !string.IsNullOrWhiteSpace(path) && File.Exists(path);
}
