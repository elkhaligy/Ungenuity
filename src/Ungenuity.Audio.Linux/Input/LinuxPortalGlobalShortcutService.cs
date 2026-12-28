using Ungenuity.Core.Interfaces;
using Ungenuity.Core.Models;
using Ungenuity.Core.Models.Shortcuts;

namespace Ungenuity.Audio.Linux.Input;

/// <summary>
/// Wayland XDG Desktop Portal <c>org.freedesktop.portal.GlobalShortcuts</c> implementation of
/// <see cref="IGlobalShortcutService"/>. Probes availability asynchronously off the UI thread and
/// fails gracefully on X11 or older Wayland compositors without GlobalShortcuts support.
/// </summary>
public sealed class LinuxPortalGlobalShortcutService : IGlobalShortcutService, IAsyncDisposable
{
    public const string DefaultUnsupportedReason =
        "Your desktop environment does not expose org.freedesktop.portal.GlobalShortcuts (supported on KDE Plasma 6, Hyprland, and GNOME 48+ on Wayland).";
    public const string DefaultUnsupportedBadge = "Portal Unsupported";
    public const string MissingDesktopEntryBadge = "Desktop Entry Required";
    public const string MissingDesktopEntryReason =
        $"Linux global shortcuts require an installed {AppIdentity.LinuxDesktopFileName} entry so the desktop portal can identify Ungenuity (automatically provided by native packages, or place {AppIdentity.LinuxDesktopFileName} in ~/.local/share/applications/ for unpackaged builds).";
    public const string CheckingReason =
        "Checking desktop environment support for org.freedesktop.portal.GlobalShortcuts...";
    public const string CheckingBadge = "Checking";
    public const string LinuxPlatformNote =
        "Note: Global keybinds on Linux are managed via the desktop portal (org.freedesktop.portal.GlobalShortcuts); your compositor may prompt to approve or customize bindings.";

    public static readonly TimeSpan DefaultProbeTimeout = TimeSpan.FromSeconds(2);
    public static readonly TimeSpan DefaultBindTimeout = TimeSpan.FromSeconds(30);

    private readonly IPortalGlobalShortcutsTransport _transport;
    private readonly TimeSpan _probeTimeout;
    private readonly TimeSpan _bindTimeout;
    private readonly Func<CancellationToken, Task<ShortcutTrigger?>>? _localTriggerCapture;
    private readonly Lock _stateGate = new();
    private readonly CancellationTokenSource _disposeCts = new();

    private bool _probed;
    private bool _isSupported;
    private string? _unavailableReason = CheckingReason;
    private string? _unavailableBadgeText = CheckingBadge;

    private bool _desiredEnabled;
    private ShortcutBinding[] _desiredBindings = [];
    private long _desiredVersion;
    private long _reconciledVersion;
    private CancellationTokenSource? _activeSyncCts;
    private Task? _syncTask;

    private string? _activeSessionHandle;
    private bool _hasBoundShortcuts;
    private PortalShortcutDefinition[] _boundDefinitions = [];
    private bool _pushToMuteHeld;
    private int _disposedFlag;

    public LinuxPortalGlobalShortcutService(
        Func<CancellationToken, Task<ShortcutTrigger?>>? localTriggerCapture = null)
        : this(
            transport: null,
            probeTimeout: null,
            bindTimeout: null,
            localTriggerCapture: localTriggerCapture)
    {
    }

    internal LinuxPortalGlobalShortcutService(
        IPortalGlobalShortcutsTransport? transport,
        TimeSpan? probeTimeout = null,
        TimeSpan? bindTimeout = null,
        Func<CancellationToken, Task<ShortcutTrigger?>>? localTriggerCapture = null)
    {
        _transport = transport ?? new TmdsDBusGlobalShortcutsTransport();
        _probeTimeout = probeTimeout.HasValue && probeTimeout.Value > TimeSpan.Zero
            ? probeTimeout.Value
            : DefaultProbeTimeout;
        _bindTimeout = bindTimeout.HasValue && bindTimeout.Value > TimeSpan.Zero
            ? bindTimeout.Value
            : DefaultBindTimeout;
        _localTriggerCapture = localTriggerCapture;

        _transport.ShortcutSignalReceived += OnPortalSignalReceived;
        _transport.SessionClosed += OnPortalSessionClosed;
    }

    public bool IsSupported
    {
        get
        {
            lock (_stateGate)
            {
                return _isSupported && !IsDisposed;
            }
        }
    }

