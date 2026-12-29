using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Ungenuity.Core.Interfaces;
using Ungenuity.Core.Models;
using Ungenuity.Presentation.Services;

namespace Ungenuity.Presentation.ViewModels;

public sealed record SpatialModeOption(SpatialMode Mode, string Label);

public sealed partial class SpatialAudioViewModel : ObservableObject
{
    private static readonly SpatialMode[] CanonicalModeOrder =
    [
        SpatialMode.Off,
        SpatialMode.DtsHeadphoneX,
        SpatialMode.WindowsSonic,
        SpatialMode.HeSuVi,
    ];

    private readonly IFileDialogService _fileDialogService;
    private readonly ISpatialAudioService? _spatialAudioService;
    private bool _suppressChangeNotification;

    public SpatialAudioViewModel(
        IFileDialogService fileDialogService,
        ISpatialAudioService? spatialAudioService = null)
    {
        _fileDialogService = fileDialogService ?? throw new ArgumentNullException(nameof(fileDialogService));
        _spatialAudioService = spatialAudioService;
        AvailableModeOptions = new ObservableCollection<SpatialModeOption>(
            CanonicalModeOrder.Select(static mode => new SpatialModeOption(mode, FormatShortLabel(mode))));
    }

    public Func<SpatialMode, string?, Task>? SpatialSettingsChanged { get; set; }

    public ObservableCollection<SpatialModeOption> AvailableModeOptions { get; }

    public IReadOnlyList<SpatialMode> AvailableModes =>
        AvailableModeOptions.Select(static option => option.Mode).ToArray();

    public bool IsDtsAvailable => AvailableModeOptions.Any(static o => o.Mode == SpatialMode.DtsHeadphoneX);
    public bool IsWindowsSonicAvailable => AvailableModeOptions.Any(static o => o.Mode == SpatialMode.WindowsSonic);
    public bool IsHeSuViAvailable => AvailableModeOptions.Any(static o => o.Mode == SpatialMode.HeSuVi);
    public bool HasSystemSpatialModes => IsDtsAvailable || IsWindowsSonicAvailable;

    [ObservableProperty]
    public partial SpatialMode SelectedMode { get; set; }

    [ObservableProperty]
    public partial string? HeSuViWavPath { get; set; }

    [ObservableProperty]
    public partial string DspBackendName { get; set; } = "Software DSP";

    [ObservableProperty]
    public partial bool HasStatusMessage { get; set; }

