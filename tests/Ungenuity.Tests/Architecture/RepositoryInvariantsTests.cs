using System.Reflection;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Ungenuity.Core.Interfaces;
using Ungenuity.Core.Models;
using Ungenuity.Hardware.Hid.Registry;
using Ungenuity.Presentation.ViewModels;

namespace Ungenuity.Tests.Architecture;

public sealed class RepositoryInvariantsTests
{
    [Fact]
    public async Task EveryConcreteHeadsetDriver_AcceptsTraceLoggerAndIsRegisteredInDefaultRegistry()
    {
        Assembly hidAssembly = typeof(HeadsetDriverRegistry).Assembly;
        Type[] concreteDriverTypes = GetConcreteHeadsetDriverTypes(hidAssembly);

        Assert.NotEmpty(concreteDriverTypes);

        foreach (Type driverType in concreteDriverTypes)
        {
            bool hasTraceLoggerCtor = driverType
                .GetConstructors(BindingFlags.Public | BindingFlags.Instance)
                .Any(c => c.GetParameters().Any(p => p.ParameterType == typeof(IHidTraceLogger)));

            Assert.True(
                hasTraceLoggerCtor,
                $"Concrete driver '{driverType.FullName}' must expose a public constructor accepting {nameof(IHidTraceLogger)}.");
        }

        var registry = HeadsetDriverRegistry.CreateDefault();
        var registeredDriverTypes = new HashSet<Type>();

        foreach (var descriptor in registry.RegisteredDescriptors)
        {
            IHeadsetDriver driver = descriptor.Factory();
            try
            {
                registeredDriverTypes.Add(driver.GetType());
            }
            finally
            {
                await driver.DisposeAsync();
            }
        }

        Type[] missingDrivers = concreteDriverTypes
            .Where(t => !registeredDriverTypes.Contains(t))
            .ToArray();

        Assert.True(
            missingDrivers.Length == 0,
            $"Concrete driver(s) missing from HeadsetDriverRegistry.CreateDefault(): {string.Join(", ", missingDrivers.Select(t => t.FullName))}");
    }

