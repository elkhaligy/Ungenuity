using System.ComponentModel;
using Ungenuity.Audio.Linux.Dsp;
using Ungenuity.Audio.Linux.Endpoints;
using Ungenuity.Audio.Linux.Process;
using Ungenuity.Core.Interfaces;
using Ungenuity.Core.Models;

namespace Ungenuity.Audio.Linux.Diagnostics;

public sealed class LinuxAudioPrerequisitesChecker : IAudioPrerequisitesChecker
{
    public const string BackendName = "PipeWire";
    public const string BackendShortName = "PipeWire";
    public const string SystemUdevRulePath = "/usr/lib/udev/rules.d/60-ungenuity.rules";
    public const string LocalUdevRulePath = "/etc/udev/rules.d/60-ungenuity.rules";

    private readonly ILinuxProcessRunner _processRunner;
    private readonly string? _configuredRnNoisePath;
    private readonly string? _appBaseDirectory;
    private readonly string? _userHomeDirectory;
    private readonly Func<string, bool> _fileExists;
    private readonly Func<string, bool> _pathExists;
    private readonly Func<string, string?> _environmentVariableReader;

    public LinuxAudioPrerequisitesChecker(
        ILinuxProcessRunner? processRunner = null,
        string? configuredRnNoisePath = null,
        string? appBaseDirectory = null,
        string? userHomeDirectory = null,
        Func<string, bool>? fileExists = null,
        Func<string, bool>? pathExists = null,
        Func<string, string?>? environmentVariableReader = null)
    {
        _processRunner = processRunner ?? new LinuxProcessRunner();
        _configuredRnNoisePath = string.IsNullOrWhiteSpace(configuredRnNoisePath)
            ? null
            : configuredRnNoisePath.Trim();
        _appBaseDirectory = appBaseDirectory;
        _userHomeDirectory = userHomeDirectory;
        _fileExists = fileExists ?? File.Exists;
        _pathExists = pathExists ?? Path.Exists;
        _environmentVariableReader = environmentVariableReader ?? Environment.GetEnvironmentVariable;
    }

