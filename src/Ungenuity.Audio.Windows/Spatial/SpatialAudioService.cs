using System.ComponentModel;
using System.Diagnostics;
using Ungenuity.Core.Interfaces;
using Ungenuity.Core.Models;

namespace Ungenuity.Audio.Windows.Spatial;

public sealed class SpatialAudioService : ISpatialAudioService
{
    public const string DefaultDeviceId = @"HyperX Cloud III\Device\Headphones\Render";
    public const string ExecutableFileName = "SoundVolumeView.exe";
    public const string DtsHeadphoneXFormat = "DTS Headphone:X";
    public const string DtsHeadphoneXFormatGuid = WindowsSpatialStateReader.DtsHeadphoneXFormatGuid;
    public const string WindowsSonicFormat = "{b53d940c-b846-4831-9f76-d102b9b725a0}";
    public const string DtsActivationFailedMessage =
        "DTS Headphone:X could not be enabled on this headset. Install DTS Sound Unbound from the Microsoft Store and verify that your headset or Microsoft account has an active license.";

    public static readonly TimeSpan DefaultDtsVerificationTimeout = TimeSpan.FromMilliseconds(450);
    public static readonly TimeSpan DefaultDtsVerificationPollInterval = TimeSpan.FromMilliseconds(50);

    private readonly IProcessRunner _processRunner;
    private readonly IWindowsSpatialStateReader _spatialStateReader;
    private readonly TimeSpan _dtsVerificationTimeout;
    private readonly TimeSpan _dtsVerificationPollInterval;
    private readonly string? _configuredExecutablePath;
    private string _fallbackDeviceId;
    private string? _resolvedPlaybackDeviceId;
    private readonly string _appBaseDirectory;
    private readonly string _localAppDataDirectory;
    private readonly string? _pathEnvironmentVariable;
    private readonly Func<string, bool> _fileExists;

    private SpatialMode _activeMode = SpatialMode.Off;

    public SpatialAudioService()
        : this(processRunner: null)
    {
    }

    public SpatialAudioService(
        IProcessRunner? processRunner = null,
        string? configuredExecutablePath = null,
        string deviceId = DefaultDeviceId,
        string? appBaseDirectory = null,
        string? localAppDataDirectory = null,
        string? pathEnvironmentVariable = null,
        Func<string, bool>? fileExists = null)
        : this(
            processRunner,
            configuredExecutablePath,
            deviceId,
            appBaseDirectory,
            localAppDataDirectory,
            pathEnvironmentVariable,
            fileExists,
            spatialStateReader: null,
            dtsVerificationTimeout: null,
            dtsVerificationPollInterval: null)
    {
    }

    internal SpatialAudioService(
        IProcessRunner? processRunner,
        string? configuredExecutablePath,
        string deviceId,
        string? appBaseDirectory,
        string? localAppDataDirectory,
        string? pathEnvironmentVariable,
        Func<string, bool>? fileExists,
        IWindowsSpatialStateReader? spatialStateReader,
        TimeSpan? dtsVerificationTimeout = null,
        TimeSpan? dtsVerificationPollInterval = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(deviceId);

        _processRunner = processRunner ?? new ProcessRunner();
        _spatialStateReader = spatialStateReader ?? new WindowsSpatialStateReader();
        _dtsVerificationTimeout = dtsVerificationTimeout ?? DefaultDtsVerificationTimeout;
        _dtsVerificationPollInterval = dtsVerificationPollInterval ?? DefaultDtsVerificationPollInterval;
        if (_dtsVerificationTimeout < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(dtsVerificationTimeout));
        }

