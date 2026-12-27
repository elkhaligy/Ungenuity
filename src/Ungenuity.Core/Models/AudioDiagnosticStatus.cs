namespace Ungenuity.Core.Models;

public sealed record AudioDiagnosticWarning(
    string Message,
    bool IsOptionalWhenDspUnused = false);

public sealed record AudioDiagnosticStatus(
    string DspBackendName,
    bool IsDspBackendReady,
    string? DspBackendPath,
    bool HasDspConfigLinked,
    bool IsMicNoiseSuppressionReady,
    string? MicNoiseSuppressionPluginPath,
    bool IsSpatialToolAvailable,
    string? SpatialToolPath,
    IReadOnlyList<string> Warnings)
{
    public string DspBackendShortName { get; init; } = "DSP";
    public string DiagnosticsSectionTitle { get; init; } = "AUDIO ENGINE";
    public bool RequiresDspConfigLink { get; init; } = true;
    public string DspConfigLinkLabel { get; init; } = "DSP Configuration Hooks";
    public string DspConfigLinkDetails { get; init; } = string.Empty;
    public string MicNoiseSuppressionLabel { get; init; } = "Noise Suppression Plugin";
    public string MicNoiseSuppressionDescription { get; init; } =
        "Real-time neural voice isolation before EQ and gain (requires 48 kHz mic format).";
    public bool SupportsMicNoiseSuppressionChunkData { get; init; }
    public string MicNoiseSuppressionChunkDataDescription { get; init; } =
        "Optional plugin preset ChunkData string. Leave blank unless supplying a custom preset.";
    public bool SupportsSpatialTool { get; init; }
    public string SpatialToolLabel { get; init; } = "Spatial Audio Helper";
    public IReadOnlyList<AudioDiagnosticWarning>? DetailedWarnings { get; init; }
    public string? ChecklistTitle { get; init; }
    public IReadOnlyList<string> ChecklistItems { get; init; } = Array.Empty<string>();

    public IReadOnlyList<AudioDiagnosticWarning> GetEffectiveWarnings() =>
        DetailedWarnings is not null
            ? DetailedWarnings
            : Warnings.Select(static w => new AudioDiagnosticWarning(w, IsOptionalWhenDspUnused: false)).ToArray();
}
