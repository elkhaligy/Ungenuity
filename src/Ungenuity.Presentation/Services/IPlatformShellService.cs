using Ungenuity.Core.Models;

namespace Ungenuity.Presentation.Services;

public interface IPlatformShellService
{
    bool SupportsLaunchOnStartup { get; }

    bool IsLaunchOnStartupEnabled();

    void SetLaunchOnStartupEnabled(bool enabled);

    void SetLaunchOnStartupEnabled(bool enabled, bool startMinimized) =>
        SetLaunchOnStartupEnabled(enabled);

    Task CopyTextToClipboardAsync(string text, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;

    bool TryLaunchExternalFile(string filePath) => false;

    bool TryOpenUrl(string url) => false;

    bool TryLaunchProcess(string filePath, string arguments) => false;

    Task<UpdateInstallResult> RunElevatedProcessAsync(
        string filePath,
        IReadOnlyList<string> arguments,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(new UpdateInstallResult(
            Succeeded: false,
            ErrorMessage: "Elevated package installation is not supported on this platform."));

    void RequestShowMainWindow()
    {
    }

    void RequestExitApplication()
    {
    }

    void RequestRelaunchApplication() => RequestExitApplication();
}
