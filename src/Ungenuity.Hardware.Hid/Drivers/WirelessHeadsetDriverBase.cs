using Ungenuity.Core.Interfaces;
using Ungenuity.Core.Models;

namespace Ungenuity.Hardware.Hid.Drivers;

/// <summary>
/// Base class adding 2.4 GHz RF-dongle lifecycle concerns on top of <see cref="HidHeadsetDriverBase"/>:
/// thread-safe telemetry gating, single-lock fallback polling with overlap protection,
/// coalesced debounced wake refreshes, standby transitions, and stream-fault handling.
/// </summary>
public abstract class WirelessHeadsetDriverBase : HidHeadsetDriverBase
{
    protected static readonly TimeSpan DefaultWirelessQueryTimeout = TimeSpan.FromMilliseconds(900);
    protected static readonly TimeSpan DefaultWirelessFallbackPollInterval = TimeSpan.FromSeconds(60);
    protected static readonly TimeSpan DefaultWirelessWakeRefreshDelay = TimeSpan.FromMilliseconds(400);

    private readonly TimeSpan _queryTimeout;
    private readonly TimeSpan _fallbackPollInterval;
    private readonly TimeSpan _wakeRefreshDelay;
    private readonly Lock _telemetryGate = new();

    // Always guarded exclusively by _telemetryGate (lock order: LifecycleLock -> _telemetryGate).
    private Timer? _pollTimer;
    private CancellationTokenSource? _wakeRefreshCts;
    private int _wakeRefreshPending;
    private int _pollInFlight;
    private int _lastBatteryPercent = -1;
    private bool? _lastIsCharging;

    protected WirelessHeadsetDriverBase(
        IHidTraceLogger? traceLogger = null,
        TimeSpan? queryTimeout = null,
        TimeSpan? fallbackPollInterval = null,
        TimeSpan? wakeRefreshDelay = null)
        : base(traceLogger)
    {
        _queryTimeout = queryTimeout ?? DefaultWirelessQueryTimeout;
        if (_queryTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(queryTimeout));
        }

