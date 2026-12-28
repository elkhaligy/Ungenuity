using Ungenuity.Core.Models;

namespace Ungenuity.Audio.Linux.Endpoints;

internal sealed record PipeWireDeviceInfo(
    int Id,
    string? Name,
    string? Description,
    string? AlsaCardName,
    int? VendorId,
    int? ProductId);

internal sealed record PipeWireNodeInfo(
    int Id,
    string Name,
    string MediaClass,
    string? Description,
    string? DeviceDescription,
    string? AlsaCardName,
    int? DeviceId,
    int? VendorId,
    int? ProductId,
    bool IsDefault,
    float? VolumeScalar = null,
    bool? IsMuted = null)
{
    public const string VirtualNodePrefix = "ungenuity.";

    public bool IsUngenuityVirtualNode =>
        Name.StartsWith(VirtualNodePrefix, StringComparison.OrdinalIgnoreCase);

    public bool IsAudioSink =>
        string.Equals(MediaClass, "Audio/Sink", StringComparison.OrdinalIgnoreCase);

    public bool IsAudioSource =>
        string.Equals(MediaClass, "Audio/Source", StringComparison.OrdinalIgnoreCase);

    public string DisplayName =>
        !string.IsNullOrWhiteSpace(Description)
            ? Description
            : !string.IsNullOrWhiteSpace(DeviceDescription)
                ? DeviceDescription
                : Name;

    public AudioEndpointInfo ToAudioEndpointInfo() =>
        new(
            Id: Name,
            FriendlyName: DisplayName,
            IsDefault: IsDefault,
            DeviceInterfaceFriendlyName: DeviceDescription ?? AlsaCardName);
}

internal sealed record PipeWireGraphSnapshot(
    IReadOnlyList<PipeWireDeviceInfo> Devices,
    IReadOnlyList<PipeWireNodeInfo> Nodes,
    string? DefaultSinkName,
    string? DefaultSourceName);
