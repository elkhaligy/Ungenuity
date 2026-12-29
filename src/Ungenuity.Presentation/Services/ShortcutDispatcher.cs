using System.ComponentModel;
using Ungenuity.Core.Interfaces;
using Ungenuity.Core.Models;
using Ungenuity.Core.Models.Shortcuts;
using Ungenuity.Presentation.ViewModels;

namespace Ungenuity.Presentation.Services;

/// <summary>
/// Synchronizes persisted <see cref="ShortcutSettings"/> with an <see cref="IGlobalShortcutService"/>
/// and executes triggered actions against the Presentation ViewModels and Core Audio mute controls.
/// </summary>
public sealed class ShortcutDispatcher : IDisposable
{
    private readonly IGlobalShortcutService _shortcutService;
    private readonly IAudioEndpointService _audioEndpointService;
    private readonly IAppSettingsStore _appSettingsStore;
    private readonly IUiDispatcher _dispatcher;
    private readonly AudioEqViewModel _audioEq;
    private readonly SpatialAudioViewModel _spatialAudio;
    private readonly MicrophoneViewModel _microphone;
    private readonly DeviceDiagnosticsViewModel _deviceDiagnostics;
    private readonly IShortcutAudioCueService _audioCueService;
    private readonly SemaphoreSlim _micMuteGate = new(1, 1);
    private readonly SemaphoreSlim _spatialToggleGate = new(1, 1);
    private readonly Lock _stateGate = new();

    private ShortcutSettings _currentSettings;
    private SpatialMode _lastNonOffSpatialMode = SpatialMode.WindowsSonic;
    private bool _pushToMuteActive;
    private bool _pushToMutePriorMuted;
    private bool _initialized;
    private bool _disposed;

    public ShortcutDispatcher(
        IGlobalShortcutService shortcutService,
        IAudioEndpointService audioEndpointService,
        IAppSettingsStore appSettingsStore,
        IUiDispatcher dispatcher,
        AudioEqViewModel audioEq,
        SpatialAudioViewModel spatialAudio,
        MicrophoneViewModel microphone,
        DeviceDiagnosticsViewModel deviceDiagnostics,
        IShortcutAudioCueService? audioCueService = null)
    {
        _shortcutService = shortcutService ?? throw new ArgumentNullException(nameof(shortcutService));
        _audioEndpointService = audioEndpointService ?? throw new ArgumentNullException(nameof(audioEndpointService));
        _appSettingsStore = appSettingsStore ?? throw new ArgumentNullException(nameof(appSettingsStore));
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _audioEq = audioEq ?? throw new ArgumentNullException(nameof(audioEq));
        _spatialAudio = spatialAudio ?? throw new ArgumentNullException(nameof(spatialAudio));
        _microphone = microphone ?? throw new ArgumentNullException(nameof(microphone));
        _deviceDiagnostics = deviceDiagnostics ?? throw new ArgumentNullException(nameof(deviceDiagnostics));
        _audioCueService = audioCueService ?? NoOpShortcutAudioCueService.Instance;

        _currentSettings = _appSettingsStore.Load().Shortcuts;
        if (_spatialAudio.SelectedMode != SpatialMode.Off)
        {
            _lastNonOffSpatialMode = _spatialAudio.SelectedMode;
        }
    }

    public bool IsSupported => _shortcutService.IsSupported;

    public string? UnavailableReason => _shortcutService.UnavailableReason;

    public string? UnavailableBadgeText => _shortcutService.UnavailableBadgeText;

    public string? PlatformNote => _shortcutService.PlatformNote;

    public bool IsEnabled
    {
        get
        {
            lock (_stateGate)
            {
                return _currentSettings.Enabled;
            }
        }
    }

    public bool AudioCuesEnabled
    {
        get
        {
            lock (_stateGate)
            {
                return _currentSettings.AudioCuesEnabled;
            }
        }
    }

    public IReadOnlyList<ShortcutBinding> Bindings
    {
        get
        {
            lock (_stateGate)
            {
                return _currentSettings.Bindings;
            }
        }
    }

