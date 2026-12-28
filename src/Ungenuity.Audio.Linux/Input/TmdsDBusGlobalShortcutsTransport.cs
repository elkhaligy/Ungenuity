using System.Globalization;
using Tmds.DBus.Protocol;

namespace Ungenuity.Audio.Linux.Input;

internal sealed class TmdsDBusGlobalShortcutsTransport : IPortalGlobalShortcutsTransport
{
    private const string PortalBusName = "org.freedesktop.portal.Desktop";
    private const string PortalObjectPath = "/org/freedesktop/portal/desktop";
    private const string PortalRequestInterface = "org.freedesktop.portal.Request";
    private const string PortalSessionInterface = "org.freedesktop.portal.Session";
    private const string GlobalShortcutsInterface = "org.freedesktop.portal.GlobalShortcuts";
    private const string DBusPropertiesInterface = "org.freedesktop.DBus.Properties";

    private DBusConnection? _connection;
    private IDisposable? _activatedSubscription;
    private IDisposable? _deactivatedSubscription;
    private IDisposable? _sessionClosedSubscription;
    private long _tokenCounter;
    private int _disposedFlag;

    public event Action<PortalShortcutSignal>? ShortcutSignalReceived;

    public event Action<string>? SessionClosed;

    public async Task<PortalProbeResult> ConnectAndProbeAsync(CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _disposedFlag) != 0)
        {
            return new PortalProbeResult(
                IsAvailable: false,
                UnavailableReason: "Global shortcuts service has been disposed.");
        }

        string? sessionAddress = DBusAddress.Session;
        if (string.IsNullOrWhiteSpace(sessionAddress))
        {
            return new PortalProbeResult(
                IsAvailable: false,
                UnavailableReason: "D-Bus session bus is unavailable; global keybinds require org.freedesktop.portal.GlobalShortcuts.");
        }

        DBusConnection? connection = null;
        try
        {
            connection = new DBusConnection(new DBusConnectionOptions(sessionAddress)
            {
                AutoConnect = false,
            });
            await connection.ConnectAsync().AsTask().WaitAsync(cancellationToken).ConfigureAwait(false);

            uint version = await QueryPortalVersionAsync(connection, cancellationToken).ConfigureAwait(false);
            if (version < 1)
            {
                connection.Dispose();
                return new PortalProbeResult(
                    IsAvailable: false,
                    UnavailableReason: "This desktop environment does not expose org.freedesktop.portal.GlobalShortcuts.");
            }

            _activatedSubscription = await connection.WatchSignalAsync<PortalShortcutSignal>(
                sender: PortalBusName,
                path: PortalObjectPath,
                @interface: GlobalShortcutsInterface,
                signal: "Activated",
                reader: ReadActivatedSignal,
                handler: OnShortcutSignalNotification,
                flags: ObserverFlags.None,
                emitOnCapturedContext: false,
                state: null).AsTask().WaitAsync(cancellationToken).ConfigureAwait(false);

            _deactivatedSubscription = await connection.WatchSignalAsync<PortalShortcutSignal>(
                sender: PortalBusName,
                path: PortalObjectPath,
                @interface: GlobalShortcutsInterface,
                signal: "Deactivated",
                reader: ReadDeactivatedSignal,
                handler: OnShortcutSignalNotification,
                flags: ObserverFlags.None,
                emitOnCapturedContext: false,
                state: null).AsTask().WaitAsync(cancellationToken).ConfigureAwait(false);

            _sessionClosedSubscription = await connection.WatchSignalAsync<string>(
                sender: PortalBusName,
                path: null,
                @interface: PortalSessionInterface,
                signal: "Closed",
                reader: ReadSessionClosedPath,
                handler: OnSessionClosedNotification,
                flags: ObserverFlags.None,
                emitOnCapturedContext: false,
                state: null).AsTask().WaitAsync(cancellationToken).ConfigureAwait(false);

            _connection = connection;
            return new PortalProbeResult(IsAvailable: true, Version: version);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            DisposeConnectionAndSubscriptions(connection);
            throw;
        }
        catch (DBusErrorReplyException ex)
        {
            DisposeConnectionAndSubscriptions(connection);
            return new PortalProbeResult(
                IsAvailable: false,
                UnavailableReason: FormatUnavailableReason(ex));
        }
        catch (Exception ex) when (ex is DBusExceptionBase or TimeoutException or IOException or InvalidOperationException)
        {
            DisposeConnectionAndSubscriptions(connection);
            return new PortalProbeResult(
                IsAvailable: false,
                UnavailableReason: "Could not connect to org.freedesktop.portal.GlobalShortcuts on the session D-Bus.");
        }
    }

    public async Task<string?> CreateSessionAsync(CancellationToken cancellationToken)
    {
        DBusConnection? connection = _connection;
        if (connection is null || Volatile.Read(ref _disposedFlag) != 0)
        {
            return null;
        }

        string handleToken = NextToken("ungenuity_req");
        string sessionHandleToken = NextToken("ungenuity_sess");
        string requestPath = BuildRequestObjectPath(connection, handleToken);

        var responseTcs = new TaskCompletionSource<(uint Code, Dictionary<string, VariantValue> Results)>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        using IDisposable responseSubscription = await connection.WatchSignalAsync<(uint Code, Dictionary<string, VariantValue> Results)>(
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
            state: null).AsTask().WaitAsync(cancellationToken).ConfigureAwait(false);

        MessageBuffer createSessionMessage;
        using (MessageWriter writer = connection.GetMessageWriter())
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

        await connection.CallMethodAsync(createSessionMessage, ReadObjectPathReply, readerState: null)
            .WaitAsync(cancellationToken)
            .ConfigureAwait(false);

        (uint code, Dictionary<string, VariantValue> results) =
            await responseTcs.Task.WaitAsync(cancellationToken).ConfigureAwait(false);

        if (code != 0 || !results.TryGetValue("session_handle", out VariantValue sessionHandleValue))
        {
            return null;
        }

        return sessionHandleValue.Type switch
        {
            VariantValueType.String => sessionHandleValue.GetString(),
            VariantValueType.ObjectPath => sessionHandleValue.GetObjectPathAsString(),
            _ => null,
        };
    }

    public async Task<PortalBindResult> BindShortcutsAsync(
        string sessionHandle,
        IReadOnlyList<PortalShortcutDefinition> shortcuts,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionHandle);
        ArgumentNullException.ThrowIfNull(shortcuts);

        DBusConnection? connection = _connection;
        if (connection is null || Volatile.Read(ref _disposedFlag) != 0)
        {
            return new PortalBindResult(Succeeded: false, ResponseCode: 2, ErrorMessage: "Portal connection is closed.");
        }

        string handleToken = NextToken("ungenuity_bind");
        string requestPath = BuildRequestObjectPath(connection, handleToken);

        var responseTcs = new TaskCompletionSource<(uint Code, Dictionary<string, VariantValue> Results)>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        using IDisposable responseSubscription = await connection.WatchSignalAsync<(uint Code, Dictionary<string, VariantValue> Results)>(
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
            state: null).AsTask().WaitAsync(cancellationToken).ConfigureAwait(false);

        MessageBuffer bindMessage;
        using (MessageWriter writer = connection.GetMessageWriter())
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

        await connection.CallMethodAsync(bindMessage, ReadObjectPathReply, readerState: null)
            .WaitAsync(cancellationToken)
            .ConfigureAwait(false);

        (uint code, _) = await responseTcs.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        return new PortalBindResult(Succeeded: code == 0, ResponseCode: code);
    }

    public async Task CloseSessionAsync(string sessionHandle, CancellationToken cancellationToken)
    {
        DBusConnection? connection = _connection;
        if (connection is null || string.IsNullOrWhiteSpace(sessionHandle))
        {
            return;
        }

        try
        {
            MessageBuffer closeMessage;
            using (MessageWriter writer = connection.GetMessageWriter())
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

            await connection.CallMethodAsync(closeMessage).WaitAsync(cancellationToken).ConfigureAwait(false);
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

        DBusConnection? connection = Interlocked.Exchange(ref _connection, null);
        DisposeConnectionAndSubscriptions(connection);
        return ValueTask.CompletedTask;
    }

    private void DisposeConnectionAndSubscriptions(DBusConnection? connection)
    {
        Interlocked.Exchange(ref _activatedSubscription, null)?.Dispose();
        Interlocked.Exchange(ref _deactivatedSubscription, null)?.Dispose();
        Interlocked.Exchange(ref _sessionClosedSubscription, null)?.Dispose();

        try
        {
            connection?.Dispose();
        }
        catch
        {
            // Ignore disposal errors during shutdown.
        }
    }

    private void OnShortcutSignalNotification(Notification<PortalShortcutSignal> notification)
    {
        try
        {
            if (notification.HasValue)
            {
                ShortcutSignalReceived?.Invoke(notification.Value);
            }
        }
        catch
        {
            // Never allow exceptions to unwind into Tmds.DBus.Protocol's reader loop.
        }
    }

    private void OnSessionClosedNotification(Notification<string> notification)
    {
        try
        {
            if (notification.HasValue && !string.IsNullOrWhiteSpace(notification.Value))
            {
                SessionClosed?.Invoke(notification.Value);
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

    private static string BuildRequestObjectPath(DBusConnection connection, string handleToken)
    {
        string sender = connection.UniqueName ?? string.Empty;
        string sanitizedSender = sender.TrimStart(':').Replace('.', '_');
        return $"/org/freedesktop/portal/desktop/request/{sanitizedSender}/{handleToken}";
    }

    private static async Task<uint> QueryPortalVersionAsync(
        DBusConnection connection,
        CancellationToken cancellationToken)
    {
        MessageBuffer message;
        using (MessageWriter writer = connection.GetMessageWriter())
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

        return await connection.CallMethodAsync(message, ReadVersionVariant, readerState: null)
            .WaitAsync(cancellationToken)
            .ConfigureAwait(false);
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

    private static string FormatUnavailableReason(DBusErrorReplyException ex) =>
        ex.ErrorName switch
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
