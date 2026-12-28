using System.ComponentModel;
using System.Diagnostics;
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
    public const string PwCliExecutable = "pw-cli";
    public const string PlaybackConfigFileName = "ungenuity-playback.conf";
    public const string MicConfigFileName = "ungenuity-mic.conf";
    public const string PlaybackVirtualSinkNodeName = "ungenuity.playback.eq";
    public const string PlaybackVirtualOutputNodeName = "ungenuity.playback.eq.out";
    public const string MicVirtualSourceNodeName = "ungenuity.mic.dsp";
    public const string MicVirtualCaptureNodeName = "ungenuity.mic.dsp.in";
    public const double DefaultVadThresholdPercent = 50.0;
    public static readonly TimeSpan DefaultVirtualNodePollInterval = TimeSpan.FromMilliseconds(100);
    public static readonly TimeSpan DefaultVirtualNodePollTimeout = TimeSpan.FromMilliseconds(2000);
    public static readonly TimeSpan DefaultTeardownHandoffDelay = TimeSpan.FromMilliseconds(175);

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
    private readonly string? _appBaseDirectory;
    private readonly string? _userHomeDirectory;
    private readonly Func<string, bool> _fileExists;
    private readonly Func<string, string?> _environmentVariableReader;
    private readonly Func<string, int?> _wavChannelCountReader;
    private readonly TimeSpan _virtualNodePollInterval;
    private readonly TimeSpan _virtualNodePollTimeout;
    private readonly TimeSpan _teardownHandoffDelay;
    private readonly int _maxVirtualNodePollAttempts;
    private readonly SemaphoreSlim _writeLock = new(1, 1);

    private HeadsetAudioTarget _audioTarget = HeadsetAudioTarget.Cloud3Wired;
    private string? _resolvedPlaybackNodeName;
    private bool _resolvedPlaybackEndpointIsDefault;
    private string? _resolvedCaptureNodeName;
    private bool _resolvedCaptureEndpointIsDefault;

    private IManagedLinuxProcess? _playbackProcess;
    private string? _lastPlaybackConfigContent;
    private PlaybackTopologyKey? _activePlaybackTopology;
    private int? _cachedPlaybackNodeId;
    private bool _switchedDefaultToVirtualSink;
    private string? _previousHardwareSinkNodeName;

    private IManagedLinuxProcess? _micProcess;
    private string? _lastMicConfigContent;
    private MicTopologyKey? _activeMicTopology;
    private int? _cachedMicNodeId;
    private bool _switchedDefaultToVirtualSource;
    private string? _previousHardwareSourceNodeName;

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
        Func<string, int?>? wavChannelCountReader = null,
        TimeSpan? virtualNodePollInterval = null,
        TimeSpan? virtualNodePollTimeout = null,
        TimeSpan? teardownHandoffDelay = null,
        int? virtualNodePollMaxAttempts = null,
        string? appBaseDirectory = null,
        string? userHomeDirectory = null,
        Func<string, string?>? environmentVariableReader = null)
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
        _appBaseDirectory = appBaseDirectory;
        _userHomeDirectory = userHomeDirectory;
        _fileExists = fileExists ?? File.Exists;
        _environmentVariableReader = environmentVariableReader ?? Environment.GetEnvironmentVariable;
        _wavChannelCountReader = wavChannelCountReader ?? WavHeaderInspector.TryReadChannelCount;

        _virtualNodePollInterval = SanitizeNonNegative(virtualNodePollInterval ?? DefaultVirtualNodePollInterval);
        _virtualNodePollTimeout = SanitizeNonNegative(virtualNodePollTimeout ?? DefaultVirtualNodePollTimeout);
        _teardownHandoffDelay = SanitizeNonNegative(teardownHandoffDelay ?? DefaultTeardownHandoffDelay);
        if (virtualNodePollMaxAttempts.HasValue)
        {
            _maxVirtualNodePollAttempts = Math.Max(1, virtualNodePollMaxAttempts.Value);
        }
        else if (_virtualNodePollInterval > TimeSpan.Zero)
        {
            _maxVirtualNodePollAttempts = Math.Max(
                1,
                (int)Math.Ceiling(_virtualNodePollTimeout.TotalMilliseconds / _virtualNodePollInterval.TotalMilliseconds) + 1);
        }
        else
        {
            _maxVirtualNodePollAttempts = _virtualNodePollTimeout <= TimeSpan.Zero ? 1 : 20;
        }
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
            _resolvedPlaybackEndpointIsDefault = false;
            _resolvedCaptureNodeName = null;
            _resolvedCaptureEndpointIsDefault = false;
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
            _resolvedPlaybackEndpointIsDefault = playbackEndpoint?.IsDefault ?? false;
            _resolvedCaptureNodeName = NormalizeNodeName(captureEndpoint?.Id);
            _resolvedCaptureEndpointIsDefault = captureEndpoint?.IsDefault ?? false;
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
            appBaseDirectory: _appBaseDirectory,
            userHomeDirectory: _userHomeDirectory,
            fileExists: _fileExists,
            ladspaPathEnvironment: _environmentVariableReader(LinuxRnNoisePluginResolver.LadspaPathEnvironmentVariable) ?? string.Empty);

    public string? BuildPlaybackConfigContent(
        EqProfile eqProfile,
        SpatialMode spatialMode = SpatialMode.Off,
        string? heSuViWavPath = null) =>
        BuildPlaybackConfigContentCore(
            eqProfile,
            spatialMode,
            heSuViWavPath,
            allowFlatWhenActive: false,
            out _,
            out _,
            out _);

    private string? BuildPlaybackConfigContentCore(
        EqProfile eqProfile,
        SpatialMode spatialMode,
        string? heSuViWavPath,
        bool allowFlatWhenActive,
        out PlaybackTopologyKey? topologyKey,
        out double effectivePreampDb,
        out EqBand[]? fixedBands)
    {
        ArgumentNullException.ThrowIfNull(eqProfile);

        bool eqActive = DspRequirementPolicy.HasNonFlatEq(eqProfile);
        ResolveHeSuViWav(spatialMode, heSuViWavPath, out string? resolvedWavPath, out int? wavChannels);

        if (!eqActive && wavChannels is null && !allowFlatWhenActive)
        {
            topologyKey = null;
            effectivePreampDb = 0.0;
            fixedBands = null;
            return null;
        }

        fixedBands = NormalizeFixedTenBands(eqProfile);
        double maxPositiveBandDb = fixedBands.Max(static b => Math.Max(0.0, b.GainDb));
        effectivePreampDb = eqProfile.PreampDb - maxPositiveBandDb;

        topologyKey = new PlaybackTopologyKey(
            TargetHardwareNodeName: _resolvedPlaybackNodeName,
            EndpointNameToken: _audioTarget.EndpointNameToken,
            HeSuViActive: wavChannels is 14 or 2,
            ResolvedWavPath: resolvedWavPath,
            WavChannels: wavChannels);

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
            AppendHeSuVi14Graph(sb, resolvedWavPath, effectivePreampDb, fixedBands);
        }
        else if (wavChannels == 2 && resolvedWavPath is not null)
        {
            AppendStereoConvolverGraph(sb, resolvedWavPath, effectivePreampDb, fixedBands);
        }
        else
        {
            AppendEqOnlyGraph(sb, effectivePreampDb, fixedBands);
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

    public string? BuildMicConfigContent(MicDspSettings micSettings, string? rnNoisePluginPath) =>
        BuildMicConfigContentCore(
            micSettings,
            rnNoisePluginPath,
            out _,
            out _,
            out _);

    private string? BuildMicConfigContentCore(
        MicDspSettings micSettings,
        string? rnNoisePluginPath,
        out MicTopologyKey? topologyKey,
        out bool rnNoiseActive,
        out double effectiveHpfHz)
    {
        ArgumentNullException.ThrowIfNull(micSettings);

        rnNoiseActive = micSettings.RnNoiseEnabled && !string.IsNullOrWhiteSpace(rnNoisePluginPath);
        bool hpfActive = micSettings.HighPassEnabled && micSettings.HighPassHz > 0;
        bool anyToneOrGainActive =
            Math.Abs(micSettings.LowGainDb) >= ZeroEpsilon ||
            Math.Abs(micSettings.MidGainDb) >= ZeroEpsilon ||
            Math.Abs(micSettings.HighGainDb) >= ZeroEpsilon ||
            Math.Abs(micSettings.GainDb) >= ZeroEpsilon;

        if (!rnNoiseActive && !hpfActive && !anyToneOrGainActive)
        {
            topologyKey = null;
            effectiveHpfHz = 0.0;
            return null;
        }

        string? normalizedPluginPath = rnNoiseActive ? rnNoisePluginPath!.Trim() : null;
        effectiveHpfHz = hpfActive ? micSettings.HighPassHz : 0.0;

        topologyKey = new MicTopologyKey(
            TargetCaptureNodeName: _resolvedCaptureNodeName,
            EndpointNameToken: _audioTarget.EndpointNameToken,
            RnNoiseActive: rnNoiseActive,
            ResolvedRnNoisePath: normalizedPluginPath);

        var stages = new List<(string InputPort, string OutputPort)>(6);
        var nodeLines = new List<string>(6);

        // Stage 1: RNNoise LADSPA (only when enabled and .so exists)
        if (rnNoiseActive && normalizedPluginPath is not null)
        {
            nodeLines.Add(
                "                    {\n" +
                "                        type    = ladspa\n" +
                "                        name    = rnnoise\n" +
                $"                        plugin = \"{LinuxRnNoisePluginResolver.PluginName}\"\n" +
                "                        label   = noise_suppressor_mono\n" +
                "                        control = {\n" +
                $"                            \"VAD Threshold (%)\" = {FormatInvariant(DefaultVadThresholdPercent)}\n" +
                "                        }\n" +
                "                    }");
            stages.Add(("rnnoise:Input", "rnnoise:Output"));
        }

        // Stage 2: High-Pass Filter (kept in graph with Freq = 0 when bypassed while mic DSP is active)
        nodeLines.Add(FormatBiquadNode(
            name: "mic_hpf",
            label: "bq_highpass",
            freqHz: effectiveHpfHz,
            qFactor: 0.707,
            gainDb: null));
        stages.Add(("mic_hpf:In", "mic_hpf:Out"));

        // Stage 3: Fixed 3-Band Voice EQ (120 Hz, 1000 Hz, 6000 Hz; Q = 1.0)
        nodeLines.Add(FormatBiquadNode("mic_eq_low", "bq_peaking", MicDspSettings.LowBandFrequencyHz, 1.0, micSettings.LowGainDb));
        stages.Add(("mic_eq_low:In", "mic_eq_low:Out"));
        nodeLines.Add(FormatBiquadNode("mic_eq_mid", "bq_peaking", MicDspSettings.MidBandFrequencyHz, 1.0, micSettings.MidGainDb));
        stages.Add(("mic_eq_mid:In", "mic_eq_mid:Out"));
        nodeLines.Add(FormatBiquadNode("mic_eq_high", "bq_peaking", MicDspSettings.HighBandFrequencyHz, 1.0, micSettings.HighGainDb));
        stages.Add(("mic_eq_high:In", "mic_eq_high:Out"));

        // Stage 4: Fixed Mic Preamp
        nodeLines.Add(FormatBiquadNode("mic_preamp", "bq_highshelf", 0.0, 1.0, micSettings.GainDb));
        stages.Add(("mic_preamp:In", "mic_preamp:Out"));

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
            RestoreDefaultsAndStopAllProcessesLocked();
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

        ResolveHeSuViWav(spatialMode, heSuViWavPath, out string? resolvedWavPath, out int? wavChannels);
        var nextTopology = new PlaybackTopologyKey(
            TargetHardwareNodeName: _resolvedPlaybackNodeName,
            EndpointNameToken: _audioTarget.EndpointNameToken,
            HeSuViActive: wavChannels is 14 or 2,
            ResolvedWavPath: resolvedWavPath,
            WavChannels: wavChannels);

        bool isRunning = IsProcessRunning(_playbackProcess);
        if (!isRunning)
        {
            _cachedPlaybackNodeId = null;
            _activePlaybackTopology = null;
        }

        bool sameTopology = isRunning && Equals(_activePlaybackTopology, nextTopology);

        string? content = BuildPlaybackConfigContentCore(
            eqProfile,
            spatialMode,
            heSuViWavPath,
            allowFlatWhenActive: sameTopology,
            out PlaybackTopologyKey? resolvedTopology,
            out double effectivePreampDb,
            out EqBand[]? fixedBands);

        if (content is null || resolvedTopology is null || fixedBands is null)
        {
            _lastPlaybackConfigContent = null;
            _activePlaybackTopology = null;
            _cachedPlaybackNodeId = null;
            await StopPlaybackProcessAndRestoreDefaultAsyncLocked(cancellationToken).ConfigureAwait(false);
            return;
        }

        if (sameTopology && string.Equals(_lastPlaybackConfigContent, content, StringComparison.Ordinal))
        {
            return;
        }

        await LinuxAtomicFileWriter.WriteAllTextAsync(PlaybackConfigPath, content, cancellationToken)
            .ConfigureAwait(false);

        if (sameTopology)
        {
            string propsPayload = BuildPlaybackPropsPayload(
                isConvolverStereoDualChain: resolvedTopology.WavChannels is 14 or 2,
                effectivePreampDb,
                fixedBands);

            int? nodeId = _cachedPlaybackNodeId;
            if (!nodeId.HasValue)
            {
                nodeId = await TryResolveVirtualNodeIdViaPwDumpAsync(PlaybackVirtualSinkNodeName, cancellationToken)
                    .ConfigureAwait(false);
                _cachedPlaybackNodeId = nodeId;
            }

            if (nodeId.HasValue &&
                await TryPushLivePropsAsync(nodeId.Value, propsPayload, cancellationToken).ConfigureAwait(false))
            {
                _lastPlaybackConfigContent = content;
                return;
            }

            _cachedPlaybackNodeId = null;
        }

        bool shouldSwitchDefault = await ShouldSwitchDefaultToVirtualAsync(
            _resolvedPlaybackNodeName,
            PlaybackVirtualSinkNodeName,
            isCapture: false,
            _resolvedPlaybackEndpointIsDefault,
            _switchedDefaultToVirtualSink,
            cancellationToken).ConfigureAwait(false);

        StopManagedProcess(ref _playbackProcess);
        _cachedPlaybackNodeId = null;
        _activePlaybackTopology = null;

        string pipewireExe = _processRunner.FindExecutable(PipeWireExecutable) ?? PipeWireExecutable;
        _playbackProcess = StartPipeWireFilterChain(pipewireExe, PlaybackConfigPath);
        _lastPlaybackConfigContent = content;
        _activePlaybackTopology = resolvedTopology;

        if (shouldSwitchDefault)
        {
            _previousHardwareSinkNodeName = _resolvedPlaybackNodeName;
            int? virtualNodeId = await WaitForVirtualNodeIdViaPwDumpAsync(
                PlaybackVirtualSinkNodeName,
                _playbackProcess,
                cancellationToken).ConfigureAwait(false);

            if (virtualNodeId.HasValue)
            {
                _cachedPlaybackNodeId = virtualNodeId;
                _switchedDefaultToVirtualSink = await TryWpctlSetDefaultAsync(virtualNodeId.Value, cancellationToken)
                    .ConfigureAwait(false);
            }
            else
            {
                _switchedDefaultToVirtualSink = false;
            }
        }
        else
        {
            _switchedDefaultToVirtualSink = false;
        }
    }

    private async Task ApplyMicDspLockedAsync(MicDspSettings micSettings, CancellationToken cancellationToken)
    {
        string? rnNoisePluginPath = micSettings.RnNoiseEnabled ? ResolveRnNoisePluginPath() : null;
        string? content = BuildMicConfigContentCore(
            micSettings,
            rnNoisePluginPath,
            out MicTopologyKey? resolvedTopology,
            out bool rnNoiseActive,
            out double effectiveHpfHz);

        if (content is null || resolvedTopology is null)
        {
            _lastMicConfigContent = null;
            _activeMicTopology = null;
            _cachedMicNodeId = null;
            await StopMicProcessAndRestoreDefaultAsyncLocked(cancellationToken).ConfigureAwait(false);
            return;
        }

        bool isRunning = IsProcessRunning(_micProcess);
        if (!isRunning)
        {
            _cachedMicNodeId = null;
            _activeMicTopology = null;
        }

        bool sameTopology = isRunning && Equals(_activeMicTopology, resolvedTopology);
        if (sameTopology && string.Equals(_lastMicConfigContent, content, StringComparison.Ordinal))
        {
            return;
        }

        await LinuxAtomicFileWriter.WriteAllTextAsync(MicConfigPath, content, cancellationToken)
            .ConfigureAwait(false);

        if (sameTopology)
        {
            string propsPayload = BuildMicPropsPayload(rnNoiseActive, effectiveHpfHz, micSettings);

            int? nodeId = _cachedMicNodeId;
            if (!nodeId.HasValue)
            {
                nodeId = await TryResolveVirtualNodeIdViaPwDumpAsync(MicVirtualSourceNodeName, cancellationToken)
                    .ConfigureAwait(false);
                _cachedMicNodeId = nodeId;
            }

            if (nodeId.HasValue &&
                await TryPushLivePropsAsync(nodeId.Value, propsPayload, cancellationToken).ConfigureAwait(false))
            {
                _lastMicConfigContent = content;
                return;
            }

            _cachedMicNodeId = null;
        }

        bool shouldSwitchDefault = await ShouldSwitchDefaultToVirtualAsync(
            _resolvedCaptureNodeName,
            MicVirtualSourceNodeName,
            isCapture: true,
            _resolvedCaptureEndpointIsDefault,
            _switchedDefaultToVirtualSource,
            cancellationToken).ConfigureAwait(false);

        StopManagedProcess(ref _micProcess);
        _cachedMicNodeId = null;
        _activeMicTopology = null;

        string pipewireExe = _processRunner.FindExecutable(PipeWireExecutable) ?? PipeWireExecutable;
        IReadOnlyDictionary<string, string>? environmentVariables = null;
        if (rnNoiseActive && !string.IsNullOrWhiteSpace(rnNoisePluginPath))
        {
            string? existingLadspaPath = _environmentVariableReader(LinuxRnNoisePluginResolver.LadspaPathEnvironmentVariable);
            string childLadspaPath = LinuxRnNoisePluginResolver.BuildChildLadspaPath(
                rnNoisePluginPath,
                existingLadspaPath ?? string.Empty);
            if (!string.IsNullOrWhiteSpace(childLadspaPath))
            {
                environmentVariables = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    [LinuxRnNoisePluginResolver.LadspaPathEnvironmentVariable] = childLadspaPath,
                };
            }
        }

        _micProcess = StartPipeWireFilterChain(pipewireExe, MicConfigPath, environmentVariables);
        _lastMicConfigContent = content;
        _activeMicTopology = resolvedTopology;

        if (shouldSwitchDefault)
        {
            _previousHardwareSourceNodeName = _resolvedCaptureNodeName;
            int? virtualNodeId = await WaitForVirtualNodeIdViaPwDumpAsync(
                MicVirtualSourceNodeName,
                _micProcess,
                cancellationToken).ConfigureAwait(false);

            if (virtualNodeId.HasValue)
            {
                _cachedMicNodeId = virtualNodeId;
                _switchedDefaultToVirtualSource = await TryWpctlSetDefaultAsync(virtualNodeId.Value, cancellationToken)
                    .ConfigureAwait(false);
            }
            else
            {
                _switchedDefaultToVirtualSource = false;
            }
        }
        else
        {
            _switchedDefaultToVirtualSource = false;
        }
    }

    private IManagedLinuxProcess StartPipeWireFilterChain(
        string pipewireExe,
        string configPath,
        IReadOnlyDictionary<string, string>? environmentVariables = null)
    {
        try
        {
            return _processRunner.StartManaged(
                pipewireExe,
                ["-c", configPath],
                environmentVariables: environmentVariables);
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or InvalidOperationException)
        {
            throw new IOException($"Failed to start PipeWire filter-chain process using '{configPath}': {ex.Message}", ex);
        }
    }

    private async Task StopPlaybackProcessAndRestoreDefaultAsyncLocked(CancellationToken cancellationToken)
    {
        try
        {
            bool processRunning = IsProcessRunning(_playbackProcess);
            if (processRunning || _switchedDefaultToVirtualSink)
            {
                bool restored = await TryRestoreHardwareDefaultBeforeStopAsync(
                    isCapture: false,
                    PlaybackVirtualSinkNodeName,
                    _previousHardwareSinkNodeName,
                    _resolvedPlaybackNodeName,
                    _switchedDefaultToVirtualSink,
                    cancellationToken).ConfigureAwait(false);

                if (restored && processRunning && _teardownHandoffDelay > TimeSpan.Zero)
                {
                    await Task.Delay(_teardownHandoffDelay, cancellationToken).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            StopManagedProcess(ref _playbackProcess);
            _activePlaybackTopology = null;
            _cachedPlaybackNodeId = null;
            _switchedDefaultToVirtualSink = false;
            _previousHardwareSinkNodeName = null;
        }
    }

    private async Task StopMicProcessAndRestoreDefaultAsyncLocked(CancellationToken cancellationToken)
    {
        try
        {
            bool processRunning = IsProcessRunning(_micProcess);
            if (processRunning || _switchedDefaultToVirtualSource)
            {
                bool restored = await TryRestoreHardwareDefaultBeforeStopAsync(
                    isCapture: true,
                    MicVirtualSourceNodeName,
                    _previousHardwareSourceNodeName,
                    _resolvedCaptureNodeName,
                    _switchedDefaultToVirtualSource,
                    cancellationToken).ConfigureAwait(false);

                if (restored && processRunning && _teardownHandoffDelay > TimeSpan.Zero)
                {
                    await Task.Delay(_teardownHandoffDelay, cancellationToken).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            StopManagedProcess(ref _micProcess);
            _activeMicTopology = null;
            _cachedMicNodeId = null;
            _switchedDefaultToVirtualSource = false;
            _previousHardwareSourceNodeName = null;
        }
    }

    private void RestoreDefaultsAndStopAllProcessesLocked()
    {
        bool playbackRunning = IsProcessRunning(_playbackProcess);
        bool micRunning = IsProcessRunning(_micProcess);
        bool restoredAny = false;

        try
        {
            if (playbackRunning || _switchedDefaultToVirtualSink)
            {
                try
                {
                    Task<bool> restorePlayback = Task.Run(() => TryRestoreHardwareDefaultBeforeStopAsync(
                        isCapture: false,
                        PlaybackVirtualSinkNodeName,
                        _previousHardwareSinkNodeName,
                        _resolvedPlaybackNodeName,
                        _switchedDefaultToVirtualSink,
                        CancellationToken.None));
                    if (restorePlayback.Wait(TimeSpan.FromSeconds(2)) && restorePlayback.Result)
                    {
                        restoredAny = true;
                    }
                }
                catch
                {
                    // Best-effort default sink restore during shutdown.
                }
            }

            if (micRunning || _switchedDefaultToVirtualSource)
            {
                try
                {
                    Task<bool> restoreMic = Task.Run(() => TryRestoreHardwareDefaultBeforeStopAsync(
                        isCapture: true,
                        MicVirtualSourceNodeName,
                        _previousHardwareSourceNodeName,
                        _resolvedCaptureNodeName,
                        _switchedDefaultToVirtualSource,
                        CancellationToken.None));
                    if (restoreMic.Wait(TimeSpan.FromSeconds(2)) && restoreMic.Result)
                    {
                        restoredAny = true;
                    }
                }
                catch
                {
                    // Best-effort default source restore during shutdown.
                }
            }

            if (restoredAny && (playbackRunning || micRunning) && _teardownHandoffDelay > TimeSpan.Zero)
            {
                Thread.Sleep(_teardownHandoffDelay);
            }
        }
        finally
        {
            StopManagedProcess(ref _playbackProcess);
            StopManagedProcess(ref _micProcess);
            _lastPlaybackConfigContent = null;
            _activePlaybackTopology = null;
            _cachedPlaybackNodeId = null;
            _switchedDefaultToVirtualSink = false;
            _previousHardwareSinkNodeName = null;
            _lastMicConfigContent = null;
            _activeMicTopology = null;
            _cachedMicNodeId = null;
            _switchedDefaultToVirtualSource = false;
            _previousHardwareSourceNodeName = null;
        }
    }

    private async Task<bool> ShouldSwitchDefaultToVirtualAsync(
        string? hardwareNodeName,
        string virtualNodeName,
        bool isCapture,
        bool resolvedEndpointWasDefault,
        bool alreadySwitchedToVirtual,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(hardwareNodeName))
        {
            return false;
        }

        PipeWireGraphSnapshot? snapshot = await TryQueryGraphViaPwDumpAsync(cancellationToken).ConfigureAwait(false);
        string? currentDefault = isCapture ? snapshot?.DefaultSourceName : snapshot?.DefaultSinkName;
        if (!string.IsNullOrWhiteSpace(currentDefault))
        {
            return string.Equals(currentDefault, hardwareNodeName, StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(currentDefault, virtualNodeName, StringComparison.OrdinalIgnoreCase);
        }

        return resolvedEndpointWasDefault || alreadySwitchedToVirtual;
    }

    private async Task<bool> TryRestoreHardwareDefaultBeforeStopAsync(
        bool isCapture,
        string virtualNodeName,
        string? previousHardwareNodeName,
        string? resolvedHardwareNodeName,
        bool switchedFlag,
        CancellationToken cancellationToken)
    {
        string? restoreTarget = previousHardwareNodeName ?? resolvedHardwareNodeName;
        if (string.IsNullOrWhiteSpace(restoreTarget))
        {
            return false;
        }

        PipeWireGraphSnapshot? snapshot = await TryQueryGraphViaPwDumpAsync(cancellationToken).ConfigureAwait(false);
        string? currentDefault = isCapture ? snapshot?.DefaultSourceName : snapshot?.DefaultSinkName;

        bool shouldRestore = !string.IsNullOrWhiteSpace(currentDefault)
            ? string.Equals(currentDefault, virtualNodeName, StringComparison.OrdinalIgnoreCase)
            : switchedFlag;

        if (!shouldRestore)
        {
            return false;
        }

        int? nodeId = snapshot?.Nodes.FirstOrDefault(
            n => string.Equals(n.Name, restoreTarget, StringComparison.OrdinalIgnoreCase))?.Id;

        if (!nodeId.HasValue && _endpointService is not null)
        {
            try
            {
                nodeId = await _endpointService.TryResolveNodeIdAsync(restoreTarget, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is Win32Exception or IOException or InvalidOperationException or TimeoutException or AudioBackendException or OperationCanceledException)
            {
                nodeId = null;
            }
        }

        if (!nodeId.HasValue)
        {
            return false;
        }

        return await TryWpctlSetDefaultAsync(nodeId.Value, cancellationToken).ConfigureAwait(false);
    }

    private async Task<int?> WaitForVirtualNodeIdViaPwDumpAsync(
        string nodeName,
        IManagedLinuxProcess? process,
        CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        int attempt = 0;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            PipeWireGraphSnapshot? snapshot = await TryQueryGraphViaPwDumpAsync(cancellationToken).ConfigureAwait(false);
            PipeWireNodeInfo? node = snapshot?.Nodes.FirstOrDefault(
                n => string.Equals(n.Name, nodeName, StringComparison.OrdinalIgnoreCase));
            if (node is not null)
            {
                return node.Id;
            }

            attempt++;
            if ((process is not null && process.HasExited) ||
                attempt >= _maxVirtualNodePollAttempts ||
                stopwatch.Elapsed >= _virtualNodePollTimeout)
            {
                return null;
            }

            if (_virtualNodePollInterval > TimeSpan.Zero)
            {
                TimeSpan remaining = _virtualNodePollTimeout - stopwatch.Elapsed;
                TimeSpan delay = remaining < _virtualNodePollInterval ? remaining : _virtualNodePollInterval;
                if (delay > TimeSpan.Zero)
                {
                    await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
                }
            }
        }
    }

    private async Task<bool> TryWpctlSetDefaultAsync(int nodeId, CancellationToken cancellationToken)
    {
        try
        {
            string wpctlExe = _processRunner.FindExecutable(WpctlExecutable) ?? WpctlExecutable;
            LinuxProcessResult result = await _processRunner.RunAsync(
                wpctlExe,
                ["set-default", nodeId.ToString(CultureInfo.InvariantCulture)],
                timeout: TimeSpan.FromSeconds(2),
                cancellationToken).ConfigureAwait(false);

            return result.ExitCode == 0;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or InvalidOperationException or TimeoutException or AudioBackendException or OperationCanceledException)
        {
            return false;
        }
    }

    private async Task<PipeWireGraphSnapshot?> TryQueryGraphViaPwDumpAsync(CancellationToken cancellationToken)
    {
        try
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

            return PipeWireDumpParser.Parse(result.StandardOutput);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or InvalidOperationException or TimeoutException or AudioBackendException or OperationCanceledException)
        {
            return null;
        }
    }

    private async Task<int?> TryResolveVirtualNodeIdViaPwDumpAsync(string nodeName, CancellationToken cancellationToken)
    {
        PipeWireGraphSnapshot? snapshot = await TryQueryGraphViaPwDumpAsync(cancellationToken).ConfigureAwait(false);
        return snapshot?.Nodes.FirstOrDefault(
            n => string.Equals(n.Name, nodeName, StringComparison.OrdinalIgnoreCase))?.Id;
    }

    private async Task<bool> TryPushLivePropsAsync(
        int nodeId,
        string propsPayload,
        CancellationToken cancellationToken)
    {
        string? pwCliExe = _processRunner.FindExecutable(PwCliExecutable);
        if (pwCliExe is null)
        {
            return false;
        }

        try
        {
            LinuxProcessResult result = await _processRunner.RunAsync(
                pwCliExe,
                ["s", nodeId.ToString(CultureInfo.InvariantCulture), "Props", propsPayload],
                timeout: TimeSpan.FromSeconds(2),
                cancellationToken).ConfigureAwait(false);

            return result.ExitCode == 0;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or InvalidOperationException or TimeoutException or OperationCanceledException)
        {
            return false;
        }
    }

    private static TimeSpan SanitizeNonNegative(TimeSpan value) =>
        value < TimeSpan.Zero ? TimeSpan.Zero : value;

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

    private void ResolveHeSuViWav(
        SpatialMode spatialMode,
        string? heSuViWavPath,
        out string? resolvedWavPath,
        out int? wavChannels)
    {
        resolvedWavPath = null;
        wavChannels = null;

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
    }

    private static EqBand[] NormalizeFixedTenBands(EqProfile eqProfile)
    {
        IReadOnlyList<double> canonicalFreqs = EqProfile.DefaultBandFrequenciesHz;
        var result = new EqBand[canonicalFreqs.Count];

        for (int i = 0; i < canonicalFreqs.Count; i++)
        {
            double freq = canonicalFreqs[i];
            EqBand? match = null;
            for (int j = 0; j < eqProfile.Bands.Count; j++)
            {
                EqBand candidate = eqProfile.Bands[j];
                if (Math.Abs(candidate.FrequencyHz - freq) <= 0.5)
                {
                    match = candidate;
                    break;
                }
            }

            double gain = match is not null && Math.Abs(match.GainDb) >= ZeroEpsilon
                ? match.GainDb
                : 0.0;
            double q = match is not null && match.QFactor > 0
                ? match.QFactor
                : 1.41;

            result[i] = new EqBand(freq, gain, q);
        }

        return result;
    }

    private static string BuildPlaybackPropsPayload(
        bool isConvolverStereoDualChain,
        double effectivePreampDb,
        IReadOnlyList<EqBand> fixedBands)
    {
        var sb = new StringBuilder();
        sb.Append("{ params = [ ");

        if (isConvolverStereoDualChain)
        {
            AppendEqPropsParams(sb, "eq_L", effectivePreampDb, fixedBands);
            AppendEqPropsParams(sb, "eq_R", effectivePreampDb, fixedBands);
        }
        else
        {
            AppendEqPropsParams(sb, "eq", effectivePreampDb, fixedBands);
        }

        sb.Append("] }");
        return sb.ToString();
    }

    private static void AppendEqPropsParams(
        StringBuilder sb,
        string prefix,
        double effectivePreampDb,
        IReadOnlyList<EqBand> fixedBands)
    {
        sb.Append('"').Append(prefix).Append("_preamp:Gain\" ")
            .Append(FormatSpaFloat(effectivePreampDb)).Append(' ');

        for (int i = 0; i < fixedBands.Count; i++)
        {
            sb.Append('"').Append(prefix).Append("_band_")
                .Append(i.ToString(CultureInfo.InvariantCulture))
                .Append(":Gain\" ")
                .Append(FormatSpaFloat(fixedBands[i].GainDb)).Append(' ');
        }
    }

    private static string BuildMicPropsPayload(
        bool rnNoiseActive,
        double effectiveHpfHz,
        MicDspSettings micSettings)
    {
        var sb = new StringBuilder();
        sb.Append("{ params = [ ");

        if (rnNoiseActive)
        {
            sb.Append("\"rnnoise:VAD Threshold (%)\" ")
                .Append(FormatSpaFloat(DefaultVadThresholdPercent)).Append(' ');
        }

        sb.Append("\"mic_hpf:Freq\" ").Append(FormatSpaFloat(effectiveHpfHz)).Append(' ');
        sb.Append("\"mic_eq_low:Gain\" ").Append(FormatSpaFloat(micSettings.LowGainDb)).Append(' ');
        sb.Append("\"mic_eq_mid:Gain\" ").Append(FormatSpaFloat(micSettings.MidGainDb)).Append(' ');
        sb.Append("\"mic_eq_high:Gain\" ").Append(FormatSpaFloat(micSettings.HighGainDb)).Append(' ');
        sb.Append("\"mic_preamp:Gain\" ").Append(FormatSpaFloat(micSettings.GainDb)).Append(' ');
        sb.Append("] }");
        return sb.ToString();
    }

    private static void AppendEqOnlyGraph(
        StringBuilder sb,
        double effectivePreampDb,
        IReadOnlyList<EqBand> fixedBands)
    {
        var chainNames = new List<string>(1 + fixedBands.Count) { "eq_preamp" };
        sb.Append("                nodes = [\n");
        sb.Append(FormatBiquadNode(
            name: "eq_preamp",
            label: "bq_highshelf",
            freqHz: 0.0,
            qFactor: 1.0,
            gainDb: effectivePreampDb)).Append('\n');

        for (int i = 0; i < fixedBands.Count; i++)
        {
            EqBand band = fixedBands[i];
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

    private static void AppendHeSuVi14Graph(
        StringBuilder sb,
        string wavPath,
        double effectivePreampDb,
        IReadOnlyList<EqBand> fixedBands)
    {
        string escapedWav = EscapeSpaString(wavPath);
        var links = new List<string>(64);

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

        // Always emit fixed 10-band EQ chains so slider edits and Bypass never alter graph topology.
        string finalL = AppendChannelEqChain(sb, links, "eq_L", "mixL", effectivePreampDb, fixedBands);
        string finalR = AppendChannelEqChain(sb, links, "eq_R", "mixR", effectivePreampDb, fixedBands);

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
        double effectivePreampDb,
        IReadOnlyList<EqBand> fixedBands)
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

        // Always emit fixed 10-band EQ chains so slider edits and Bypass never alter graph topology.
        string finalL = AppendChannelEqChain(sb, links, "eq_L", "conv_L", effectivePreampDb, fixedBands);
        string finalR = AppendChannelEqChain(sb, links, "eq_R", "conv_R", effectivePreampDb, fixedBands);

        sb.Append("                ]\n");

        sb.Append("                links = [\n");
        foreach (string link in links)
        {
            sb.Append("                    ").Append(link).Append('\n');
        }
        sb.Append("                ]\n");

        sb.Append("                inputs  = [ \"conv_L:In\" \"conv_R:In\" ]\n");
        sb.Append("                outputs = [ \"").Append(finalL).Append(":Out\" \"").Append(finalR).Append(":Out\" ]\n");
    }

    private static string AppendChannelEqChain(
        StringBuilder sb,
        List<string> links,
        string prefix,
        string upstreamNode,
        double effectivePreampDb,
        IReadOnlyList<EqBand> fixedBands)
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
        for (int i = 0; i < fixedBands.Count; i++)
        {
            EqBand band = fixedBands[i];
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
            sb.Append("                            \"Gain\" = ").Append(FormatSpaFloat(gainDb.Value)).Append('\n');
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

    internal static string FormatSpaFloat(double value)
    {
        double normalized = Math.Abs(value) < ZeroEpsilon ? 0.0 : value;
        return normalized.ToString("0.0##", CultureInfo.InvariantCulture);
    }

    private sealed record PlaybackTopologyKey(
        string? TargetHardwareNodeName,
        string EndpointNameToken,
        bool HeSuViActive,
        string? ResolvedWavPath,
        int? WavChannels);

    private sealed record MicTopologyKey(
        string? TargetCaptureNodeName,
        string EndpointNameToken,
        bool RnNoiseActive,
        string? ResolvedRnNoisePath);

    private static string EscapeSpaString(string value) =>
        value
            .Replace("\r", string.Empty, StringComparison.Ordinal)
            .Replace("\n", string.Empty, StringComparison.Ordinal)
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("\"", "\\\"", StringComparison.Ordinal);

    private static string? NormalizeNodeName(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
