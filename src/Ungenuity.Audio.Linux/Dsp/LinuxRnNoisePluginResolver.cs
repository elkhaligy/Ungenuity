namespace Ungenuity.Audio.Linux.Dsp;

public static class LinuxRnNoisePluginResolver
{
    public const string PluginFileName = "librnnoise_ladspa.so";
    public const string PluginName = "librnnoise_ladspa";
    public const string BundledSystemPluginPath = "/usr/lib/ungenuity/ladspa/librnnoise_ladspa.so";
    public const string LadspaPathEnvironmentVariable = "LADSPA_PATH";

    public static IReadOnlyList<string> GetSearchPaths(
        string? configuredPath = null,
        string? appBaseDirectory = null,
        string? userHomeDirectory = null,
        string? ladspaPathEnvironment = null)
    {
        var paths = new List<string>(10);
        var seen = new HashSet<string>(StringComparer.Ordinal);

        void AddUnique(string candidate)
        {
            if (!string.IsNullOrWhiteSpace(candidate) && seen.Add(candidate))
            {
                paths.Add(candidate);
            }
        }

        if (!string.IsNullOrWhiteSpace(configuredPath))
        {
            AddUnique(configuredPath.Trim());
        }

        string resolvedBaseDir = string.IsNullOrWhiteSpace(appBaseDirectory)
            ? AppContext.BaseDirectory
            : appBaseDirectory.Trim();
        if (!string.IsNullOrWhiteSpace(resolvedBaseDir))
        {
            AddUnique(Path.Combine(resolvedBaseDir, "ladspa", PluginFileName));
        }

        AddUnique(BundledSystemPluginPath);

        string resolvedHome = string.IsNullOrWhiteSpace(userHomeDirectory)
            ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            : userHomeDirectory.Trim();

        string? ladspaPath = ladspaPathEnvironment ?? Environment.GetEnvironmentVariable(LadspaPathEnvironmentVariable);
        foreach (string dir in SplitLadspaPath(ladspaPath))
        {
            string expandedDir = ExpandHomePrefix(dir, resolvedHome);
            if (!string.IsNullOrWhiteSpace(expandedDir))
            {
                AddUnique(Path.Combine(expandedDir, PluginFileName));
            }
        }

        AddUnique($"/usr/lib/ladspa/{PluginFileName}");
        AddUnique($"/usr/lib64/ladspa/{PluginFileName}");
        AddUnique($"/usr/local/lib/ladspa/{PluginFileName}");

        if (!string.IsNullOrWhiteSpace(resolvedHome))
        {
            AddUnique(Path.Combine(resolvedHome, ".ladspa", PluginFileName));
        }

        return paths;
    }

    public static string? Resolve(
        string? configuredPath = null,
        string? appBaseDirectory = null,
        string? userHomeDirectory = null,
        Func<string, bool>? fileExists = null,
        string? ladspaPathEnvironment = null)
    {
        Func<string, bool> exists = fileExists ?? File.Exists;
        foreach (string candidate in GetSearchPaths(configuredPath, appBaseDirectory, userHomeDirectory, ladspaPathEnvironment))
        {
            if (exists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    public static string BuildChildLadspaPath(
        string resolvedPluginPath,
        string? existingLadspaPath = null)
    {
        string? pluginDir = GetPluginDirectory(resolvedPluginPath);
        string? existing = existingLadspaPath ?? Environment.GetEnvironmentVariable(LadspaPathEnvironmentVariable);

        var ordered = new List<string>(6);
        var seen = new HashSet<string>(StringComparer.Ordinal);

        if (!string.IsNullOrWhiteSpace(pluginDir) && seen.Add(pluginDir))
        {
            ordered.Add(pluginDir);
        }

        foreach (string segment in SplitLadspaPath(existing))
        {
            string normalized = TrimTrailingSeparator(segment);
            if (!string.IsNullOrWhiteSpace(normalized) && seen.Add(normalized))
            {
                ordered.Add(normalized);
            }
        }

        return string.Join(':', ordered);
    }

    private static string? GetPluginDirectory(string pluginPath)
    {
        if (string.IsNullOrWhiteSpace(pluginPath))
        {
            return null;
        }

        string trimmed = pluginPath.Trim();
        if (trimmed.StartsWith('/'))
        {
            int lastSlash = trimmed.LastIndexOf('/');
            return lastSlash <= 0 ? "/" : trimmed[..lastSlash];
        }

        string? directory = Path.GetDirectoryName(trimmed);
        return string.IsNullOrWhiteSpace(directory) ? null : TrimTrailingSeparator(directory);
    }

    private static IEnumerable<string> SplitLadspaPath(string? rawValue)
    {
        if (string.IsNullOrWhiteSpace(rawValue))
        {
            yield break;
        }

        string[] separatorChunks = OperatingSystem.IsWindows() && rawValue.Contains(';', StringComparison.Ordinal)
            ? rawValue.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            : [rawValue];

        foreach (string chunk in separatorChunks)
        {
            int start = 0;
            for (int i = 0; i < chunk.Length; i++)
            {
                if (chunk[i] != ':')
                {
                    continue;
                }

                // Preserve Windows drive-letter colons such as C:\ladspa or D:/ladspa.
                if (i == start + 1 &&
                    char.IsAsciiLetter(chunk[start]) &&
                    i + 1 < chunk.Length &&
                    chunk[i + 1] is '\\' or '/')
                {
                    continue;
                }

                string entry = chunk[start..i].Trim().Trim('"');
                if (!string.IsNullOrWhiteSpace(entry))
                {
                    yield return entry;
                }

                start = i + 1;
            }

            if (start < chunk.Length)
            {
                string entry = chunk[start..].Trim().Trim('"');
                if (!string.IsNullOrWhiteSpace(entry))
                {
                    yield return entry;
                }
            }
        }
    }

    private static string ExpandHomePrefix(string path, string resolvedHome)
    {
        if (string.IsNullOrWhiteSpace(resolvedHome))
        {
            return path;
        }

        if (string.Equals(path, "~", StringComparison.Ordinal))
        {
            return resolvedHome;
        }

        if (path.StartsWith("~/", StringComparison.Ordinal) || path.StartsWith("~\\", StringComparison.Ordinal))
        {
            return Path.Combine(resolvedHome, path[2..]);
        }

        return path;
    }

    private static string TrimTrailingSeparator(string path)
    {
        string trimmed = path.Trim();
        if (trimmed.Length <= 1)
        {
            return trimmed;
        }

        return trimmed.TrimEnd('/', '\\') is { Length: > 0 } result ? result : "/";
    }
}
