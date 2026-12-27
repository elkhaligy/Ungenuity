namespace Ungenuity.Core.Interfaces;

public sealed record AudioBackendToolResult(
    bool Succeeded,
    string Title,
    string Message,
    bool IsError = false);

public interface IAudioBackendToolsService
{
    string? DspBackendInstallUrl { get; }

    string? InstallDspBackendLabel { get; }

    bool SupportsExternalConfigurator { get; }

    string ExternalConfiguratorLabel { get; }

    string? ResolveExternalConfiguratorPath(string? dspBackendPath);

    bool SupportsSpatialToolInstall { get; }

    string? SpatialToolExecutableFileName { get; }

    string? GetSuggestedSpatialToolSearchDirectory(string? currentSpatialToolPath);

    AudioBackendToolResult InstallSpatialTool(string selectedSourcePath);
}

public sealed class NoOpAudioBackendToolsService : IAudioBackendToolsService
{
    private NoOpAudioBackendToolsService()
    {
    }

    public static NoOpAudioBackendToolsService Instance { get; } = new();

    public string? DspBackendInstallUrl => null;

    public string? InstallDspBackendLabel => null;

    public bool SupportsExternalConfigurator => false;

    public string ExternalConfiguratorLabel => "Open Configurator";

    public string? ResolveExternalConfiguratorPath(string? dspBackendPath) => null;

    public bool SupportsSpatialToolInstall => false;

    public string? SpatialToolExecutableFileName => null;

    public string? GetSuggestedSpatialToolSearchDirectory(string? currentSpatialToolPath) => null;

    public AudioBackendToolResult InstallSpatialTool(string selectedSourcePath) =>
        new(
            Succeeded: false,
            Title: "Spatial Tool Not Supported",
            Message: "External spatial audio tool installation is not supported on this platform.",
            IsError: false);
}