    public bool IsEnabled
    {
        get
        {
            lock (_stateGate)
            {
                return _isSupported && _desiredEnabled && !IsDisposed;
            }
        }
    }

    public string? UnavailableReason
    {
        get
        {
            lock (_stateGate)
            {
                return _unavailableReason;
            }
        }
    }

    public string? UnavailableBadgeText
    {
        get
        {
            lock (_stateGate)
            {
                return _unavailableBadgeText;
            }
        }
    }

    public string? PlatformNote => LinuxPlatformNote;

    public event EventHandler<ShortcutTriggeredEventArgs>? ShortcutTriggered;

    public event EventHandler? AvailabilityChanged;

    private bool IsDisposed => Volatile.Read(ref _disposedFlag) != 0;

    public void UpdateConfiguration(bool enabled, IReadOnlyList<ShortcutBinding> bindings)
    {
        ArgumentNullException.ThrowIfNull(bindings);

        CancellationTokenSource? ctsToCancel;
        lock (_stateGate)
        {
            if (IsDisposed)
            {
                return;
            }

            _desiredEnabled = enabled;
            _desiredBindings = [.. bindings];
            _desiredVersion++;

            // Cancel any pending BindShortcuts call so rapid configuration edits converge cleanly.
            ctsToCancel = _activeSyncCts;

            if (_syncTask is null || _syncTask.IsCompleted)
            {
                _syncTask = Task.Run(RunReconciliationLoopAsync);
            }
        }

        TryCancel(ctsToCancel);
    }

    public Task<ShortcutTrigger?> CaptureNextTriggerAsync(CancellationToken cancellationToken = default)
    {
        if (IsDisposed || !IsSupported || !IsEnabled || _localTriggerCapture is null)
        {
            return Task.FromResult<ShortcutTrigger?>(null);
        }

        return _localTriggerCapture(cancellationToken);
    }

    internal async Task WaitForPendingSyncAsync(CancellationToken cancellationToken = default)
    {
        while (true)
        {
            Task? currentTask;
            lock (_stateGate)
            {
                currentTask = _syncTask;
                if (currentTask is null ||
                    (currentTask.IsCompleted &&
                     (IsDisposed || (_probed && !_isSupported) || _reconciledVersion == _desiredVersion)))
                {
                    return;
                }
            }

            await currentTask.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposedFlag, 1) != 0)
        {
            return;
        }

        _disposeCts.Cancel();

        Task? pendingSync;
        CancellationTokenSource? syncCts;
        bool releasePushToMute;
        string? sessionToClose;

        lock (_stateGate)
        {
            pendingSync = _syncTask;
            syncCts = _activeSyncCts;
            _activeSyncCts = null;
            releasePushToMute = _pushToMuteHeld;
            _pushToMuteHeld = false;
            sessionToClose = _activeSessionHandle;
            _activeSessionHandle = null;
            _hasBoundShortcuts = false;
            _boundDefinitions = [];
            _isSupported = false;
        }

        TryCancel(syncCts);

        if (pendingSync is not null)
        {
            try
            {
                await pendingSync.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
            catch
            {
                // Bounded wait during shutdown.
            }
        }

        if (releasePushToMute)
        {
            InvokeShortcutTriggeredSafe(new ShortcutTriggeredEventArgs(ShortcutAction.PushToMuteMic, isPressed: false));
        }

        _transport.ShortcutSignalReceived -= OnPortalSignalReceived;
        _transport.SessionClosed -= OnPortalSessionClosed;

        if (!string.IsNullOrWhiteSpace(sessionToClose))
        {
            try
            {
                using var closeCts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                await _transport.CloseSessionAsync(sessionToClose, closeCts.Token).ConfigureAwait(false);
            }
            catch
            {
                // Best-effort session close on shutdown.
            }
        }

        try
        {
            await _transport.DisposeAsync().ConfigureAwait(false);
        }
        catch
        {
            // Best-effort transport cleanup.
        }

        _disposeCts.Dispose();
    }

