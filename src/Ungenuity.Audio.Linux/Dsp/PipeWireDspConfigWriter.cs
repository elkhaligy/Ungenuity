using System.ComponentModel;
using System.Globalization;
using System.Text;
using Ungenuity.Audio.Linux.Endpoints;
using Ungenuity.Audio.Linux.IO;
using Ungenuity.Audio.Linux.Process;
using Ungenuity.Core.Interfaces;
using Ungenuity.Core.Models;

namespace Ungenuity.Audio.Linux.Dsp;

public sealed class PipeWireDspConfigWriter : IDspConfigWriter, IDisposable
{
    public const string PipeWireExecutable = "pipewire";
    public const string WpctlExecutable = "wpctl";
    public const string PlaybackConfigFileName = "ungenuity-playback.conf";
    public const string MicConfigFileName = "ungenuity-mic.conf";
    public const string PlaybackVirtualSinkNodeName = "ungenuity.playback.eq";
    public const string PlaybackVirtualOutputNodeName = "ungenuity.playback.eq.out";
    public const string MicVirtualSourceNodeName = "ungenuity.mic.dsp";
    public const string MicVirtualCaptureNodeName = "ungenuity.mic.dsp.in";
    public const double DefaultVadThresholdPercent = 50.0;

    private const double ZeroEpsilon = 1e-9;

    private static readonly (string NodeName, int ChannelIndex, string SourceCopy, string TargetMixer, int MixerInputIndex)[] HeSuViChannelMap =
    [
        ("convFL_L", 0, "copyFL", "mixL", 1),
        ("convFL_R", 1, "copyFL", "mixR", 1),
        ("convSL_L", 2, "copySL", "mixL", 2),
        ("convSL_R", 3, "copySL", "mixR", 2),
        ("convRL_L", 4, "copyRL", "mixL", 3),
        ("convRL_R", 5, "copyRL", "mixR", 3),
        ("convFC_L", 6, "copyFC", "mixL", 4),
        ("convFR_R", 7, "copyFR", "mixR", 5),
        ("convFR_L", 8, "copyFR", "mixL", 5),
        ("convSR_R", 9, "copySR", "mixR", 6),
        ("convSR_L", 10, "copySR", "mixL", 6),
        ("convRR_R", 11, "copyRR", "mixR", 7),
        ("convRR_L", 12, "copyRR", "mixL", 7),
        ("convFC_R", 13, "copyFC", "mixR", 4),
    ];

    private static readonly string[] SurroundCopyNodes =
    [
        "copyFL", "copyFR", "copyFC", "copyLFE", "copyRL", "copyRR", "copySL", "copySR",
    ];

    private readonly ILinuxProcessRunner _processRunner;
    private readonly PipeWireEndpointService? _endpointService;
    private readonly string? _configuredRnNoisePath;
    private readonly Func<string, bool> _fileExists;
    private readonly Func<string, int?> _wavChannelCountReader;
    private readonly SemaphoreSlim _writeLock = new(1, 1);

    private HeadsetAudioTarget _audioTarget = HeadsetAudioTarget.Cloud3Wired;
    private string? _resolvedPlaybackNodeName;
    private string? _resolvedCaptureNodeName;

    private IManagedLinuxProcess? _playbackProcess;
    private string? _lastPlaybackConfigContent;
    private bool _switchedDefaultToVirtualSink;
    private string? _previousHardwareSinkNodeName;

    private IManagedLinuxProcess? _micProcess;
    private string? _lastMicConfigContent;

    private bool _hasAppliedPlayback;
    private EqProfile _lastEqProfile = EqProfile.CreateFlat();
    private SpatialMode _lastSpatialMode = SpatialMode.Off;
    private string? _lastHeSuViWavPath;
    private int _disposedFlag;

    public PipeWireDspConfigWriter(
        ILinuxProcessRunner? processRunner = null,
        PipeWireEndpointService? endpointService = null,
        string? configDirectoryOverride = null,
        string? configuredRnNoisePath = null,
        Func<string, bool>? fileExists = null,
        Func<string, int?>? wavChannelCountReader = null)
    {
        _processRunner = processRunner ?? new LinuxProcessRunner();
        _endpointService = endpointService;
        ConfigDirectory = !string.IsNullOrWhiteSpace(configDirectoryOverride)
            ? Path.GetFullPath(configDirectoryOverride.Trim())
            : ResolveDefaultConfigDirectory();
        PlaybackConfigPath = Path.Combine(ConfigDirectory, PlaybackConfigFileName);
        MicConfigPath = Path.Combine(ConfigDirectory, MicConfigFileName);
        _configuredRnNoisePath = string.IsNullOrWhiteSpace(configuredRnNoisePath)
            ? null
            : configuredRnNoisePath.Trim();
        _fileExists = fileExists ?? File.Exists;
        _wavChannelCountReader = wavChannelCountReader ?? WavHeaderInspector.TryReadChannelCount;
    }

