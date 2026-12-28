using System.Globalization;
using System.Text.Json;

namespace Ungenuity.Audio.Linux.Endpoints;

/// <summary>
/// Filters <c>pw-dump --monitor</c> JSON array frames so transient objects such as
/// <c>PipeWire:Interface:Client</c> (created/destroyed by every short-lived <c>pw-dump</c> or
/// <c>wpctl</c> invocation), links, ports, streams, and Ungenuity's own virtual nodes do not
/// trigger a self-sustaining refresh loop.
/// </summary>
internal sealed class PipeWireMonitorFrameFilter
{
    private readonly Func<int, bool> _isKnownRelevantId;
    private readonly HashSet<int> _relevantIds = [];
    private readonly HashSet<int> _ignoredIds = [];
    private bool _hasProcessedFirstFrame;

    public PipeWireMonitorFrameFilter(Func<int, bool>? isKnownRelevantId = null)
    {
        _isKnownRelevantId = isKnownRelevantId ?? (static _ => false);
    }

    public bool ShouldRefresh(string frameJson)
    {
        if (string.IsNullOrWhiteSpace(frameJson))
        {
            return false;
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(frameJson);
        }
        catch (JsonException)
        {
            return false;
        }

        bool hasRelevantChange = false;
        bool isInitialCoreDump = false;

        using (document)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Array)
            {
                return false;
            }

