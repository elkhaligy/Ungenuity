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

internal sealed record PortalProbeResult(
    bool IsAvailable,
    uint Version = 0,
    string? UnavailableReason = null);

internal sealed record PortalBindResult(
    bool Succeeded,
    uint ResponseCode,
    string? ErrorMessage = null);

internal interface IPortalGlobalShortcutsTransport : IAsyncDisposable
{
    event Action<PortalShortcutSignal>? ShortcutSignalReceived;

    event Action<string>? SessionClosed;

    Task<PortalProbeResult> ConnectAndProbeAsync(CancellationToken cancellationToken);

    Task<string?> CreateSessionAsync(CancellationToken cancellationToken);

    Task<PortalBindResult> BindShortcutsAsync(
        string sessionHandle,
        IReadOnlyList<PortalShortcutDefinition> shortcuts,
        CancellationToken cancellationToken);

    Task CloseSessionAsync(string sessionHandle, CancellationToken cancellationToken);
}
