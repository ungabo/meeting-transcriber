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
            foreach (var project in LocalProjectDirectories(codexRoot))
            {
                var candidate = Path.Combine(project, "parakeet-runtime", "Scripts", "python.exe");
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

    internal static IEnumerable<string> LocalProjectDirectories(string codexRoot)
    {
        var options = new EnumerationOptions
        {
            IgnoreInaccessible = true,
            RecurseSubdirectories = false,
            AttributesToSkip = FileAttributes.ReparsePoint
        };

        foreach (var folder in Directory.EnumerateDirectories(codexRoot, "*", options))
        {
            yield return folder;
            if (DateOnly.TryParseExact(Path.GetFileName(folder), "yyyy-MM-dd", out _))
            {
                foreach (var project in Directory.EnumerateDirectories(folder, "*", options))
                {
                    yield return project;
                }
            }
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