    public AudioDiagnosticStatus Check()
    {
        var warnings = new List<string>();
        var detailedWarnings = new List<AudioDiagnosticWarning>();

        string? pipewirePath = _processRunner.FindExecutable(PipeWireDspConfigWriter.PipeWireExecutable);
        string? pwDumpPath = _processRunner.FindExecutable(PipeWireEndpointService.PwDumpExecutable);
        string? wpctlPath = _processRunner.FindExecutable(PipeWireEndpointService.WpctlExecutable);
        string? pwCliPath = _processRunner.FindExecutable(PipeWireDspConfigWriter.PwCliExecutable);

        bool toolsPresent = pipewirePath is not null && pwDumpPath is not null && wpctlPath is not null;
        bool runtimeActive = false;
        if (toolsPresent)
        {
            runtimeActive = IsPipeWireRuntimeSocketPresent() || ProbePwDumpReady(pwDumpPath!);
        }

        bool isPipeWireReady = toolsPresent && runtimeActive;
        bool hasPwCli = pwCliPath is not null;
        if (!toolsPresent)
        {
            var missingTools = new List<string>(3);
            if (pipewirePath is null) missingTools.Add("pipewire");
            if (pwDumpPath is null) missingTools.Add("pw-dump");
            if (wpctlPath is null) missingTools.Add("wpctl");

            string message =
                $"PipeWire tools missing ({string.Join(", ", missingTools)}). Install PipeWire and WirePlumber so software EQ, HeSuVi convolution, and mic DSP can run.";
            warnings.Add(message);
            detailedWarnings.Add(new AudioDiagnosticWarning(message, IsOptionalWhenDspUnused: true));
        }
        else if (!runtimeActive)
        {
            string message =
                "PipeWire tools were found, but no active PipeWire user daemon socket was detected. Start your PipeWire user session to enable audio endpoint and DSP control.";
            warnings.Add(message);
            detailedWarnings.Add(new AudioDiagnosticWarning(message, IsOptionalWhenDspUnused: true));
        }
        else if (!hasPwCli)
        {
            const string message =
                "PipeWire CLI tool 'pw-cli' was not found. Live click-free EQ and mic DSP updates will fall back to restarting the PipeWire filter-chain.";
            warnings.Add(message);
            detailedWarnings.Add(new AudioDiagnosticWarning(message, IsOptionalWhenDspUnused: true));
        }

        string? rnNoisePath = LinuxRnNoisePluginResolver.Resolve(
            configuredPath: _configuredRnNoisePath,
            appBaseDirectory: _appBaseDirectory,
            userHomeDirectory: _userHomeDirectory,
            fileExists: _fileExists,
            ladspaPathEnvironment: _environmentVariableReader(LinuxRnNoisePluginResolver.LadspaPathEnvironmentVariable) ?? string.Empty);
        bool isRnNoiseReady = rnNoisePath is not null;
        if (!isRnNoiseReady)
        {
            string message =
                $"RNNoise LADSPA plugin ({LinuxRnNoisePluginResolver.PluginFileName}) was not found. Install noise-suppression-for-voice (LADSPA) to enable AI mic noise suppression.";
            warnings.Add(message);
            detailedWarnings.Add(new AudioDiagnosticWarning(message, IsOptionalWhenDspUnused: true));
        }

        bool hasUdevRule = _fileExists(SystemUdevRulePath) || _fileExists(LocalUdevRulePath);
        if (!hasUdevRule)
        {
            string message =
                $"udev rule '60-ungenuity.rules' was not found in '{SystemUdevRulePath}' or '{LocalUdevRulePath}'. Without it, USB /dev/hidraw access may require elevated permissions.";
            warnings.Add(message);
            detailedWarnings.Add(new AudioDiagnosticWarning(message, IsOptionalWhenDspUnused: false));
        }

        return new AudioDiagnosticStatus(
            DspBackendName: BackendName,
            IsDspBackendReady: isPipeWireReady,
            DspBackendPath: isPipeWireReady ? pipewirePath : null,
            HasDspConfigLinked: isPipeWireReady,
            IsMicNoiseSuppressionReady: isRnNoiseReady,
            MicNoiseSuppressionPluginPath: rnNoisePath,
            IsSpatialToolAvailable: isPipeWireReady,
            SpatialToolPath: isPipeWireReady ? pipewirePath : null,
            Warnings: warnings)
        {
            DspBackendShortName = BackendShortName,
            DiagnosticsSectionTitle = "AUDIO ENGINE & PIPEWIRE",
            RequiresDspConfigLink = false,
            DspConfigLinkLabel = "PipeWire Filter-Chain",
            DspConfigLinkDetails = hasPwCli
                ? "App-managed standalone pipewire -c processes with live pw-cli updates (system daemon untouched)."
                : "App-managed standalone pipewire -c processes (pw-cli missing; updates restart filter-chain).",
            MicNoiseSuppressionLabel = "RNNoise LADSPA Plugin",
            MicNoiseSuppressionDescription =
                "Real-time neural voice isolation via PipeWire LADSPA (librnnoise_ladspa.so, 48 kHz mono).",
            SupportsMicNoiseSuppressionChunkData = false,
            SupportsSpatialTool = false,
            SpatialToolLabel = "PipeWire Convolver",
            DetailedWarnings = detailedWarnings,
            ChecklistTitle = "LINUX AUDIO CHECKLIST",
            ChecklistItems =
            [
                "• Ensure PipeWire and WirePlumber are running in your user session (Ungenuity never restarts your system daemon).",
                "• RNNoise (librnnoise_ladspa.so) is resolved from bundled /usr/lib/ungenuity/ladspa, LADSPA_PATH, /usr/lib/ladspa, /usr/lib64/ladspa, /usr/local/lib/ladspa, or ~/.ladspa.",
                "• Install 60-ungenuity.rules in /etc/udev/rules.d/ (or /usr/lib/udev/rules.d/) for non-root /dev/hidraw headset access.",
                "• For HeSuVi virtual surround, select a 14-channel HeSuVi HRIR .wav (or 2-channel stereo IR .wav) in Spatial Audio.",
            ],
        };
    }

    private bool IsPipeWireRuntimeSocketPresent()
    {
        string remote = _environmentVariableReader("PIPEWIRE_REMOTE")?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(remote))
        {
            remote = "pipewire-0";
        }

        string? pwRuntimeDir = _environmentVariableReader("PIPEWIRE_RUNTIME_DIR");
        if (!string.IsNullOrWhiteSpace(pwRuntimeDir) &&
            _pathExists(Path.Combine(pwRuntimeDir.Trim(), remote)))
        {
            return true;
        }

        string? xdgRuntimeDir = _environmentVariableReader("XDG_RUNTIME_DIR");
        if (!string.IsNullOrWhiteSpace(xdgRuntimeDir) &&
            _pathExists(Path.Combine(xdgRuntimeDir.Trim(), remote)))
        {
            return true;
        }

        return false;
    }

    private bool ProbePwDumpReady(string pwDumpPath)
    {
        try
        {
            LinuxProcessResult result = _processRunner
                .RunAsync(pwDumpPath, [], timeout: TimeSpan.FromSeconds(2), CancellationToken.None)
                .GetAwaiter()
                .GetResult();
            return result.ExitCode == 0;
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or InvalidOperationException or TimeoutException)
        {
            return false;
        }
    }
}
