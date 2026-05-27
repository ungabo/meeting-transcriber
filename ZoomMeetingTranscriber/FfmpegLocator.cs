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

        var codexFfmpeg = FindUnderCodex();
        if (IsUsable(codexFfmpeg))
        {
            return codexFfmpeg;
        }

        return FindOnPath();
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
            return Directory
                .EnumerateFiles(codexRoot, "ffmpeg.exe", SearchOption.AllDirectories)
                .OrderByDescending(path => path.Contains($"{Path.DirectorySeparatorChar}tools{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
                .FirstOrDefault();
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