    public string ConfigDirectory { get; }

    public string PlaybackConfigPath { get; }

    public string MicConfigPath { get; }

    private bool IsDisposed => Volatile.Read(ref _disposedFlag) != 0;

    public static string ResolveDefaultConfigDirectory(
        string? xdgConfigHome = null,
        string? userHomeDirectory = null)
    {
        string? resolvedXdg = xdgConfigHome ?? Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        if (!string.IsNullOrWhiteSpace(resolvedXdg))
        {
            return Path.GetFullPath(Path.Combine(resolvedXdg.Trim(), "Ungenuity", "pipewire"));
        }

        string resolvedHome = string.IsNullOrWhiteSpace(userHomeDirectory)
            ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            : userHomeDirectory.Trim();

        return Path.GetFullPath(Path.Combine(resolvedHome, ".config", "Ungenuity", "pipewire"));
    }

    public void SetAudioTarget(HeadsetAudioTarget audioTarget)
    {
        ArgumentNullException.ThrowIfNull(audioTarget);

        _writeLock.Wait();
        try
        {
            _audioTarget = audioTarget;
            _resolvedPlaybackNodeName = null;
            _resolvedCaptureNodeName = null;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public void SetResolvedEndpoints(AudioEndpointInfo? playbackEndpoint, AudioEndpointInfo? captureEndpoint)
    {
        _writeLock.Wait();
        try
        {
            _resolvedPlaybackNodeName = NormalizeNodeName(playbackEndpoint?.Id);
            _resolvedCaptureNodeName = NormalizeNodeName(captureEndpoint?.Id);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public void EnsureMasterConfigIncludes()
    {
        // PipeWire filter-chains are launched as standalone managed child processes;
        // Ungenuity never modifies or restarts the user's system PipeWire daemon.
    }

    public Task ApplyEqAsync(EqProfile eqProfile, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(eqProfile);
        return ApplyPlaybackAsync(eqProfile, SpatialMode.Off, heSuViWavPath: null, cancellationToken);
    }

    public async Task ApplyPlaybackAsync(
        EqProfile eqProfile,
        SpatialMode spatialMode = SpatialMode.Off,
        string? heSuViWavPath = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(eqProfile);
        ObjectDisposedException.ThrowIf(IsDisposed, this);

        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await ApplyPlaybackLockedAsync(eqProfile, spatialMode, heSuViWavPath, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task ApplyMicDspAsync(MicDspSettings micSettings, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(micSettings);
        ObjectDisposedException.ThrowIf(IsDisposed, this);

        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await ApplyMicDspLockedAsync(micSettings, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task ApplyProfileAsync(UserProfile profile, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ObjectDisposedException.ThrowIf(IsDisposed, this);

        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            EqProfile effectiveEq = profile.EqBypassed
                ? EqProfile.CreateFlat(profile.EqProfile.Name)
                : profile.EqProfile;

            await ApplyPlaybackLockedAsync(effectiveEq, profile.SpatialMode, profile.HeSuViWavPath, cancellationToken)
                .ConfigureAwait(false);
            await ApplyMicDspLockedAsync(profile.MicDspSettings, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    internal async Task UpdateSpatialModeAsync(SpatialMode mode, CancellationToken cancellationToken = default)
    {
        if (IsDisposed)
        {
            return;
        }

        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!_hasAppliedPlayback)
            {
                _lastSpatialMode = mode;
                return;
            }

            await ApplyPlaybackLockedAsync(_lastEqProfile, mode, _lastHeSuViWavPath, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public string? ResolveRnNoisePluginPath() =>
        LinuxRnNoisePluginResolver.Resolve(
            configuredPath: _configuredRnNoisePath,
            fileExists: _fileExists);

    public string? BuildPlaybackConfigContent(
        EqProfile eqProfile,
        SpatialMode spatialMode = SpatialMode.Off,
        string? heSuViWavPath = null)
    {
        ArgumentNullException.ThrowIfNull(eqProfile);

        bool eqActive = DspRequirementPolicy.HasNonFlatEq(eqProfile);
        int? wavChannels = null;
        string? resolvedWavPath = null;

        if (spatialMode == SpatialMode.HeSuVi && !string.IsNullOrWhiteSpace(heSuViWavPath))
        {
            string trimmedPath = heSuViWavPath.Trim();
            int? detectedChannels = _wavChannelCountReader(trimmedPath);
            if (detectedChannels is 14 or 2)
            {
                wavChannels = detectedChannels;
                resolvedWavPath = trimmedPath;
            }
        }

        if (!eqActive && wavChannels is null)
        {
            return null;
        }

        double maxPositiveBandDb = eqProfile.Bands.Count > 0
            ? Math.Max(0.0, eqProfile.Bands.Max(static b => b.GainDb))
            : 0.0;
        double effectivePreampDb = eqProfile.PreampDb - maxPositiveBandDb;
        List<EqBand> activeBands = eqProfile.Bands
            .OrderBy(static b => b.FrequencyHz)
            .Where(static b => Math.Abs(b.GainDb) >= ZeroEpsilon)
            .ToList();

        string modelName = EscapeSpaString(_audioTarget.EndpointNameToken);
        string nodeDescription = $"Ungenuity ({modelName})";

        var sb = new StringBuilder();
        AppendStandaloneHeader(sb);
        sb.Append("    {\n");
        sb.Append("        name = libpipewire-module-filter-chain\n");
        sb.Append("        args = {\n");
        sb.Append("            node.description = \"").Append(nodeDescription).Append("\"\n");
        sb.Append("            media.name       = \"").Append(nodeDescription).Append("\"\n");
        sb.Append("            filter.graph = {\n");

        if (wavChannels == 14 && resolvedWavPath is not null)
        {
            AppendHeSuVi14Graph(sb, resolvedWavPath, eqActive, effectivePreampDb, activeBands);
        }
        else if (wavChannels == 2 && resolvedWavPath is not null)
        {
            AppendStereoConvolverGraph(sb, resolvedWavPath, eqActive, effectivePreampDb, activeBands);
        }
        else
        {
            AppendEqOnlyGraph(sb, effectivePreampDb, activeBands);
        }

        sb.Append("            }\n");

        sb.Append("            capture.props = {\n");
        sb.Append("                node.name      = \"").Append(PlaybackVirtualSinkNodeName).Append("\"\n");
        sb.Append("                node.description = \"").Append(nodeDescription).Append("\"\n");
        sb.Append("                media.class    = Audio/Sink\n");
        if (wavChannels == 14)
        {
            sb.Append("                audio.channels = 8\n");
            sb.Append("                audio.position = [ FL FR FC LFE RL RR SL SR ]\n");
        }
        else
        {
            sb.Append("                audio.channels = 2\n");
            sb.Append("                audio.position = [ FL FR ]\n");
        }
        sb.Append("            }\n");

        sb.Append("            playback.props = {\n");
        sb.Append("                node.name      = \"").Append(PlaybackVirtualOutputNodeName).Append("\"\n");
        sb.Append("                node.passive   = true\n");
        sb.Append("                audio.channels = 2\n");
        sb.Append("                audio.position = [ FL FR ]\n");
        if (!string.IsNullOrWhiteSpace(_resolvedPlaybackNodeName))
        {
            sb.Append("                target.object  = \"").Append(EscapeSpaString(_resolvedPlaybackNodeName)).Append("\"\n");
        }
        sb.Append("            }\n");

        sb.Append("        }\n");
        sb.Append("    }\n");
        sb.Append("]\n");
        return sb.ToString();
    }

    public string? BuildMicConfigContent(MicDspSettings micSettings, string? rnNoisePluginPath)
    {
        ArgumentNullException.ThrowIfNull(micSettings);

        var stages = new List<(string InputPort, string OutputPort)>(6);
        var nodeLines = new List<string>(6);

        // Stage 1: RNNoise LADSPA (only when enabled and .so exists)
        if (micSettings.RnNoiseEnabled && !string.IsNullOrWhiteSpace(rnNoisePluginPath))
        {
            nodeLines.Add(
                "                    {\n" +
                "                        type    = ladspa\n" +
                "                        name    = rnnoise\n" +
                $"                        plugin  = \"{EscapeSpaString(rnNoisePluginPath.Trim())}\"\n" +
                "                        label   = noise_suppressor_mono\n" +
                "                        control = {\n" +
                $"                            \"VAD Threshold (%)\" = {FormatInvariant(DefaultVadThresholdPercent)}\n" +
                "                        }\n" +
                "                    }");
            stages.Add(("rnnoise:Input", "rnnoise:Output"));
        }

        // Stage 2: High-Pass Filter
        if (micSettings.HighPassEnabled && micSettings.HighPassHz > 0)
        {
            nodeLines.Add(FormatBiquadNode(
                name: "mic_hpf",
                label: "bq_highpass",
                freqHz: micSettings.HighPassHz,
                qFactor: 0.707,
                gainDb: null));
            stages.Add(("mic_hpf:In", "mic_hpf:Out"));
        }

        // Stage 3: 3-Band Voice EQ (120 Hz, 1000 Hz, 6000 Hz; Q = 1.0; non-zero only)
        AppendMicPeakingStageIfNonZero(nodeLines, stages, "mic_eq_low", MicDspSettings.LowBandFrequencyHz, micSettings.LowGainDb);
        AppendMicPeakingStageIfNonZero(nodeLines, stages, "mic_eq_mid", MicDspSettings.MidBandFrequencyHz, micSettings.MidGainDb);
        AppendMicPeakingStageIfNonZero(nodeLines, stages, "mic_eq_high", MicDspSettings.HighBandFrequencyHz, micSettings.HighGainDb);

        // Stage 4: Mic Preamp (non-zero only)
        if (Math.Abs(micSettings.GainDb) >= ZeroEpsilon)
        {
            nodeLines.Add(FormatBiquadNode(
                name: "mic_preamp",
                label: "bq_highshelf",
                freqHz: 0.0,
                qFactor: 1.0,
                gainDb: micSettings.GainDb));
            stages.Add(("mic_preamp:In", "mic_preamp:Out"));
        }

        if (stages.Count == 0)
        {
            return null;
        }

        string modelName = EscapeSpaString(_audioTarget.EndpointNameToken);
        string nodeDescription = $"Ungenuity Mic ({modelName})";

        var sb = new StringBuilder();
        AppendStandaloneHeader(sb);
        sb.Append("    {\n");
        sb.Append("        name = libpipewire-module-filter-chain\n");
        sb.Append("        args = {\n");
        sb.Append("            node.description = \"").Append(nodeDescription).Append("\"\n");
        sb.Append("            media.name       = \"").Append(nodeDescription).Append("\"\n");
        sb.Append("            filter.graph = {\n");
        sb.Append("                nodes = [\n");
        foreach (string node in nodeLines)
        {
            sb.Append(node).Append('\n');
        }
        sb.Append("                ]\n");

        if (stages.Count > 1)
        {
            sb.Append("                links = [\n");
            for (int i = 0; i < stages.Count - 1; i++)
            {
                sb.Append("                    { output = \"")
                    .Append(stages[i].OutputPort)
                    .Append("\" input = \"")
                    .Append(stages[i + 1].InputPort)
                    .Append("\" }\n");
            }
            sb.Append("                ]\n");
        }

        sb.Append("                inputs  = [ \"").Append(stages[0].InputPort).Append("\" ]\n");
        sb.Append("                outputs = [ \"").Append(stages[^1].OutputPort).Append("\" ]\n");
        sb.Append("            }\n");

        sb.Append("            capture.props = {\n");
        sb.Append("                node.name      = \"").Append(MicVirtualCaptureNodeName).Append("\"\n");
        sb.Append("                node.passive   = true\n");
        sb.Append("                audio.rate     = 48000\n");
        sb.Append("                audio.channels = 1\n");
        sb.Append("                audio.position = [ MONO ]\n");
        if (!string.IsNullOrWhiteSpace(_resolvedCaptureNodeName))
        {
            sb.Append("                target.object  = \"").Append(EscapeSpaString(_resolvedCaptureNodeName)).Append("\"\n");
        }
        sb.Append("            }\n");

        sb.Append("            playback.props = {\n");
        sb.Append("                node.name        = \"").Append(MicVirtualSourceNodeName).Append("\"\n");
        sb.Append("                node.description = \"").Append(nodeDescription).Append("\"\n");
        sb.Append("                media.class      = Audio/Source\n");
        sb.Append("                audio.rate       = 48000\n");
        sb.Append("                audio.channels   = 1\n");
        sb.Append("                audio.position   = [ MONO ]\n");
        sb.Append("            }\n");

        sb.Append("        }\n");
        sb.Append("    }\n");
        sb.Append("]\n");
        return sb.ToString();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposedFlag, 1) != 0)
        {
            return;
        }

        _writeLock.Wait();
        try
        {
            StopPlaybackProcessAndRestoreDefaultLocked();
            StopManagedProcess(ref _micProcess);
            _lastPlaybackConfigContent = null;
            _lastMicConfigContent = null;
        }
        finally
        {
            _writeLock.Release();
            _writeLock.Dispose();
        }
    }

    private async Task ApplyPlaybackLockedAsync(
        EqProfile eqProfile,
        SpatialMode spatialMode,
        string? heSuViWavPath,
        CancellationToken cancellationToken)
    {
        _hasAppliedPlayback = true;
        _lastEqProfile = eqProfile;
        _lastSpatialMode = spatialMode;
        _lastHeSuViWavPath = heSuViWavPath;

        string? content = BuildPlaybackConfigContent(eqProfile, spatialMode, heSuViWavPath);
        if (content is null)
        {
            _lastPlaybackConfigContent = null;
            await StopPlaybackProcessAndRestoreDefaultAsyncLocked(cancellationToken).ConfigureAwait(false);
            return;
        }

        if (IsProcessRunning(_playbackProcess) &&
            string.Equals(_lastPlaybackConfigContent, content, StringComparison.Ordinal))
        {
            return;
        }

        await LinuxAtomicFileWriter.WriteAllTextAsync(PlaybackConfigPath, content, cancellationToken)
            .ConfigureAwait(false);
        _lastPlaybackConfigContent = content;

        StopManagedProcess(ref _playbackProcess);

        string pipewireExe = _processRunner.FindExecutable(PipeWireExecutable) ?? PipeWireExecutable;
        _playbackProcess = StartPipeWireFilterChain(pipewireExe, PlaybackConfigPath);

        if (!string.IsNullOrWhiteSpace(_resolvedPlaybackNodeName))
        {
            _previousHardwareSinkNodeName = _resolvedPlaybackNodeName;
            bool switched = await TrySetDefaultSinkByNodeNameAsync(PlaybackVirtualSinkNodeName, cancellationToken)
                .ConfigureAwait(false);
            if (switched)
            {
                _switchedDefaultToVirtualSink = true;
            }
        }
    }

    private async Task ApplyMicDspLockedAsync(MicDspSettings micSettings, CancellationToken cancellationToken)
    {
        string? rnNoisePluginPath = micSettings.RnNoiseEnabled ? ResolveRnNoisePluginPath() : null;
        string? content = BuildMicConfigContent(micSettings, rnNoisePluginPath);
        if (content is null)
        {
            _lastMicConfigContent = null;
            StopManagedProcess(ref _micProcess);
            return;
        }

        if (IsProcessRunning(_micProcess) &&
            string.Equals(_lastMicConfigContent, content, StringComparison.Ordinal))
        {
            return;
        }

        await LinuxAtomicFileWriter.WriteAllTextAsync(MicConfigPath, content, cancellationToken)
            .ConfigureAwait(false);
        _lastMicConfigContent = content;

        StopManagedProcess(ref _micProcess);

        string pipewireExe = _processRunner.FindExecutable(PipeWireExecutable) ?? PipeWireExecutable;
        _micProcess = StartPipeWireFilterChain(pipewireExe, MicConfigPath);
    }

    private IManagedLinuxProcess StartPipeWireFilterChain(string pipewireExe, string configPath)
    {
        try
        {
            return _processRunner.StartManaged(pipewireExe, ["-c", configPath]);
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or InvalidOperationException)
        {
            throw new IOException($"Failed to start PipeWire filter-chain process using '{configPath}': {ex.Message}", ex);
        }
    }

    private async Task StopPlaybackProcessAndRestoreDefaultAsyncLocked(CancellationToken cancellationToken)
    {
        StopManagedProcess(ref _playbackProcess);

        if (_switchedDefaultToVirtualSink && !string.IsNullOrWhiteSpace(_previousHardwareSinkNodeName))
        {
            await TrySetDefaultSinkByNodeNameAsync(_previousHardwareSinkNodeName, cancellationToken)
                .ConfigureAwait(false);
        }

        _switchedDefaultToVirtualSink = false;
    }

    private void StopPlaybackProcessAndRestoreDefaultLocked()
    {
        StopManagedProcess(ref _playbackProcess);

        if (_switchedDefaultToVirtualSink && !string.IsNullOrWhiteSpace(_previousHardwareSinkNodeName))
        {
            try
            {
                Task.Run(() => TrySetDefaultSinkByNodeNameAsync(_previousHardwareSinkNodeName, CancellationToken.None))
                    .Wait(TimeSpan.FromSeconds(1));
            }
            catch
            {
                // Best-effort default sink restore during shutdown.
            }
        }

        _switchedDefaultToVirtualSink = false;
    }

    private async Task<bool> TrySetDefaultSinkByNodeNameAsync(string nodeName, CancellationToken cancellationToken)
    {
        try
        {
            int? nodeId = _endpointService is not null
                ? await _endpointService.TryResolveNodeIdAsync(nodeName, cancellationToken).ConfigureAwait(false)
                : await ResolveNodeIdViaPwDumpAsync(nodeName, cancellationToken).ConfigureAwait(false);

            if (!nodeId.HasValue)
            {
                return false;
            }

            string wpctlExe = _processRunner.FindExecutable(WpctlExecutable) ?? WpctlExecutable;
            LinuxProcessResult result = await _processRunner.RunAsync(
                wpctlExe,
                ["set-default", nodeId.Value.ToString(CultureInfo.InvariantCulture)],
                timeout: TimeSpan.FromSeconds(2),
                cancellationToken).ConfigureAwait(false);

            return result.ExitCode == 0;
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or InvalidOperationException or TimeoutException or AudioBackendException or OperationCanceledException)
        {
            return false;
        }
    }

    private async Task<int?> ResolveNodeIdViaPwDumpAsync(string nodeName, CancellationToken cancellationToken)
    {
        string pwDumpExe = _processRunner.FindExecutable(PipeWireEndpointService.PwDumpExecutable)
            ?? PipeWireEndpointService.PwDumpExecutable;
        LinuxProcessResult result = await _processRunner.RunAsync(
            pwDumpExe,
            [],
            timeout: TimeSpan.FromSeconds(2),
            cancellationToken).ConfigureAwait(false);

        if (result.ExitCode != 0)
        {
            return null;
        }

        PipeWireGraphSnapshot snapshot = PipeWireDumpParser.Parse(result.StandardOutput);
        PipeWireNodeInfo? node = snapshot.Nodes.FirstOrDefault(
            n => string.Equals(n.Name, nodeName, StringComparison.OrdinalIgnoreCase));
        return node?.Id;
    }

    private static bool IsProcessRunning(IManagedLinuxProcess? process) =>
        process is not null && !process.HasExited;

    private static void StopManagedProcess(ref IManagedLinuxProcess? process)
    {
        IManagedLinuxProcess? current = process;
        process = null;
        if (current is null)
        {
            return;
        }

        try
        {
            current.Terminate();
            current.Dispose();
        }
        catch
        {
            // Ignore teardown races.
        }
    }

    private static void AppendStandaloneHeader(StringBuilder sb)
    {
        sb.Append("# Generated by Ungenuity — do not edit manually.\n");
        sb.Append("context.properties = {\n");
        sb.Append("    log.level = 0\n");
        sb.Append("}\n\n");
        sb.Append("context.spa-libs = {\n");
        sb.Append("    audio.convert.* = audioconvert/libspa-audioconvert\n");
        sb.Append("    support.*       = support/libspa-support\n");
        sb.Append("}\n\n");
        sb.Append("context.modules = [\n");
        sb.Append("    {\n");
        sb.Append("        name = libpipewire-module-rt\n");
        sb.Append("        flags = [ ifexists nofail ]\n");
        sb.Append("    }\n");
        sb.Append("    { name = libpipewire-module-protocol-native }\n");
        sb.Append("    { name = libpipewire-module-client-node }\n");
        sb.Append("    { name = libpipewire-module-adapter }\n");
    }

    private static void AppendEqOnlyGraph(
        StringBuilder sb,
        double effectivePreampDb,
        IReadOnlyList<EqBand> activeBands)
    {
        var chainNames = new List<string>(1 + activeBands.Count) { "eq_preamp" };
        sb.Append("                nodes = [\n");
        sb.Append(FormatBiquadNode(
            name: "eq_preamp",
            label: "bq_highshelf",
            freqHz: 0.0,
            qFactor: 1.0,
            gainDb: effectivePreampDb)).Append('\n');

        for (int i = 0; i < activeBands.Count; i++)
        {
            EqBand band = activeBands[i];
            string nodeName = $"eq_band_{i}";
            chainNames.Add(nodeName);
            sb.Append(FormatBiquadNode(
                name: nodeName,
                label: "bq_peaking",
                freqHz: band.FrequencyHz,
                qFactor: band.QFactor,
                gainDb: band.GainDb)).Append('\n');
        }

        sb.Append("                ]\n");

        if (chainNames.Count > 1)
        {
            sb.Append("                links = [\n");
            for (int i = 0; i < chainNames.Count - 1; i++)
            {
                sb.Append("                    { output = \"")
                    .Append(chainNames[i])
                    .Append(":Out\" input = \"")
                    .Append(chainNames[i + 1])
                    .Append(":In\" }\n");
            }
            sb.Append("                ]\n");
        }
    }

    private static void AppendHeSuVi14Graph(
        StringBuilder sb,
        string wavPath,
        bool eqActive,
        double effectivePreampDb,
        IReadOnlyList<EqBand> activeBands)
    {
        string escapedWav = EscapeSpaString(wavPath);
        var links = new List<string>(40);

        sb.Append("                nodes = [\n");

        // 8 copy nodes for 7.1 surround input
        foreach (string copyNode in SurroundCopyNodes)
        {
            sb.Append("                    { type = builtin name = ").Append(copyNode).Append(" label = copy }\n");
        }

        // 14 convolver nodes (standard PipeWire sink-virtual-surround-7.1-hesuvi.conf layout)
        foreach (var entry in HeSuViChannelMap)
        {
            sb.Append("                    {\n");
            sb.Append("                        type   = builtin\n");
            sb.Append("                        name   = ").Append(entry.NodeName).Append('\n');
            sb.Append("                        label  = convolver\n");
            sb.Append("                        config = {\n");
            sb.Append("                            filename = \"").Append(escapedWav).Append("\"\n");
            sb.Append("                            channel  = ").Append(entry.ChannelIndex.ToString(CultureInfo.InvariantCulture)).Append('\n');
            sb.Append("                        }\n");
            sb.Append("                    }\n");

            links.Add($"{{ output = \"{entry.SourceCopy}:Out\" input = \"{entry.NodeName}:In\" }}");
            links.Add($"{{ output = \"{entry.NodeName}:Out\" input = \"{entry.TargetMixer}:In {entry.MixerInputIndex.ToString(CultureInfo.InvariantCulture)}\" }}");
        }

        // Mix L / Mix R
        sb.Append("                    { type = builtin name = mixL label = mixer }\n");
        sb.Append("                    { type = builtin name = mixR label = mixer }\n");
        links.Add("{ output = \"copyLFE:Out\" input = \"mixL:In 8\" }");
        links.Add("{ output = \"copyLFE:Out\" input = \"mixR:In 8\" }");

        string finalL = "mixL";
        string finalR = "mixR";

        if (eqActive)
        {
            finalL = AppendChannelEqChain(sb, links, "eq_L", "mixL", effectivePreampDb, activeBands);
            finalR = AppendChannelEqChain(sb, links, "eq_R", "mixR", effectivePreampDb, activeBands);
        }

        sb.Append("                ]\n");
        sb.Append("                links = [\n");
        foreach (string link in links)
        {
            sb.Append("                    ").Append(link).Append('\n');
        }
        sb.Append("                ]\n");
        sb.Append("                inputs  = [ \"copyFL:In\" \"copyFR:In\" \"copyFC:In\" \"copyLFE:In\" \"copyRL:In\" \"copyRR:In\" \"copySL:In\" \"copySR:In\" ]\n");
        sb.Append("                outputs = [ \"").Append(finalL).Append(":Out\" \"").Append(finalR).Append(":Out\" ]\n");
    }

    private static void AppendStereoConvolverGraph(
        StringBuilder sb,
        string wavPath,
        bool eqActive,
        double effectivePreampDb,
        IReadOnlyList<EqBand> activeBands)
    {
        string escapedWav = EscapeSpaString(wavPath);
        var links = new List<string>(24);

        sb.Append("                nodes = [\n");
        sb.Append("                    {\n");
        sb.Append("                        type   = builtin\n");
        sb.Append("                        name   = conv_L\n");
        sb.Append("                        label  = convolver\n");
        sb.Append("                        config = {\n");
        sb.Append("                            filename = \"").Append(escapedWav).Append("\"\n");
        sb.Append("                            channel  = 0\n");
        sb.Append("                        }\n");
        sb.Append("                    }\n");
        sb.Append("                    {\n");
        sb.Append("                        type   = builtin\n");
        sb.Append("                        name   = conv_R\n");
        sb.Append("                        label  = convolver\n");
        sb.Append("                        config = {\n");
        sb.Append("                            filename = \"").Append(escapedWav).Append("\"\n");
        sb.Append("                            channel  = 1\n");
        sb.Append("                        }\n");
        sb.Append("                    }\n");

        string finalL = "conv_L";
        string finalR = "conv_R";

        if (eqActive)
        {
            finalL = AppendChannelEqChain(sb, links, "eq_L", "conv_L", effectivePreampDb, activeBands);
            finalR = AppendChannelEqChain(sb, links, "eq_R", "conv_R", effectivePreampDb, activeBands);
        }

        sb.Append("                ]\n");

        if (links.Count > 0)
        {
            sb.Append("                links = [\n");
            foreach (string link in links)
            {
                sb.Append("                    ").Append(link).Append('\n');
            }
            sb.Append("                ]\n");
        }

        sb.Append("                inputs  = [ \"conv_L:In\" \"conv_R:In\" ]\n");
        sb.Append("                outputs = [ \"").Append(finalL).Append(":Out\" \"").Append(finalR).Append(":Out\" ]\n");
    }

    private static string AppendChannelEqChain(
        StringBuilder sb,
        List<string> links,
        string prefix,
        string upstreamNode,
        double effectivePreampDb,
        IReadOnlyList<EqBand> activeBands)
    {
        string preampNode = $"{prefix}_preamp";
        sb.Append(FormatBiquadNode(
            name: preampNode,
            label: "bq_highshelf",
            freqHz: 0.0,
            qFactor: 1.0,
            gainDb: effectivePreampDb)).Append('\n');
        links.Add($"{{ output = \"{upstreamNode}:Out\" input = \"{preampNode}:In\" }}");

        string previousNode = preampNode;
        for (int i = 0; i < activeBands.Count; i++)
        {
            EqBand band = activeBands[i];
            string bandNode = $"{prefix}_band_{i}";
            sb.Append(FormatBiquadNode(
                name: bandNode,
                label: "bq_peaking",
                freqHz: band.FrequencyHz,
                qFactor: band.QFactor,
                gainDb: band.GainDb)).Append('\n');
            links.Add($"{{ output = \"{previousNode}:Out\" input = \"{bandNode}:In\" }}");
            previousNode = bandNode;
        }

        return previousNode;
    }

    private static void AppendMicPeakingStageIfNonZero(
        List<string> nodeLines,
        List<(string InputPort, string OutputPort)> stages,
        string nodeName,
        double frequencyHz,
        double gainDb)
    {
        if (Math.Abs(gainDb) < ZeroEpsilon)
        {
            return;
        }

        nodeLines.Add(FormatBiquadNode(
            name: nodeName,
            label: "bq_peaking",
            freqHz: frequencyHz,
            qFactor: 1.0,
            gainDb: gainDb));
        stages.Add(($"{nodeName}:In", $"{nodeName}:Out"));
    }

    private static string FormatBiquadNode(
        string name,
        string label,
        double freqHz,
        double qFactor,
        double? gainDb)
    {
        var sb = new StringBuilder();
        sb.Append("                    {\n");
        sb.Append("                        type    = builtin\n");
        sb.Append("                        name    = ").Append(name).Append('\n');
        sb.Append("                        label   = ").Append(label).Append('\n');
        sb.Append("                        control = {\n");
        sb.Append("                            \"Freq\" = ").Append(FormatInvariant(freqHz)).Append('\n');
        sb.Append("                            \"Q\"    = ").Append(FormatInvariant(qFactor)).Append('\n');
        if (gainDb.HasValue)
        {
            sb.Append("                            \"Gain\" = ").Append(FormatInvariant(gainDb.Value)).Append('\n');
        }
        sb.Append("                        }\n");
        sb.Append("                    }");
        return sb.ToString();
    }

    internal static string FormatInvariant(double value)
    {
        double normalized = Math.Abs(value) < ZeroEpsilon ? 0.0 : value;
        return normalized.ToString("0.###", CultureInfo.InvariantCulture);
    }

    private static string EscapeSpaString(string value) =>
        value
            .Replace("\r", string.Empty, StringComparison.Ordinal)
            .Replace("\n", string.Empty, StringComparison.Ordinal)
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("\"", "\\\"", StringComparison.Ordinal);

    private static string? NormalizeNodeName(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