    private async Task RunReconciliationLoopAsync()
    {
        try
        {
            bool needsProbe;
            lock (_stateGate)
            {
                needsProbe = !_probed && !IsDisposed;
            }

            if (needsProbe)
            {
                bool available = await ProbePortalAsync().ConfigureAwait(false);
                if (!available)
                {
                    return;
                }
            }

            while (!IsDisposed)
            {
                long targetVersion;
                bool desiredEnabled;
                ShortcutBinding[] desiredBindings;
                CancellationTokenSource? syncCts = null;

                lock (_stateGate)
                {
                    if (!_isSupported || IsDisposed)
                    {
                        _reconciledVersion = _desiredVersion;
                        return;
                    }

                    targetVersion = _desiredVersion;
                    if (_reconciledVersion == targetVersion)
                    {
                        return;
                    }

                    desiredEnabled = _desiredEnabled;
                    desiredBindings = _desiredBindings;
                    syncCts = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token);
                    _activeSyncCts = syncCts;
                }

                try
                {
                    await ReconcileBindingsAsync(desiredEnabled, desiredBindings, syncCts.Token)
                        .ConfigureAwait(false);

                    lock (_stateGate)
                    {
                        if (_desiredVersion == targetVersion)
                        {
                            _reconciledVersion = targetVersion;
                        }
                    }
                }
                catch (OperationCanceledException) when (!IsDisposed)
                {
                    // Superseded by a newer UpdateConfiguration call; loop again.
                }
                catch
                {
                    lock (_stateGate)
                    {
                        if (_desiredVersion == targetVersion)
                        {
                            _reconciledVersion = targetVersion;
                        }
                    }
                }
                finally
                {
                    lock (_stateGate)
                    {
                        if (ReferenceEquals(_activeSyncCts, syncCts))
                        {
                            _activeSyncCts = null;
                        }
                    }

                    syncCts.Dispose();
                }
            }
        }
        catch
        {
            // Never let background reconciliation exceptions go unobserved.
        }
    }

    private async Task<bool> ProbePortalAsync()
    {
        PortalProbeResult probeResult;
        string? initialSession = null;
        string? unavailableBadge = DefaultUnsupportedBadge;

        try
        {
            using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token);
            probeCts.CancelAfter(_probeTimeout);

            probeResult = await _transport.ConnectAndProbeAsync(probeCts.Token).ConfigureAwait(false);
            if (!probeResult.IsAvailable)
            {
                PortalFailureKind probeFailure = probeResult.FailureKind != PortalFailureKind.None
                    ? probeResult.FailureKind
                    : TmdsDBusGlobalShortcutsTransport.ClassifyPortalError(
                        probeResult.ErrorName,
                        probeResult.ErrorMessage,
                        probeResult.RegistryResult);

                if (probeFailure == PortalFailureKind.AppIdRequired)
                {
                    unavailableBadge = MissingDesktopEntryBadge;
                    probeResult = probeResult with
                    {
                        FailureKind = PortalFailureKind.AppIdRequired,
                        UnavailableReason = MissingDesktopEntryReason,
                    };
                }
            }
            else
            {
                PortalSessionResult sessionResult = await _transport.CreateSessionAsync(probeCts.Token)
                    .ConfigureAwait(false);
                if (sessionResult.Succeeded && !string.IsNullOrWhiteSpace(sessionResult.SessionHandle))
                {
                    initialSession = sessionResult.SessionHandle;
                }
                else
                {
                    PortalFailureKind sessionFailure = sessionResult.FailureKind != PortalFailureKind.None
                        ? sessionResult.FailureKind
                        : TmdsDBusGlobalShortcutsTransport.ClassifyPortalError(
                            sessionResult.ErrorName,
                            sessionResult.ErrorMessage,
                            sessionResult.RegistryResult);

                    if (sessionFailure == PortalFailureKind.AppIdRequired)
                    {
                        unavailableBadge = MissingDesktopEntryBadge;
                        probeResult = new PortalProbeResult(
                            IsAvailable: false,
                            UnavailableReason: MissingDesktopEntryReason,
                            FailureKind: PortalFailureKind.AppIdRequired,
                            ErrorName: sessionResult.ErrorName,
                            ErrorMessage: sessionResult.ErrorMessage,
                            RegistryResult: sessionResult.RegistryResult);
                    }
                    else
                    {
                        probeResult = new PortalProbeResult(
                            IsAvailable: false,
                            UnavailableReason: DefaultUnsupportedReason,
                            FailureKind: sessionFailure,
                            ErrorName: sessionResult.ErrorName,
                            ErrorMessage: sessionResult.ErrorMessage,
                            RegistryResult: sessionResult.RegistryResult);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (IsDisposed)
        {
            return false;
        }
        catch (OperationCanceledException)
        {
            probeResult = new PortalProbeResult(
                IsAvailable: false,
                UnavailableReason: "Timed out probing org.freedesktop.portal.GlobalShortcuts on the session bus.",
                FailureKind: PortalFailureKind.TimedOut);
        }
        catch
        {
            probeResult = new PortalProbeResult(
                IsAvailable: false,
                UnavailableReason: DefaultUnsupportedReason,
                FailureKind: PortalFailureKind.Failed);
        }

        if (!probeResult.IsAvailable)
        {
            SetUnavailableState(
                string.IsNullOrWhiteSpace(probeResult.UnavailableReason)
                    ? DefaultUnsupportedReason
                    : probeResult.UnavailableReason,
                unavailableBadge);
            try
            {
                await _transport.DisposeAsync().ConfigureAwait(false);
            }
            catch
            {
                // Best-effort cleanup after unavailable probe.
            }

            return false;
        }

        bool notify;
        lock (_stateGate)
        {
            if (IsDisposed)
            {
                return false;
            }

            _probed = true;
            _isSupported = true;
            _unavailableReason = null;
            _unavailableBadgeText = null;
            _activeSessionHandle = initialSession;
            _hasBoundShortcuts = false;
            _boundDefinitions = [];
            notify = true;
        }

        if (notify)
        {
            InvokeAvailabilityChangedSafe();
        }

        return true;
    }

    private async Task ReconcileBindingsAsync(
        bool desiredEnabled,
        ShortcutBinding[] desiredBindings,
        CancellationToken cancellationToken)
    {
        PortalShortcutDefinition[] desiredDefinitions = BuildPortalDefinitions(desiredBindings);

        if (!desiredEnabled || desiredDefinitions.Length == 0)
        {
            bool releaseHold;
            string? sessionToClose;
            bool hadBound;

            lock (_stateGate)
            {
                releaseHold = _pushToMuteHeld;
                _pushToMuteHeld = false;
                hadBound = _hasBoundShortcuts;
                sessionToClose = hadBound ? _activeSessionHandle : null;
                if (hadBound)
                {
                    _activeSessionHandle = null;
                    _hasBoundShortcuts = false;
                    _boundDefinitions = [];
                }
            }

            if (releaseHold)
            {
                InvokeShortcutTriggeredSafe(new ShortcutTriggeredEventArgs(ShortcutAction.PushToMuteMic, isPressed: false));
            }

            if (!string.IsNullOrWhiteSpace(sessionToClose))
            {
                using var closeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                closeCts.CancelAfter(_probeTimeout);
                await _transport.CloseSessionAsync(sessionToClose, closeCts.Token).ConfigureAwait(false);
            }

            return;
        }

        string? sessionToReplace = null;
        string? existingSession;
        lock (_stateGate)
        {
            if (_hasBoundShortcuts &&
                !string.IsNullOrWhiteSpace(_activeSessionHandle) &&
                desiredDefinitions.SequenceEqual(_boundDefinitions))
            {
                return;
            }

            if (_hasBoundShortcuts && !string.IsNullOrWhiteSpace(_activeSessionHandle))
            {
                sessionToReplace = _activeSessionHandle;
                _activeSessionHandle = null;
                _hasBoundShortcuts = false;
                _boundDefinitions = [];
            }

            existingSession = _activeSessionHandle;
        }

        if (!string.IsNullOrWhiteSpace(sessionToReplace))
        {
            using var closeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            closeCts.CancelAfter(_probeTimeout);
            await _transport.CloseSessionAsync(sessionToReplace, closeCts.Token).ConfigureAwait(false);
        }

        if (string.IsNullOrWhiteSpace(existingSession))
        {
            using var createCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            createCts.CancelAfter(_probeTimeout);
            PortalSessionResult sessionResult = await _transport.CreateSessionAsync(createCts.Token)
                .ConfigureAwait(false);
            if (!sessionResult.Succeeded || string.IsNullOrWhiteSpace(sessionResult.SessionHandle))
            {
                PortalFailureKind sessionFailure = sessionResult.FailureKind != PortalFailureKind.None
                    ? sessionResult.FailureKind
                    : TmdsDBusGlobalShortcutsTransport.ClassifyPortalError(
                        sessionResult.ErrorName,
                        sessionResult.ErrorMessage,
                        sessionResult.RegistryResult);

                if (sessionFailure == PortalFailureKind.AppIdRequired)
                {
                    SetUnavailableState(MissingDesktopEntryReason, MissingDesktopEntryBadge);
                }

                return;
            }

            existingSession = sessionResult.SessionHandle;
            lock (_stateGate)
            {
                if (IsDisposed)
                {
                    return;
                }

                _activeSessionHandle = existingSession;
            }
        }

        using var bindCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        bindCts.CancelAfter(_bindTimeout);
        PortalBindResult bindResult = await _transport.BindShortcutsAsync(
            existingSession,
            desiredDefinitions,
            bindCts.Token).ConfigureAwait(false);

        if (bindResult.Succeeded)
        {
            lock (_stateGate)
            {
                if (!IsDisposed && string.Equals(_activeSessionHandle, existingSession, StringComparison.Ordinal))
                {
                    _hasBoundShortcuts = true;
                    _boundDefinitions = desiredDefinitions;
                }
            }
        }
    }

    private void OnPortalSignalReceived(PortalShortcutSignal signal)
    {
        if (signal is null || IsDisposed)
        {
            return;
        }

        if (!XdgShortcutTriggerFormatter.TryParsePortalShortcutId(signal.ShortcutId, out ShortcutAction action))
        {
            return;
        }

        bool shouldInvoke = false;
        lock (_stateGate)
        {
            if (IsDisposed ||
                !_isSupported ||
                string.IsNullOrWhiteSpace(_activeSessionHandle) ||
                !string.Equals(_activeSessionHandle, signal.SessionHandle, StringComparison.Ordinal))
            {
                return;
            }

            if (action == ShortcutAction.PushToMuteMic)
            {
                if (signal.IsActivated)
                {
                    if (_desiredEnabled)
                    {
                        _pushToMuteHeld = true;
                        shouldInvoke = true;
                    }
                }
                else if (_pushToMuteHeld)
                {
                    // Always allow failsafe release even if shortcuts were just disabled.
                    _pushToMuteHeld = false;
                    shouldInvoke = true;
                }
            }
            else if (signal.IsActivated && _desiredEnabled)
            {
                shouldInvoke = true;
            }
        }

        if (shouldInvoke)
        {
            InvokeShortcutTriggeredSafe(new ShortcutTriggeredEventArgs(action, signal.IsActivated));
        }
    }

    private void OnPortalSessionClosed(string sessionHandle)
    {
        if (string.IsNullOrWhiteSpace(sessionHandle))
        {
            return;
        }

        bool releasePushToMute = false;
        lock (_stateGate)
        {
            if (!string.Equals(_activeSessionHandle, sessionHandle, StringComparison.Ordinal))
            {
                return;
            }

            _activeSessionHandle = null;
            _hasBoundShortcuts = false;
            _boundDefinitions = [];
            releasePushToMute = _pushToMuteHeld;
            _pushToMuteHeld = false;
        }

        if (releasePushToMute)
        {
            InvokeShortcutTriggeredSafe(new ShortcutTriggeredEventArgs(ShortcutAction.PushToMuteMic, isPressed: false));
        }
    }

    private void SetUnavailableState(string reason, string badgeText = DefaultUnsupportedBadge)
    {
        bool notify;
        lock (_stateGate)
        {
            if (IsDisposed)
            {
                return;
            }

            _probed = true;
            _isSupported = false;
            _unavailableReason = reason;
            _unavailableBadgeText = badgeText;
            _activeSessionHandle = null;
            _hasBoundShortcuts = false;
            _boundDefinitions = [];
            _reconciledVersion = _desiredVersion;
            notify = true;
        }

        if (notify)
        {
            InvokeAvailabilityChangedSafe();
        }
    }

    private void InvokeAvailabilityChangedSafe()
    {
        try
        {
            AvailabilityChanged?.Invoke(this, EventArgs.Empty);
        }
        catch
        {
            // Isolate subscriber failures.
        }
    }

    private void InvokeShortcutTriggeredSafe(ShortcutTriggeredEventArgs args)
    {
        try
        {
            ShortcutTriggered?.Invoke(this, args);
        }
        catch
        {
            // Isolate subscriber failures.
        }
    }

    private static PortalShortcutDefinition[] BuildPortalDefinitions(IReadOnlyList<ShortcutBinding> bindings) =>
        bindings
            .Where(static b => b.IsEnabled && b.Trigger is { IsValid: true })
            .OrderBy(static b => (int)b.Action)
            .Select(static b => new PortalShortcutDefinition(
                Id: XdgShortcutTriggerFormatter.GetPortalShortcutId(b.Action),
                Description: XdgShortcutTriggerFormatter.GetPortalDescription(b.Action),
                PreferredTrigger: XdgShortcutTriggerFormatter.FormatPreferredTrigger(b.Trigger)))
            .ToArray();

    private static void TryCancel(CancellationTokenSource? cts)
    {
        if (cts is null)
        {
            return;
        }

        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Already completed and disposed.
        }
    }
}
