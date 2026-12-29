using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Ungenuity.Core.Interfaces;
using Ungenuity.Core.Models;
using Ungenuity.Presentation.Services;

namespace Ungenuity.Presentation.ViewModels;

public sealed partial class AudioEqViewModel : ObservableObject, IDisposable
{
    public const double SoftwareMinGainDb = -12.0;
    public const double SoftwareMaxGainDb = 12.0;
    public const double HardwareEqMinGainDb = -8.0;
    public const double HardwareEqMaxGainDb = 8.0;
    public const double PreampMinDb = -12.0;
    public const double PreampMaxDb = 12.0;
    public const double FineStepDb = 0.1;

    public const string HardwareEqPreampHintText =
        "Preamp isn't supported in Hardware EQ mode. Keep bands at or below 0 dB to prevent distortion.";

    private static readonly TimeSpan DefaultSoftwareEqDebounceDelay = TimeSpan.FromMilliseconds(75);
    private static readonly TimeSpan DefaultHardwareEqIdleCommitDelay = TimeSpan.FromMilliseconds(250);

    private readonly IAudioEndpointService _audioEndpointService;
    private readonly IProfileApplierService _profileApplier;
    private readonly IUiDispatcher _dispatcher;
    private readonly TimeSpan _eqDebounceDelay;
    private readonly TimeSpan _hardwareEqIdleDelay;
    private readonly Lock _debounceGate = new();

    private CancellationTokenSource? _eqDebounceCts;
    private int _activeDragCount;
    private bool _pendingHardwareEqCommit;
    private string? _playbackEndpointId;
    private bool _suppressEndpointWrites;
    private bool _suppressDspWrites;
    private bool _disposed;

    public AudioEqViewModel(
        IAudioEndpointService audioEndpointService,
        IProfileApplierService profileApplier,
        IUiDispatcher dispatcher,
        TimeSpan? eqDebounceDelay = null,
        TimeSpan? hardwareEqIdleDelay = null)
    {
        _audioEndpointService = audioEndpointService ?? throw new ArgumentNullException(nameof(audioEndpointService));
        _profileApplier = profileApplier ?? throw new ArgumentNullException(nameof(profileApplier));
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _eqDebounceDelay = eqDebounceDelay ?? DefaultSoftwareEqDebounceDelay;
        _hardwareEqIdleDelay = hardwareEqIdleDelay
            ?? (eqDebounceDelay == TimeSpan.Zero ? TimeSpan.Zero : DefaultHardwareEqIdleCommitDelay);

        Bands = new ObservableCollection<EqBandViewModel>(
            EqProfile.DefaultBandFrequenciesHz.Select(freq =>
            {
                var bandVm = new EqBandViewModel(
                    freq,
                    initialGainDb: 0.0,
                    beginDragCommand: BeginInteractiveDragCommand,
                    endDragCommand: EndInteractiveDragCommand);
                bandVm.GainChanged += OnBandGainChanged;
                return bandVm;
            }));

        PlaybackEndpointName = "Headset playback endpoint not detected";
        UpdateEffectivePreamp();
    }

    public ObservableCollection<EqBandViewModel> Bands { get; }

    public event EventHandler? BandsBatchChanged;

    public Func<(SpatialMode Mode, string? HeSuViWavPath)>? SpatialContextProvider { get; set; }

    public Func<bool>? IsHardwareEqActiveProvider { get; set; }

    public Func<EqProfile, CancellationToken, Task>? HardwareEqProfileSync { get; set; }

    public Action<string, string, bool>? StatusReporter { get; set; }

    public Action<string>? DspBackendMissingReporter { get; set; }

    [ObservableProperty]
    public partial double PlaybackVolumePercent { get; set; }

    [ObservableProperty]
    public partial bool IsPlaybackMuted { get; set; }

    [ObservableProperty]
    public partial string PlaybackEndpointName { get; set; }

    [ObservableProperty]
    public partial bool HasPlaybackEndpoint { get; set; }

    [ObservableProperty]
    public partial double ManualPreampDb { get; set; }

    [ObservableProperty]
    public partial bool IsEqBypassed { get; set; }

    [ObservableProperty]
    public partial double EffectivePreampDb { get; set; }

    [ObservableProperty]
    public partial bool IsHardwareEqModeActive { get; set; }

    [ObservableProperty]
    public partial string? HardwareEqShiftStatusNote { get; set; }

    public bool IsEqActive => !IsEqBypassed;

    public bool IsPreampEditable => IsEqActive && !IsHardwareEqModeActive;

    public bool ShowShiftPeakToZeroButton => IsHardwareEqModeActive;

