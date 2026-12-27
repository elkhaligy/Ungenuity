using System.Text.RegularExpressions;
using Ungenuity.Audio.Windows.Spatial;

namespace Ungenuity.Tests.Windows.Architecture;

public sealed class WindowsRepositoryInvariantsTests
{
    [Fact]
    public void SpatialAudioService_UsesLocaleIndependentWindowsSonicGuid()
    {
        const string expectedGuid = "{b53d940c-b846-4831-9f76-d102b9b725a0}";

        Assert.Equal(expectedGuid, SpatialAudioService.WindowsSonicFormat);

        string repoRoot = FindRepositoryRoot();
        string sourcePath = Path.Combine(
            repoRoot,
            "src",
            "Ungenuity.Audio.Windows",
            "Spatial",
            "SpatialAudioService.cs");

        string content = File.ReadAllText(sourcePath);

        Assert.Contains($"WindowsSonicFormat = \"{expectedGuid}\"", content, StringComparison.Ordinal);
        Assert.DoesNotContain("Windows Sonic for Headphones", content, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void InstallerScript_UsesLocaleIndependentUsersSidAndSafeIcaclsQuoting()
    {
        string repoRoot = FindRepositoryRoot();
        string issPath = Path.Combine(repoRoot, "installer", "Ungenuity.iss");
        string issContent = File.ReadAllText(issPath);
        string[] lines = File.ReadAllLines(issPath);

        string[] grantLines = lines
            .Where(line => line.Contains("/grant", StringComparison.OrdinalIgnoreCase))
            .ToArray();

        Assert.True(
            grantLines.Length >= 2,
            $"Expected at least 2 icacls /grant lines in installer/Ungenuity.iss ([Run] and ssPostInstall), found {grantLines.Length}.");

        foreach (string line in grantLines)
        {
            Assert.True(
                line.Contains("*S-1-5-32-545", StringComparison.Ordinal),
                $"icacls /grant line must use well-known SID *S-1-5-32-545: {line.Trim()}");
        }

        Assert.False(
            Regex.IsMatch(issContent, @"(?i)\bUsers:"),
            "installer/Ungenuity.iss must not reference English 'Users:' in ACL commands.");

        string[] icaclsLines = lines
            .Where(line =>
                line.Contains("icacls", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("/grant", StringComparison.OrdinalIgnoreCase))
            .ToArray();

        foreach (string line in icaclsLines)
        {
            Assert.False(
                Regex.IsMatch(line, @"\\"""),
                $"icacls line must not have a trailing backslash before a closing quote: {line.Trim()}");
        }

        Assert.False(
            Regex.IsMatch(issContent, @"(?i)config\\"),
            "installer/Ungenuity.iss must not append a trailing backslash after 'config'.");
    }

    private static string FindRepositoryRoot()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null)
        {
            if (File.Exists(Path.Combine(current.FullName, "Ungenuity.sln")))
            {
                return current.FullName;
            }

            current = current.Parent;
        }

        throw new InvalidOperationException(
            $"Could not locate repository root containing 'Ungenuity.sln' starting from '{AppContext.BaseDirectory}'.");
    }
}
