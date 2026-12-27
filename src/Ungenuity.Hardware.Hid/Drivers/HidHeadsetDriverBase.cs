using Ungenuity.Core.Capabilities;
using Ungenuity.Core.Interfaces;
using Ungenuity.Core.Models;

namespace Ungenuity.Hardware.Hid.Drivers;

/// <summary>
/// Base class encapsulating universal USB HID headset driver lifecycle concerns
/// (serialized lifecycle locking, idempotent async disposal, connection state transitions,
/// trace logging, and hot-plug watcher orchestration) without any RF-dongle machinery.
/// </summary>
public abstract class HidHeadsetDriverBase : IHeadsetDriver
{
    private readonly IHidTraceLogger? _traceLogger;
    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly CancellationToken _disposeToken;
    private readonly EventHandler _deviceWatcherHandler;

    private int _connectionState = (int)HeadsetConnectionState.Disconnected;
    private bool _shouldStayConnected;
    private bool _watcherSubscribed;
    private int _disposed;

    protected HidHeadsetDriverBase(IHidTraceLogger? traceLogger = null)
    {
        _traceLogger = traceLogger;
        _disposeToken = _disposeCts.Token;
        _deviceWatcherHandler = OnTransportDevicesChanged;
    }

    protected internal IHidTraceLogger? TraceLogger => _traceLogger;

    public abstract string DisplayName { get; }

    public abstract HeadsetCapabilities Capabilities { get; }

    public abstract HeadsetAudioTarget AudioTarget { get; }

    public virtual ushort? VendorId => null;

    public virtual ushort? ProductId => null;

    public virtual string? FirmwareVersion => null;

    public HeadsetConnectionState ConnectionState => (HeadsetConnectionState)Volatile.Read(ref _connectionState);

    public bool IsConnected => ConnectionState == HeadsetConnectionState.Connected;

    protected bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    protected SemaphoreSlim LifecycleLock => _lifecycleLock;

    protected bool ShouldStayConnected => _shouldStayConnected;

    protected CancellationToken DisposeToken => _disposeToken;

    protected virtual string TraceDeviceLabel => ProductId.HasValue
        ? $"{DisplayName} (0x{ProductId.Value:X4})"
        : DisplayName;

    public event EventHandler<bool>? ConnectionChanged;

    public event EventHandler<HeadsetConnectionState>? ConnectionStateChanged;

    public async Task ConnectAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();

        HeadsetConnectionState? stateChangeToRaise = null;
        Action? postLockNotification = null;

        await _lifecycleLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();

            bool alreadyOpenAndPresent = IsTransportOpenAndPresentLocked();
            if (!alreadyOpenAndPresent)
            {
                await CloseTransportCoreAsync().ConfigureAwait(false);

                if (!TryOpenTransportLocked())
                {
                    throw CreateTransportOpenFailedException();
                }
            }

            _shouldStayConnected = true;
            EnsureWatcherSubscribedLocked();

            LifecycleTransitionResult result = await OpenTransportAndInitializeAsync(
                alreadyOpenAndPresent,
                cancellationToken).ConfigureAwait(false);

