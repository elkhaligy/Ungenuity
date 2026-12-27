namespace Ungenuity.Audio.Linux.Dsp;

public static class LinuxRnNoisePluginResolver
{
    public const string PluginFileName = "librnnoise_ladspa.so";

    public static IReadOnlyList<string> GetSearchPaths(
        string? configuredPath = null,
        string? appBaseDirectory = null,
        string? userHomeDirectory = null)
    {
        var paths = new List<string>(8);

        if (!string.IsNullOrWhiteSpace(configuredPath))
        {
            paths.Add(configuredPath.Trim());
        }

        string resolvedBaseDir = string.IsNullOrWhiteSpace(appBaseDirectory)
            ? AppContext.BaseDirectory
            : appBaseDirectory.Trim();
        if (!string.IsNullOrWhiteSpace(resolvedBaseDir))
        {
            paths.Add(Path.Combine(resolvedBaseDir, "plugins", PluginFileName));
        }

        paths.Add($"/usr/lib/ungenuity/plugins/{PluginFileName}");
        paths.Add($"/opt/ungenuity/plugins/{PluginFileName}");
        paths.Add($"/usr/lib/ladspa/{PluginFileName}");
        paths.Add($"/usr/lib64/ladspa/{PluginFileName}");
        paths.Add($"/usr/local/lib/ladspa/{PluginFileName}");

        string resolvedHome = string.IsNullOrWhiteSpace(userHomeDirectory)
            ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            : userHomeDirectory.Trim();
        if (!string.IsNullOrWhiteSpace(resolvedHome))
        {
            paths.Add(Path.Combine(resolvedHome, ".local", "lib", "ladspa", PluginFileName));
        }

        return paths;
    }

    public static string? Resolve(
        string? configuredPath = null,
        string? appBaseDirectory = null,
        string? userHomeDirectory = null,
        Func<string, bool>? fileExists = null)
    {
        Func<string, bool> exists = fileExists ?? File.Exists;
        foreach (string candidate in GetSearchPaths(configuredPath, appBaseDirectory, userHomeDirectory))
        {
            if (exists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }
}
