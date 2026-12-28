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
    public void LinuxRnNoisePluginResolver_ChecksAllEightCandidatePathsInDeterministicOrder()
    {
        string configured = "/custom/librnnoise_ladspa.so";
        string appBase = "/app/base";
        string home = "/home/tester";

        IReadOnlyList<string> paths = LinuxRnNoisePluginResolver.GetSearchPaths(configured, appBase, home);
        Assert.Equal(8, paths.Count);
        Assert.Equal(configured, paths[0]);
        Assert.Equal(Path.Combine(appBase, "plugins", "librnnoise_ladspa.so"), paths[1]);
        Assert.Equal("/usr/lib/ungenuity/plugins/librnnoise_ladspa.so", paths[2]);
        Assert.Equal("/opt/ungenuity/plugins/librnnoise_ladspa.so", paths[3]);
        Assert.Equal("/usr/lib/ladspa/librnnoise_ladspa.so", paths[4]);
        Assert.Equal("/usr/lib64/ladspa/librnnoise_ladspa.so", paths[5]);
        Assert.Equal("/usr/local/lib/ladspa/librnnoise_ladspa.so", paths[6]);
        Assert.Equal(Path.Combine(home, ".local", "lib", "ladspa", "librnnoise_ladspa.so"), paths[7]);

        string? resolved = LinuxRnNoisePluginResolver.Resolve(
            configured,
            appBase,
            home,
            fileExists: p => p is "/usr/lib/ladspa/librnnoise_ladspa.so" or "/usr/local/lib/ladspa/librnnoise_ladspa.so");
        Assert.Equal("/usr/lib/ladspa/librnnoise_ladspa.so", resolved);
    }

    [Fact]
    public void LinuxAudioPrerequisitesChecker_ReportsReadyViaSocketOrFallbackProbe_AndFlagsMissingUdevRule()
    {
        var runner = new FakeLinuxProcessRunner();

        var readyChecker = new LinuxAudioPrerequisitesChecker(
            runner,
            fileExists: p => p is "/usr/lib/ladspa/librnnoise_ladspa.so" or LinuxAudioPrerequisitesChecker.SystemUdevRulePath,
            pathExists: p => p.EndsWith("pipewire-0", StringComparison.Ordinal),
            environmentVariableReader: name => name == "XDG_RUNTIME_DIR" ? "/run/user/1000" : null);

        AudioDiagnosticStatus ready = readyChecker.Check();
        Assert.Equal("PipeWire", ready.DspBackendName);
        Assert.Equal("PipeWire", ready.DspBackendShortName);
        Assert.True(ready.IsDspBackendReady);
        Assert.True(ready.IsMicNoiseSuppressionReady);
        Assert.Equal("/usr/lib/ladspa/librnnoise_ladspa.so", ready.MicNoiseSuppressionPluginPath);
        Assert.True(ready.IsSpatialToolAvailable);
        Assert.False(ready.RequiresDspConfigLink);
        Assert.False(ready.SupportsSpatialTool);
        Assert.Empty(ready.Warnings);
        Assert.NotEmpty(ready.ChecklistItems);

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