    public ShortcutSettings CurrentSettings
    {
        get
        {
            lock (_stateGate)
            {
                return _currentSettings;
            }
        }
    }

    public event EventHandler? SettingsChanged;

    public void Initialize()
    {
        lock (_stateGate)
        {
            if (_disposed || _initialized)
            {
                return;
            }

            _initialized = true;
            if (_spatialAudio.SelectedMode != SpatialMode.Off)
            {
                _lastNonOffSpatialMode = _spatialAudio.SelectedMode;
            }
        }

        _spatialAudio.PropertyChanged += OnSpatialAudioPropertyChanged;
        _shortcutService.ShortcutTriggered += OnShortcutTriggered;
        _shortcutService.AvailabilityChanged += OnShortcutAvailabilityChanged;

        ShortcutSettings settings = CurrentSettings;
        _shortcutService.UpdateConfiguration(settings.Enabled, settings.Bindings);
    }

    public void SetEnabled(bool enabled)
    {
        ShortcutSettings updated;
        bool shouldReleaseHold;

        lock (_stateGate)
        {
            if (_disposed)
            {
                return;
            }

            updated = _currentSettings with { Enabled = enabled };
            _currentSettings = updated;
            shouldReleaseHold = !enabled && _pushToMuteActive;
        }

        PersistSettings(updated);
        _shortcutService.UpdateConfiguration(updated.Enabled, updated.Bindings);

        if (shouldReleaseHold)
        {
            _ = ReleasePushToMuteIfActiveAsync(playCue: false);
        }

        SettingsChanged?.Invoke(this, EventArgs.Empty);
    }

    public void SetAudioCuesEnabled(bool enabled)
    {
        ShortcutSettings updated;
        lock (_stateGate)
        {
            if (_disposed)
            {
                return;
            }

            updated = _currentSettings with { AudioCuesEnabled = enabled };
            _currentSettings = updated;
        }

        PersistSettings(updated);
        SettingsChanged?.Invoke(this, EventArgs.Empty);
    }

    public void UpdateBindings(IReadOnlyList<ShortcutBinding> bindings)
    {
        ArgumentNullException.ThrowIfNull(bindings);

        ShortcutSettings updated;
        bool shouldReleaseHold;

        lock (_stateGate)
        {
            if (_disposed)
            {
                return;
            }

            updated = _currentSettings with { Bindings = [.. bindings] };
            _currentSettings = updated;
            shouldReleaseHold = _pushToMuteActive && !HasEnabledValidBindingLocked(ShortcutAction.PushToMuteMic);
        }

        PersistSettings(updated);
        _shortcutService.UpdateConfiguration(updated.Enabled, updated.Bindings);

        if (shouldReleaseHold)
        {
            _ = ReleasePushToMuteIfActiveAsync(playCue: false);
        }

        SettingsChanged?.Invoke(this, EventArgs.Empty);
    }

    public void UpdateSettings(ShortcutSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        ShortcutSettings normalized = settings with { Bindings = [.. settings.Bindings] };
        bool shouldReleaseHold;

        lock (_stateGate)
        {
            if (_disposed)
            {
                return;
            }

            _currentSettings = normalized;
            shouldReleaseHold = _pushToMuteActive &&
                (!normalized.Enabled || !HasEnabledValidBindingLocked(ShortcutAction.PushToMuteMic));
        }

        PersistSettings(normalized);
        _shortcutService.UpdateConfiguration(normalized.Enabled, normalized.Bindings);

        if (shouldReleaseHold)
        {
            _ = ReleasePushToMuteIfActiveAsync(playCue: false);
        }

        SettingsChanged?.Invoke(this, EventArgs.Empty);
    }

