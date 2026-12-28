using System.Globalization;
using Tmds.DBus.Protocol;
using Ungenuity.Core.Models;

namespace Ungenuity.Audio.Linux.Input;

internal interface IPortalDBusSession : IDisposable
{
    Task RegisterHostAppAsync(
        string appId,
        IReadOnlyDictionary<string, VariantValue> options,
        CancellationToken cancellationToken);

    Task<uint> QueryGlobalShortcutsVersionAsync(CancellationToken cancellationToken);

    Task<IDisposable> WatchActivatedAsync(Action<PortalShortcutSignal> handler, CancellationToken cancellationToken);

    Task<IDisposable> WatchDeactivatedAsync(Action<PortalShortcutSignal> handler, CancellationToken cancellationToken);

    Task<IDisposable> WatchSessionClosedAsync(Action<string> handler, CancellationToken cancellationToken);

    Task<(uint Code, Dictionary<string, VariantValue> Results)> CreateSessionAsync(
        string handleToken,
        string sessionHandleToken,
        CancellationToken cancellationToken);

    Task<uint> BindShortcutsAsync(
        string sessionHandle,
        IReadOnlyList<PortalShortcutDefinition> shortcuts,
        string handleToken,
        CancellationToken cancellationToken);

    Task CloseSessionAsync(string sessionHandle, CancellationToken cancellationToken);
}

internal sealed class TmdsDBusGlobalShortcutsTransport : IPortalGlobalShortcutsTransport
{
    internal const string PortalBusName = "org.freedesktop.portal.Desktop";
    internal const string PortalObjectPath = "/org/freedesktop/portal/desktop";
    internal const string HostRegistryInterface = "org.freedesktop.host.portal.Registry";
    internal const string PortalRequestInterface = "org.freedesktop.portal.Request";
    internal const string PortalSessionInterface = "org.freedesktop.portal.Session";
    internal const string GlobalShortcutsInterface = "org.freedesktop.portal.GlobalShortcuts";
    internal const string DBusPropertiesInterface = "org.freedesktop.DBus.Properties";

    private static readonly Dictionary<string, VariantValue> EmptyOptions = new(StringComparer.Ordinal);

    private readonly Func<CancellationToken, Task<IPortalDBusSession>> _sessionFactory;
    private readonly string _applicationId;

    private IPortalDBusSession? _session;
    private PortalRegistryResult? _lastRegistryResult;
    private IDisposable? _activatedSubscription;
    private IDisposable? _deactivatedSubscription;
    private IDisposable? _sessionClosedSubscription;
    private long _tokenCounter;
    private int _disposedFlag;

    public TmdsDBusGlobalShortcutsTransport(string? applicationId = null)
        : this(ConnectDefaultSessionAsync, applicationId)
    {
    }

    internal TmdsDBusGlobalShortcutsTransport(
        Func<CancellationToken, Task<IPortalDBusSession>> sessionFactory,
        string? applicationId = null)
    {
        _sessionFactory = sessionFactory ?? throw new ArgumentNullException(nameof(sessionFactory));
        _applicationId = string.IsNullOrWhiteSpace(applicationId)
            ? AppIdentity.LinuxApplicationId
            : applicationId.Trim();
    }

    public event Action<PortalShortcutSignal>? ShortcutSignalReceived;

    public event Action<string>? SessionClosed;

