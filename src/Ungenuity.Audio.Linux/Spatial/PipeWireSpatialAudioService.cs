using Ungenuity.Audio.Linux.Dsp;
using Ungenuity.Core.Interfaces;
using Ungenuity.Core.Models;

namespace Ungenuity.Audio.Linux.Spatial;

public sealed class PipeWireSpatialAudioService : ISpatialAudioService
{
    private static readonly SpatialMode[] SupportedModes =
    [
        SpatialMode.Off,
        SpatialMode.HeSuVi,
    ];

    private readonly PipeWireDspConfigWriter? _dspConfigWriter;
    private int _activeMode = (int)SpatialMode.Off;

    public PipeWireSpatialAudioService(PipeWireDspConfigWriter? dspConfigWriter = null)
    {
        _dspConfigWriter = dspConfigWriter;
    }

    public void SetAudioTarget(HeadsetAudioTarget audioTarget)
    {
        ArgumentNullException.ThrowIfNull(audioTarget);
    }

    public void SetResolvedPlaybackEndpoint(AudioEndpointInfo? playbackEndpoint)
    {
    }

    public Task<SpatialMode> GetActiveModeAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult((SpatialMode)Volatile.Read(ref _activeMode));
    }

    public async Task<SpatialSwitchResult> SetModeAsync(SpatialMode mode, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (mode is SpatialMode.DtsHeadphoneX or SpatialMode.WindowsSonic)
        {
            Volatile.Write(ref _activeMode, (int)SpatialMode.Off);
            if (_dspConfigWriter is not null)
            {
                try
                {
                    await _dspConfigWriter.UpdateSpatialModeAsync(SpatialMode.Off, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or AudioBackendException)
                {
                    // Best-effort reset when rejecting unsupported Windows-only spatial modes.
                }
            }

            string modeName = mode == SpatialMode.DtsHeadphoneX ? "DTS Headphone:X" : "Windows Sonic";
            return new SpatialSwitchResult(
                Succeeded: false,
                RequestedMode: mode,
                ErrorMessage: $"{modeName} is only available on Windows. Use Off or HeSuVi (PipeWire) on Linux.");
        }

        if (mode is not (SpatialMode.Off or SpatialMode.HeSuVi))
        {
            throw new ArgumentOutOfRangeException(nameof(mode), mode, "Unsupported spatial mode.");
        }

        Volatile.Write(ref _activeMode, (int)mode);

        if (_dspConfigWriter is not null)
        {
            try
            {
                await _dspConfigWriter.UpdateSpatialModeAsync(mode, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or AudioBackendException)
            {
                return new SpatialSwitchResult(
                    Succeeded: false,
                    RequestedMode: mode,
                    ErrorMessage: ex.Message);
            }
        }

        return new SpatialSwitchResult(
            Succeeded: true,
            RequestedMode: mode,
            ExitCode: 0,
            ErrorMessage: null);
    }

    public Task<IReadOnlyList<SpatialMode>> GetAvailableModesAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult<IReadOnlyList<SpatialMode>>(SupportedModes);
    }
}