    [ObservableProperty]
    public partial string StatusTitle { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string StatusMessage { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsStatusError { get; set; }

    public bool IsOffSelected => SelectedMode == SpatialMode.Off;
    public bool IsDtsSelected => SelectedMode == SpatialMode.DtsHeadphoneX;
    public bool IsWindowsSonicSelected => SelectedMode == SpatialMode.WindowsSonic;
    public bool IsHeSuViSelected => SelectedMode == SpatialMode.HeSuVi;

    public string ModeSelectionDescription => (HasSystemSpatialModes, IsHeSuViAvailable) switch
    {
        (true, true) => $"Select how Windows Spatial Sound or {DspBackendName} renders virtual surround positioning for your headset.",
        (true, false) => "Select how Windows Spatial Sound renders virtual surround positioning for your headset.",
        (false, true) => $"Select how {DspBackendName} renders virtual surround positioning for your headset.",
        _ => "Spatial virtualization is not available on this host. Playback remains in direct stereo mode.",
    };

    public string ActiveModeTitle => SelectedMode switch
    {
        SpatialMode.Off => "Stereo / Off",
        SpatialMode.DtsHeadphoneX => "DTS:X",
        SpatialMode.WindowsSonic => "Windows Sonic",
        SpatialMode.HeSuVi => "HeSuVi",
        _ => SelectedMode.ToString(),
    };

    public string ActiveEngineLabel => SelectedMode switch
    {
        SpatialMode.Off => "Direct Stereo",
        SpatialMode.DtsHeadphoneX => "Windows Spatial",
        SpatialMode.WindowsSonic => "Windows Spatial",
        SpatialMode.HeSuVi => DspBackendName,
        _ => "System",
    };

    public string ActiveModeSummary => SelectedMode switch
    {
        SpatialMode.Off => "Direct stereo playback with zero spatial virtualization.",
        SpatialMode.DtsHeadphoneX => "Hardware-licensed DTS Headphone:X 3D surround positioning.",
        SpatialMode.WindowsSonic => "Built-in Windows Sonic spatial audio virtualization.",
        SpatialMode.HeSuVi => $"Custom {DspBackendName} 7.1 HRTF impulse convolution.",
        _ => string.Empty,
    };

    public string ActiveModeExplanation => SelectedMode switch
    {
        SpatialMode.Off => "Plays native stereo audio straight to your headset without virtualization or HRTF processing. Best for music listening and neutral monitoring.",
        SpatialMode.DtsHeadphoneX => "Activates the hardware-licensed DTS Headphone:X spatial engine via Windows Spatial Sound for accurate 3D directional audio in games.",
        SpatialMode.WindowsSonic => "Enables Microsoft's built-in Windows Sonic spatializer for virtual 7.1 surround positioning without requiring an external license.",
        SpatialMode.HeSuVi => HasSystemSpatialModes
            ? $"Routes playback through a custom binaural .wav impulse response in {DspBackendName} while keeping Windows Spatial Sound set to Off."
            : $"Routes playback through a custom binaural .wav impulse response in {DspBackendName}.",
        _ => string.Empty,
    };

    public bool HasHeSuViWavPath => !string.IsNullOrWhiteSpace(HeSuViWavPath);

    public string HeSuViWavFileName => HasHeSuViWavPath
        ? ExtractFileName(HeSuViWavPath!.Trim())
        : "No .wav file selected";

    public string HeSuViWavPathDisplay => HasHeSuViWavPath
        ? HeSuViWavPath!.Trim()
        : "No impulse file selected — browse for a 7.1 HeSuVi .wav preset.";

    public bool ShowDashboardHeSuViFileRow => IsHeSuViSelected;

    public int SelectedModeIndex
    {
        get
        {
            for (int i = 0; i < AvailableModeOptions.Count; i++)
            {
                if (AvailableModeOptions[i].Mode == SelectedMode)
                {
                    return i;
                }
            }

            return -1;
        }
        set
        {
            if (value < 0 || value >= AvailableModeOptions.Count)
            {
                return;
            }

            SpatialMode next = AvailableModeOptions[value].Mode;
            if (SelectedMode != next)
            {
                SelectedMode = next;
                if (!_suppressChangeNotification && SpatialSettingsChanged is not null)
                {
                    _ = SpatialSettingsChanged(SelectedMode, NormalizedWavPath());
                }
            }
        }
    }

    public string ActiveModeDescription => SelectedMode switch
    {
        SpatialMode.Off => "Direct stereo playback with no spatial virtualization.",
        SpatialMode.DtsHeadphoneX => "Hardware-licensed DTS Headphone:X 3D surround positioning.",
        SpatialMode.WindowsSonic => "Built-in Windows Sonic spatial audio virtualization.",
        SpatialMode.HeSuVi => string.IsNullOrWhiteSpace(HeSuViWavPath)
            ? $"Custom {DspBackendName} HRTF convolution (configure .wav in Spatial Audio)."
            : $"HeSuVi HRTF convolution active ({ExtractFileName(HeSuViWavPath)}).",
        _ => string.Empty,
    };

    public async Task RefreshAvailableModesAsync(CancellationToken cancellationToken = default)
    {
        if (_spatialAudioService is null)
        {
            return;
        }

        IReadOnlyList<SpatialMode> modes = await _spatialAudioService
            .GetAvailableModesAsync(cancellationToken)
            .ConfigureAwait(false);
        UpdateAvailableModes(modes);
    }

    public void UpdateAvailableModes(IReadOnlyList<SpatialMode> modes)
    {
        SpatialMode[] normalized;
        if (modes is null || modes.Count == 0)
        {
            normalized = [SpatialMode.Off];
        }
        else
        {
            var unique = new HashSet<SpatialMode>(modes);
            normalized = CanonicalModeOrder.Where(unique.Contains).ToArray();
            if (normalized.Length == 0)
            {
                normalized = [SpatialMode.Off];
            }
        }

        if (AvailableModeOptions.Count == normalized.Length)
        {
            bool matches = true;
            for (int i = 0; i < normalized.Length; i++)
            {
                if (AvailableModeOptions[i].Mode != normalized[i])
                {
                    matches = false;
                    break;
                }
            }

            if (matches)
            {
                return;
            }
        }

        _suppressChangeNotification = true;
        try
        {
            AvailableModeOptions.Clear();
            foreach (SpatialMode mode in normalized)
            {
                AvailableModeOptions.Add(new SpatialModeOption(mode, FormatShortLabel(mode)));
            }
        }
        finally
        {
            _suppressChangeNotification = false;
        }

        OnPropertyChanged(nameof(AvailableModes));
        OnPropertyChanged(nameof(IsDtsAvailable));
        OnPropertyChanged(nameof(IsWindowsSonicAvailable));
        OnPropertyChanged(nameof(IsHeSuViAvailable));
        OnPropertyChanged(nameof(HasSystemSpatialModes));
        OnPropertyChanged(nameof(SelectedModeIndex));
        OnPropertyChanged(nameof(ModeSelectionDescription));
        OnPropertyChanged(nameof(ActiveModeExplanation));
    }

    public void LoadFromProfile(SpatialMode mode, string? heSuViWavPath)
    {
        _suppressChangeNotification = true;
        try
        {
            SelectedMode = mode;
            HeSuViWavPath = string.IsNullOrWhiteSpace(heSuViWavPath) ? null : heSuViWavPath.Trim();
            NotifyModeFlags();
        }
        finally
        {
            _suppressChangeNotification = false;
        }
    }

    public void UpdateFromSwitchResult(SpatialSwitchResult? result)
    {
        if (result is null)
        {
            HasStatusMessage = false;
            StatusTitle = string.Empty;
            StatusMessage = string.Empty;
            IsStatusError = false;
            return;
        }

        if (!result.Succeeded)
        {
            if (result.VerifiedActiveMode is { } actualMode && SelectedMode != actualMode)
            {
                _suppressChangeNotification = true;
                try
                {
                    SelectedMode = actualMode;
                    NotifyModeFlags();
                }
                finally
                {
                    _suppressChangeNotification = false;
                }
            }

            HasStatusMessage = true;
            IsStatusError = true;
            StatusTitle = $"Spatial Audio Warning ({FormatModeName(result.RequestedMode)})";
            StatusMessage = result.ErrorMessage ?? "Unable to switch spatial audio mode.";
            return;
        }

        HasStatusMessage = true;
        IsStatusError = false;
        StatusTitle = "Spatial Audio Active";
        StatusMessage = result.RequestedMode == SpatialMode.HeSuVi
            ? string.IsNullOrWhiteSpace(HeSuViWavPath)
                ? HasSystemSpatialModes
                    ? "Windows Spatial Sound set to Off; select a HeSuVi .wav file to enable HRTF convolution."
                    : "Select a HeSuVi .wav file to enable HRTF convolution."
                : $"HeSuVi HRTF convolution active: {HeSuViWavPath}"
            : $"Spatial mode switched to {FormatModeName(result.RequestedMode)}.";
    }

    [RelayCommand]
    private async Task SelectModeAsync(SpatialMode mode)
    {
        if (SelectedMode == mode)
        {
            return;
        }

        SelectedMode = mode;
        if (SpatialSettingsChanged is not null)
        {
            await SpatialSettingsChanged(SelectedMode, NormalizedWavPath()).ConfigureAwait(false);
        }
    }

    [RelayCommand]
    private async Task BrowseHeSuViWavAsync()
    {
        string? initialDir = !string.IsNullOrWhiteSpace(HeSuViWavPath)
            ? Path.GetDirectoryName(HeSuViWavPath)
            : null;

        string? selected = await _fileDialogService.PickWavFileAsync(initialDir).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(selected))
        {
            return;
        }

        _suppressChangeNotification = true;
        try
        {
            HeSuViWavPath = selected.Trim();
            SelectedMode = SpatialMode.HeSuVi;
            NotifyModeFlags();
        }
        finally
        {
            _suppressChangeNotification = false;
        }

        if (SpatialSettingsChanged is not null)
        {
            await SpatialSettingsChanged(SelectedMode, NormalizedWavPath()).ConfigureAwait(false);
        }
    }

    [RelayCommand]
    private async Task ClearHeSuViWavAsync()
    {
        if (string.IsNullOrWhiteSpace(HeSuViWavPath))
        {
            return;
        }

        HeSuViWavPath = null;
        if (SpatialSettingsChanged is not null && SelectedMode == SpatialMode.HeSuVi)
        {
            await SpatialSettingsChanged(SelectedMode, null).ConfigureAwait(false);
        }
    }

    partial void OnSelectedModeChanged(SpatialMode value)
    {
        NotifyModeFlags();
    }

    partial void OnDspBackendNameChanged(string value)
    {
        OnPropertyChanged(nameof(ActiveEngineLabel));
        OnPropertyChanged(nameof(ActiveModeSummary));
        OnPropertyChanged(nameof(ActiveModeExplanation));
        OnPropertyChanged(nameof(ActiveModeDescription));
        OnPropertyChanged(nameof(ModeSelectionDescription));
    }

    partial void OnHeSuViWavPathChanged(string? value)
    {
        OnPropertyChanged(nameof(ActiveModeDescription));
        OnPropertyChanged(nameof(HasHeSuViWavPath));
        OnPropertyChanged(nameof(HeSuViWavFileName));
        OnPropertyChanged(nameof(HeSuViWavPathDisplay));
        if (!_suppressChangeNotification && SelectedMode == SpatialMode.HeSuVi && SpatialSettingsChanged is not null)
        {
            _ = SpatialSettingsChanged(SelectedMode, NormalizedWavPath());
        }
    }

    private string? NormalizedWavPath() =>
        string.IsNullOrWhiteSpace(HeSuViWavPath) ? null : HeSuViWavPath.Trim();

    private void NotifyModeFlags()
    {
        OnPropertyChanged(nameof(IsOffSelected));
        OnPropertyChanged(nameof(IsDtsSelected));
        OnPropertyChanged(nameof(IsWindowsSonicSelected));
        OnPropertyChanged(nameof(IsHeSuViSelected));
        OnPropertyChanged(nameof(SelectedModeIndex));
        OnPropertyChanged(nameof(ActiveModeTitle));
        OnPropertyChanged(nameof(ActiveEngineLabel));
        OnPropertyChanged(nameof(ActiveModeSummary));
        OnPropertyChanged(nameof(ActiveModeExplanation));
        OnPropertyChanged(nameof(ActiveModeDescription));
        OnPropertyChanged(nameof(HasHeSuViWavPath));
        OnPropertyChanged(nameof(HeSuViWavFileName));
        OnPropertyChanged(nameof(HeSuViWavPathDisplay));
        OnPropertyChanged(nameof(ShowDashboardHeSuViFileRow));
    }

    private static string ExtractFileName(string path)
    {
        int separatorIndex = path.LastIndexOfAny(['\\', '/']);
        return separatorIndex >= 0 && separatorIndex < path.Length - 1
            ? path[(separatorIndex + 1)..]
            : path;
    }

    private static string FormatShortLabel(SpatialMode mode) => mode switch
    {
        SpatialMode.Off => "Off",
        SpatialMode.DtsHeadphoneX => "DTS:X",
        SpatialMode.WindowsSonic => "Windows Sonic",
        SpatialMode.HeSuVi => "HeSuVi",
        _ => mode.ToString(),
    };

    private static string FormatModeName(SpatialMode mode) => mode switch
    {
        SpatialMode.Off => "Off",
        SpatialMode.DtsHeadphoneX => "DTS Headphone:X",
        SpatialMode.WindowsSonic => "Windows Sonic",
        SpatialMode.HeSuVi => "HeSuVi (Custom HRTF)",
        _ => mode.ToString(),
    };
}