    public async Task<PortalProbeResult> ConnectAndProbeAsync(CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _disposedFlag) != 0)
        {
            return new PortalProbeResult(
                IsAvailable: false,
                UnavailableReason: "Global shortcuts service has been disposed.",
                FailureKind: PortalFailureKind.Unavailable);
        }

        IPortalDBusSession? session = null;
        PortalRegistryResult? registryResult = null;
        try
        {
            session = await _sessionFactory(cancellationToken).ConfigureAwait(false);
            if (session is null)
            {
                return new PortalProbeResult(
                    IsAvailable: false,
                    UnavailableReason: "D-Bus session bus is unavailable; global keybinds require org.freedesktop.portal.GlobalShortcuts.",
                    FailureKind: PortalFailureKind.Unavailable);
            }

            // Register the host application ID as the very first portal call on the exact same
            // D-Bus connection. Treat failure as non-fatal so older portals (< 1.20) lacking
            // org.freedesktop.host.portal.Registry still proceed normally.
            registryResult = await TryRegisterHostAppAsync(session, cancellationToken).ConfigureAwait(false);
            _lastRegistryResult = registryResult;

            uint version = await session.QueryGlobalShortcutsVersionAsync(cancellationToken).ConfigureAwait(false);
            if (version < 1)
            {
                DisposeSessionAndSubscriptions(session);
                return new PortalProbeResult(
                    IsAvailable: false,
                    UnavailableReason: "This desktop environment does not expose org.freedesktop.portal.GlobalShortcuts.",
                    FailureKind: PortalFailureKind.PortalUnsupported,
                    RegistryResult: registryResult);
            }

            _activatedSubscription = await session.WatchActivatedAsync(OnShortcutSignal, cancellationToken)
                .ConfigureAwait(false);
            _deactivatedSubscription = await session.WatchDeactivatedAsync(OnShortcutSignal, cancellationToken)
                .ConfigureAwait(false);
            _sessionClosedSubscription = await session.WatchSessionClosedAsync(OnSessionClosed, cancellationToken)
                .ConfigureAwait(false);

            _session = session;
            return new PortalProbeResult(IsAvailable: true, Version: version, RegistryResult: registryResult);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            DisposeSessionAndSubscriptions(session);
            throw;
        }
        catch (DBusErrorReplyException ex)
        {
            DisposeSessionAndSubscriptions(session);
            PortalFailureKind kind = ClassifyPortalError(ex.ErrorName, ex.ErrorMessage, registryResult);
            return new PortalProbeResult(
                IsAvailable: false,
                UnavailableReason: FormatUnavailableReason(ex, kind),
                FailureKind: kind,
                ErrorName: ex.ErrorName,
                ErrorMessage: ex.ErrorMessage,
                RegistryResult: registryResult);
        }
        catch (Exception ex) when (ex is DBusExceptionBase or TimeoutException or IOException or InvalidOperationException)
        {
            DisposeSessionAndSubscriptions(session);
            return new PortalProbeResult(
                IsAvailable: false,
                UnavailableReason: "Could not connect to org.freedesktop.portal.GlobalShortcuts on the session D-Bus.",
                FailureKind: PortalFailureKind.Unavailable,
                ErrorName: ex.GetType().Name,
                ErrorMessage: ex.Message,
                RegistryResult: registryResult);
        }
    }

    public async Task<PortalSessionResult> CreateSessionAsync(CancellationToken cancellationToken)
    {
        IPortalDBusSession? session = _session;
        if (session is null || Volatile.Read(ref _disposedFlag) != 0)
        {
            return new PortalSessionResult(
                Succeeded: false,
                FailureKind: PortalFailureKind.Unavailable,
                ErrorMessage: "Portal connection is closed.",
                RegistryResult: _lastRegistryResult);
        }

        string handleToken = NextToken("ungenuity_req");
        string sessionHandleToken = NextToken("ungenuity_sess");

        try
        {
            (uint code, Dictionary<string, VariantValue> results) =
                await session.CreateSessionAsync(handleToken, sessionHandleToken, cancellationToken)
                    .ConfigureAwait(false);

            if (code == 0 && results.TryGetValue("session_handle", out VariantValue sessionHandleValue))
            {
                string? handle = sessionHandleValue.Type switch
                {
                    VariantValueType.String => sessionHandleValue.GetString(),
                    VariantValueType.ObjectPath => sessionHandleValue.GetObjectPathAsString(),
                    _ => null,
                };

                if (!string.IsNullOrWhiteSpace(handle))
                {
                    return new PortalSessionResult(
                        Succeeded: true,
                        SessionHandle: handle,
                        ResponseCode: 0,
                        RegistryResult: _lastRegistryResult);
                }
            }

            PortalFailureKind kind = ClassifyPortalError(errorName: null, errorMessage: null, _lastRegistryResult);
            return new PortalSessionResult(
                Succeeded: false,
                ResponseCode: code,
                FailureKind: kind,
                ErrorName: _lastRegistryResult?.ErrorName,
                ErrorMessage: _lastRegistryResult?.ErrorMessage,
                RegistryResult: _lastRegistryResult);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (DBusErrorReplyException ex)
        {
            PortalFailureKind kind = ClassifyPortalError(ex.ErrorName, ex.ErrorMessage, _lastRegistryResult);
            return new PortalSessionResult(
                Succeeded: false,
                FailureKind: kind,
                ErrorName: ex.ErrorName,
                ErrorMessage: ex.ErrorMessage,
                RegistryResult: _lastRegistryResult);
        }
        catch (Exception ex) when (ex is DBusExceptionBase or TimeoutException or IOException or InvalidOperationException)
        {
            return new PortalSessionResult(
                Succeeded: false,
                FailureKind: PortalFailureKind.Failed,
                ErrorName: ex.GetType().Name,
                ErrorMessage: ex.Message,
                RegistryResult: _lastRegistryResult);
        }
    }

    public async Task<PortalBindResult> BindShortcutsAsync(
        string sessionHandle,
        IReadOnlyList<PortalShortcutDefinition> shortcuts,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionHandle);
        ArgumentNullException.ThrowIfNull(shortcuts);

        IPortalDBusSession? session = _session;
        if (session is null || Volatile.Read(ref _disposedFlag) != 0)
        {
            return new PortalBindResult(Succeeded: false, ResponseCode: 2, ErrorMessage: "Portal connection is closed.");
        }

        string handleToken = NextToken("ungenuity_bind");
        uint code = await session.BindShortcutsAsync(sessionHandle, shortcuts, handleToken, cancellationToken)
            .ConfigureAwait(false);
        return new PortalBindResult(Succeeded: code == 0, ResponseCode: code);
    }

    public async Task CloseSessionAsync(string sessionHandle, CancellationToken cancellationToken)
    {
        IPortalDBusSession? session = _session;
        if (session is null || string.IsNullOrWhiteSpace(sessionHandle))
        {
            return;
        }

        try
        {
            await session.CloseSessionAsync(sessionHandle, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is DBusExceptionBase or TimeoutException or IOException or InvalidOperationException or ObjectDisposedException)
        {
            // Session may already have been closed by the portal backend.
        }
    }

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposedFlag, 1) != 0)
        {
            return ValueTask.CompletedTask;
        }

        IPortalDBusSession? session = Interlocked.Exchange(ref _session, null);
        DisposeSessionAndSubscriptions(session);
        return ValueTask.CompletedTask;
    }

    internal static PortalFailureKind ClassifyPortalError(
        string? errorName,
        string? errorMessage,
        PortalRegistryResult? registryResult = null)
    {
        if (IsAppIdOrDesktopEntryError(errorName, errorMessage) ||
            (registryResult is { Succeeded: false } &&
             IsAppIdOrDesktopEntryError(registryResult.ErrorName, registryResult.ErrorMessage)))
        {
            return PortalFailureKind.AppIdRequired;
        }

        return errorName switch
        {
            "org.freedesktop.DBus.Error.ServiceUnknown" => PortalFailureKind.Unavailable,
            "org.freedesktop.DBus.Error.UnknownInterface" or
            "org.freedesktop.DBus.Error.UnknownProperty" or
            "org.freedesktop.DBus.Error.InvalidArgs" => PortalFailureKind.PortalUnsupported,
            _ => PortalFailureKind.Failed,
        };
    }

    private static bool IsAppIdOrDesktopEntryError(string? errorName, string? errorMessage)
    {
        if (string.Equals(errorName, "org.freedesktop.portal.Error.NotAllowed", StringComparison.Ordinal))
        {
            return true;
        }

        if (string.IsNullOrWhiteSpace(errorMessage))
        {
            return false;
        }

        return errorMessage.Contains("app id", StringComparison.OrdinalIgnoreCase) ||
               errorMessage.Contains("app_id", StringComparison.OrdinalIgnoreCase) ||
               errorMessage.Contains("app info", StringComparison.OrdinalIgnoreCase) ||
               errorMessage.Contains(".desktop", StringComparison.OrdinalIgnoreCase) ||
               errorMessage.Contains("desktop file", StringComparison.OrdinalIgnoreCase);
    }

    private async Task<PortalRegistryResult> TryRegisterHostAppAsync(
        IPortalDBusSession session,
        CancellationToken cancellationToken)
    {
        try
        {
            await session.RegisterHostAppAsync(_applicationId, EmptyOptions, cancellationToken)
                .ConfigureAwait(false);
            return new PortalRegistryResult(Succeeded: true);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (DBusErrorReplyException ex)
        {
            return new PortalRegistryResult(
                Succeeded: false,
                ErrorName: ex.ErrorName,
                ErrorMessage: ex.ErrorMessage);
        }
        catch (Exception ex) when (ex is DBusExceptionBase or TimeoutException or IOException or InvalidOperationException)
        {
            return new PortalRegistryResult(
                Succeeded: false,
                ErrorName: ex.GetType().Name,
                ErrorMessage: ex.Message);
        }
    }

    private static async Task<IPortalDBusSession> ConnectDefaultSessionAsync(CancellationToken cancellationToken)
    {
        string? sessionAddress = DBusAddress.Session;
        if (string.IsNullOrWhiteSpace(sessionAddress))
        {
            return null!;
        }

        var connection = new DBusConnection(new DBusConnectionOptions(sessionAddress)
        {
            AutoConnect = false,
        });

        try
        {
            await connection.ConnectAsync().AsTask().WaitAsync(cancellationToken).ConfigureAwait(false);
            return new TmdsDBusPortalSession(connection);
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    private void DisposeSessionAndSubscriptions(IPortalDBusSession? session)
    {
        Interlocked.Exchange(ref _activatedSubscription, null)?.Dispose();
        Interlocked.Exchange(ref _deactivatedSubscription, null)?.Dispose();
        Interlocked.Exchange(ref _sessionClosedSubscription, null)?.Dispose();

        try
        {
            session?.Dispose();
        }
        catch
        {
            // Ignore disposal errors during shutdown.
        }
    }

    private void OnShortcutSignal(PortalShortcutSignal signal)
    {
        try
        {
            ShortcutSignalReceived?.Invoke(signal);
        }
        catch
        {
            // Never allow exceptions to unwind into Tmds.DBus.Protocol's reader loop.
        }
    }

    private void OnSessionClosed(string sessionHandle)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(sessionHandle))
            {
                SessionClosed?.Invoke(sessionHandle);
            }
        }
        catch
        {
            // Never allow exceptions to unwind into Tmds.DBus.Protocol's reader loop.
        }
    }

    private string NextToken(string prefix)
    {
        long id = Interlocked.Increment(ref _tokenCounter);
        return $"{prefix}_{Environment.ProcessId}_{id.ToString(CultureInfo.InvariantCulture)}";
    }

    private static string FormatUnavailableReason(DBusErrorReplyException ex, PortalFailureKind kind)
    {
        if (kind == PortalFailureKind.AppIdRequired)
        {
            return LinuxPortalGlobalShortcutService.MissingDesktopEntryReason;
        }

        return ex.ErrorName switch
        {
            "org.freedesktop.DBus.Error.ServiceUnknown" =>
                "xdg-desktop-portal is not running on the session bus; global keybinds require org.freedesktop.portal.GlobalShortcuts.",
            "org.freedesktop.DBus.Error.UnknownInterface" or
            "org.freedesktop.DBus.Error.UnknownProperty" or
            "org.freedesktop.DBus.Error.InvalidArgs" =>
                "Your desktop environment does not expose org.freedesktop.portal.GlobalShortcuts (supported on KDE Plasma 6, Hyprland, and GNOME 48+ on Wayland).",
            _ =>
                $"org.freedesktop.portal.GlobalShortcuts is unavailable ({ex.ErrorName}).",
        };
    }

    private sealed class TmdsDBusPortalSession : IPortalDBusSession
    {
        private readonly DBusConnection _connection;

        public TmdsDBusPortalSession(DBusConnection connection)
        {
            _connection = connection ?? throw new ArgumentNullException(nameof(connection));
        }

        public async Task RegisterHostAppAsync(
            string appId,
            IReadOnlyDictionary<string, VariantValue> options,
            CancellationToken cancellationToken)
        {
            MessageBuffer registerMessage;
            using (MessageWriter writer = _connection.GetMessageWriter())
            {
                writer.WriteMethodCallHeader(
                    destination: PortalBusName,
                    path: PortalObjectPath,
                    @interface: HostRegistryInterface,
                    member: "Register",
                    signature: "sa{sv}",
                    flags: MessageFlags.None);
                writer.WriteString(appId);
                writer.WriteDictionary(options);

                registerMessage = writer.CreateMessage();
            }

            await _connection.CallMethodAsync(registerMessage)
                .WaitAsync(cancellationToken)
                .ConfigureAwait(false);
        }

        public async Task<uint> QueryGlobalShortcutsVersionAsync(CancellationToken cancellationToken)
        {
            MessageBuffer message;
            using (MessageWriter writer = _connection.GetMessageWriter())
            {
                writer.WriteMethodCallHeader(
                    destination: PortalBusName,
                    path: PortalObjectPath,
                    @interface: DBusPropertiesInterface,
                    member: "Get",
                    signature: "ss",
                    flags: MessageFlags.None);
                writer.WriteString(GlobalShortcutsInterface);
                writer.WriteString("version");

                message = writer.CreateMessage();
            }

            return await _connection.CallMethodAsync(message, ReadVersionVariant, readerState: null)
                .WaitAsync(cancellationToken)
                .ConfigureAwait(false);
        }

        public async Task<IDisposable> WatchActivatedAsync(
            Action<PortalShortcutSignal> handler,
            CancellationToken cancellationToken) =>
            await _connection.WatchSignalAsync(
                sender: PortalBusName,
                path: PortalObjectPath,
                @interface: GlobalShortcutsInterface,
                signal: "Activated",
                reader: ReadActivatedSignal,
                handler: notification =>
                {
                    if (notification.HasValue)
                    {
                        handler(notification.Value);
                    }
                },
                flags: ObserverFlags.None,
                emitOnCapturedContext: false,
                state: null).AsTask().WaitAsync(cancellationToken).ConfigureAwait(false);

        public async Task<IDisposable> WatchDeactivatedAsync(
            Action<PortalShortcutSignal> handler,
            CancellationToken cancellationToken) =>
            await _connection.WatchSignalAsync(
                sender: PortalBusName,
                path: PortalObjectPath,
                @interface: GlobalShortcutsInterface,
                signal: "Deactivated",
                reader: ReadDeactivatedSignal,
                handler: notification =>
                {
                    if (notification.HasValue)
                    {
                        handler(notification.Value);
                    }
                },
                flags: ObserverFlags.None,
                emitOnCapturedContext: false,
                state: null).AsTask().WaitAsync(cancellationToken).ConfigureAwait(false);

        public async Task<IDisposable> WatchSessionClosedAsync(
            Action<string> handler,
            CancellationToken cancellationToken) =>
            await _connection.WatchSignalAsync(
                sender: PortalBusName,
                path: null,
                @interface: PortalSessionInterface,
                signal: "Closed",
                reader: ReadSessionClosedPath,
                handler: notification =>
                {
                    if (notification.HasValue && !string.IsNullOrWhiteSpace(notification.Value))
                    {
                        handler(notification.Value);
                    }
                },
                flags: ObserverFlags.None,
                emitOnCapturedContext: false,
                state: null).AsTask().WaitAsync(cancellationToken).ConfigureAwait(false);

        public async Task<(uint Code, Dictionary<string, VariantValue> Results)> CreateSessionAsync(
            string handleToken,
            string sessionHandleToken,
            CancellationToken cancellationToken)
        {
            string requestPath = BuildRequestObjectPath(_connection, handleToken);
            var responseTcs = new TaskCompletionSource<(uint Code, Dictionary<string, VariantValue> Results)>(
                TaskCreationOptions.RunContinuationsAsynchronously);

            using IDisposable responseSubscription = await WatchPortalResponseAsync(requestPath, responseTcs, cancellationToken)
                .ConfigureAwait(false);

            MessageBuffer createSessionMessage;
            using (MessageWriter writer = _connection.GetMessageWriter())
            {
                writer.WriteMethodCallHeader(
                    destination: PortalBusName,
                    path: PortalObjectPath,
                    @interface: GlobalShortcutsInterface,
                    member: "CreateSession",
                    signature: "a{sv}",
                    flags: MessageFlags.None);

                var options = new Dictionary<string, VariantValue>(StringComparer.Ordinal)
                {
                    ["handle_token"] = VariantValue.String(handleToken),
                    ["session_handle_token"] = VariantValue.String(sessionHandleToken),
                };
                writer.WriteDictionary(options);

                createSessionMessage = writer.CreateMessage();
            }

            await _connection.CallMethodAsync(createSessionMessage, ReadObjectPathReply, readerState: null)
                .WaitAsync(cancellationToken)
                .ConfigureAwait(false);

            return await responseTcs.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        public async Task<uint> BindShortcutsAsync(
            string sessionHandle,
            IReadOnlyList<PortalShortcutDefinition> shortcuts,
            string handleToken,
            CancellationToken cancellationToken)
        {
            string requestPath = BuildRequestObjectPath(_connection, handleToken);
            var responseTcs = new TaskCompletionSource<(uint Code, Dictionary<string, VariantValue> Results)>(
                TaskCreationOptions.RunContinuationsAsynchronously);

            using IDisposable responseSubscription = await WatchPortalResponseAsync(requestPath, responseTcs, cancellationToken)
                .ConfigureAwait(false);

            MessageBuffer bindMessage;
            using (MessageWriter writer = _connection.GetMessageWriter())
            {
                writer.WriteMethodCallHeader(
                    destination: PortalBusName,
                    path: PortalObjectPath,
                    @interface: GlobalShortcutsInterface,
                    member: "BindShortcuts",
                    signature: "oa(sa{sv})sa{sv}",
                    flags: MessageFlags.None);

                writer.WriteObjectPath(sessionHandle);

                ArrayStart shortcutsArray = writer.WriteArrayStart(DBusType.Struct);
                foreach (PortalShortcutDefinition shortcut in shortcuts)
                {
                    writer.WriteStructureStart();
                    writer.WriteString(shortcut.Id);

                    var shortcutOptions = new Dictionary<string, VariantValue>(StringComparer.Ordinal)
                    {
                        ["description"] = VariantValue.String(shortcut.Description),
                    };

                    if (!string.IsNullOrWhiteSpace(shortcut.PreferredTrigger))
                    {
                        shortcutOptions["preferred_trigger"] = VariantValue.String(shortcut.PreferredTrigger);
                    }

                    writer.WriteDictionary(shortcutOptions);
                }
                writer.WriteArrayEnd(shortcutsArray);

                writer.WriteString(string.Empty);

                var options = new Dictionary<string, VariantValue>(StringComparer.Ordinal)
                {
                    ["handle_token"] = VariantValue.String(handleToken),
                };
                writer.WriteDictionary(options);

                bindMessage = writer.CreateMessage();
            }

            await _connection.CallMethodAsync(bindMessage, ReadObjectPathReply, readerState: null)
                .WaitAsync(cancellationToken)
                .ConfigureAwait(false);

            (uint code, _) = await responseTcs.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            return code;
        }

        public async Task CloseSessionAsync(string sessionHandle, CancellationToken cancellationToken)
        {
            MessageBuffer closeMessage;
            using (MessageWriter writer = _connection.GetMessageWriter())
            {
                writer.WriteMethodCallHeader(
                    destination: PortalBusName,
                    path: sessionHandle,
                    @interface: PortalSessionInterface,
                    member: "Close",
                    signature: null,
                    flags: MessageFlags.None);

                closeMessage = writer.CreateMessage();
            }

            await _connection.CallMethodAsync(closeMessage).WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        public void Dispose() => _connection.Dispose();

        private Task<IDisposable> WatchPortalResponseAsync(
            string requestPath,
            TaskCompletionSource<(uint Code, Dictionary<string, VariantValue> Results)> responseTcs,
            CancellationToken cancellationToken) =>
            _connection.WatchSignalAsync<(uint Code, Dictionary<string, VariantValue> Results)>(
                sender: PortalBusName,
                path: requestPath,
                @interface: PortalRequestInterface,
                signal: "Response",
                reader: ReadPortalResponse,
                handler: notification =>
                {
                    try
                    {
                        if (notification.HasValue)
                        {
                            responseTcs.TrySetResult(notification.Value);
                        }
                        else if (notification.IsCompletion)
                        {
                            responseTcs.TrySetException(
                                notification.Exception ?? new IOException("Portal Request.Response watch ended unexpectedly."));
                        }
                    }
                    catch
                    {
                        // Never throw from a Tmds.DBus.Protocol signal callback.
                    }
                },
                flags: ObserverFlags.EmitOnConnectionClosed | ObserverFlags.EmitOnReaderFailed,
                emitOnCapturedContext: false,
                state: null).AsTask().WaitAsync(cancellationToken);

        private static string BuildRequestObjectPath(DBusConnection connection, string handleToken)
        {
            string sender = connection.UniqueName ?? string.Empty;
            string sanitizedSender = sender.TrimStart(':').Replace('.', '_');
            return $"/org/freedesktop/portal/desktop/request/{sanitizedSender}/{handleToken}";
        }

        private static uint ReadVersionVariant(Message message, object? state)
        {
            Reader reader = message.GetBodyReader();
            VariantValue value = reader.ReadVariantValue();
            return value.Type switch
            {
                VariantValueType.UInt32 => value.GetUInt32(),
                VariantValueType.Int32 => (uint)Math.Max(0, value.GetInt32()),
                _ => 0u,
            };
        }

        private static string ReadObjectPathReply(Message message, object? state)
        {
            Reader reader = message.GetBodyReader();
            return reader.ReadObjectPathAsString();
        }

        private static (uint Code, Dictionary<string, VariantValue> Results) ReadPortalResponse(Message message, object? state)
        {
            Reader reader = message.GetBodyReader();
            uint code = reader.ReadUInt32();
            Dictionary<string, VariantValue> results = reader.ReadDictionaryOfStringToVariantValue();
            return (code, results);
        }

        private static PortalShortcutSignal ReadActivatedSignal(Message message, object? state) =>
            ReadShortcutSignal(message, isActivated: true);

        private static PortalShortcutSignal ReadDeactivatedSignal(Message message, object? state) =>
            ReadShortcutSignal(message, isActivated: false);

        private static PortalShortcutSignal ReadShortcutSignal(Message message, bool isActivated)
        {
            Reader reader = message.GetBodyReader();
            string sessionHandle = reader.ReadObjectPathAsString();
            string shortcutId = reader.ReadString();
            ulong timestamp = reader.ReadUInt64();
            return new PortalShortcutSignal(sessionHandle, shortcutId, timestamp, isActivated);
        }

        private static string ReadSessionClosedPath(Message message, object? state) =>
            message.PathAsString ?? string.Empty;
    }
}