        if (_dtsVerificationPollInterval < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(dtsVerificationPollInterval));
        }

        _configuredExecutablePath = string.IsNullOrWhiteSpace(configuredExecutablePath)
            ? null
            : configuredExecutablePath.Trim();
        _fallbackDeviceId = deviceId.Trim();
        _appBaseDirectory = string.IsNullOrWhiteSpace(appBaseDirectory)
            ? AppContext.BaseDirectory
            : appBaseDirectory.Trim();
        _localAppDataDirectory = string.IsNullOrWhiteSpace(localAppDataDirectory)
            ? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)
            : localAppDataDirectory.Trim();
        _pathEnvironmentVariable = pathEnvironmentVariable ?? Environment.GetEnvironmentVariable("PATH");
        _fileExists = fileExists ?? File.Exists;
    }

    public string DeviceId => Volatile.Read(ref _resolvedPlaybackDeviceId) ?? Volatile.Read(ref _fallbackDeviceId);

    public void SetAudioTarget(HeadsetAudioTarget audioTarget)
    {
        ArgumentNullException.ThrowIfNull(audioTarget);
        ArgumentException.ThrowIfNullOrWhiteSpace(audioTarget.SpatialDeviceId);

        Volatile.Write(ref _fallbackDeviceId, audioTarget.SpatialDeviceId.Trim());
        Volatile.Write(ref _resolvedPlaybackDeviceId, null);
    }

    public void SetResolvedPlaybackEndpoint(AudioEndpointInfo? playbackEndpoint)
    {
        string? resolvedId = playbackEndpoint is not null && AudioEndpointInfo.IsMmDeviceId(playbackEndpoint.Id)
            ? playbackEndpoint.Id.Trim()
            : null;

        Volatile.Write(ref _resolvedPlaybackDeviceId, resolvedId);
    }

    public string? ResolveExecutablePath()
    {
        if (!string.IsNullOrWhiteSpace(_configuredExecutablePath) && _fileExists(_configuredExecutablePath))
        {
            return _configuredExecutablePath;
        }

        if (!string.IsNullOrWhiteSpace(_appBaseDirectory))
        {
            string installerToolsPath = Path.Combine(_appBaseDirectory, "Tools", "SoundVolumeView", ExecutableFileName);
            if (_fileExists(installerToolsPath))
            {
                return installerToolsPath;
            }

            string appToolsPath = Path.Combine(_appBaseDirectory, "Tools", ExecutableFileName);
            if (_fileExists(appToolsPath))
            {
                return appToolsPath;
            }

            string appRootPath = Path.Combine(_appBaseDirectory, ExecutableFileName);
            if (_fileExists(appRootPath))
            {
                return appRootPath;
            }
        }

        if (!string.IsNullOrWhiteSpace(_localAppDataDirectory))
        {
            string localToolsPath = Path.Combine(_localAppDataDirectory, "Ungenuity", "tools", ExecutableFileName);
            if (_fileExists(localToolsPath))
            {
                return localToolsPath;
            }
        }

        if (!string.IsNullOrWhiteSpace(_pathEnvironmentVariable))
        {
            foreach (string rawSegment in _pathEnvironmentVariable.Split(
                Path.PathSeparator,
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                string segment = rawSegment.Trim('"');
                if (string.IsNullOrWhiteSpace(segment))
                {
                    continue;
                }

                string pathCandidate = Path.Combine(segment, ExecutableFileName);
                if (_fileExists(pathCandidate))
                {
                    return pathCandidate;
                }
            }
        }

        return null;
    }

    public static string MapModeToFormat(SpatialMode mode) => mode switch
    {
        SpatialMode.DtsHeadphoneX => DtsHeadphoneXFormat,
        SpatialMode.WindowsSonic => WindowsSonicFormat,
        SpatialMode.Off => string.Empty,
        SpatialMode.HeSuVi => string.Empty,
        _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, "Unsupported spatial mode."),
    };

    public Task<SpatialMode> GetActiveModeAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        WindowsSpatialReadback readback = _spatialStateReader.ReadActiveSpatialState(DeviceId);
        if (readback.IsReadbackAvailable && readback.ActiveMode is { } liveMode)
        {
            if (_activeMode == SpatialMode.HeSuVi && liveMode == SpatialMode.Off)
            {
                return Task.FromResult(SpatialMode.HeSuVi);
            }

            _activeMode = liveMode;
            return Task.FromResult(liveMode);
        }

        return Task.FromResult(_activeMode);
    }

    public async Task<SpatialSwitchResult> SetModeAsync(SpatialMode mode, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        string format = MapModeToFormat(mode);
        string? executablePath = ResolveExecutablePath();

        if (executablePath is null)
        {
            return new SpatialSwitchResult(
                Succeeded: false,
                RequestedMode: mode,
                ExecutablePath: null,
                ExitCode: null,
                ErrorMessage:
                $"{ExecutableFileName} was not found. Checked configured path, " +
                "<AppBaseDir>\\Tools\\SoundVolumeView, <AppBaseDir>\\Tools, <AppBaseDir>, %LocalAppData%\\Ungenuity\\tools, and PATH.");
        }

        string targetDeviceId = DeviceId;
        ProcessExecutionResult result;
        try
        {
            result = await _processRunner.RunAsync(
                executablePath,
                ["/SetSpatial", targetDeviceId, format],
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or InvalidOperationException or TimeoutException)
        {
            return new SpatialSwitchResult(
                Succeeded: false,
                RequestedMode: mode,
                ExecutablePath: executablePath,
                ExitCode: null,
                ErrorMessage: $"Failed to execute '{executablePath}': {ex.Message}");
        }

        if (result.ExitCode != 0)
        {
            string details = !string.IsNullOrWhiteSpace(result.StandardError)
                ? result.StandardError.Trim()
                : result.StandardOutput.Trim();
            string message = string.IsNullOrWhiteSpace(details)
                ? $"SoundVolumeView.exe exited with code {result.ExitCode}."
                : $"SoundVolumeView.exe exited with code {result.ExitCode}: {details}";

            return new SpatialSwitchResult(
                Succeeded: false,
                RequestedMode: mode,
                ExecutablePath: executablePath,
                ExitCode: result.ExitCode,
                ErrorMessage: message);
        }

        if (mode == SpatialMode.DtsHeadphoneX)
        {
            SpatialSwitchResult? verificationFailure = await VerifyDtsActivationAsync(
                targetDeviceId,
                executablePath,
                cancellationToken).ConfigureAwait(false);

            if (verificationFailure is not null)
            {
                return verificationFailure;
            }
        }

        _activeMode = mode;
        return new SpatialSwitchResult(
            Succeeded: true,
            RequestedMode: mode,
            ExecutablePath: executablePath,
            ExitCode: 0,
            ErrorMessage: null,
            VerifiedActiveMode: mode);
    }

    public Task<IReadOnlyList<SpatialMode>> GetAvailableModesAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        IReadOnlyList<SpatialMode> modes = ResolveExecutablePath() is not null
            ? [SpatialMode.Off, SpatialMode.DtsHeadphoneX, SpatialMode.WindowsSonic, SpatialMode.HeSuVi]
            : [SpatialMode.Off, SpatialMode.HeSuVi];

        return Task.FromResult(modes);
    }

    private async Task<SpatialSwitchResult?> VerifyDtsActivationAsync(
        string targetDeviceId,
        string executablePath,
        CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        SpatialMode? lastObservedMode = null;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            WindowsSpatialReadback readback = _spatialStateReader.ReadActiveSpatialState(targetDeviceId);
            if (!readback.IsReadbackAvailable)
            {
                // Fallback device IDs or hosts without WinRT spatial readback cannot be queried directly;
                // do not false-fail when the tool exited 0.
                return null;
            }

            SpatialMode observed = readback.ActiveMode ?? SpatialMode.Off;
            if (observed == SpatialMode.DtsHeadphoneX)
            {
                return null;
            }

            lastObservedMode = observed;

            TimeSpan remaining = _dtsVerificationTimeout - stopwatch.Elapsed;
            if (remaining <= TimeSpan.Zero)
            {
                break;
            }

            TimeSpan delay = _dtsVerificationPollInterval < remaining
                ? _dtsVerificationPollInterval
                : remaining;
            if (delay > TimeSpan.Zero)
            {
                await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
            }
        }

        SpatialMode actualMode = lastObservedMode ?? SpatialMode.Off;
        _activeMode = actualMode;
        return new SpatialSwitchResult(
            Succeeded: false,
            RequestedMode: SpatialMode.DtsHeadphoneX,
            ExecutablePath: executablePath,
            ExitCode: 0,
            ErrorMessage: DtsActivationFailedMessage,
            VerifiedActiveMode: actualMode);
    }
}
