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

    bool UsesInProcessPackageInstaller => false;

    PlatformUpdatePackageSpec? GetManagedUpdatePackageSpec() => null;

    Task<UpdateInstallResult> InstallVerifiedUpdatePackageAsync(
        string packagePath,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(new UpdateInstallResult(
            Succeeded: false,
            ErrorMessage: "In-app package installation is not supported on this platform."));

    void RequestShowMainWindow()
    {
    }

    void RequestExitApplication()
    {
    }

    void RequestRelaunchApplication() => RequestExitApplication();
}
