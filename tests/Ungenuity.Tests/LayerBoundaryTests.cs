using System.Reflection;
using Ungenuity.Core.Capabilities;

namespace Ungenuity.Tests;

public sealed class LayerBoundaryTests
{
    [Fact]
    public void CoreAssembly_HasNoExternalHidAudioOrUiDependencies()
    {
        var referencedNames = typeof(HeadsetCapabilities).Assembly
            .GetReferencedAssemblies()
            .Select(a => a.Name ?? string.Empty)
            .ToArray();

        Assert.DoesNotContain(referencedNames, n => n.Contains("HidSharp", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(referencedNames, n => n.Contains("NAudio", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(referencedNames, n => n.Contains("Avalonia", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(referencedNames, n => n.StartsWith("System.Windows", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void HardwareHidAssembly_HasNoAudioOrUiDependencies()
    {
        var hidAssembly = Assembly.Load("Ungenuity.Hardware.Hid");
        var referencedNames = hidAssembly
            .GetReferencedAssemblies()
            .Select(a => a.Name ?? string.Empty)
            .ToArray();

        Assert.DoesNotContain(referencedNames, n => n.Contains("NAudio", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(referencedNames, n => n.Contains("Avalonia", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(referencedNames, n => n.StartsWith("System.Windows", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void PresentationAssembly_HasNoUiHidOrAudioDependencies()
    {
        var presentationAssembly = Assembly.Load("Ungenuity.Presentation");
        var referencedNames = presentationAssembly
            .GetReferencedAssemblies()
            .Select(a => a.Name ?? string.Empty)
            .ToArray();

        Assert.DoesNotContain(referencedNames, n => n.Contains("HidSharp", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(referencedNames, n => n.Contains("NAudio", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(referencedNames, n => n.Contains("Avalonia", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(referencedNames, n => n.Contains("Ungenuity.Audio.Windows", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(referencedNames, n => n.Contains("Ungenuity.Hardware.Hid", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(referencedNames, n => n.StartsWith("System.Windows", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void PresentationSources_ContainNoWindowsAudioToolOrComExceptionReferences()
    {
        string repoRoot = FindRepositoryRoot();
        string presentationDir = Path.Combine(repoRoot, "src", "Ungenuity.Presentation");
        string[] sourceFiles = Directory.GetFiles(presentationDir, "*.cs", SearchOption.AllDirectories);
        Assert.NotEmpty(sourceFiles);

        string[] forbiddenTokens =
        [
            "COMException",
            "SoundVolumeView.exe",
            "Configurator.exe",
            "Editor.exe",
            "sourceforge",
            "Equalizer APO",
        ];

        foreach (string file in sourceFiles)
        {
            string content = File.ReadAllText(file);
            foreach (string token in forbiddenTokens)
            {
                Assert.False(
                    content.Contains(token, StringComparison.OrdinalIgnoreCase),
                    $"Presentation source file '{Path.GetRelativePath(repoRoot, file)}' must not reference '{token}'.");
            }
        }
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
