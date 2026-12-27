using Ungenuity.Core.Models;

namespace Ungenuity.Audio.Linux.Endpoints;

internal static class PipeWireHeadsetMatcher
{
    public static PipeWireNodeInfo? FindBestMatch(
        IEnumerable<PipeWireNodeInfo> nodes,
        HeadsetAudioTarget target,
        bool isCapture)
    {
        ArgumentNullException.ThrowIfNull(nodes);
        ArgumentNullException.ThrowIfNull(target);

        List<PipeWireNodeInfo> candidates = nodes
            .Where(n =>
                !n.IsUngenuityVirtualNode &&
                (isCapture ? n.IsAudioSource : n.IsAudioSink))
            .ToList();

        if (candidates.Count == 0)
        {
            return null;
        }

        // Primary: exact USB VID/PID match via HeadsetAudioTarget.MatchesUsbDevice
        List<PipeWireNodeInfo> usbMatches = candidates
            .Where(n =>
                n.VendorId.HasValue &&
                n.ProductId.HasValue &&
                target.MatchesUsbDevice(n.VendorId.Value, n.ProductId.Value))
            .ToList();

        if (usbMatches.Count > 0)
        {
            return usbMatches
                .OrderByDescending(static n => n.IsDefault)
                .ThenByDescending(static n => !IsDigitalProfileNode(n.Name))
                .ThenBy(static n => n.Name.Length)
                .ThenBy(static n => n.Name, StringComparer.OrdinalIgnoreCase)
                .First();
        }

        // Fallback: case-insensitive substring match against EndpointNameToken
        string token = target.EndpointNameToken?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(token))
        {
            return null;
        }

        List<PipeWireNodeInfo> nameMatches = candidates
            .Where(n => MatchesNameToken(n, token))
            .ToList();

        if (nameMatches.Count == 0)
        {
            return null;
        }

        return nameMatches
            .OrderByDescending(n => HasExactDeviceName(n, token))
            .ThenByDescending(static n => n.IsDefault)
            .ThenByDescending(static n => !IsDigitalProfileNode(n.Name))
            .ThenBy(static n => n.DisplayName.Length)
            .ThenBy(static n => n.Name, StringComparer.OrdinalIgnoreCase)
            .First();
    }

    private static bool MatchesNameToken(PipeWireNodeInfo node, string token) =>
        ContainsIgnoreCase(node.Description, token) ||
        ContainsIgnoreCase(node.DeviceDescription, token) ||
        ContainsIgnoreCase(node.AlsaCardName, token) ||
        ContainsIgnoreCase(node.Name, token);

    private static bool HasExactDeviceName(PipeWireNodeInfo node, string token) =>
        string.Equals(node.DeviceDescription?.Trim(), token, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(node.AlsaCardName?.Trim(), token, StringComparison.OrdinalIgnoreCase);

    private static bool ContainsIgnoreCase(string? source, string token) =>
        !string.IsNullOrWhiteSpace(source) &&
        source.Contains(token, StringComparison.OrdinalIgnoreCase);

    private static bool IsDigitalProfileNode(string nodeName) =>
        nodeName.Contains("iec958", StringComparison.OrdinalIgnoreCase) ||
        nodeName.Contains("digital", StringComparison.OrdinalIgnoreCase);
}
