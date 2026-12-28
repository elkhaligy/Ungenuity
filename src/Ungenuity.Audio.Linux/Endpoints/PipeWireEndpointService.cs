using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.Globalization;
using System.Text;
using Ungenuity.Audio.Linux.Process;
using Ungenuity.Core.Interfaces;
using Ungenuity.Core.Models;

namespace Ungenuity.Audio.Linux.Endpoints;

public sealed class PipeWireEndpointService : IAudioEndpointService
{
    public const string PwDumpExecutable = "pw-dump";
    public const string WpctlExecutable = "wpctl";
    public const string PwCatExecutable = "pw-cat";

    private const float VolumeChangeEpsilon = 0.001f;
    private const long PeakStaleTimeoutMs = 300;
    private const int MaxMonitorFrameChars = 4 * 1024 * 1024;
    private static readonly TimeSpan DefaultMonitorDebounceDelay = TimeSpan.FromMilliseconds(150);

    private readonly ILinuxProcessRunner _processRunner;
    private readonly bool _enableMonitoring;
    private readonly TimeSpan _monitorDebounceDelay;
    private readonly ConcurrentDictionary<string, int> _nodeIdsByName = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<int, byte> _knownRelevantObjectIds = new();
    private readonly Lock _monitorGate = new();
    private readonly Lock _micMeterGate = new();
    private readonly Lock _stateGate = new();

    private HeadsetAudioTarget _audioTarget;
    private string? _resolvedPlaybackNodeName;
    private string? _resolvedCaptureNodeName;
    private string? _lastHardwareTopologySignature;
    private (float Volume, bool Muted)? _lastPlaybackState;
    private (float Volume, bool Muted)? _lastCaptureState;

    private IManagedLinuxProcess? _monitorProcess;
    private CancellationTokenSource? _monitorCts;
    private Task? _monitorTask;
    private bool _monitorStartAttempted;

    private IManagedLinuxProcess? _micMeterProcess;
    private CancellationTokenSource? _micMeterCts;
    private Task? _micMeterTask;
    private string? _meteredCaptureNodeName;
    private volatile bool _micMeteringRequested;
    private int _micPeakBits;
    private long _lastMicFrameTicks;
    private int _disposedFlag;

    public PipeWireEndpointService(
        ILinuxProcessRunner? processRunner = null,
        HeadsetAudioTarget? initialAudioTarget = null,
        bool enableMonitoring = true,
        TimeSpan? monitorDebounceDelay = null)
    {
        _processRunner = processRunner ?? new LinuxProcessRunner();
        _audioTarget = initialAudioTarget ?? HeadsetAudioTarget.Cloud3Wired;
        _enableMonitoring = enableMonitoring;
        _monitorDebounceDelay = monitorDebounceDelay ?? DefaultMonitorDebounceDelay;
    }

    public event EventHandler<AudioVolumeChangedEventArgs>? EndpointVolumeChanged;
    public event EventHandler? EndpointsChanged;

    private bool IsDisposed => Volatile.Read(ref _disposedFlag) != 0;

    public void SetAudioTarget(HeadsetAudioTarget audioTarget)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        ArgumentNullException.ThrowIfNull(audioTarget);