            foreach (JsonElement item in document.RootElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                int? id = TryGetInt32(item, "id");
                string? type = TryGetString(item, "type");
                bool hasNullInfo = item.TryGetProperty("info", out JsonElement infoElement) &&
                                   infoElement.ValueKind == JsonValueKind.Null;

                if (!string.IsNullOrWhiteSpace(type))
                {
                    if (string.Equals(type, "PipeWire:Interface:Core", StringComparison.Ordinal))
                    {
                        if (!_hasProcessedFirstFrame)
                        {
                            isInitialCoreDump = true;
                        }

                        TrackIgnored(id);
                        continue;
                    }

                    if (string.Equals(type, "PipeWire:Interface:Device", StringComparison.Ordinal))
                    {
                        if (hasNullInfo)
                        {
                            if (HandleRemoval(id))
                            {
                                hasRelevantChange = true;
                            }
                        }
                        else
                        {
                            TrackRelevant(id);
                            hasRelevantChange = true;
                        }

                        continue;
                    }

                    if (string.Equals(type, "PipeWire:Interface:Metadata", StringComparison.Ordinal))
                    {
                        if (hasNullInfo)
                        {
                            if (HandleRemoval(id))
                            {
                                hasRelevantChange = true;
                            }

                            continue;
                        }

                        string? metadataName = TryGetMetadataName(item, infoElement);
                        if (!string.IsNullOrWhiteSpace(metadataName) &&
                            !string.Equals(metadataName, "default", StringComparison.OrdinalIgnoreCase))
                        {
                            TrackIgnored(id);
                        }
                        else
                        {
                            TrackRelevant(id);
                            hasRelevantChange = true;
                        }

                        continue;
                    }

                    if (string.Equals(type, "PipeWire:Interface:Node", StringComparison.Ordinal))
                    {
                        if (hasNullInfo)
                        {
                            if (HandleRemoval(id))
                            {
                                hasRelevantChange = true;
                            }

                            continue;
                        }

                        if (EvaluateNodeUpdate(id, infoElement))
                        {
                            hasRelevantChange = true;
                        }

                        continue;
                    }

                    // All other interfaces (Client, Link, Port, Factory, Module, Profiler, SecurityContext, etc.)
                    TrackIgnored(id);
                    continue;
                }

                // No "type" field: either a removal event {"id": N, "info": null} or a minimal synthetic frame.
                if (hasNullInfo)
                {
                    if (HandleRemoval(id))
                    {
                        hasRelevantChange = true;
                    }
                }
                else if (!id.HasValue || !_ignoredIds.Contains(id.Value))
                {
                    hasRelevantChange = true;
                }
            }
        }

        bool isFirst = !_hasProcessedFirstFrame;
        _hasProcessedFirstFrame = true;

        if (isFirst && isInitialCoreDump)
        {
            // Initial pw-dump --monitor frame mirrors the QueryGraphAsync snapshot that started monitoring.
            return false;
        }

        return hasRelevantChange;
    }

    private bool EvaluateNodeUpdate(int? id, JsonElement infoElement)
    {
        if (infoElement.ValueKind == JsonValueKind.Object &&
            infoElement.TryGetProperty("props", out JsonElement props) &&
            props.ValueKind == JsonValueKind.Object)
        {
            string? nodeName = TryGetString(props, "node.name");
            if (!string.IsNullOrWhiteSpace(nodeName) &&
                nodeName.StartsWith(PipeWireNodeInfo.VirtualNodePrefix, StringComparison.OrdinalIgnoreCase))
            {
                TrackIgnored(id);
                return false;
            }

            string? mediaClass = TryGetString(props, "media.class");
            if (!string.IsNullOrWhiteSpace(mediaClass))
            {
                bool isAudioEndpoint =
                    string.Equals(mediaClass, "Audio/Sink", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(mediaClass, "Audio/Source", StringComparison.OrdinalIgnoreCase);

                if (!isAudioEndpoint)
                {
                    TrackIgnored(id);
                    return false;
                }

                bool alreadyKnown = id.HasValue && (_relevantIds.Contains(id.Value) || _isKnownRelevantId(id.Value));
                TrackRelevant(id);

                if (alreadyKnown && HasOnlyNonRelevantChangeMask(infoElement))
                {
                    return false;
                }

                return true;
            }
        }

        if (id.HasValue && _ignoredIds.Contains(id.Value))
        {
            return false;
        }

        return true;
    }

    private bool HandleRemoval(int? id)
    {
        if (!id.HasValue)
        {
            return false;
        }

        if (_ignoredIds.Remove(id.Value))
        {
            return false;
        }

        if (_relevantIds.Remove(id.Value) || _isKnownRelevantId(id.Value))
        {
            return true;
        }

        return false;
    }

    private void TrackRelevant(int? id)
    {
        if (!id.HasValue)
        {
            return;
        }

        _ignoredIds.Remove(id.Value);
        _relevantIds.Add(id.Value);
    }

    private void TrackIgnored(int? id)
    {
        if (!id.HasValue)
        {
            return;
        }

        _relevantIds.Remove(id.Value);
        _ignoredIds.Add(id.Value);
    }

    private static bool HasOnlyNonRelevantChangeMask(JsonElement infoElement)
    {
        if (!infoElement.TryGetProperty("change-mask", out JsonElement changeMask) ||
            changeMask.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        bool sawAny = false;
        foreach (JsonElement entry in changeMask.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.String)
            {
                continue;
            }

            sawAny = true;
            string? value = entry.GetString();
            if (string.Equals(value, "props", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(value, "params", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return sawAny;
    }

    private static string? TryGetMetadataName(JsonElement item, JsonElement infoElement)
    {
        if (item.TryGetProperty("props", out JsonElement rootProps) && rootProps.ValueKind == JsonValueKind.Object)
        {
            string? name = TryGetString(rootProps, "metadata.name");
            if (!string.IsNullOrWhiteSpace(name))
            {
                return name;
            }
        }

        if (infoElement.ValueKind == JsonValueKind.Object &&
            infoElement.TryGetProperty("props", out JsonElement infoProps) &&
            infoProps.ValueKind == JsonValueKind.Object)
        {
            return TryGetString(infoProps, "metadata.name");
        }

        return null;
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

    private static int? TryGetInt32(JsonElement obj, string propertyName)
    {
        if (!obj.TryGetProperty(propertyName, out JsonElement element))
        {
            return null;
        }

        if (element.ValueKind == JsonValueKind.Number && element.TryGetInt32(out int num))
        {
            return num;
        }

        if (element.ValueKind == JsonValueKind.String &&
            int.TryParse(element.GetString()?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed))
        {
            return parsed;
        }

        return null;
    }
}