            stateChangeToRaise = result.StateChangeToRaise;
            postLockNotification = result.PostLockNotification;
        }
        catch (IOException)
        {
            OnBeforeDisconnectCloseLocked();
            await CloseTransportCoreAsync().ConfigureAwait(false);
            OnDisconnectedResetState();
            stateChangeToRaise = UpdateConnectionState(HeadsetConnectionState.Disconnected) ?? stateChangeToRaise;
            throw;
        }
        finally
        {
            _lifecycleLock.Release();
            RaiseConnectionNotifications(stateChangeToRaise);
            postLockNotification?.Invoke();
        }
    }

    public async Task DisconnectAsync(CancellationToken cancellationToken = default)
    {
        if (IsDisposed)
        {
            return;
        }

        HeadsetConnectionState? stateChangeToRaise = null;
        bool lockAcquired = false;

        try
        {
            await _lifecycleLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            lockAcquired = true;

            if (IsDisposed)
            {
                return;
            }

            _shouldStayConnected = false;
            UnsubscribeWatcherLocked();
            OnBeforeDisconnectCloseLocked();
            await CloseTransportCoreAsync().ConfigureAwait(false);
            OnDisconnectedResetState();
            stateChangeToRaise = UpdateConnectionState(HeadsetConnectionState.Disconnected);
            if (stateChangeToRaise == HeadsetConnectionState.Disconnected)
            {
                LogTraceInfo("Disconnected.");
            }
        }
        catch (ObjectDisposedException)
        {
            // Concurrent disposal already tore down the driver.
        }
        finally
        {
            if (lockAcquired)
            {
                _lifecycleLock.Release();
            }

            RaiseConnectionNotifications(stateChangeToRaise);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _disposeCts.Cancel();
        OnDisposingBeforeLock();

        HeadsetConnectionState? stateChangeToRaise = null;
        bool lockAcquired = false;

        try
        {
            await _lifecycleLock.WaitAsync().ConfigureAwait(false);
            lockAcquired = true;

            _shouldStayConnected = false;
            UnsubscribeWatcherLocked();
            OnBeforeDisconnectCloseLocked();
            await CloseTransportCoreAsync().ConfigureAwait(false);
            OnDisconnectedResetState();
            stateChangeToRaise = UpdateConnectionState(HeadsetConnectionState.Disconnected);
            if (stateChangeToRaise == HeadsetConnectionState.Disconnected)
            {
                LogTraceInfo("Disposed; disconnected.");
            }
        }
        catch (ObjectDisposedException)
        {
            // Already disposed concurrently.
        }
        finally
        {
            if (lockAcquired)
            {
                _lifecycleLock.Release();
            }

            _disposeCts.Dispose();
            DisposeAdditionalResources();
            _lifecycleLock.Dispose();
            RaiseConnectionNotifications(stateChangeToRaise);
        }
    }

    protected abstract bool HasOpenTransportLocked { get; }

    protected abstract bool IsTransportOpenAndPresentLocked();

    protected abstract bool TryOpenTransportLocked();

    protected abstract IOException CreateTransportOpenFailedException();

    protected abstract Task CloseTransportCoreAsync();

    protected abstract void SubscribeDeviceWatcher(EventHandler handler);

    protected abstract void UnsubscribeDeviceWatcher(EventHandler handler);

    protected virtual void OnDisconnectedResetState() { }

    protected virtual void OnBeforeDisconnectCloseLocked() { }

    protected virtual void OnDisposingBeforeLock() { }

    protected virtual void DisposeAdditionalResources() { }

    protected virtual Task<LifecycleTransitionResult> OpenTransportAndInitializeAsync(
        bool reusedExistingTransport,
        CancellationToken cancellationToken)
    {
        HeadsetConnectionState? stateChange = UpdateConnectionState(HeadsetConnectionState.Connected);
        return Task.FromResult(new LifecycleTransitionResult(stateChange));
    }

    protected virtual Task<HotPlugReconnectResult> OnHotPlugTransportReopenedLockedAsync(
        CancellationToken cancellationToken)
    {
        HeadsetConnectionState? stateChange = UpdateConnectionState(HeadsetConnectionState.Connected);
        LogTraceInfo("Device reconnected.");
        return Task.FromResult(new HotPlugReconnectResult(stateChange));
    }

    protected void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(IsDisposed, this);

    protected void LogTraceInfo(string message) => _traceLogger?.LogInfo(TraceDeviceLabel, message);

    protected void LogTraceTx(ReadOnlySpan<byte> report) => _traceLogger?.LogTx(TraceDeviceLabel, report);

    protected void LogTraceRx(ReadOnlySpan<byte> report) => _traceLogger?.LogRx(TraceDeviceLabel, report);

    protected void LogTraceTimeout(string operation, TimeSpan timeout) =>
        _traceLogger?.LogTimeout(TraceDeviceLabel, operation, timeout);

    protected HeadsetConnectionState? UpdateConnectionState(HeadsetConnectionState nextState)
    {
        int prev = Interlocked.Exchange(ref _connectionState, (int)nextState);
        return prev != (int)nextState ? nextState : null;
    }

    protected void RaiseConnectionNotifications(HeadsetConnectionState? newState)
    {
        if (!newState.HasValue)
        {
            return;
        }

        ConnectionChanged?.Invoke(this, newState.Value == HeadsetConnectionState.Connected);
        ConnectionStateChanged?.Invoke(this, newState.Value);
    }

    private void EnsureWatcherSubscribedLocked()
    {
        if (!_watcherSubscribed)
        {
            SubscribeDeviceWatcher(_deviceWatcherHandler);
            _watcherSubscribed = true;
        }
    }

    private void UnsubscribeWatcherLocked()
    {
        if (_watcherSubscribed)
        {
            UnsubscribeDeviceWatcher(_deviceWatcherHandler);
            _watcherSubscribed = false;
        }
    }

    private void OnTransportDevicesChanged(object? sender, EventArgs e)
    {
        if (IsDisposed)
        {
            return;
        }

        _ = Task.Run(() => HandleDeviceListChangedAsync(_disposeToken));
    }

    private async Task HandleDeviceListChangedAsync(CancellationToken cancellationToken)
    {
        HeadsetConnectionState? stateChangeToRaise = null;
        Action? postLockNotification = null;
        Func<CancellationToken, Task>? postLockAsyncWork = null;
        bool lockAcquired = false;

        try
        {
            await _lifecycleLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            lockAcquired = true;

            if (IsDisposed || !_shouldStayConnected)
            {
                return;
            }

            if (HasOpenTransportLocked)
            {
                if (!IsTransportOpenAndPresentLocked())
                {
                    OnBeforeDisconnectCloseLocked();
                    await CloseTransportCoreAsync().ConfigureAwait(false);
                    OnDisconnectedResetState();
                    stateChangeToRaise = UpdateConnectionState(HeadsetConnectionState.Disconnected);
                    LogTraceInfo("Device removed; disconnected.");
                }
            }
            else if (TryOpenTransportLocked())
            {
                HotPlugReconnectResult reconnectResult = await OnHotPlugTransportReopenedLockedAsync(
                    cancellationToken).ConfigureAwait(false);
                stateChangeToRaise = reconnectResult.StateChangeToRaise;
                postLockNotification = reconnectResult.PostLockNotification;
                postLockAsyncWork = reconnectResult.PostLockAsyncWork;
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
        {
            // Driver is being disposed; ignore shutdown race.
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            // Keep watcher armed so a subsequent device-change event can retry reconnect safely.
            OnBeforeDisconnectCloseLocked();
            await CloseTransportCoreAsync().ConfigureAwait(false);
            OnDisconnectedResetState();
            stateChangeToRaise = UpdateConnectionState(HeadsetConnectionState.Disconnected);
            LogTraceInfo($"HID reconnect failed ({ex.Message}); disconnected.");
        }
        finally
        {
            if (lockAcquired)
            {
                _lifecycleLock.Release();
            }

            RaiseConnectionNotifications(stateChangeToRaise);
            postLockNotification?.Invoke();
        }

        if (postLockAsyncWork is not null && !IsDisposed && !cancellationToken.IsCancellationRequested)
        {
            try
            {
                await postLockAsyncWork(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
            {
                // Driver is being disposed; ignore shutdown race.
            }
        }
    }

    protected readonly record struct LifecycleTransitionResult(
        HeadsetConnectionState? StateChangeToRaise,
        Action? PostLockNotification = null);

    protected readonly record struct HotPlugReconnectResult(
        HeadsetConnectionState? StateChangeToRaise,
        Action? PostLockNotification = null,
        Func<CancellationToken, Task>? PostLockAsyncWork = null);
}
