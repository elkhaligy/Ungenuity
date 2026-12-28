using System.Globalization;
using System.Text.Json;
using Ungenuity.Core.Models;

namespace Ungenuity.Audio.Linux.Endpoints;

internal static class PipeWireDumpParser
{
    public static PipeWireGraphSnapshot Parse(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return new PipeWireGraphSnapshot([], [], null, null);
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json);
        }
        catch (JsonException ex)
        {
            throw new AudioBackendException($"Failed to parse PipeWire pw-dump JSON output: {ex.Message}", ex);
        }

        using (document)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Array)
            {
                throw new AudioBackendException("Unexpected pw-dump JSON root element; expected an array.");
            }

            string? defaultSink = null;
            string? configuredDefaultSink = null;
            string? defaultSource = null;
            string? configuredDefaultSource = null;

            var devicesById = new Dictionary<int, PipeWireDeviceInfo>();
            var rawNodes = new List<RawNodeRecord>();

            foreach (JsonElement item in document.RootElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                string? type = TryGetString(item, "type");
                if (string.IsNullOrWhiteSpace(type))
                {
                    continue;
                }

                if (string.Equals(type, "PipeWire:Interface:Metadata", StringComparison.Ordinal))
                {
                    ParseMetadata(
                        item,
                        ref defaultSink,
                        ref configuredDefaultSink,
                        ref defaultSource,
                        ref configuredDefaultSource);
                }
                else if (string.Equals(type, "PipeWire:Interface:Device", StringComparison.Ordinal))
                {
                    if (TryParseDevice(item, out PipeWireDeviceInfo? device) && device is not null)
                    {
                        devicesById[device.Id] = device;
                    }
                }
                else if (string.Equals(type, "PipeWire:Interface:Node", StringComparison.Ordinal))
                {
                    if (TryParseRawNode(item, out RawNodeRecord rawNode))
                    {
                        rawNodes.Add(rawNode);
                    }
                }
            }

            string? effectiveDefaultSink = !string.IsNullOrWhiteSpace(defaultSink) ? defaultSink : configuredDefaultSink;
            string? effectiveDefaultSource = !string.IsNullOrWhiteSpace(defaultSource) ? defaultSource : configuredDefaultSource;

            var resolvedNodes = new List<PipeWireNodeInfo>(rawNodes.Count);
            foreach (RawNodeRecord raw in rawNodes)
            {
                PipeWireDeviceInfo? parentDevice = null;
                if (raw.DeviceId.HasValue)
                {
                    devicesById.TryGetValue(raw.DeviceId.Value, out parentDevice);
                }

                int? vendorId = raw.VendorId ?? parentDevice?.VendorId;
                int? productId = raw.ProductId ?? parentDevice?.ProductId;
                string? deviceDescription = raw.DeviceDescription ?? parentDevice?.Description;
                string? alsaCardName = raw.AlsaCardName ?? parentDevice?.AlsaCardName;

                bool isDefault =
                    (string.Equals(raw.MediaClass, "Audio/Sink", StringComparison.OrdinalIgnoreCase) &&
                     effectiveDefaultSink is not null &&
                     string.Equals(raw.Name, effectiveDefaultSink, StringComparison.OrdinalIgnoreCase)) ||
                    (string.Equals(raw.MediaClass, "Audio/Source", StringComparison.OrdinalIgnoreCase) &&
                     effectiveDefaultSource is not null &&
                     string.Equals(raw.Name, effectiveDefaultSource, StringComparison.OrdinalIgnoreCase));

                resolvedNodes.Add(new PipeWireNodeInfo(
                    Id: raw.Id,
                    Name: raw.Name,
                    MediaClass: raw.MediaClass,
                    Description: raw.Description,
                    DeviceDescription: deviceDescription,
                    AlsaCardName: alsaCardName,
                    DeviceId: raw.DeviceId,
                    VendorId: vendorId,
                    ProductId: productId,
                    IsDefault: isDefault,
                    VolumeScalar: raw.VolumeScalar,
                    IsMuted: raw.IsMuted));
            }

            return new PipeWireGraphSnapshot(
                Devices: devicesById.Values.OrderBy(static d => d.Id).ToArray(),
                Nodes: resolvedNodes,
                DefaultSinkName: effectiveDefaultSink,
                DefaultSourceName: effectiveDefaultSource);
        }
    }

    public static bool TryParseUsbId(JsonElement element, out int value)
    {
        value = 0;
        switch (element.ValueKind)
        {
            case JsonValueKind.Number:
                return element.TryGetInt32(out value) && value >= 0;

            case JsonValueKind.String:
                string? raw = element.GetString();
                if (string.IsNullOrWhiteSpace(raw))
                {
                    return false;
                }

                string trimmed = raw.Trim();
                if (trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                {
                    return int.TryParse(
                        trimmed.AsSpan(2),
                        NumberStyles.AllowHexSpecifier,
                        CultureInfo.InvariantCulture,
                        out value) && value >= 0;
                }

                return int.TryParse(
                    trimmed,
                    NumberStyles.Integer,
                    CultureInfo.InvariantCulture,
                    out value) && value >= 0;

            default:
                return false;
        }
    }

    public static bool TryParseWpctlVolume(string? stdout, out float volumeScalar, out bool isMuted)
    {
        volumeScalar = 0.0f;
        isMuted = false;

        if (string.IsNullOrWhiteSpace(stdout))
        {
            return false;
        }

        string trimmed = stdout.Trim();
        const string prefix = "Volume:";
        int prefixIndex = trimmed.IndexOf(prefix, StringComparison.OrdinalIgnoreCase);
        if (prefixIndex < 0)
        {
            return false;
        }

        string remainder = trimmed[(prefixIndex + prefix.Length)..].Trim();
        if (remainder.Length == 0)
        {
            return false;
        }

        isMuted = remainder.Contains("[MUTED]", StringComparison.OrdinalIgnoreCase);

        int tokenEnd = remainder.IndexOfAny([' ', '\t', '\r', '\n']);
        string numberToken = tokenEnd >= 0 ? remainder[..tokenEnd] : remainder;

        if (!float.TryParse(numberToken, NumberStyles.Float, CultureInfo.InvariantCulture, out float parsed) ||
            float.IsNaN(parsed) ||
            float.IsInfinity(parsed))
        {
            return false;
        }

        volumeScalar = Math.Clamp(parsed, 0.0f, 1.0f);
        return true;
    }

    public static (float VolumeScalar, bool IsMuted) ParseWpctlVolume(string? stdout)
    {
        if (!TryParseWpctlVolume(stdout, out float volumeScalar, out bool isMuted))
        {
            throw new AudioBackendException($"Unable to parse wpctl volume output: '{stdout?.Trim()}'.");
        }

        return (volumeScalar, isMuted);
    }

    private static void ParseMetadata(
        JsonElement item,
        ref string? defaultSink,
        ref string? configuredDefaultSink,
        ref string? defaultSource,
        ref string? configuredDefaultSource)
    {
        JsonElement infoProps = default;
        bool hasInfoProps = item.TryGetProperty("info", out JsonElement info) &&
                            info.ValueKind == JsonValueKind.Object &&
                            info.TryGetProperty("props", out infoProps) &&
                            infoProps.ValueKind == JsonValueKind.Object;

        JsonElement rootProps = default;
        bool hasRootProps = item.TryGetProperty("props", out rootProps) &&
                            rootProps.ValueKind == JsonValueKind.Object;

        string? metadataName = null;
        if (hasRootProps)
        {
            metadataName = TryGetString(rootProps, "metadata.name");
        }

        if (metadataName is null && hasInfoProps)
        {
            metadataName = TryGetString(infoProps, "metadata.name");
        }

        if (!string.Equals(metadataName, "default", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (!item.TryGetProperty("metadata", out JsonElement entries) || entries.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        foreach (JsonElement entry in entries.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            string? key = TryGetString(entry, "key");
            if (string.IsNullOrWhiteSpace(key) || !entry.TryGetProperty("value", out JsonElement valueElement))
            {
                continue;
            }

            string? targetName = ExtractMetadataNodeName(valueElement);
            if (string.IsNullOrWhiteSpace(targetName))
            {
                continue;
            }

            if (string.Equals(key, "default.audio.sink", StringComparison.OrdinalIgnoreCase))
            {
                defaultSink = targetName;
            }
            else if (string.Equals(key, "default.configured.audio.sink", StringComparison.OrdinalIgnoreCase))
            {
                configuredDefaultSink = targetName;
            }
            else if (string.Equals(key, "default.audio.source", StringComparison.OrdinalIgnoreCase))
            {
                defaultSource = targetName;
            }
            else if (string.Equals(key, "default.configured.audio.source", StringComparison.OrdinalIgnoreCase))
            {
                configuredDefaultSource = targetName;
            }
        }
    }

    private static string? ExtractMetadataNodeName(JsonElement valueElement)
    {
        if (valueElement.ValueKind == JsonValueKind.Object)
        {
            return TryGetString(valueElement, "name");
        }

        if (valueElement.ValueKind == JsonValueKind.String)
        {
            string? raw = valueElement.GetString();
            if (string.IsNullOrWhiteSpace(raw))
            {
                return null;
            }

            string trimmed = raw.Trim();
            if (trimmed.StartsWith('{'))
            {
                try
                {
                    using JsonDocument nested = JsonDocument.Parse(trimmed);
                    if (nested.RootElement.ValueKind == JsonValueKind.Object)
                    {
                        return TryGetString(nested.RootElement, "name");
                    }
                }
                catch (JsonException)
                {
                    return null;
                }
            }

            return trimmed;
        }

        return null;
    }

    private static bool TryParseDevice(JsonElement item, out PipeWireDeviceInfo? device)
    {
        device = null;
        if (!TryGetInt32(item, "id", out int id))
        {
            return false;
        }

        if (!item.TryGetProperty("info", out JsonElement info) || info.ValueKind != JsonValueKind.Object ||
            !info.TryGetProperty("props", out JsonElement props) || props.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        device = new PipeWireDeviceInfo(
            Id: id,
            Name: TryGetString(props, "device.name"),
            Description: TryGetString(props, "device.description"),
            AlsaCardName: TryGetString(props, "alsa.card_name"),
            VendorId: TryGetUsbId(props, "device.vendor.id"),
            ProductId: TryGetUsbId(props, "device.product.id"));
        return true;
    }

    private static bool TryParseRawNode(JsonElement item, out RawNodeRecord node)
    {
        node = default;
        if (!TryGetInt32(item, "id", out int id))
        {
            return false;
        }

        if (!item.TryGetProperty("info", out JsonElement info) || info.ValueKind != JsonValueKind.Object ||
            !info.TryGetProperty("props", out JsonElement props) || props.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        string? mediaClass = TryGetString(props, "media.class");
        if (mediaClass is null ||
            (!string.Equals(mediaClass, "Audio/Sink", StringComparison.OrdinalIgnoreCase) &&
             !string.Equals(mediaClass, "Audio/Source", StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        string? name = TryGetString(props, "node.name");
        if (string.IsNullOrWhiteSpace(name))
        {
            return false;
        }

        TryParseNodePropsParams(info, out float? volumeScalar, out bool? isMuted);

        node = new RawNodeRecord(
            Id: id,
            Name: name.Trim(),
            MediaClass: mediaClass.Trim(),
            Description: TryGetString(props, "node.description"),
            DeviceDescription: TryGetString(props, "device.description"),
            AlsaCardName: TryGetString(props, "alsa.card_name"),
            DeviceId: TryGetNullableInt32(props, "device.id"),
            VendorId: TryGetUsbId(props, "device.vendor.id"),
            ProductId: TryGetUsbId(props, "device.product.id"),
            VolumeScalar: volumeScalar,
            IsMuted: isMuted);
        return true;
    }

    private static void TryParseNodePropsParams(
        JsonElement info,
        out float? volumeScalar,
        out bool? isMuted)
    {
        volumeScalar = null;
        isMuted = null;

        if (!info.TryGetProperty("params", out JsonElement paramsObj) ||
            paramsObj.ValueKind != JsonValueKind.Object ||
            !paramsObj.TryGetProperty("Props", out JsonElement propsArray) ||
            propsArray.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        foreach (JsonElement entry in propsArray.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            if (entry.TryGetProperty("mute", out JsonElement muteEl) &&
                (muteEl.ValueKind == JsonValueKind.True || muteEl.ValueKind == JsonValueKind.False))
            {
                isMuted = muteEl.GetBoolean();
            }

            if (entry.TryGetProperty("channelVolumes", out JsonElement channelVolumesEl) &&
                channelVolumesEl.ValueKind == JsonValueKind.Array)
            {
                double sum = 0.0;
                int count = 0;
                foreach (JsonElement ch in channelVolumesEl.EnumerateArray())
                {
                    if (ch.ValueKind == JsonValueKind.Number &&
                        ch.TryGetDouble(out double rawCh) &&
                        !double.IsNaN(rawCh) &&
                        !double.IsInfinity(rawCh) &&
                        rawCh >= 0.0)
                    {
                        sum += rawCh;
                        count++;
                    }
                }

                if (count > 0)
                {
                    float linear = (float)(sum / count);
                    volumeScalar = Math.Clamp(MathF.Cbrt(linear), 0.0f, 1.0f);
                }
            }
            else if (!volumeScalar.HasValue &&
                     entry.TryGetProperty("volume", out JsonElement volumeEl) &&
                     volumeEl.ValueKind == JsonValueKind.Number &&
                     volumeEl.TryGetDouble(out double rawVol) &&
                     !double.IsNaN(rawVol) &&
                     !double.IsInfinity(rawVol) &&
                     rawVol >= 0.0)
            {
                volumeScalar = Math.Clamp(MathF.Cbrt((float)rawVol), 0.0f, 1.0f);
            }
        }
    }

    private static string? TryGetString(JsonElement obj, string propertyName)
    {
        if (!obj.TryGetProperty(propertyName, out JsonElement element) || element.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        string? value = element.GetString();
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    private static bool TryGetInt32(JsonElement obj, string propertyName, out int value)
    {
        value = 0;
        if (!obj.TryGetProperty(propertyName, out JsonElement element))
        {
            return false;
        }

        if (element.ValueKind == JsonValueKind.Number)
        {
            return element.TryGetInt32(out value);
        }

        if (element.ValueKind == JsonValueKind.String)
        {
            return int.TryParse(element.GetString()?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
        }

        return false;
    }

    private static int? TryGetNullableInt32(JsonElement obj, string propertyName) =>
        TryGetInt32(obj, propertyName, out int value) ? value : null;

    private static int? TryGetUsbId(JsonElement obj, string propertyName) =>
        obj.TryGetProperty(propertyName, out JsonElement element) && TryParseUsbId(element, out int value)
            ? value
            : null;

    private readonly record struct RawNodeRecord(
        int Id,
        string Name,
        string MediaClass,
        string? Description,
        string? DeviceDescription,
        string? AlsaCardName,
        int? DeviceId,
        int? VendorId,
        int? ProductId,
        float? VolumeScalar,
        bool? IsMuted);
}