        lock (_stateGate)
        {
            _audioTarget = audioTarget;
            _resolvedPlaybackNodeName = null;
            _resolvedCaptureNodeName = null;
            _lastPlaybackState = null;
            _lastCaptureState = null;
        }
    }

    public async Task<IReadOnlyList<AudioEndpointInfo>> GetPlaybackEndpointsAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        PipeWireGraphSnapshot snapshot = await QueryGraphAsync(cancellationToken).ConfigureAwait(false);
        return snapshot.Nodes
            .Where(static n => n.IsAudioSink && !n.IsUngenuityVirtualNode)
            .Select(static n => n.ToAudioEndpointInfo())
            .ToArray();
    }

    public async Task<IReadOnlyList<AudioEndpointInfo>> GetCaptureEndpointsAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        PipeWireGraphSnapshot snapshot = await QueryGraphAsync(cancellationToken).ConfigureAwait(false);
        return snapshot.Nodes
            .Where(static n => n.IsAudioSource && !n.IsUngenuityVirtualNode)
            .Select(static n => n.ToAudioEndpointInfo())
            .ToArray();
    }

    public async Task<AudioEndpointInfo?> FindHeadsetPlaybackEndpointAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        PipeWireGraphSnapshot snapshot = await QueryGraphAsync(cancellationToken).ConfigureAwait(false);

        HeadsetAudioTarget target;
        lock (_stateGate)
        {
            target = _audioTarget;
        }

        PipeWireNodeInfo? match = PipeWireHeadsetMatcher.FindBestMatch(snapshot.Nodes, target, isCapture: false);
        lock (_stateGate)
        {
            if (!string.Equals(_resolvedPlaybackNodeName, match?.Name, StringComparison.OrdinalIgnoreCase))
            {
                _lastPlaybackState = null;
            }

            _resolvedPlaybackNodeName = match?.Name;
        }

        return match?.ToAudioEndpointInfo();
    }

    public async Task<AudioEndpointInfo?> FindHeadsetCaptureEndpointAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        PipeWireGraphSnapshot snapshot = await QueryGraphAsync(cancellationToken).ConfigureAwait(false);

        HeadsetAudioTarget target;
        lock (_stateGate)
        {
            target = _audioTarget;
        }

        PipeWireNodeInfo? match = PipeWireHeadsetMatcher.FindBestMatch(snapshot.Nodes, target, isCapture: true);
        string? previousCaptureNode;
        lock (_stateGate)
        {
            previousCaptureNode = _resolvedCaptureNodeName;
            if (!string.Equals(_resolvedCaptureNodeName, match?.Name, StringComparison.OrdinalIgnoreCase))
            {
                _lastCaptureState = null;
            }

            _resolvedCaptureNodeName = match?.Name;
        }

        if (_micMeteringRequested &&
            !string.Equals(previousCaptureNode, match?.Name, StringComparison.OrdinalIgnoreCase))
        {
            RestartMicMeterProcessIfRequested();
        }

        return match?.ToAudioEndpointInfo();
    }

    public async Task<float> GetMasterVolumeAsync(string endpointId, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(endpointId);

        (float volume, bool muted) = await QueryWpctlVolumeAsync(endpointId, cancellationToken).ConfigureAwait(false);
        UpdateTrackedEndpointState(endpointId, volume, muted);
        return volume;
    }

    public async Task SetMasterVolumeAsync(string endpointId, float volumeScalar, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(endpointId);

        float clamped = Math.Clamp(volumeScalar, 0.0f, 1.0f);
        int nodeId = await ResolveWpctlNodeIdAsync(endpointId, cancellationToken).ConfigureAwait(false);
        string valueArg = clamped.ToString("0.000", CultureInfo.InvariantCulture);

        await RunWpctlCommandAsync(
            ["set-volume", nodeId.ToString(CultureInfo.InvariantCulture), valueArg],
            $"setting volume for '{endpointId}'",
            cancellationToken).ConfigureAwait(false);

        UpdateTrackedEndpointVolume(endpointId, clamped);
    }

    public async Task<bool> GetMuteAsync(string endpointId, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(endpointId);

        (float volume, bool muted) = await QueryWpctlVolumeAsync(endpointId, cancellationToken).ConfigureAwait(false);
        UpdateTrackedEndpointState(endpointId, volume, muted);
        return muted;
    }

    public async Task SetMuteAsync(string endpointId, bool muted, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(endpointId);

        int nodeId = await ResolveWpctlNodeIdAsync(endpointId, cancellationToken).ConfigureAwait(false);
        await RunWpctlCommandAsync(
            ["set-mute", nodeId.ToString(CultureInfo.InvariantCulture), muted ? "1" : "0"],
            $"setting mute for '{endpointId}'",
            cancellationToken).ConfigureAwait(false);

        UpdateTrackedEndpointMute(endpointId, muted);
    }

    public async Task<bool?> GetCaptureMuteAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        AudioEndpointInfo? endpoint = await FindHeadsetCaptureEndpointAsync(cancellationToken).ConfigureAwait(false);
        if (endpoint is null)
        {
            return null;
        }

        return await GetMuteAsync(endpoint.Id, cancellationToken).ConfigureAwait(false);
    }

    public async Task SetCaptureMuteAsync(bool muted, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        AudioEndpointInfo? endpoint = await FindHeadsetCaptureEndpointAsync(cancellationToken).ConfigureAwait(false);
        if (endpoint is null)
        {
            return;
        }

        await SetMuteAsync(endpoint.Id, muted, cancellationToken).ConfigureAwait(false);
    }

    public float GetPeakLevel(string endpointId)
    {
        if (IsDisposed || string.IsNullOrWhiteSpace(endpointId))
        {
            return 0.0f;
        }

        string? activeNode;
        lock (_micMeterGate)
        {
            activeNode = _meteredCaptureNodeName;
        }

        return activeNode is not null && string.Equals(activeNode, endpointId, StringComparison.OrdinalIgnoreCase)
            ? GetHeadsetMicPeakLevel()
            : 0.0f;
    }

    public float GetHeadsetMicPeakLevel()
    {
        if (IsDisposed || !_micMeteringRequested)
        {
            return 0.0f;
        }

        long lastTicks = Volatile.Read(ref _lastMicFrameTicks);
        if (lastTicks == 0 || Environment.TickCount64 - lastTicks > PeakStaleTimeoutMs)
        {
            return 0.0f;
        }

        float peak = BitConverter.Int32BitsToSingle(Volatile.Read(ref _micPeakBits));
        return float.IsNaN(peak) || float.IsInfinity(peak) ? 0.0f : Math.Clamp(peak, 0.0f, 1.0f);
    }

    public void StartMicMetering()
    {
        if (IsDisposed)
        {
            return;
        }

        _micMeteringRequested = true;
        RestartMicMeterProcessIfRequested();
    }

    public void StopMicMetering()
    {
        _micMeteringRequested = false;
        Volatile.Write(ref _micPeakBits, 0);
        Volatile.Write(ref _lastMicFrameTicks, 0);
        StopMicMeterProcess();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposedFlag, 1) != 0)
        {
            return;
        }

        StopMicMetering();
        StopMonitor();
    }

    internal async Task<int?> TryResolveNodeIdAsync(string nodeName, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(nodeName))
        {
            return null;
        }

        if (_nodeIdsByName.TryGetValue(nodeName, out int cachedId))
        {
            return cachedId;
        }

        try
        {
            await QueryGraphAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (AudioBackendException)
        {
            return null;
        }

        return _nodeIdsByName.TryGetValue(nodeName, out int refreshedId) ? refreshedId : null;
    }

    internal static float ComputeFloat32Peak(ReadOnlySpan<byte> buffer)
    {
        float peak = 0.0f;
        int sampleCount = buffer.Length / sizeof(float);
        for (int i = 0; i < sampleCount; i++)
        {
            float sample = BinaryPrimitives.ReadSingleLittleEndian(buffer.Slice(i * sizeof(float), sizeof(float)));
            if (float.IsNaN(sample) || float.IsInfinity(sample))
            {
                continue;
            }

            float abs = MathF.Abs(sample);
            if (abs > peak)
            {
                peak = abs;
            }
        }

        return Math.Clamp(peak, 0.0f, 1.0f);
    }

    private async Task<PipeWireGraphSnapshot> QueryGraphAsync(CancellationToken cancellationToken)
    {
        string pwDumpExe = _processRunner.FindExecutable(PwDumpExecutable) ?? PwDumpExecutable;
        LinuxProcessResult result;
        try
        {
            result = await _processRunner.RunAsync(pwDumpExe, [], timeout: null, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or InvalidOperationException or TimeoutException)
        {
            throw new AudioBackendException($"Failed to execute '{pwDumpExe}': {ex.Message}", ex);
        }

        if (result.ExitCode != 0)
        {
            string details = FormatProcessErrorDetails(result);
            throw new AudioBackendException(
                string.IsNullOrWhiteSpace(details)
                    ? $"pw-dump exited with code {result.ExitCode}."
                    : $"pw-dump exited with code {result.ExitCode}: {details}",
                errorCode: result.ExitCode);
        }

        PipeWireGraphSnapshot snapshot = PipeWireDumpParser.Parse(result.StandardOutput);
        UpdateNodeCache(snapshot);
        EnsureMonitorStarted();
        return snapshot;
    }

    private void UpdateNodeCache(PipeWireGraphSnapshot snapshot)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenObjectIds = new HashSet<int>();
        foreach (PipeWireDeviceInfo device in snapshot.Devices)
        {
            _knownRelevantObjectIds[device.Id] = 0;
            seenObjectIds.Add(device.Id);
        }

        foreach (PipeWireNodeInfo node in snapshot.Nodes)
        {
            _nodeIdsByName[node.Name] = node.Id;
            seen.Add(node.Name);

            if (!node.IsUngenuityVirtualNode && (node.IsAudioSink || node.IsAudioSource))
            {
                _knownRelevantObjectIds[node.Id] = 0;
                seenObjectIds.Add(node.Id);
            }
        }

        foreach (string key in _nodeIdsByName.Keys)
        {
            if (!seen.Contains(key))
            {
                _nodeIdsByName.TryRemove(key, out _);
            }
        }

        foreach (int objectId in _knownRelevantObjectIds.Keys)
        {
            if (!seenObjectIds.Contains(objectId))
            {
                _knownRelevantObjectIds.TryRemove(objectId, out _);
            }
        }

        lock (_stateGate)
        {
            _lastHardwareTopologySignature ??= BuildHardwareTopologySignature(snapshot);
        }
    }

    private async Task<int> ResolveWpctlNodeIdAsync(string endpointId, CancellationToken cancellationToken)
    {
        string trimmed = endpointId.Trim();
        if (int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out int numericId))
        {
            return numericId;
        }

        if (_nodeIdsByName.TryGetValue(trimmed, out int cachedId))
        {
            return cachedId;
        }

        await QueryGraphAsync(cancellationToken).ConfigureAwait(false);
        if (_nodeIdsByName.TryGetValue(trimmed, out int refreshedId))
        {
            return refreshedId;
        }

        throw new AudioBackendException($"PipeWire endpoint '{endpointId}' was not found.");
    }

    private async Task<(float VolumeScalar, bool IsMuted)> QueryWpctlVolumeAsync(
        string endpointId,
        CancellationToken cancellationToken)
    {
        int nodeId = await ResolveWpctlNodeIdAsync(endpointId, cancellationToken).ConfigureAwait(false);
        LinuxProcessResult result = await RunWpctlCommandAsync(
            ["get-volume", nodeId.ToString(CultureInfo.InvariantCulture)],
            $"reading volume for '{endpointId}'",
            cancellationToken).ConfigureAwait(false);

        return PipeWireDumpParser.ParseWpctlVolume(result.StandardOutput);
    }

    private async Task<LinuxProcessResult> RunWpctlCommandAsync(
        IReadOnlyList<string> arguments,
        string operationName,
        CancellationToken cancellationToken)
    {
        string wpctlExe = _processRunner.FindExecutable(WpctlExecutable) ?? WpctlExecutable;
        LinuxProcessResult result;
        try
        {
            result = await _processRunner.RunAsync(wpctlExe, arguments, timeout: null, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or InvalidOperationException or TimeoutException)
        {
            throw new AudioBackendException($"Failed to execute wpctl while {operationName}: {ex.Message}", ex);
        }

        if (result.ExitCode != 0)
        {
            string details = FormatProcessErrorDetails(result);
            throw new AudioBackendException(
                string.IsNullOrWhiteSpace(details)
                    ? $"wpctl exited with code {result.ExitCode} while {operationName}."
                    : $"wpctl exited with code {result.ExitCode} while {operationName}: {details}",
                errorCode: result.ExitCode);
        }

        return result;
    }

    private void RestartMicMeterProcessIfRequested()
    {
        StopMicMeterProcess();

        if (IsDisposed || !_micMeteringRequested)
        {
            return;
        }

        string? captureNodeName;
        lock (_stateGate)
        {
            captureNodeName = _resolvedCaptureNodeName;
        }

        if (string.IsNullOrWhiteSpace(captureNodeName))
        {
            return;
        }

        string pwCatExe = _processRunner.FindExecutable(PwCatExecutable) ?? PwCatExecutable;
        IManagedLinuxProcess? process = null;
        CancellationTokenSource? cts = null;

        try
        {
            process = _processRunner.StartManaged(
                pwCatExe,
                ["--record", "--target", captureNodeName, "--format", "f32", "--rate", "48000", "--channels", "1", "-"],
                redirectStandardOutput: true,
                redirectStandardError: false);

            Stream? stdout = process.StandardOutputStream;
            if (stdout is null)
            {
                process.Terminate();
                process.Dispose();
                return;
            }

            cts = new CancellationTokenSource();
            CancellationToken token = cts.Token;
            Task readerTask = Task.Run(() => ReadMicMeterStreamAsync(stdout, token), token);

            lock (_micMeterGate)
            {
                if (IsDisposed || !_micMeteringRequested)
                {
                    cts.Cancel();
                    process.Terminate();
                    process.Dispose();
                    cts.Dispose();
                    return;
                }

                _micMeterProcess = process;
                _micMeterCts = cts;
                _micMeterTask = readerTask;
                _meteredCaptureNodeName = captureNodeName;
            }
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or InvalidOperationException)
        {
            cts?.Dispose();
            if (process is not null)
            {
                try
                {
                    process.Terminate();
                    process.Dispose();
                }
                catch
                {
                    // Best-effort cleanup.
                }
            }
        }
    }

    private async Task ReadMicMeterStreamAsync(Stream stdout, CancellationToken cancellationToken)
    {
        byte[] readBuffer = new byte[4096];
        int carryCount = 0;

        try
        {
            while (!cancellationToken.IsCancellationRequested && !IsDisposed)
            {
                int bytesRead = await stdout.ReadAsync(
                    readBuffer.AsMemory(carryCount, readBuffer.Length - carryCount),
                    cancellationToken).ConfigureAwait(false);

                if (bytesRead <= 0)
                {
                    break;
                }

                int totalBytes = carryCount + bytesRead;
                int alignedBytes = totalBytes - (totalBytes % sizeof(float));

                if (alignedBytes > 0)
                {
                    float peak = ComputeFloat32Peak(readBuffer.AsSpan(0, alignedBytes));
                    Volatile.Write(ref _micPeakBits, BitConverter.SingleToInt32Bits(peak));
                    Volatile.Write(ref _lastMicFrameTicks, Environment.TickCount64);
                }

                carryCount = totalBytes - alignedBytes;
                if (carryCount > 0)
                {
                    Buffer.BlockCopy(readBuffer, alignedBytes, readBuffer, 0, carryCount);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Expected on StopMicMetering / Dispose.
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            // Process stdout closed during stop/shutdown.
        }
    }

    private void StopMicMeterProcess()
    {
        IManagedLinuxProcess? process;
        CancellationTokenSource? cts;

        lock (_micMeterGate)
        {
            process = _micMeterProcess;
            cts = _micMeterCts;
            _micMeterProcess = null;
            _micMeterCts = null;
            _micMeterTask = null;
            _meteredCaptureNodeName = null;
        }

        if (cts is not null)
        {
            try
            {
                cts.Cancel();
            }
            catch
            {
                // Ignore cancel race.
            }
        }

        if (process is not null)
        {
            try
            {
                process.Terminate();
                process.Dispose();
            }
            catch
            {
                // Ignore teardown race.
            }
        }

        cts?.Dispose();
    }

    private void EnsureMonitorStarted()
    {
        if (!_enableMonitoring || IsDisposed)
        {
            return;
        }

        lock (_monitorGate)
        {
            if (_monitorStartAttempted || _monitorProcess is not null || IsDisposed)
            {
                return;
            }

            _monitorStartAttempted = true;
            string pwDumpExe = _processRunner.FindExecutable(PwDumpExecutable) ?? PwDumpExecutable;

            try
            {
                IManagedLinuxProcess process = _processRunner.StartManaged(
                    pwDumpExe,
                    ["--monitor"],
                    redirectStandardOutput: true,
                    redirectStandardError: false);

                StreamReader? reader = process.StandardOutputReader;
                if (reader is null)
                {
                    process.Terminate();
                    process.Dispose();
                    return;
                }

                var cts = new CancellationTokenSource();
                _monitorProcess = process;
                _monitorCts = cts;
                _monitorTask = Task.Run(() => RunMonitorLoopAsync(reader, cts.Token), cts.Token);
            }
            catch (Exception ex) when (ex is Win32Exception or IOException or InvalidOperationException)
            {
                // Monitoring is optional; endpoint queries still work without pw-dump --monitor.
            }
        }
    }

    private async Task RunMonitorLoopAsync(StreamReader reader, CancellationToken cancellationToken)
    {
        var frameFilter = new PipeWireMonitorFrameFilter(id => _knownRelevantObjectIds.ContainsKey(id));
        var frameBuffer = new StringBuilder();
        bool frameTooLarge = false;
        CancellationTokenSource? debounceCts = null;
        int bracketDepth = 0;
        bool inString = false;
        bool escapeNext = false;
        bool sawArrayContent = false;

        try
        {
            while (!cancellationToken.IsCancellationRequested && !IsDisposed)
            {
                string? line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
                if (line is null)
                {
                    break;
                }

                if (string.IsNullOrWhiteSpace(line) && bracketDepth == 0)
                {
                    continue;
                }

                for (int i = 0; i < line.Length; i++)
                {
                    char c = line[i];
                    if (bracketDepth > 0 && !frameTooLarge)
                    {
                        if (frameBuffer.Length < MaxMonitorFrameChars)
                        {
                            frameBuffer.Append(c);
                        }
                        else
                        {
                            frameTooLarge = true;
                        }
                    }

                    if (inString)
                    {
                        if (escapeNext)
                        {
                            escapeNext = false;
                        }
                        else if (c == '\\')
                        {
                            escapeNext = true;
                        }
                        else if (c == '"')
                        {
                            inString = false;
                        }

                        continue;
                    }

                    switch (c)
                    {
                        case '"':
                            inString = true;
                            break;
                        case '[':
                            if (bracketDepth == 0)
                            {
                                frameBuffer.Clear();
                                frameBuffer.Append(c);
                                frameTooLarge = false;
                                sawArrayContent = false;
                            }

                            bracketDepth++;
                            break;
                        case ']':
                            if (bracketDepth > 0)
                            {
                                bracketDepth--;
                                if (bracketDepth == 0)
                                {
                                    bool shouldRefresh = sawArrayContent &&
                                        (frameTooLarge || frameFilter.ShouldRefresh(frameBuffer.ToString()));
                                    frameBuffer.Clear();
                                    frameTooLarge = false;
                                    sawArrayContent = false;

                                    if (shouldRefresh)
                                    {
                                        try
                                        {
                                            debounceCts?.Cancel();
                                        }
                                        catch (ObjectDisposedException)
                                        {
                                            // Previous debounce task already completed and disposed its CTS.
                                        }

                                        CancellationTokenSource nextDebounceCts =
                                            CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                                        debounceCts = nextDebounceCts;
                                        _ = DebouncedMonitorRefreshAsync(nextDebounceCts);
                                    }
                                }
                            }
                            break;
                        default:
                            if (bracketDepth > 0 && !char.IsWhiteSpace(c))
                            {
                                sawArrayContent = true;
                            }
                            break;
                    }
                }

                if (bracketDepth > 0 && !frameTooLarge)
                {
                    if (frameBuffer.Length < MaxMonitorFrameChars)
                    {
                        frameBuffer.Append('\n');
                    }
                    else
                    {
                        frameTooLarge = true;
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Expected during shutdown.
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            // Monitor stream closed during shutdown.
        }
        finally
        {
            // Ownership of each debounceCts belongs to DebouncedMonitorRefreshAsync so canceling
            // here cannot race with Dispose while the task is observing the token.
            try
            {
                debounceCts?.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Already completed and disposed by DebouncedMonitorRefreshAsync.
            }
        }
    }

    private async Task DebouncedMonitorRefreshAsync(CancellationTokenSource debounceCts)
    {
        CancellationToken cancellationToken = debounceCts.Token;
        try
        {
            if (_monitorDebounceDelay > TimeSpan.Zero)
            {
                await Task.Delay(_monitorDebounceDelay, cancellationToken).ConfigureAwait(false);
            }

            if (cancellationToken.IsCancellationRequested || IsDisposed)
            {
                return;
            }

            await CheckForTopologyAndVolumeChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Superseded by newer monitor event or shutting down.
        }
        catch (Exception ex) when (ex is AudioBackendException or ObjectDisposedException or IOException)
        {
            // Ignore transient races while PipeWire objects come and go.
        }
        finally
        {
            debounceCts.Dispose();
        }
    }

    private async Task CheckForTopologyAndVolumeChangesAsync(CancellationToken cancellationToken)
    {
        PipeWireGraphSnapshot snapshot = await QueryGraphAsync(cancellationToken).ConfigureAwait(false);
        string nextSignature = BuildHardwareTopologySignature(snapshot);

        bool topologyChanged;
        string? playbackNode;
        string? captureNode;
        lock (_stateGate)
        {
            topologyChanged = !string.Equals(_lastHardwareTopologySignature, nextSignature, StringComparison.Ordinal);
            _lastHardwareTopologySignature = nextSignature;
            playbackNode = _resolvedPlaybackNodeName;
            captureNode = _resolvedCaptureNodeName;
        }

        if (topologyChanged && !IsDisposed)
        {
            EndpointsChanged?.Invoke(this, EventArgs.Empty);
        }

        if (!string.IsNullOrWhiteSpace(playbackNode) && _nodeIdsByName.ContainsKey(playbackNode))
        {
            await CheckNodeVolumeChangeAsync(playbackNode, isCapture: false, cancellationToken).ConfigureAwait(false);
        }

        if (!string.IsNullOrWhiteSpace(captureNode) && _nodeIdsByName.ContainsKey(captureNode))
        {
            await CheckNodeVolumeChangeAsync(captureNode, isCapture: true, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task CheckNodeVolumeChangeAsync(
        string nodeName,
        bool isCapture,
        CancellationToken cancellationToken)
    {
        (float volume, bool muted) = await QueryWpctlVolumeAsync(nodeName, cancellationToken).ConfigureAwait(false);

        bool changed;
        lock (_stateGate)
        {
            (float Volume, bool Muted)? previous = isCapture ? _lastCaptureState : _lastPlaybackState;
            changed = previous is null ||
                      MathF.Abs(previous.Value.Volume - volume) > VolumeChangeEpsilon ||
                      previous.Value.Muted != muted;

            if (isCapture)
            {
                _lastCaptureState = (volume, muted);
            }
            else
            {
                _lastPlaybackState = (volume, muted);
            }
        }

        if (changed && !IsDisposed)
        {
            EndpointVolumeChanged?.Invoke(
                this,
                new AudioVolumeChangedEventArgs(nodeName, isCapture, volume, muted));
        }
    }

    private void UpdateTrackedEndpointState(string endpointId, float volume, bool muted)
    {
        lock (_stateGate)
        {
            if (_resolvedPlaybackNodeName is not null &&
                string.Equals(_resolvedPlaybackNodeName, endpointId, StringComparison.OrdinalIgnoreCase))
            {
                _lastPlaybackState = (volume, muted);
            }

            if (_resolvedCaptureNodeName is not null &&
                string.Equals(_resolvedCaptureNodeName, endpointId, StringComparison.OrdinalIgnoreCase))
            {
                _lastCaptureState = (volume, muted);
            }
        }
    }

    private void UpdateTrackedEndpointVolume(string endpointId, float volume)
    {
        lock (_stateGate)
        {
            if (_resolvedPlaybackNodeName is not null &&
                string.Equals(_resolvedPlaybackNodeName, endpointId, StringComparison.OrdinalIgnoreCase))
            {
                bool muted = _lastPlaybackState?.Muted ?? false;
                _lastPlaybackState = (volume, muted);
            }

            if (_resolvedCaptureNodeName is not null &&
                string.Equals(_resolvedCaptureNodeName, endpointId, StringComparison.OrdinalIgnoreCase))
            {
                bool muted = _lastCaptureState?.Muted ?? false;
                _lastCaptureState = (volume, muted);
            }
        }
    }

    private void UpdateTrackedEndpointMute(string endpointId, bool muted)
    {
        lock (_stateGate)
        {
            if (_resolvedPlaybackNodeName is not null &&
                string.Equals(_resolvedPlaybackNodeName, endpointId, StringComparison.OrdinalIgnoreCase))
            {
                float volume = _lastPlaybackState?.Volume ?? 1.0f;
                _lastPlaybackState = (volume, muted);
            }

            if (_resolvedCaptureNodeName is not null &&
                string.Equals(_resolvedCaptureNodeName, endpointId, StringComparison.OrdinalIgnoreCase))
            {
                float volume = _lastCaptureState?.Volume ?? 1.0f;
                _lastCaptureState = (volume, muted);
            }
        }
    }

    private void StopMonitor()
    {
        IManagedLinuxProcess? process;
        CancellationTokenSource? cts;

        lock (_monitorGate)
        {
            process = _monitorProcess;
            cts = _monitorCts;
            _monitorProcess = null;
            _monitorCts = null;
            _monitorTask = null;
        }

        if (cts is not null)
        {
            try
            {
                cts.Cancel();
            }
            catch
            {
                // Ignore cancel race.
            }
        }

        if (process is not null)
        {
            try
            {
                process.Terminate();
                process.Dispose();
            }
            catch
            {
                // Ignore teardown race.
            }
        }

        cts?.Dispose();
    }

    private static string BuildHardwareTopologySignature(PipeWireGraphSnapshot snapshot) =>
        string.Join(
            '|',
            snapshot.Nodes
                .Where(static n => !n.IsUngenuityVirtualNode && (n.IsAudioSink || n.IsAudioSource))
                .OrderBy(static n => n.MediaClass, StringComparer.OrdinalIgnoreCase)
                .ThenBy(static n => n.Name, StringComparer.OrdinalIgnoreCase)
                .Select(static n => $"{n.MediaClass}:{n.Name}:{n.Id}:{n.VendorId}:{n.ProductId}"));

    private static string FormatProcessErrorDetails(LinuxProcessResult result) =>
        !string.IsNullOrWhiteSpace(result.StandardError)
            ? result.StandardError.Trim()
            : result.StandardOutput.Trim();
}