    [Fact]
    public void PresentationAssembly_DoesNotReferenceUiHidOrAudioAssemblies()
    {
        string[] referencedNames = typeof(MainViewModel).Assembly
            .GetReferencedAssemblies()
            .Select(a => a.Name ?? string.Empty)
            .ToArray();

        Assert.DoesNotContain(referencedNames, n => n.Contains("Avalonia", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(referencedNames, n => n.Contains("HidSharp", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(referencedNames, n => n.Contains("NAudio", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(referencedNames, n => n.Contains("Ungenuity.Hardware.Hid", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(referencedNames, n => n.Contains("Ungenuity.Audio.Windows", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(referencedNames, n => n.StartsWith("System.Windows", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void PresentationViewModels_DoNotReferenceConcreteHardwareDrivers()
    {
        Assembly hidAssembly = typeof(HeadsetDriverRegistry).Assembly;
        Type[] concreteDriverTypes = GetConcreteHeadsetDriverTypes(hidAssembly);
        var concreteDriverSet = new HashSet<Type>(concreteDriverTypes);
        Assert.NotEmpty(concreteDriverSet);

        Assembly presentationAssembly = typeof(MainViewModel).Assembly;
        Type[] viewModelTypes = presentationAssembly
            .GetTypes()
            .Where(t =>
                string.Equals(t.Namespace, "Ungenuity.Presentation.ViewModels", StringComparison.Ordinal) ||
                t.Name.EndsWith("ViewModel", StringComparison.Ordinal))
            .ToArray();

        Assert.NotEmpty(viewModelTypes);

        const BindingFlags MemberFlags =
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;

        foreach (Type vmType in viewModelTypes)
        {
            foreach (FieldInfo field in vmType.GetFields(MemberFlags))
            {
                AssertNoHardwareDriverType(vmType, $"field '{field.Name}'", field.FieldType, hidAssembly, concreteDriverSet);
            }

            foreach (PropertyInfo property in vmType.GetProperties(MemberFlags))
            {
                AssertNoHardwareDriverType(vmType, $"property '{property.Name}'", property.PropertyType, hidAssembly, concreteDriverSet);
            }

            foreach (ConstructorInfo ctor in vmType.GetConstructors(MemberFlags))
            {
                foreach (ParameterInfo parameter in ctor.GetParameters())
                {
                    AssertNoHardwareDriverType(vmType, $"constructor parameter '{parameter.Name}'", parameter.ParameterType, hidAssembly, concreteDriverSet);
                }
            }

            foreach (MethodInfo method in vmType.GetMethods(MemberFlags))
            {
                AssertNoHardwareDriverType(vmType, $"method '{method.Name}' return type", method.ReturnType, hidAssembly, concreteDriverSet);

                foreach (ParameterInfo parameter in method.GetParameters())
                {
                    AssertNoHardwareDriverType(vmType, $"method '{method.Name}' parameter '{parameter.Name}'", parameter.ParameterType, hidAssembly, concreteDriverSet);
                }
            }
        }

        string repoRoot = FindRepositoryRoot();
        string viewModelsDir = Path.Combine(repoRoot, "src", "Ungenuity.Presentation", "ViewModels");
        string[] vmFiles = Directory.GetFiles(viewModelsDir, "*.cs", SearchOption.AllDirectories);
        Assert.NotEmpty(vmFiles);

        string[] driverTypeNames = concreteDriverTypes.Select(t => t.Name).ToArray();
        foreach (string vmFile in vmFiles)
        {
            string source = File.ReadAllText(vmFile);
            foreach (string driverName in driverTypeNames)
            {
                Assert.False(
                    source.Contains(driverName, StringComparison.Ordinal),
                    $"ViewModel source file '{Path.GetFileName(vmFile)}' must not reference concrete driver '{driverName}'.");
            }
        }
    }

    [Fact]
    public void ReleaseVersionStrings_MatchAcrossBuildPropsAvaloniaInstallerAndReleaseScript()
    {
        string repoRoot = FindRepositoryRoot();

        string buildPropsPath = Path.Combine(repoRoot, "Directory.Build.props");
        string buildPropsVersion = XDocument.Load(buildPropsPath)
            .Descendants("Version")
            .Single()
            .Value
            .Trim();

        string avaloniaCsprojPath = Path.Combine(
            repoRoot,
            "src",
            "Ungenuity.App.Avalonia",
            "Ungenuity.App.Avalonia.csproj");
        XDocument avaloniaCsproj = XDocument.Load(avaloniaCsprojPath);
        Assert.Empty(avaloniaCsproj.Descendants("Version"));
        Assert.Empty(avaloniaCsproj.Descendants("AssemblyVersion"));
        Assert.Empty(avaloniaCsproj.Descendants("FileVersion"));

        string issPath = Path.Combine(repoRoot, "installer", "Ungenuity.iss");
        string issText = File.ReadAllText(issPath);
        Match issMatch = Regex.Match(issText, @"#define\s+MyAppVersion\s+""([^""]+)""");
        Assert.True(issMatch.Success, "Could not parse #define MyAppVersion from installer/Ungenuity.iss.");
        string issVersion = issMatch.Groups[1].Value.Trim();

        string releaseScriptPath = Path.Combine(repoRoot, "scripts", "build-release.ps1");
        string releaseScriptText = File.ReadAllText(releaseScriptPath);
        Match scriptMatch = Regex.Match(releaseScriptText, @"\[string\]\$Version\s*=\s*""([^""]+)""");
        Assert.True(scriptMatch.Success, "Could not parse [string]$Version default from scripts/build-release.ps1.");
        string scriptVersion = scriptMatch.Groups[1].Value.Trim();

        string nfpmPath = Path.Combine(repoRoot, "packaging", "linux", "nfpm.yaml");
        string nfpmText = File.ReadAllText(nfpmPath);
        Match nfpmMatch = Regex.Match(nfpmText, @"(?m)^version:\s*""?([^""\r\n]+)""?\s*$");
        Assert.True(nfpmMatch.Success, "Could not parse version from packaging/linux/nfpm.yaml.");
        string nfpmVersion = nfpmMatch.Groups[1].Value.Trim();

        var versions = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Directory.Build.props"] = buildPropsVersion,
            ["installer/Ungenuity.iss"] = issVersion,
            ["scripts/build-release.ps1"] = scriptVersion,
            ["packaging/linux/nfpm.yaml"] = nfpmVersion,
        };

        foreach (var (source, version) in versions)
        {
            Assert.True(
                Regex.IsMatch(version, @"^\d+\.\d+\.\d+$"),
                $"Version '{version}' in '{source}' must match major.minor.patch.");
        }

        string distinctSummary = string.Join(", ", versions.Select(kvp => $"{kvp.Key}={kvp.Value}"));
        Assert.True(
            versions.Values.Distinct(StringComparer.Ordinal).Count() == 1,
            $"Version mismatch across release files: {distinctSummary}");
    }

    [Fact]
    public void LinuxPackagingFiles_MatchAppIdentityAndSupportedHeadsetVidPids()
    {
        string repoRoot = FindRepositoryRoot();
        string packagingDir = Path.Combine(repoRoot, "packaging", "linux");

        string desktopPath = Path.Combine(packagingDir, AppIdentity.LinuxDesktopFileName);
        Assert.True(File.Exists(desktopPath), $"Expected desktop file at '{desktopPath}'.");
        string desktopText = File.ReadAllText(desktopPath);
        Assert.DoesNotContain("\r", desktopText, StringComparison.Ordinal);
        Assert.Contains("Exec=/usr/bin/ungenuity\n", desktopText, StringComparison.Ordinal);
        Assert.Contains($"Icon={AppIdentity.LinuxApplicationId}\n", desktopText, StringComparison.Ordinal);
        Assert.Contains($"StartupWMClass={AppIdentity.LinuxApplicationId}\n", desktopText, StringComparison.Ordinal);
        Assert.Contains("Categories=AudioVideo;Audio;Utility;\n", desktopText, StringComparison.Ordinal);
        Assert.Contains("Terminal=false\n", desktopText, StringComparison.Ordinal);

        string rulesPath = Path.Combine(packagingDir, "60-ungenuity.rules");
        Assert.True(File.Exists(rulesPath), $"Expected udev rules file at '{rulesPath}'.");
        string rulesText = File.ReadAllText(rulesPath);
        Assert.DoesNotContain("\r", rulesText, StringComparison.Ordinal);

        string[] ruleLines = rulesText
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(line => !line.StartsWith('#'))
            .ToArray();

        var registry = HeadsetDriverRegistry.CreateDefault();
        Assert.NotEmpty(registry.RegisteredDescriptors);
        foreach (var descriptor in registry.RegisteredDescriptors)
        {
            string vidHex = descriptor.VendorId.ToString("x4", System.Globalization.CultureInfo.InvariantCulture);
            string pidHex = descriptor.ProductId.ToString("x4", System.Globalization.CultureInfo.InvariantCulture);

            bool hasMatchingRule = ruleLines.Any(line =>
                line.Contains("SUBSYSTEM==\"hidraw\"", StringComparison.Ordinal) &&
                line.Contains($"ATTRS{{idVendor}}==\"{vidHex}\"", StringComparison.Ordinal) &&
                line.Contains($"ATTRS{{idProduct}}==\"{pidHex}\"", StringComparison.Ordinal) &&
                line.Contains("MODE=\"0660\"", StringComparison.Ordinal) &&
                line.Contains("TAG+=\"uaccess\"", StringComparison.Ordinal));

            Assert.True(
                hasMatchingRule,
                $"packaging/linux/60-ungenuity.rules is missing hidraw udev rule for {descriptor.ModelName} ({vidHex}:{pidHex}).");
        }

        foreach (string scriptName in new[] { "postinstall.sh", "postremove.sh" })
        {
            string scriptPath = Path.Combine(packagingDir, scriptName);
            Assert.True(File.Exists(scriptPath), $"Expected script at '{scriptPath}'.");
            string scriptText = File.ReadAllText(scriptPath);
            Assert.StartsWith("#!/bin/sh\n", scriptText, StringComparison.Ordinal);
            Assert.DoesNotContain("\r", scriptText, StringComparison.Ordinal);
        }

        string noticesPath = Path.Combine(packagingDir, "THIRD-PARTY-LICENSES.txt");
        Assert.True(File.Exists(noticesPath), $"Expected notices file at '{noticesPath}'.");
        string noticesText = File.ReadAllText(noticesPath);
        Assert.DoesNotContain("\r", noticesText, StringComparison.Ordinal);
        Assert.Contains("https://github.com/werman/noise-suppression-for-voice", noticesText, StringComparison.Ordinal);
        Assert.Contains("v1.22", noticesText, StringComparison.Ordinal);
        Assert.Contains("GPL-3.0", noticesText, StringComparison.Ordinal);

        string nfpmPath = Path.Combine(packagingDir, "nfpm.yaml");
        string nfpmText = File.ReadAllText(nfpmPath);
        Assert.DoesNotContain("\r", nfpmText, StringComparison.Ordinal);
        Assert.Contains("/usr/lib/ungenuity/ladspa/librnnoise_ladspa.so", nfpmText, StringComparison.Ordinal);
        Assert.Contains("/usr/lib/udev/rules.d/60-ungenuity.rules", nfpmText, StringComparison.Ordinal);
        Assert.Contains($"/usr/share/applications/{AppIdentity.LinuxDesktopFileName}", nfpmText, StringComparison.Ordinal);
        Assert.Contains($"/usr/share/icons/hicolor/256x256/apps/{AppIdentity.LinuxApplicationId}.png", nfpmText, StringComparison.Ordinal);
        Assert.Contains("/usr/share/doc/ungenuity/THIRD-PARTY-LICENSES.txt", nfpmText, StringComparison.Ordinal);
    }

    private static Type[] GetConcreteHeadsetDriverTypes(Assembly hidAssembly) =>
        hidAssembly
            .GetTypes()
            .Where(t => t.IsClass && !t.IsAbstract && typeof(IHeadsetDriver).IsAssignableFrom(t))
            .OrderBy(t => t.FullName, StringComparer.Ordinal)
            .ToArray();

    private static void AssertNoHardwareDriverType(
        Type ownerType,
        string memberDescription,
        Type candidateType,
        Assembly hidAssembly,
        HashSet<Type> concreteDriverSet)
    {
        foreach (Type visited in EnumerateReferencedTypes(candidateType))
        {
            Assert.False(
                concreteDriverSet.Contains(visited) || visited.Assembly == hidAssembly,
                $"ViewModel '{ownerType.FullName}' {memberDescription} must not reference hardware type '{visited.FullName}'.");
        }
    }

    private static IEnumerable<Type> EnumerateReferencedTypes(Type root)
    {
        var visited = new HashSet<Type>();
        var stack = new Stack<Type>();
        stack.Push(root);

        while (stack.Count > 0)
        {
            Type current = stack.Pop();
            if (!visited.Add(current))
            {
                continue;
            }

            yield return current;

            if (current.HasElementType && current.GetElementType() is { } elementType)
            {
                stack.Push(elementType);
            }

            if (current.IsGenericType)
            {
                foreach (Type arg in current.GetGenericArguments())
                {
                    stack.Push(arg);
                }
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
