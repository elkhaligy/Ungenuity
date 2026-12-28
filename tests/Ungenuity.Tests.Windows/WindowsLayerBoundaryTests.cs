using System.Reflection;

namespace Ungenuity.Tests.Windows;

public sealed class WindowsLayerBoundaryTests
{
    [Fact]
    public void AudioWindowsAssembly_HasNoHidOrUiDependencies()
    {
        var audioAssembly = Assembly.Load("Ungenuity.Audio.Windows");
        var referencedNames = audioAssembly
            .GetReferencedAssemblies()
            .Select(a => a.Name ?? string.Empty)
            .ToArray();

        Assert.DoesNotContain(referencedNames, n => n.Contains("HidSharp", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(referencedNames, n => n.Contains("Ungenuity.Hardware.Hid", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(referencedNames, n => n.Contains("Avalonia", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(referencedNames, n => n.StartsWith("System.Windows", StringComparison.OrdinalIgnoreCase));
    }
}
