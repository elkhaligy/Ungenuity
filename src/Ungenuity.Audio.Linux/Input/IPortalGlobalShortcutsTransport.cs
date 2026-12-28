namespace Ungenuity.Audio.Linux.Input;

internal sealed record PortalShortcutDefinition(
    string Id,
    string Description,
    string? PreferredTrigger);

internal sealed record PortalShortcutSignal(
    string SessionHandle,
    string ShortcutId,
    ulong Timestamp,
    bool IsActivated);

internal enum PortalFailureKind
{
    None = 0,
    Unavailable = 1,
    PortalUnsupported = 2,
    AppIdRequired = 3,
    TimedOut = 4,
    Failed = 5,
}

internal sealed record PortalRegistryResult(
    bool Succeeded,
    string? ErrorName = null,
    string? ErrorMessage = null);

internal sealed record PortalProbeResult(
    bool IsAvailable,
    uint Version = 0,
    string? UnavailableReason = null,
    PortalFailureKind FailureKind = PortalFailureKind.None,
    string? ErrorName = null,
    string? ErrorMessage = null,
    PortalRegistryResult? RegistryResult = null);

internal sealed record PortalSessionResult(
    bool Succeeded,
    string? SessionHandle = null,
    uint? ResponseCode = null,
    PortalFailureKind FailureKind = PortalFailureKind.None,
    string? ErrorName = null,
    string? ErrorMessage = null,
    PortalRegistryResult? RegistryResult = null);

internal sealed record PortalBindResult(
    bool Succeeded,
    uint ResponseCode,
    string? ErrorMessage = null);

internal interface IPortalGlobalShortcutsTransport : IAsyncDisposable
{
    event Action<PortalShortcutSignal>? ShortcutSignalReceived;

    event Action<string>? SessionClosed;

    Task<PortalProbeResult> ConnectAndProbeAsync(CancellationToken cancellationToken);

    Task<PortalSessionResult> CreateSessionAsync(CancellationToken cancellationToken);

    Task<PortalBindResult> BindShortcutsAsync(
        string sessionHandle,
        IReadOnlyList<PortalShortcutDefinition> shortcuts,
        CancellationToken cancellationToken);

    Task CloseSessionAsync(string sessionHandle, CancellationToken cancellationToken);
}
