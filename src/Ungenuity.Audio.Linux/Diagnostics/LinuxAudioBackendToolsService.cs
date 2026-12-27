using Ungenuity.Audio.Linux.Dsp;
using Ungenuity.Core.Interfaces;

namespace Ungenuity.Audio.Linux.Diagnostics;

public sealed class LinuxAudioBackendToolsService : IAudioBackendToolsService
{
    public const string PipeWireDocsUrl = "https://pipewire.org/";

    private readonly string _configDirectory;

    public LinuxAudioBackendToolsService(PipeWireDspConfigWriter? dspConfigWriter = null)
        : this(dspConfigWriter?.ConfigDirectory)
    {
    }

    public LinuxAudioBackendToolsService(string? configDirectoryOverride)
    {
        _configDirectory = !string.IsNullOrWhiteSpace(configDirectoryOverride)
            ? Path.GetFullPath(configDirectoryOverride.Trim())
            : PipeWireDspConfigWriter.ResolveDefaultConfigDirectory();
    }

    public string? DspBackendInstallUrl => PipeWireDocsUrl;

    public string? InstallDspBackendLabel => "PipeWire Setup";

    public bool SupportsExternalConfigurator => true;

    public string ExternalConfiguratorLabel => "Open Config Folder";

    public string? ResolveExternalConfiguratorPath(string? dspBackendPath)
    {
        try
        {
            Directory.CreateDirectory(_configDirectory);
            return Path.TrimEndingDirectorySeparator(_configDirectory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    public bool SupportsSpatialToolInstall => false;

    public string? SpatialToolExecutableFileName => null;

    public string? GetSuggestedSpatialToolSearchDirectory(string? currentSpatialToolPath) => null;

    public AudioBackendToolResult InstallSpatialTool(string selectedSourcePath) =>
        new(
            Succeeded: false,
            Title: "Spatial Tool Not Required",
            Message: "PipeWire provides built-in HeSuVi convolution without an external spatial audio tool.",
            IsError: false);
}
