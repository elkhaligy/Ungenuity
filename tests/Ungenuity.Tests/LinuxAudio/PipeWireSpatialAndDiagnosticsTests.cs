using Ungenuity.Audio.Linux.Diagnostics;
using Ungenuity.Audio.Linux.Dsp;
using Ungenuity.Audio.Linux.Process;
using Ungenuity.Audio.Linux.Spatial;
using Ungenuity.Core.Models;

namespace Ungenuity.Tests.LinuxAudio;

public sealed class PipeWireSpatialAndDiagnosticsTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(
        Path.GetTempPath(),
        "UngenuityTests",
        $"PipeWireDiag_{Guid.NewGuid():N}");

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task PipeWireSpatialAudioService_ReturnsOnlyOffAndHeSuVi_AndRejectsWindowsModes()
    {
        var runner = new FakeLinuxProcessRunner();
        using var writer = new PipeWireDspConfigWriter(runner, configDirectoryOverride: _tempDir);
        var spatial = new PipeWireSpatialAudioService(writer);

        IReadOnlyList<SpatialMode> modes = await spatial.GetAvailableModesAsync();
        Assert.Equal([SpatialMode.Off, SpatialMode.HeSuVi], modes);

        SpatialSwitchResult hesuviResult = await spatial.SetModeAsync(SpatialMode.HeSuVi);
        Assert.True(hesuviResult.Succeeded);
        Assert.Equal(SpatialMode.HeSuVi, await spatial.GetActiveModeAsync());

        SpatialSwitchResult dtsResult = await spatial.SetModeAsync(SpatialMode.DtsHeadphoneX);
        Assert.False(dtsResult.Succeeded);
        Assert.Equal(SpatialMode.Off, await spatial.GetActiveModeAsync());

        SpatialSwitchResult sonicResult = await spatial.SetModeAsync(SpatialMode.WindowsSonic);
        Assert.False(sonicResult.Succeeded);
        Assert.Equal(SpatialMode.Off, await spatial.GetActiveModeAsync());
    }

    [Fact]
    public void LinuxRnNoisePluginResolver_ChecksBundledLadspaPathAndSystemCandidatesInOrder()
    {
        string configured = "/custom/librnnoise_ladspa.so";
        string appBase = "/app/base";
        string home = "/home/tester";
        string envLadspa = "/opt/env-ladspa:/srv/more-ladspa:~/my-ladspa";

        IReadOnlyList<string> paths = LinuxRnNoisePluginResolver.GetSearchPaths(
            configured,
            appBase,
            home,
            ladspaPathEnvironment: envLadspa);

        Assert.Equal(10, paths.Count);
        Assert.Equal(configured, paths[0]);
        Assert.Equal(Path.Combine(appBase, "ladspa", "librnnoise_ladspa.so"), paths[1]);
        Assert.Equal("/usr/lib/ungenuity/ladspa/librnnoise_ladspa.so", paths[2]);
        Assert.Equal(Path.Combine("/opt/env-ladspa", "librnnoise_ladspa.so"), paths[3]);
        Assert.Equal(Path.Combine("/srv/more-ladspa", "librnnoise_ladspa.so"), paths[4]);
        Assert.Equal(Path.Combine(home, "my-ladspa", "librnnoise_ladspa.so"), paths[5]);
        Assert.Equal("/usr/lib/ladspa/librnnoise_ladspa.so", paths[6]);
        Assert.Equal("/usr/lib64/ladspa/librnnoise_ladspa.so", paths[7]);
        Assert.Equal("/usr/local/lib/ladspa/librnnoise_ladspa.so", paths[8]);
        Assert.Equal(Path.Combine(home, ".ladspa", "librnnoise_ladspa.so"), paths[9]);

        // Bundled system path takes precedence over LADSPA_PATH and /usr/lib/ladspa.
        string? bundledResolved = LinuxRnNoisePluginResolver.Resolve(
            configuredPath: null,
            appBaseDirectory: appBase,
            userHomeDirectory: home,
            fileExists: p =>
                p == "/usr/lib/ungenuity/ladspa/librnnoise_ladspa.so" ||
                p == Path.Combine("/opt/env-ladspa", "librnnoise_ladspa.so") ||
                p == "/usr/lib/ladspa/librnnoise_ladspa.so",
            ladspaPathEnvironment: envLadspa);
        Assert.Equal("/usr/lib/ungenuity/ladspa/librnnoise_ladspa.so", bundledResolved);

        // App-base bundled path takes precedence over /usr/lib/ungenuity/ladspa.
        string appBundled = Path.Combine(appBase, "ladspa", "librnnoise_ladspa.so");
        string? appResolved = LinuxRnNoisePluginResolver.Resolve(
            configuredPath: null,
            appBaseDirectory: appBase,
            userHomeDirectory: home,
            fileExists: p => p == appBundled || p == "/usr/lib/ungenuity/ladspa/librnnoise_ladspa.so",
            ladspaPathEnvironment: string.Empty);
        Assert.Equal(appBundled, appResolved);

        // LADSPA_PATH takes precedence over standard system directories.
        string envCandidate = Path.Combine("/opt/env-ladspa", "librnnoise_ladspa.so");
        string? envResolved = LinuxRnNoisePluginResolver.Resolve(
            configuredPath: null,
            appBaseDirectory: appBase,
            userHomeDirectory: home,
            fileExists: p => p == envCandidate || p == "/usr/lib/ladspa/librnnoise_ladspa.so",
            ladspaPathEnvironment: envLadspa);
        Assert.Equal(envCandidate, envResolved);

        // Standard /usr/lib/ladspa fallback works when bundled and LADSPA_PATH entries are absent.
        string? systemResolved = LinuxRnNoisePluginResolver.Resolve(
            configured,
            appBase,
            home,
            fileExists: p => p is "/usr/lib/ladspa/librnnoise_ladspa.so" or "/usr/local/lib/ladspa/librnnoise_ladspa.so",
            ladspaPathEnvironment: string.Empty);
        Assert.Equal("/usr/lib/ladspa/librnnoise_ladspa.so", systemResolved);
    }

    [Fact]
    public void LinuxRnNoisePluginResolver_BuildChildLadspaPath_PrependsAndDeduplicates()
    {
        Assert.Equal(
            "/usr/lib/ungenuity/ladspa",
            LinuxRnNoisePluginResolver.BuildChildLadspaPath(
                "/usr/lib/ungenuity/ladspa/librnnoise_ladspa.so",
                existingLadspaPath: string.Empty));

        Assert.Equal(
            "/usr/lib/ungenuity/ladspa:/usr/lib/ladspa:/opt/custom/ladspa",
            LinuxRnNoisePluginResolver.BuildChildLadspaPath(
                "/usr/lib/ungenuity/ladspa/librnnoise_ladspa.so",
                existingLadspaPath: "/usr/lib/ladspa:/usr/lib/ungenuity/ladspa/:/opt/custom/ladspa:/usr/lib/ladspa"));
    }

    [Fact]
    public void LinuxAudioPrerequisitesChecker_ReportsReadyViaSocketOrFallbackProbe_AndFlagsMissingUdevRule()
    {
        var runner = new FakeLinuxProcessRunner();

        var readyChecker = new LinuxAudioPrerequisitesChecker(
            runner,
            fileExists: p => p is "/usr/lib/ungenuity/ladspa/librnnoise_ladspa.so" or LinuxAudioPrerequisitesChecker.SystemUdevRulePath,
            pathExists: p => p.EndsWith("pipewire-0", StringComparison.Ordinal),
            environmentVariableReader: name => name == "XDG_RUNTIME_DIR" ? "/run/user/1000" : null);

        AudioDiagnosticStatus ready = readyChecker.Check();
        Assert.Equal("PipeWire", ready.DspBackendName);
        Assert.Equal("PipeWire", ready.DspBackendShortName);
        Assert.True(ready.IsDspBackendReady);
        Assert.True(ready.IsMicNoiseSuppressionReady);
        Assert.Equal("/usr/lib/ungenuity/ladspa/librnnoise_ladspa.so", ready.MicNoiseSuppressionPluginPath);
        Assert.True(ready.IsSpatialToolAvailable);
        Assert.False(ready.RequiresDspConfigLink);
        Assert.False(ready.SupportsSpatialTool);
        Assert.Empty(ready.Warnings);
        Assert.NotEmpty(ready.ChecklistItems);

        // LADSPA_PATH directory is respected during prerequisite checks.
        string envLadspaCandidate = Path.Combine("/opt/extra-ladspa", "librnnoise_ladspa.so");
        var envLadspaChecker = new LinuxAudioPrerequisitesChecker(
            runner,
            fileExists: p => p == envLadspaCandidate || p == LinuxAudioPrerequisitesChecker.SystemUdevRulePath,
            pathExists: p => p.EndsWith("pipewire-0", StringComparison.Ordinal),
            environmentVariableReader: name => name switch
            {
                "XDG_RUNTIME_DIR" => "/run/user/1000",
                "LADSPA_PATH" => "/opt/extra-ladspa",
                _ => null,
            });
        AudioDiagnosticStatus envLadspaStatus = envLadspaChecker.Check();
        Assert.True(envLadspaStatus.IsMicNoiseSuppressionReady);
        Assert.Equal(envLadspaCandidate, envLadspaStatus.MicNoiseSuppressionPluginPath);

        // Missing socket falls back to pw-dump probe; missing udev rule produces non-optional warning.
        runner.CommandHandler = (exe, _) => exe.EndsWith("pw-dump", StringComparison.Ordinal)
            ? new LinuxProcessResult(0, "[]", string.Empty)
            : new LinuxProcessResult(1, string.Empty, "error");

        var probeChecker = new LinuxAudioPrerequisitesChecker(
            runner,
            fileExists: _ => false,
            pathExists: _ => false,
            environmentVariableReader: _ => null);

        AudioDiagnosticStatus probeStatus = probeChecker.Check();
        Assert.True(probeStatus.IsDspBackendReady);
        Assert.False(probeStatus.IsMicNoiseSuppressionReady);
        Assert.Contains(probeStatus.GetEffectiveWarnings(), w => w.Message.Contains("60-ungenuity.rules") && !w.IsOptionalWhenDspUnused);
        Assert.Contains(probeStatus.GetEffectiveWarnings(), w => w.Message.Contains("RNNoise") && w.IsOptionalWhenDspUnused);

        // Missing PipeWire binaries -> backend not ready, warning marked optional when DSP unused.
        var missingRunner = new FakeLinuxProcessRunner { ExecutableResolver = _ => null };
        var missingChecker = new LinuxAudioPrerequisitesChecker(
            missingRunner,
            fileExists: _ => true,
            pathExists: _ => false,
            environmentVariableReader: _ => null);

        AudioDiagnosticStatus missingStatus = missingChecker.Check();
        Assert.False(missingStatus.IsDspBackendReady);
        Assert.False(missingStatus.IsSpatialToolAvailable);
        Assert.Contains(missingStatus.GetEffectiveWarnings(), w => w.Message.Contains("PipeWire tools missing") && w.IsOptionalWhenDspUnused);

        // Missing pw-cli only -> backend remains ready with informational optional warning.
        var noPwCliRunner = new FakeLinuxProcessRunner
        {
            ExecutableResolver = exe => exe == PipeWireDspConfigWriter.PwCliExecutable
                ? null
                : $"/usr/bin/{exe}",
        };
        var noPwCliChecker = new LinuxAudioPrerequisitesChecker(
            noPwCliRunner,
            fileExists: p => p is "/usr/lib/ladspa/librnnoise_ladspa.so" or LinuxAudioPrerequisitesChecker.SystemUdevRulePath,
            pathExists: p => p.EndsWith("pipewire-0", StringComparison.Ordinal),
            environmentVariableReader: name => name == "XDG_RUNTIME_DIR" ? "/run/user/1000" : null);

        AudioDiagnosticStatus noPwCliStatus = noPwCliChecker.Check();
        Assert.True(noPwCliStatus.IsDspBackendReady);
        Assert.Contains(noPwCliStatus.GetEffectiveWarnings(), w => w.Message.Contains("pw-cli", StringComparison.Ordinal) && w.IsOptionalWhenDspUnused);
        Assert.Contains("pw-cli missing", noPwCliStatus.DspConfigLinkDetails, StringComparison.Ordinal);
    }

    [Fact]
    public void LinuxAudioBackendToolsService_ExposesPipeWireConfigFolderAndHidesWindowsOnlyTools()
    {
        var tools = new LinuxAudioBackendToolsService(_tempDir);
        Assert.Equal("https://pipewire.org/", tools.DspBackendInstallUrl);
        Assert.True(tools.SupportsExternalConfigurator);
        Assert.False(tools.SupportsSpatialToolInstall);
        Assert.Null(tools.SpatialToolExecutableFileName);
        Assert.Null(tools.GetSuggestedSpatialToolSearchDirectory(null));

        string? configFolder = tools.ResolveExternalConfiguratorPath(null);
        Assert.Equal(Path.TrimEndingDirectorySeparator(Path.GetFullPath(_tempDir)), configFolder);
        Assert.True(Directory.Exists(_tempDir));

        var installResult = tools.InstallSpatialTool("/tmp/fake");
        Assert.False(installResult.Succeeded);
        Assert.False(installResult.IsError);
    }
}
