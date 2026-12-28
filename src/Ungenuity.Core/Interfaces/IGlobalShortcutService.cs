using Ungenuity.Core.Models.Shortcuts;

namespace Ungenuity.Core.Interfaces;

public interface IGlobalShortcutService
{
    bool IsSupported { get; }

    bool IsEnabled { get; }

    string? UnavailableReason => null;

    string? UnavailableBadgeText => null;

    string? PlatformNote => null;

    event EventHandler<ShortcutTriggeredEventArgs>? ShortcutTriggered;

    event EventHandler? AvailabilityChanged
    {
        add { }
        remove { }
    }

    void UpdateConfiguration(bool enabled, IReadOnlyList<ShortcutBinding> bindings);

    Task<ShortcutTrigger?> CaptureNextTriggerAsync(CancellationToken cancellationToken = default);
}