        _fallbackPollInterval = fallbackPollInterval ?? DefaultWirelessFallbackPollInterval;
        _wakeRefreshDelay = wakeRefreshDelay ?? DefaultWirelessWakeRefreshDelay;
        if (_wakeRefreshDelay < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(wakeRefreshDelay));
        }
    }

    protected Lock TelemetryGate => _telemetryGate;

    protected TimeSpan QueryTimeout => _queryTimeout;

    protected TimeSpan FallbackPollInterval => _fallbackPollInterval;

    protected virtual TimeSpan WakeRefreshDelay => _wakeRefreshDelay;

    protected bool IsWakeRefreshPending => Volatile.Read(ref _wakeRefreshPending) != 0;

    protected int CachedBatteryPercent
    {
        get
        {
            lock (_telemetryGate)
            {
                return _lastBatteryPercent;
            }
        }
    }

    protected bool? CachedIsChargingFlag
    {
        get
        {
            lock (_telemetryGate)
            {
                return _lastIsCharging;
            }
        }
    }

    protected abstract Task<WirelessLinkProbeResult> ProbeWirelessLinkLockedAsync(CancellationToken cancellationToken);

    protected abstract Task<Action?> QueryInitialTelemetryAfterConnectLockedAsync(
        Action? probeNotification,
        CancellationToken cancellationToken);

    protected virtual Task RefreshTelemetryAfterHotPlugReconnectAsync(CancellationToken cancellationToken) =>
        RefreshTelemetryAfterWakeCoreAsync(cancellationToken);

    protected abstract Task RefreshTelemetryAfterWakeCoreAsync(CancellationToken cancellationToken);

    protected abstract Task PollTelemetryCoreAsync(CancellationToken cancellationToken);

    protected virtual void ResetWirelessTelemetryLocked() { }

    protected override void OnDisposingBeforeLock() => CancelWakeRefreshSafe();

    protected override void OnBeforeDisconnectCloseLocked()
    {
        CancelWakeRefreshSafe();
        StopPollTimer();
    }

    protected sealed override void OnDisconnectedResetState()
    {
        lock (_telemetryGate)
        {
            _lastBatteryPercent = -1;
            _lastIsCharging = null;
            ResetWirelessTelemetryLocked();
        }
    }

    protected sealed override async Task<LifecycleTransitionResult> OpenTransportAndInitializeAsync(
        bool reusedExistingTransport,
        CancellationToken cancellationToken)
    {
        WirelessLinkProbeResult probe = await ProbeWirelessLinkLockedAsync(cancellationToken).ConfigureAwait(false);
        if (!probe.IsLinked)
        {
            CancelWakeRefreshSafe();
            StopPollTimer();
            OnDisconnectedResetState();
            HeadsetConnectionState? standbyChange = UpdateConnectionState(HeadsetConnectionState.Standby);
            LogTraceInfo("Transitioned to Standby after initial link probe.");
            return new LifecycleTransitionResult(standbyChange);
        }

        // Transition to Connected BEFORE querying initial telemetry so unsolicited reports
        // arriving during those queries are not misinterpreted as wake-from-standby.
        HeadsetConnectionState? connectedChange = UpdateConnectionState(HeadsetConnectionState.Connected);
        StartPollTimer();
        LogTraceInfo("Transitioned to Connected.");

        Action? postLockNotification = await QueryInitialTelemetryAfterConnectLockedAsync(
            probe.PostLockNotification,
            cancellationToken).ConfigureAwait(false);

        return new LifecycleTransitionResult(connectedChange, postLockNotification);
    }

    protected sealed override async Task<HotPlugReconnectResult> OnHotPlugTransportReopenedLockedAsync(
        CancellationToken cancellationToken)
    {
        WirelessLinkProbeResult probe = await ProbeWirelessLinkLockedAsync(cancellationToken).ConfigureAwait(false);
        if (!probe.IsLinked)
        {
            CancelWakeRefreshSafe();
            StopPollTimer();
            OnDisconnectedResetState();
            return new HotPlugReconnectResult(UpdateConnectionState(HeadsetConnectionState.Standby));
        }

        HeadsetConnectionState? connectedChange = UpdateConnectionState(HeadsetConnectionState.Connected);
        StartPollTimer();
        return new HotPlugReconnectResult(
            connectedChange,
            probe.PostLockNotification,
            RefreshTelemetryAfterHotPlugReconnectAsync);
    }

    protected void StartPollTimer()
    {
        if (_fallbackPollInterval <= TimeSpan.Zero || _fallbackPollInterval == Timeout.InfiniteTimeSpan)
        {
            return;
        }

        lock (_telemetryGate)
        {
            if (IsDisposed)
            {
                return;
            }

            Timer pollTimer = _pollTimer ??= new Timer(
                OnFallbackPollTimerTick,
                null,
                _fallbackPollInterval,
                _fallbackPollInterval);
            pollTimer.Change(_fallbackPollInterval, _fallbackPollInterval);
        }
    }

    protected void StopPollTimer()
    {
        lock (_telemetryGate)
        {
            _pollTimer?.Dispose();
            _pollTimer = null;
        }
    }

    protected void ScheduleWakeTelemetryRefresh()
    {
        CancellationTokenSource cts;
        CancellationToken token;

        lock (_telemetryGate)
        {
            if (IsDisposed)
            {
                return;
            }

            _wakeRefreshCts?.Cancel();
            _wakeRefreshCts?.Dispose();

            try
            {
                cts = CancellationTokenSource.CreateLinkedTokenSource(DisposeToken);
                token = cts.Token;
            }
            catch (ObjectDisposedException)
            {
                _wakeRefreshCts = null;
                Volatile.Write(ref _wakeRefreshPending, 0);
                return;
            }

            _wakeRefreshCts = cts;
            Volatile.Write(ref _wakeRefreshPending, 1);
        }

        _ = Task.Run(() => RefreshTelemetryAfterWakeAsync(cts, token));
    }

    protected void CancelWakeRefreshSafe()
    {
        Volatile.Write(ref _wakeRefreshPending, 0);
        lock (_telemetryGate)
        {
            _wakeRefreshCts?.Cancel();
            _wakeRefreshCts?.Dispose();
            _wakeRefreshCts = null;
        }
    }

    protected async Task TransitionToStandbyAsync()
    {
        if (IsDisposed)
        {
            return;
        }

        HeadsetConnectionState? stateChangeToRaise = null;
        bool lockAcquired = false;

        try
        {
            await LifecycleLock.WaitAsync().ConfigureAwait(false);
            lockAcquired = true;

            if (IsDisposed || !HasOpenTransportLocked)
            {
                return;
            }

            CancelWakeRefreshSafe();
            StopPollTimer();
            OnDisconnectedResetState();
            stateChangeToRaise = UpdateConnectionState(HeadsetConnectionState.Standby);
        }
        catch (ObjectDisposedException)
        {
            // Concurrent disposal already tore down the driver.
        }
        finally
        {
            if (lockAcquired)
            {
                LifecycleLock.Release();
            }

            RaiseConnectionNotifications(stateChangeToRaise);
        }
    }

    protected async Task HandleTransportIoFailureAsync()
    {
        if (IsDisposed)
        {
            return;
        }

        HeadsetConnectionState? stateChangeToRaise = null;
        bool lockAcquired = false;

        try
        {
            await LifecycleLock.WaitAsync().ConfigureAwait(false);
            lockAcquired = true;

            if (IsDisposed)
            {
                return;
            }

            CancelWakeRefreshSafe();
            StopPollTimer();
            await CloseTransportCoreAsync().ConfigureAwait(false);
            OnDisconnectedResetState();
            stateChangeToRaise = UpdateConnectionState(HeadsetConnectionState.Disconnected);
            LogTraceInfo("Transport faulted; transitioned to Disconnected.");
        }
        catch (ObjectDisposedException)
        {
            // Concurrent disposal already tore down the driver.
        }
        finally
        {
            if (lockAcquired)
            {
                LifecycleLock.Release();
            }

            RaiseConnectionNotifications(stateChangeToRaise);
        }
    }

    protected void OnSessionStreamFaulted(object? sender, Exception ex)
    {
        if (IsDisposed)
        {
            return;
        }

        _ = Task.Run(HandleTransportIoFailureAsync);
    }

    protected HeadsetConnectionState? EnsureConnectedFromUnsolicitedEvent(out bool transitionedToConnected)
    {
        if (ConnectionState != HeadsetConnectionState.Connected)
        {
            HeadsetConnectionState? stateChange = UpdateConnectionState(HeadsetConnectionState.Connected);
            StartPollTimer();
            transitionedToConnected = stateChange == HeadsetConnectionState.Connected;
            return stateChange;
        }

        transitionedToConnected = false;
        return null;
    }

    protected HeadsetConnectionState? TransitionToStandbyFromUnsolicitedEvent()
    {
        CancelWakeRefreshSafe();
        StopPollTimer();
        OnDisconnectedResetState();
        return UpdateConnectionState(HeadsetConnectionState.Standby);
    }

    protected (int? Level, BatteryStatus? Status) RecordBatteryLevel(int percent)
    {
        lock (_telemetryGate)
        {
            return RecordBatteryLevelLocked(percent);
        }
    }

    protected (int? Level, BatteryStatus? Status) RecordBatteryLevelLocked(int percent)
    {
        int clamped = Math.Clamp(percent, 0, 100);
        bool levelChanged = _lastBatteryPercent != clamped;
        _lastBatteryPercent = clamped;
        if (!levelChanged)
        {
            return (null, null);
        }

        return (clamped, new BatteryStatus(clamped, _lastIsCharging ?? false));
    }

    protected BatteryStatus? RecordChargingFlag(bool isCharging)
    {
        lock (_telemetryGate)
        {
            return RecordChargingFlagLocked(isCharging);
        }
    }

    protected BatteryStatus? RecordChargingFlagLocked(bool isCharging)
    {
        bool changed = !_lastIsCharging.HasValue || _lastIsCharging.Value != isCharging;
        _lastIsCharging = isCharging;
        if (!changed || _lastBatteryPercent < 0)
        {
            return null;
        }

        return new BatteryStatus(_lastBatteryPercent, isCharging);
    }

    protected static bool? ReadTriState(ref int field) => Volatile.Read(ref field) switch
    {
        1 => true,
        0 => false,
        _ => null,
    };

    protected static bool? RecordTriState(ref int field, bool value)
    {
        int next = value ? 1 : 0;
        int prev = Interlocked.Exchange(ref field, next);
        return prev != next ? value : null;
    }

    private void OnFallbackPollTimerTick(object? state)
    {
        if (IsDisposed || ConnectionState != HeadsetConnectionState.Connected || IsWakeRefreshPending)
        {
            return;
        }

        if (Interlocked.Exchange(ref _pollInFlight, 1) != 0)
        {
            return;
        }

        _ = Task.Run(ExecuteFallbackPollAsync);
    }

    private async Task ExecuteFallbackPollAsync()
    {
        try
        {
            if (IsDisposed || ConnectionState != HeadsetConnectionState.Connected)
            {
                return;
            }

            await PollTelemetryCoreAsync(DisposeToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            if (!IsWakeRefreshPending)
            {
                await TransitionToStandbyAsync().ConfigureAwait(false);
            }
        }
        catch (IOException)
        {
            await HandleTransportIoFailureAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
        {
            // Ignore shutdown races.
        }
        finally
        {
            Interlocked.Exchange(ref _pollInFlight, 0);
        }
    }

    private async Task RefreshTelemetryAfterWakeAsync(CancellationTokenSource cts, CancellationToken cancellationToken)
    {
        TimeSpan delay = WakeRefreshDelay;
        try
        {
            if (delay > TimeSpan.Zero)
            {
                await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
        {
            return;
        }

        try
        {
            lock (_telemetryGate)
            {
                if (ReferenceEquals(_wakeRefreshCts, cts))
                {
                    Volatile.Write(ref _wakeRefreshPending, 0);
                }
                else
                {
                    return;
                }
            }

            if (IsDisposed || cancellationToken.IsCancellationRequested || ConnectionState != HeadsetConnectionState.Connected)
            {
                return;
            }

            await RefreshTelemetryAfterWakeCoreAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
        {
            // Ignore shutdown races.
        }
        finally
        {
            lock (_telemetryGate)
            {
                if (ReferenceEquals(_wakeRefreshCts, cts))
                {
                    Volatile.Write(ref _wakeRefreshPending, 0);
                    _wakeRefreshCts = null;
                    cts.Dispose();
                }
            }
        }
    }

    protected readonly record struct WirelessLinkProbeResult(
        bool IsLinked,
        Action? PostLockNotification = null);
}