    public Task<ShortcutTrigger?> CaptureNextTriggerAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed || !IsEnabled)
        {
            return Task.FromResult<ShortcutTrigger?>(null);
        }

        return _shortcutService.CaptureNextTriggerAsync(cancellationToken);
    }

    internal async Task HandleTriggerAsync(ShortcutTriggeredEventArgs e)
    {
        ArgumentNullException.ThrowIfNull(e);

        if (_disposed)
        {
            return;
        }

        // Always allow failsafe release for an actively held PushToMuteMic action
        // even after master disable or binding removal so the mic is restored.
        if (e.Action == ShortcutAction.PushToMuteMic && !e.IsPressed)
        {
            await ReleasePushToMuteIfActiveAsync().ConfigureAwait(false);
            return;
        }

        bool allowed;
        lock (_stateGate)
        {
            allowed = _currentSettings.Enabled && HasEnabledValidBindingLocked(e.Action);
        }

        if (!allowed)
        {
            return;
        }

        if (e.Action == ShortcutAction.PushToMuteMic)
        {
            await PressPushToMuteAsync().ConfigureAwait(false);
            return;
        }

        if (!e.IsPressed)
        {
            return;
        }

        switch (e.Action)
        {
            case ShortcutAction.ToggleMicMute:
                await ToggleMicMuteAsync().ConfigureAwait(false);
                break;

            case ShortcutAction.ToggleSidetone:
                await ToggleBoolAsync(() => _deviceDiagnostics.SupportsSidetoneToggle
                    ? !_deviceDiagnostics.SidetoneEnabled
                    : null, v => _deviceDiagnostics.SidetoneEnabled = v, activateIsPositive: true).ConfigureAwait(false);
                break;

            case ShortcutAction.ToggleEqBypass:
                await ToggleBoolAsync(() => !_audioEq.IsEqBypassed, v => _audioEq.IsEqBypassed = v, activateIsPositive: false).ConfigureAwait(false);
                break;

            case ShortcutAction.ToggleRnNoise:
                await ToggleBoolAsync(() => !_microphone.RnNoiseEnabled, v => _microphone.RnNoiseEnabled = v, activateIsPositive: true).ConfigureAwait(false);
                break;

            case ShortcutAction.ToggleSpatialAudio:
                await ToggleSpatialAudioAsync().ConfigureAwait(false);
                break;
        }
    }

    private void OnShortcutAvailabilityChanged(object? sender, EventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        SettingsChanged?.Invoke(this, EventArgs.Empty);
    }

    private void OnShortcutTriggered(object? sender, ShortcutTriggeredEventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await HandleTriggerAsync(e).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                StartupLogger.LogException("ShortcutDispatch", ex);
            }
        });
    }

    private void OnSpatialAudioPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (null or "" or nameof(SpatialAudioViewModel.SelectedMode)))
        {
            return;
        }

        SpatialMode mode = _spatialAudio.SelectedMode;
        if (mode != SpatialMode.Off)
        {
            lock (_stateGate)
            {
                _lastNonOffSpatialMode = mode;
            }
        }
    }

    private async Task ToggleBoolAsync(Func<bool?> computeNext, Action<bool> apply, bool activateIsPositive)
    {
        bool? next = null;
        await _dispatcher.InvokeAsync(() =>
        {
            if (!_disposed && computeNext() is { } value)
            {
                next = value;
                apply(value);
            }
        }).ConfigureAwait(false);

        if (next.HasValue)
        {
            bool activated = activateIsPositive ? next.Value : !next.Value;
            PlayCueIfEnabled(activated ? ShortcutCueKind.Activated : ShortcutCueKind.Deactivated);
        }
    }

    private async Task ToggleMicMuteAsync()
    {
        if (_disposed)
        {
            return;
        }

        bool? next = null;
        await _dispatcher.InvokeAsync(() =>
        {
            if (!_disposed && _microphone.HasCaptureEndpoint)
            {
                next = !_microphone.IsMicMuted;
                _microphone.ApplyMicMuteStateSilently(next.Value);
            }
        }).ConfigureAwait(false);

        if (!next.HasValue)
        {
            bool? current = await _audioEndpointService.GetCaptureMuteAsync().ConfigureAwait(false);
            if (!current.HasValue || _disposed)
            {
                return;
            }

            next = !current.Value;
            await _dispatcher.InvokeAsync(() =>
            {
                if (!_disposed)
                {
                    _microphone.ApplyMicMuteStateSilently(next.Value);
                }
            }).ConfigureAwait(false);
        }

        PlayCueIfEnabled(next.Value ? ShortcutCueKind.Deactivated : ShortcutCueKind.Activated);
        await _audioEndpointService.SetCaptureMuteAsync(next.Value).ConfigureAwait(false);
    }

    private async Task PressPushToMuteAsync()
    {
        await _micMuteGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed)
            {
                return;
            }

            lock (_stateGate)
            {
                if (_pushToMuteActive)
                {
                    return;
                }
            }

            bool? current = _microphone.HasCaptureEndpoint
                ? _microphone.IsMicMuted
                : await _audioEndpointService.GetCaptureMuteAsync().ConfigureAwait(false);
            if (!current.HasValue)
            {
                return;
            }

            lock (_stateGate)
            {
                _pushToMutePriorMuted = current.Value;
                _pushToMuteActive = true;
            }

            await _dispatcher.InvokeAsync(() => _microphone.ApplyMicMuteStateSilently(true)).ConfigureAwait(false);
            PlayCueIfEnabled(ShortcutCueKind.Deactivated);
            await _audioEndpointService.SetCaptureMuteAsync(true).ConfigureAwait(false);
        }
        finally
        {
            _micMuteGate.Release();
        }
    }

    private async Task ReleasePushToMuteIfActiveAsync(bool playCue = true)
    {
        bool gateAcquired = false;
        try
        {
            await _micMuteGate.WaitAsync().ConfigureAwait(false);
            gateAcquired = true;

            bool restoreMuted;
            lock (_stateGate)
            {
                if (!_pushToMuteActive)
                {
                    return;
                }

                restoreMuted = _pushToMutePriorMuted;
                _pushToMuteActive = false;
            }

            await _dispatcher.InvokeAsync(() => _microphone.ApplyMicMuteStateSilently(restoreMuted)).ConfigureAwait(false);

            if (playCue)
            {
                PlayCueIfEnabled(ShortcutCueKind.Activated);
            }

            await _audioEndpointService.SetCaptureMuteAsync(restoreMuted).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            // Dispatcher is already shutting down.
        }
        finally
        {
            if (gateAcquired)
            {
                _micMuteGate.Release();
            }
        }
    }

    private async Task ToggleSpatialAudioAsync()
    {
        bool gateAcquired = false;
        try
        {
            await _spatialToggleGate.WaitAsync().ConfigureAwait(false);
            gateAcquired = true;

            SpatialMode targetMode = SpatialMode.Off;
            await _dispatcher.InvokeAsync(() =>
            {
                if (_disposed)
                {
                    return;
                }

                SpatialMode current = _spatialAudio.SelectedMode;
                if (current != SpatialMode.Off)
                {
                    lock (_stateGate)
                    {
                        _lastNonOffSpatialMode = current;
                    }

                    targetMode = SpatialMode.Off;
                }
                else
                {
                    IReadOnlyList<SpatialMode> available = _spatialAudio.AvailableModes;
                    lock (_stateGate)
                    {
                        if (_lastNonOffSpatialMode != SpatialMode.Off && available.Contains(_lastNonOffSpatialMode))
                        {
                            targetMode = _lastNonOffSpatialMode;
                        }
                        else
                        {
                            targetMode = available.FirstOrDefault(static m => m != SpatialMode.Off);
                        }
                    }
                }
            }).ConfigureAwait(false);

            if (_disposed)
            {
                return;
            }

            await ExecuteSelectSpatialModeOnUiThreadAsync(targetMode).ConfigureAwait(false);

            SpatialMode resultingMode = SpatialMode.Off;
            bool canFallbackToSonic = false;
            await _dispatcher.InvokeAsync(() =>
            {
                resultingMode = _spatialAudio.SelectedMode;
                canFallbackToSonic =
                    targetMode == SpatialMode.DtsHeadphoneX &&
                    resultingMode == SpatialMode.Off &&
                    _spatialAudio.AvailableModes.Contains(SpatialMode.WindowsSonic);
            }).ConfigureAwait(false);

            // If DTS Headphone:X failed post-apply validation, fall back once to Windows Sonic so
            // the keybind remains responsive without looping on an unlicensed DTS endpoint.
            if (canFallbackToSonic && !_disposed)
            {
                await ExecuteSelectSpatialModeOnUiThreadAsync(SpatialMode.WindowsSonic).ConfigureAwait(false);
                await _dispatcher.InvokeAsync(() => resultingMode = _spatialAudio.SelectedMode).ConfigureAwait(false);
                if (resultingMode == SpatialMode.WindowsSonic)
                {
                    lock (_stateGate)
                    {
                        _lastNonOffSpatialMode = SpatialMode.WindowsSonic;
                    }
                }
            }

            PlayCueIfEnabled(resultingMode != SpatialMode.Off ? ShortcutCueKind.Activated : ShortcutCueKind.Deactivated);
        }
        catch (ObjectDisposedException)
        {
            // Dispatcher is already shutting down.
        }
        finally
        {
            if (gateAcquired)
            {
                _spatialToggleGate.Release();
            }
        }
    }

    private async Task ExecuteSelectSpatialModeOnUiThreadAsync(SpatialMode mode)
    {
        Task selectTask = Task.CompletedTask;
        await _dispatcher.InvokeAsync(() =>
        {
            if (!_disposed)
            {
                selectTask = _spatialAudio.SelectModeCommand.ExecuteAsync(mode);
            }
        }).ConfigureAwait(false);

        await selectTask.ConfigureAwait(false);
    }

    private void PlayCueIfEnabled(ShortcutCueKind cue)
    {
        bool shouldPlay;
        lock (_stateGate)
        {
            shouldPlay = !_disposed && _currentSettings.Enabled && _currentSettings.AudioCuesEnabled;
        }

        if (!shouldPlay)
        {
            return;
        }

        try
        {
            _audioCueService.PlayCue(cue);
        }
        catch (Exception ex)
        {
            StartupLogger.LogException("ShortcutAudioCue", ex);
        }
    }

    private bool HasEnabledValidBindingLocked(ShortcutAction action) =>
        _currentSettings.Bindings.Any(b =>
            b.Action == action &&
            b.IsEnabled &&
            b.Trigger is not null &&
            b.Trigger.IsValid);

    private void PersistSettings(ShortcutSettings shortcuts)
    {
        AppSettings existing = _appSettingsStore.Load();
        _appSettingsStore.Save(existing with { Shortcuts = shortcuts });
    }

    public void Dispose()
    {
        bool shouldReleaseHold;
        lock (_stateGate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            shouldReleaseHold = _pushToMuteActive;
        }

        if (_initialized)
        {
            _spatialAudio.PropertyChanged -= OnSpatialAudioPropertyChanged;
            _shortcutService.ShortcutTriggered -= OnShortcutTriggered;
            _shortcutService.AvailabilityChanged -= OnShortcutAvailabilityChanged;
        }

        if (shouldReleaseHold)
        {
            bool restoreMuted;
            lock (_stateGate)
            {
                restoreMuted = _pushToMutePriorMuted;
                _pushToMuteActive = false;
            }

            try
            {
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await _audioEndpointService.SetCaptureMuteAsync(restoreMuted).ConfigureAwait(false);
                    }
                    catch
                    {
                        // Best-effort failsafe restore during shutdown.
                    }
                }).Wait(TimeSpan.FromMilliseconds(500));
            }
            catch
            {
                // Ignore shutdown wait timeouts.
            }
        }

        _micMuteGate.Dispose();
        _spatialToggleGate.Dispose();
    }
}