    public bool HasPositiveBandPeak => Bands.Any(static b => b.GainDb > 1e-6);

    public bool CanShiftPeakToZero => IsHardwareEqModeActive && IsEqActive && HasPositiveBandPeak;

    public bool HasHardwareEqShiftStatusNote => !string.IsNullOrWhiteSpace(HardwareEqShiftStatusNote);

    public string HardwareEqPreampHint => HardwareEqPreampHintText;

    public double ActiveBandMinGainDb => IsHardwareEqModeActive ? HardwareEqMinGainDb : SoftwareMinGainDb;

    public double ActiveBandMaxGainDb => IsHardwareEqModeActive ? HardwareEqMaxGainDb : SoftwareMaxGainDb;

    public string PreampStatusBadgeText => IsHardwareEqModeActive ? "Locked · HW EQ" : EffectivePreampDisplay;

    public string ManualPreampDisplay => DbValueParser.FormatSignedDb(ManualPreampDb);

    public string EffectivePreampDisplay => DbValueParser.FormatSignedDb(EffectivePreampDb);

    public async Task<AudioEndpointInfo?> RefreshPlaybackEndpointAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed)
        {
            return null;
        }

        AudioEndpointInfo? endpoint = await _audioEndpointService
            .FindHeadsetPlaybackEndpointAsync(cancellationToken)
            .ConfigureAwait(false);

        if (endpoint is null)
        {
            await _dispatcher.InvokeAsync(() =>
            {
                _suppressEndpointWrites = true;
                try
                {
                    _playbackEndpointId = null;
                    HasPlaybackEndpoint = false;
                    PlaybackEndpointName = "Headset playback endpoint not detected";
                }
                finally
                {
                    _suppressEndpointWrites = false;
                }
            }).ConfigureAwait(false);
            return null;
        }

        float volumeScalar = await _audioEndpointService
            .GetMasterVolumeAsync(endpoint.Id, cancellationToken)
            .ConfigureAwait(false);
        bool muted = await _audioEndpointService
            .GetMuteAsync(endpoint.Id, cancellationToken)
            .ConfigureAwait(false);

        await _dispatcher.InvokeAsync(() =>
        {
            _suppressEndpointWrites = true;
            try
            {
                _playbackEndpointId = endpoint.Id;
                HasPlaybackEndpoint = true;
                PlaybackEndpointName = endpoint.FriendlyName;
                PlaybackVolumePercent = Math.Round(Math.Clamp(volumeScalar, 0.0f, 1.0f) * 100.0, 1);
                IsPlaybackMuted = muted;
            }
            finally
            {
                _suppressEndpointWrites = false;
            }
        }).ConfigureAwait(false);

        return endpoint;
    }

    public void HandleVolumeChanged(AudioVolumeChangedEventArgs e)
    {
        ArgumentNullException.ThrowIfNull(e);

        if (_disposed || e.IsCapture || string.IsNullOrWhiteSpace(_playbackEndpointId))
        {
            return;
        }

        if (!string.Equals(e.EndpointId, _playbackEndpointId, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _dispatcher.Invoke(() =>
        {
            _suppressEndpointWrites = true;
            try
            {
                PlaybackVolumePercent = Math.Round(Math.Clamp(e.MasterVolumeScalar, 0.0f, 1.0f) * 100.0, 1);
                IsPlaybackMuted = e.Muted;
            }
            finally
            {
                _suppressEndpointWrites = false;
            }
        });
    }

    public void LoadFromProfile(EqProfile eqProfile, bool isEqBypassed = false)
    {
        ArgumentNullException.ThrowIfNull(eqProfile);

        CancelPendingDebounce();

        _suppressDspWrites = true;
        try
        {
            ManualPreampDb = DbValueParser.NormalizeDb(eqProfile.PreampDb, PreampMinDb, PreampMaxDb);
            IsEqBypassed = isEqBypassed;
            HardwareEqShiftStatusNote = null;
            var gainsByFrequency = eqProfile.Bands.ToDictionary(b => b.FrequencyHz, b => b.GainDb);

            foreach (EqBandViewModel band in Bands)
            {
                double gain = gainsByFrequency.TryGetValue(band.FrequencyHz, out double found) ? found : 0.0;
                band.SetGainSilently(gain);
            }

            UpdateEffectivePreamp();
        }
        finally
        {
            _suppressDspWrites = false;
        }
    }

    public EqProfile ToEqProfile(string profileName)
    {
        string name = string.IsNullOrWhiteSpace(profileName) ? "Custom" : profileName.Trim();
        return new EqProfile(
            Name: name,
            PreampDb: DbValueParser.NormalizeDb(ManualPreampDb, PreampMinDb, PreampMaxDb),
            Bands:
            [
                .. Bands.Select(b => new EqBand(
                    b.FrequencyHz,
                    DbValueParser.NormalizeDb(b.GainDb, SoftwareMinGainDb, SoftwareMaxGainDb))),
            ]);
    }

    public bool TrySetManualPreampFromText(string? text)
    {
        if (!IsPreampEditable)
        {
            return false;
        }

        if (!DbValueParser.TryParse(text, PreampMinDb, PreampMaxDb, out double parsed))
        {
            return false;
        }

        ManualPreampDb = parsed;
        return true;
    }

    [RelayCommand]
    public void BeginInteractiveDrag()
    {
        lock (_debounceGate)
        {
            _activeDragCount++;
            if (IsHardwareEqModeActive || (IsHardwareEqActiveProvider?.Invoke() == true))
            {
                _eqDebounceCts?.Cancel();
                _eqDebounceCts?.Dispose();
                _eqDebounceCts = null;
            }
        }
    }

    [RelayCommand]
    public void EndInteractiveDrag()
    {
        bool shouldCommitNow = false;
        lock (_debounceGate)
        {
            if (_activeDragCount > 0)
            {
                _activeDragCount--;
            }

            if (_activeDragCount == 0 && _pendingHardwareEqCommit)
            {
                _pendingHardwareEqCommit = false;
                shouldCommitNow = true;
                _eqDebounceCts?.Cancel();
                _eqDebounceCts?.Dispose();
                _eqDebounceCts = null;
            }
        }

        if (shouldCommitNow && !_disposed)
        {
            _ = ApplyPlaybackDspNowAsync();
        }
    }

    [RelayCommand]
    private void TogglePlaybackMute()
    {
        IsPlaybackMuted = !IsPlaybackMuted;
    }

    [RelayCommand(CanExecute = nameof(IsPreampEditable))]
    private void NudgePreampDown()
    {
        if (!IsPreampEditable)
        {
            return;
        }

        ManualPreampDb = DbValueParser.NormalizeDb(ManualPreampDb - FineStepDb, PreampMinDb, PreampMaxDb);
    }

    [RelayCommand(CanExecute = nameof(IsPreampEditable))]
    private void NudgePreampUp()
    {
        if (!IsPreampEditable)
        {
            return;
        }

        ManualPreampDb = DbValueParser.NormalizeDb(ManualPreampDb + FineStepDb, PreampMinDb, PreampMaxDb);
    }

    [RelayCommand(CanExecute = nameof(CanShiftPeakToZero))]
    private async Task ShiftPeakToZeroAsync()
    {
        if (!IsHardwareEqModeActive || IsEqBypassed || Bands.Count == 0)
        {
            return;
        }

        double peak = Bands.Max(static b => b.GainDb);
        if (peak <= 1e-9)
        {
            return;
        }

        CancelPendingDebounce();

        _suppressDspWrites = true;
        try
        {
            int clampedCount = 0;
            foreach (EqBandViewModel band in Bands)
            {
                double shifted = Math.Round(band.GainDb - peak, 1, MidpointRounding.AwayFromZero);
                if (shifted < HardwareEqMinGainDb - 1e-9)
                {
                    shifted = HardwareEqMinGainDb;
                    clampedCount++;
                }
                else if (shifted > HardwareEqMaxGainDb)
                {
                    shifted = HardwareEqMaxGainDb;
                }

                if (Math.Abs(shifted) < 1e-9)
                {
                    shifted = 0.0;
                }

                band.SetGainSilently(shifted);
            }

            HardwareEqShiftStatusNote = clampedCount switch
            {
                1 => "Normalized to 0.0 dB (1 band reached the -8.0 dB limit).",
                > 1 => $"Normalized to 0.0 dB ({clampedCount} bands reached the -8.0 dB limit).",
                _ => null,
            };

            UpdateEffectivePreamp();
        }
        finally
        {
            _suppressDspWrites = false;
        }

        BandsBatchChanged?.Invoke(this, EventArgs.Empty);
        await ApplyPlaybackDspNowAsync().ConfigureAwait(false);
    }

    [RelayCommand]
    private async Task ResetFlatAsync()
    {
        CancelPendingDebounce();

        _suppressDspWrites = true;
        try
        {
            if (!IsHardwareEqModeActive)
            {
                ManualPreampDb = 0.0;
            }

            IsEqBypassed = false;
            HardwareEqShiftStatusNote = null;
            foreach (EqBandViewModel band in Bands)
            {
                band.SetGainSilently(0.0);
            }

            UpdateEffectivePreamp();
        }
        finally
        {
            _suppressDspWrites = false;
        }

        BandsBatchChanged?.Invoke(this, EventArgs.Empty);
        await ApplyPlaybackDspNowAsync().ConfigureAwait(false);
    }

    public Task FlushPendingEqAsync(bool syncHardwareEq = true)
    {
        CancelPendingDebounce();
        return ApplyPlaybackDspNowAsync(syncHardwareEq: syncHardwareEq);
    }

    partial void OnPlaybackVolumePercentChanged(double value)
    {
        double clamped = Math.Clamp(value, 0.0, 100.0);
        if (Math.Abs(clamped - value) > 1e-6)
        {
            PlaybackVolumePercent = clamped;
            return;
        }

        if (_suppressEndpointWrites || string.IsNullOrWhiteSpace(_playbackEndpointId))
        {
            return;
        }

        string endpointId = _playbackEndpointId;
        float scalar = (float)(clamped / 100.0);
        _ = SetMasterVolumeSafeAsync(endpointId, scalar);
    }

    partial void OnIsPlaybackMutedChanged(bool value)
    {
        if (_suppressEndpointWrites || string.IsNullOrWhiteSpace(_playbackEndpointId))
        {
            return;
        }

        string endpointId = _playbackEndpointId;
        _ = SetMuteSafeAsync(endpointId, value);
    }

    partial void OnManualPreampDbChanged(double value)
    {
        double normalized = DbValueParser.NormalizeDb(value, PreampMinDb, PreampMaxDb);
        if (Math.Abs(normalized - value) > 1e-6)
        {
            ManualPreampDb = normalized;
            return;
        }

        OnPropertyChanged(nameof(ManualPreampDisplay));
        UpdateEffectivePreamp();

        if (!_suppressDspWrites && !IsHardwareEqModeActive)
        {
            ScheduleDebouncedPlaybackApply(_eqDebounceDelay);
        }
    }

    partial void OnIsEqBypassedChanged(bool value)
    {
        OnPropertyChanged(nameof(IsEqActive));
        OnPropertyChanged(nameof(IsPreampEditable));
        OnPropertyChanged(nameof(CanShiftPeakToZero));
        NudgePreampDownCommand.NotifyCanExecuteChanged();
        NudgePreampUpCommand.NotifyCanExecuteChanged();
        ShiftPeakToZeroCommand.NotifyCanExecuteChanged();
        UpdateEffectivePreamp();

        if (!_suppressDspWrites)
        {
            CancelPendingDebounce();
            _ = ApplyPlaybackDspNowAsync();
        }
    }

    partial void OnIsHardwareEqModeActiveChanged(bool value)
    {
        double minDb = value ? HardwareEqMinGainDb : SoftwareMinGainDb;
        double maxDb = value ? HardwareEqMaxGainDb : SoftwareMaxGainDb;
        foreach (EqBandViewModel band in Bands)
        {
            band.SetGainRange(minDb, maxDb);
        }

        HardwareEqShiftStatusNote = null;
        OnPropertyChanged(nameof(IsPreampEditable));
        OnPropertyChanged(nameof(ShowShiftPeakToZeroButton));
        OnPropertyChanged(nameof(CanShiftPeakToZero));
        OnPropertyChanged(nameof(ActiveBandMinGainDb));
        OnPropertyChanged(nameof(ActiveBandMaxGainDb));
        OnPropertyChanged(nameof(PreampStatusBadgeText));
        NudgePreampDownCommand.NotifyCanExecuteChanged();
        NudgePreampUpCommand.NotifyCanExecuteChanged();
        ShiftPeakToZeroCommand.NotifyCanExecuteChanged();
        UpdateEffectivePreamp();
    }

    partial void OnHardwareEqShiftStatusNoteChanged(string? value) =>
        OnPropertyChanged(nameof(HasHardwareEqShiftStatusNote));

    private void OnBandGainChanged(object? sender, EventArgs e)
    {
        HardwareEqShiftStatusNote = null;
        UpdateEffectivePreamp();

        if (_suppressDspWrites)
        {
            return;
        }

        bool hardwareEqActive = IsHardwareEqModeActive || (IsHardwareEqActiveProvider?.Invoke() == true);
        if (hardwareEqActive)
        {
            lock (_debounceGate)
            {
                if (_activeDragCount > 0)
                {
                    _pendingHardwareEqCommit = true;
                    return;
                }
            }

            ScheduleDebouncedPlaybackApply(_hardwareEqIdleDelay);
        }
        else
        {
            ScheduleDebouncedPlaybackApply(_eqDebounceDelay);
        }
    }

    private void UpdateEffectivePreamp()
    {
        if (IsEqBypassed || IsHardwareEqModeActive)
        {
            EffectivePreampDb = 0.0;
        }
        else
        {
            double maxPositive = Bands.Count > 0 ? Math.Max(0.0, Bands.Max(static b => b.GainDb)) : 0.0;
            double effective = Math.Round(ManualPreampDb - maxPositive, 1, MidpointRounding.AwayFromZero);
            EffectivePreampDb = Math.Abs(effective) < 1e-9 ? 0.0 : effective;
        }

        OnPropertyChanged(nameof(EffectivePreampDisplay));
        OnPropertyChanged(nameof(PreampStatusBadgeText));
        OnPropertyChanged(nameof(HasPositiveBandPeak));
        OnPropertyChanged(nameof(CanShiftPeakToZero));
        ShiftPeakToZeroCommand.NotifyCanExecuteChanged();
    }

    private void ScheduleDebouncedPlaybackApply(TimeSpan delay)
    {
        if (_disposed)
        {
            return;
        }

        CancellationTokenSource cts;
        lock (_debounceGate)
        {
            _eqDebounceCts?.Cancel();
            _eqDebounceCts?.Dispose();
            _eqDebounceCts = new CancellationTokenSource();
            cts = _eqDebounceCts;
        }

        _ = DebouncedApplyAsync(delay, cts.Token);
    }

    private async Task DebouncedApplyAsync(TimeSpan delay, CancellationToken cancellationToken)
    {
        try
        {
            if (delay > TimeSpan.Zero)
            {
                await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
            }

            if (cancellationToken.IsCancellationRequested || _disposed)
            {
                return;
            }

            await ApplyPlaybackDspNowAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Superseded by a newer slider movement.
        }
    }

    private async Task ApplyPlaybackDspNowAsync(
        CancellationToken cancellationToken = default,
        bool syncHardwareEq = true)
    {
        (SpatialMode spatialMode, string? heSuViWavPath) = SpatialContextProvider?.Invoke() ?? (SpatialMode.Off, null);
        bool hardwareEqActive = IsHardwareEqModeActive || (IsHardwareEqActiveProvider?.Invoke() == true);
        EqProfile activeProfile = ToEqProfile("Active");

        DspApplyResult result = await _profileApplier
            .ApplyPlaybackDspAsync(
                activeProfile,
                spatialMode,
                heSuViWavPath,
                IsEqBypassed || hardwareEqActive,
                cancellationToken)
            .ConfigureAwait(false);

        if (!result.Succeeded)
        {
            if (result.IsDspBackendMissing)
            {
                _dispatcher.Invoke(() => DspBackendMissingReporter?.Invoke(result.RequiredFeatureName ?? "Software EQ"));
            }
            else
            {
                string backendName = string.IsNullOrWhiteSpace(result.DspBackendName) ? "Audio DSP" : result.DspBackendName;
                ReportStatus(
                    $"{backendName} Write Failed",
                    result.ErrorMessage ?? "Unable to write playback EQ config. Ensure the DSP configuration folder is writable.",
                    isError: true);
            }
        }

        if (syncHardwareEq && hardwareEqActive && HardwareEqProfileSync is not null)
        {
            EqProfile hwProfile = IsEqBypassed ? EqProfile.CreateFlat("Active") : activeProfile;
            await HardwareEqProfileSync(hwProfile, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task SetMasterVolumeSafeAsync(string endpointId, float scalar)
    {
        try
        {
            await _audioEndpointService.SetMasterVolumeAsync(endpointId, scalar).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is InvalidOperationException or AudioBackendException or InvalidCastException or ObjectDisposedException)
        {
            ReportStatus("Playback Volume Error", ex.Message, isError: true);
        }
    }

    private async Task SetMuteSafeAsync(string endpointId, bool muted)
    {
        try
        {
            await _audioEndpointService.SetMuteAsync(endpointId, muted).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is InvalidOperationException or AudioBackendException or InvalidCastException or ObjectDisposedException)
        {
            ReportStatus("Playback Mute Error", ex.Message, isError: true);
        }
    }

    private void ReportStatus(string title, string message, bool isError) =>
        _dispatcher.Invoke(() => StatusReporter?.Invoke(title, message, isError));

    private void CancelPendingDebounce()
    {
        lock (_debounceGate)
        {
            _eqDebounceCts?.Cancel();
            _eqDebounceCts?.Dispose();
            _eqDebounceCts = null;
            _pendingHardwareEqCommit = false;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        CancelPendingDebounce();

        foreach (EqBandViewModel band in Bands)
        {
            band.GainChanged -= OnBandGainChanged;
        }
    }
}
