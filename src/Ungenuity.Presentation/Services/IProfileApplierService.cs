using Ungenuity.Core.Interfaces;
using Ungenuity.Core.Models;

namespace Ungenuity.Presentation.Services;

public sealed record DspApplyResult(
    bool Succeeded,
    string? ErrorMessage = null,
    bool IsDspBackendMissing = false,
    string? RequiredFeatureName = null,
    string? DspBackendName = null);

public sealed record HardwareApplyResult(bool Succeeded, string? ErrorMessage = null);

public sealed record ProfileApplyResult(
    bool DspSucceeded,
    string? DspError,
    SpatialSwitchResult? SpatialResult,
    bool HardwareSucceeded,
    string? HardwareError,
    bool IsDspBackendMissing = false,
    string? RequiredDspFeatureName = null,
    string? DspBackendName = null);

public interface IProfileApplierService
{
    void SetAudioTarget(HeadsetAudioTarget audioTarget);

    void SetResolvedEndpoints(AudioEndpointInfo? playbackEndpoint, AudioEndpointInfo? captureEndpoint);

    Task<IReadOnlyList<SpatialMode>> GetAvailableSpatialModesAsync(CancellationToken cancellationToken = default);

    Task<ProfileApplyResult> ApplyProfileAsync(
        UserProfile profile,
        IHeadsetDriver? driver,
        bool? eqBypassed = null,
        CancellationToken cancellationToken = default);

    Task<DspApplyResult> ApplyPlaybackDspAsync(
        EqProfile eqProfile,
        SpatialMode spatialMode,
        string? heSuViWavPath,
        bool eqBypassed,
        CancellationToken cancellationToken = default);

    Task<DspApplyResult> ApplyMicDspAsync(
        MicDspSettings micSettings,
        CancellationToken cancellationToken = default);

    Task<SpatialSwitchResult> ApplySpatialModeAsync(
        SpatialMode mode,
        CancellationToken cancellationToken = default);

    Task<HardwareApplyResult> ApplyHardwareStateAsync(
        IHeadsetDriver? driver,
        bool? sidetoneEnabled,
        int? sidetoneUiPercent,
        int? autoPowerOffMinutes = null,
        bool? voicePromptsEnabled = null,
        bool? hardwareEqEnabled = null,
        EqProfile? hardwareEqProfile = null,
        CancellationToken cancellationToken = default);
}
