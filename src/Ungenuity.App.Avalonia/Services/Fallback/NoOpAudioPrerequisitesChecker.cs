using Ungenuity.Core.Interfaces;
using Ungenuity.Core.Models;

namespace Ungenuity.App.Avalonia.Services.Fallback;

/// <summary>
/// Safe audio diagnostics checker used on non-Windows hosts or fallback mode.
/// </summary>
public sealed class NoOpAudioPrerequisitesChecker : IAudioPrerequisitesChecker
{
    public AudioDiagnosticStatus Check() =>
        new(
            DspBackendName: "Software DSP",
            IsDspBackendReady: false,
            DspBackendPath: null,
            HasDspConfigLinked: false,
            IsMicNoiseSuppressionReady: false,
            MicNoiseSuppressionPluginPath: null,
            IsSpatialToolAvailable: false,
            SpatialToolPath: null,
            Warnings:
            [
                "No software audio DSP backend is active on this host. Hardware USB HID controls remain available.",
            ])
        {
            DspBackendShortName = "DSP",
            DiagnosticsSectionTitle = "AUDIO ENGINE",
            RequiresDspConfigLink = false,
            MicNoiseSuppressionLabel = "AI Noise Suppression (RNNoise)",
            SupportsMicNoiseSuppressionChunkData = false,
            SupportsSpatialTool = false,
        };
}
