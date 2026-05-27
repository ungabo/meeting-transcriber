using System.IO;

namespace ZoomMeetingTranscriber;

public static class ParakeetRuntimeLocator
{
    public static string? FindDefaultPython()
    {
        var configured = Environment.GetEnvironmentVariable("PARAKEET_PYTHON");
        if (IsUsable(configured))
        {
            return configured;
        }

        var documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        var codexRoot = Path.Combine(documents, "Codex");
        if (!Directory.Exists(codexRoot))
        {
            return null;
        }

        try
        {
            return Directory
                .EnumerateFiles(codexRoot, "python.exe", SearchOption.AllDirectories)
                .FirstOrDefault(path =>
                    path.Contains($"{Path.DirectorySeparatorChar}parakeet-runtime{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase) &&
                    path.Contains($"{Path.DirectorySeparatorChar}Scripts{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase));
        }
        catch
        {
            return null;
        }
    }

    public static string? ModelCacheRootForPython(string pythonPath)
    {
        try
        {
            var scriptsDirectory = Directory.GetParent(pythonPath);
            var runtimeDirectory = scriptsDirectory?.Parent;
            if (runtimeDirectory is null)
            {
                return null;
            }

            return Path.Combine(runtimeDirectory.FullName, "model-cache");
        }
        catch
        {
            return null;
        }
    }

    private static bool IsUsable(string? path) =>
        !string.IsNullOrWhiteSpace(path) && File.Exists(path);
}
