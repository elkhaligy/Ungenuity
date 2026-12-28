using Ungenuity.Core.Capabilities;
using Ungenuity.Core.Interfaces;
using Ungenuity.Core.Models;
using Ungenuity.Presentation.Services;
using Ungenuity.Presentation.ViewModels;

namespace Ungenuity.Tests;

public sealed class ApoOptionalToleranceTests
{
    [Fact]
    public void DspRequirementPolicy_EvaluatesHardwareEqBypassMicDspAndHeSuViCorrectly()
    {
        var boostedEq = new EqProfile(
            "Boost",
            PreampDb: 0.0,
            Bands: EqProfile.DefaultBandFrequenciesHz.Select(f => new EqBand(f, 3.0)).ToArray());

        // Hardware EQ active on capable driver -> DSP NOT required
        var hwEqProfile = new UserProfile(
            "hw", "HW", boostedEq, MicDspSettings.Default, SpatialMode.Off, HardwareEqEnabled: true);
        Assert.False(DspRequirementPolicy.IsDspRequired(hwEqProfile, HeadsetCapabilities.HardwareEq));

        // Same profile on driver WITHOUT HardwareEq capability -> Software EQ IS required
        Assert.True(DspRequirementPolicy.IsDspRequired(hwEqProfile, HeadsetCapabilities.None));

        // Bypassed non-flat EQ -> DSP NOT required
        Assert.False(DspRequirementPolicy.IsDspRequired(hwEqProfile with { HardwareEqEnabled = false, EqBypassed = true }, HeadsetCapabilities.None));

        // Flat EQ + default mic + Off / DTS / Windows Sonic -> DSP NOT required
        var flatProfile = new UserProfile("flat", "Flat", EqProfile.CreateFlat(), MicDspSettings.Default, SpatialMode.DtsHeadphoneX);
        Assert.False(DspRequirementPolicy.IsDspRequired(flatProfile, HeadsetCapabilities.None));
        Assert.False(DspRequirementPolicy.IsDspRequired(flatProfile with { SpatialMode = SpatialMode.WindowsSonic }, HeadsetCapabilities.None));

        // Software EQ active -> DSP required
        var swEqProfile = new UserProfile("sw", "SW", boostedEq, MicDspSettings.Default, SpatialMode.Off, HardwareEqEnabled: false);
        Assert.True(DspRequirementPolicy.IsDspRequired(swEqProfile, HeadsetCapabilities.HardwareEq));

        // Mic DSP features -> DSP required even with Hardware EQ
        Assert.True(DspRequirementPolicy.IsDspRequired(hwEqProfile with { MicDspSettings = new MicDspSettings(RnNoiseEnabled: true) }, HeadsetCapabilities.HardwareEq));
        Assert.True(DspRequirementPolicy.IsDspRequired(hwEqProfile with { MicDspSettings = new MicDspSettings(HighPassEnabled: true) }, HeadsetCapabilities.HardwareEq));
        Assert.True(DspRequirementPolicy.IsDspRequired(hwEqProfile with { MicDspSettings = new MicDspSettings(LowGainDb: 1.5) }, HeadsetCapabilities.HardwareEq));
        Assert.True(DspRequirementPolicy.IsDspRequired(hwEqProfile with { MicDspSettings = new MicDspSettings(MidGainDb: -1.0) }, HeadsetCapabilities.HardwareEq));
        Assert.True(DspRequirementPolicy.IsDspRequired(hwEqProfile with { MicDspSettings = new MicDspSettings(HighGainDb: 2.0) }, HeadsetCapabilities.HardwareEq));
        Assert.True(DspRequirementPolicy.IsDspRequired(hwEqProfile with { MicDspSettings = new MicDspSettings(GainDb: 3.0) }, HeadsetCapabilities.HardwareEq));

        // HeSuVi spatial audio -> DSP required even with Hardware EQ
        Assert.True(DspRequirementPolicy.IsDspRequired(hwEqProfile with { SpatialMode = SpatialMode.HeSuVi }, HeadsetCapabilities.HardwareEq));
    }

    [Fact]
    public async Task ProfileApplierService_WhenDspMissingAndHardwareEqActive_SuppressesAllDspWritesSilently()
    {
        var dspWriter = new RecordingDspWriter();
        var prereqs = new StubPrereqs(apoInstalled: false);
        var applier = new ProfileApplierService(dspWriter, new StubSpatialService(), prereqs);
        var driver = new FakeHardwareEqDriver();

        var boostedEq = new EqProfile(
            "Boost",
            PreampDb: 0.0,
            Bands: EqProfile.DefaultBandFrequenciesHz.Select(f => new EqBand(f, 4.0)).ToArray());
        var profile = new UserProfile(
            "hw", "HW", boostedEq, MicDspSettings.Default, SpatialMode.Off, HardwareEqEnabled: true);

        ProfileApplyResult result = await applier.ApplyProfileAsync(profile, driver);

        Assert.True(result.DspSucceeded);
        Assert.False(result.IsDspBackendMissing);
        Assert.Null(result.DspError);
        Assert.Equal(0, dspWriter.WriteCallCount);
        Assert.True(result.HardwareSucceeded);
        Assert.Single(driver.HardwareEqWrites);

        // Enabling RNNoise when DSP backend is missing skips write and reports IsDspBackendMissing
        DspApplyResult micResult = await applier.ApplyMicDspAsync(new MicDspSettings(RnNoiseEnabled: true));
        Assert.False(micResult.Succeeded);
        Assert.True(micResult.IsDspBackendMissing);
        Assert.Equal("Microphone DSP", micResult.RequiredFeatureName);
        Assert.Equal("Equalizer APO", micResult.DspBackendName);
        Assert.Equal(0, dspWriter.WriteCallCount);

        // Enabling HeSuVi when DSP backend is missing skips write and reports IsDspBackendMissing
        DspApplyResult spatialResult = await applier.ApplyPlaybackDspAsync(EqProfile.CreateFlat(), SpatialMode.HeSuVi, null, eqBypassed: true);
        Assert.False(spatialResult.Succeeded);
        Assert.True(spatialResult.IsDspBackendMissing);
        Assert.Equal("HeSuVi spatial audio", spatialResult.RequiredFeatureName);
        Assert.Equal("Equalizer APO", spatialResult.DspBackendName);
        Assert.Equal(0, dspWriter.WriteCallCount);
    }

    [Fact]
    public async Task MainViewModel_WhenDspMissingAndHardwareEqActive_ShowsOptionalStatusWithZeroErrorBanners_AndPromptsOnceWhenFeatureEnabled()
    {
        var dspWriter = new RecordingDspWriter();
        var prereqs = new StubPrereqs(apoInstalled: false);
        var driver = new FakeHardwareEqDriver();
        var endpoints = new StubAudioEndpoints();
        var spatial = new StubSpatialService();
        var applier = new ProfileApplierService(dspWriter, spatial, prereqs);
        var dispatcher = new SyncDispatcher();

        var hwProfile = new UserProfile(
            "hw-default",
            "Hardware Preset",
            new EqProfile("Hardware Preset", 0.0, EqProfile.DefaultBandFrequenciesHz.Select(f => new EqBand(f, 3.0)).ToArray()),
            MicDspSettings.Default,
            SpatialMode.Off,
            HardwareEqEnabled: true);

        using var vm = new MainViewModel(
            driver,
            new SingleProfileStore(hwProfile),
            endpoints,
            applier,
            dispatcher,
            new AudioEqViewModel(endpoints, applier, dispatcher, TimeSpan.Zero),
            new SpatialAudioViewModel(new StubFileDialog(), spatial),
            new MicrophoneViewModel(endpoints, applier, dispatcher, new StubTimer(), TimeSpan.Zero),
            new DeviceDiagnosticsViewModel(
                prereqs,
                dspWriter,
                new StubShell(),
                applier,
                dispatcher,
                TimeSpan.Zero,
                backendTools: new StubInstallableBackendTools()));

        await vm.InitializeAsync();

        // Zero nagging / zero DSP writes / neutral optional status
        Assert.Equal(0, dspWriter.WriteCallCount);
        Assert.False(vm.IsStatusBannerOpen);
        Assert.False(vm.ShowSoftwareEqDspNotice);
        Assert.False(vm.ShowMicDspNotice);
        Assert.Equal("Not Installed (Optional)", vm.DeviceDiagnostics.DspBackendStatusLabel);
        Assert.Equal(PrerequisiteStatusTone.Optional, vm.DeviceDiagnostics.DspBackendStatusTone);
        Assert.Equal("Optional", vm.DeviceDiagnostics.DspConfigLinkStatusLabel);
        Assert.Equal("Optional", vm.DeviceDiagnostics.MicNoiseSuppressionStatusLabel);
        Assert.False(vm.DeviceDiagnostics.ShowLinkDspConfigButton);
        Assert.True(vm.DeviceDiagnostics.ShowInstallDspBackendButton);
        Assert.Empty(vm.DeviceDiagnostics.DiagnosticWarnings);

        // User actively enables RNNoise -> inline notice appears + single informational banner (non-error)
        vm.Microphone.RnNoiseEnabled = true;
        await Task.Delay(50);

        Assert.Equal(0, dspWriter.WriteCallCount);
        Assert.True(vm.ShowMicDspNotice);
        Assert.True(vm.IsStatusBannerOpen);
        Assert.False(vm.IsStatusBannerError);
        Assert.Equal("Equalizer APO Required", vm.StatusBannerTitle);
        Assert.Contains("Microphone DSP", vm.StatusBannerMessage);

        // Dismiss banner and tweak another mic DSP setting -> must NOT spam the banner again
        vm.DismissStatusBannerCommand.Execute(null);
        Assert.False(vm.IsStatusBannerOpen);
        vm.Microphone.HighPassEnabled = true;
        await Task.Delay(50);
        Assert.False(vm.IsStatusBannerOpen);
    }

    [Fact]
    public void DeviceDiagnosticsViewModel_WithNoOpBackendTools_HidesInstallConfiguratorAndSpatialToolButtons()
    {
        var dspWriter = new RecordingDspWriter();
        var applier = new ProfileApplierService(dspWriter, new StubSpatialService());
        using var diag = new DeviceDiagnosticsViewModel(
            new FallbackPrereqs(),
            dspWriter,
            new StubShell(),
            applier,
            new SyncDispatcher(),
            TimeSpan.Zero,
            backendTools: NoOpAudioBackendToolsService.Instance);

        diag.RefreshDiagnostics();

        Assert.False(diag.CanInstallDspBackend);
        Assert.False(diag.ShowInstallDspBackendButton);
        Assert.False(diag.ShowExternalConfiguratorButton);
        Assert.False(diag.CanOpenExternalConfigurator);
        Assert.False(diag.RequiresDspConfigLink);
        Assert.False(diag.ShowLinkDspConfigButton);
        Assert.False(diag.SupportsSpatialTool);
        Assert.False(diag.ShowBrowseSpatialToolButton);
        Assert.False(diag.HasChecklist);
        Assert.Equal("Unavailable (Optional)", diag.DspBackendStatusLabel);
    }

    private sealed class StubInstallableBackendTools : IAudioBackendToolsService
    {
        public string? DspBackendInstallUrl => "https://example.invalid/apo";
        public string? InstallDspBackendLabel => "Install APO";
        public bool SupportsExternalConfigurator => true;
        public string ExternalConfiguratorLabel => "Open Configurator";
        public string? ResolveExternalConfiguratorPath(string? dspBackendPath) => null;
        public bool SupportsSpatialToolInstall => true;
        public string? SpatialToolExecutableFileName => "SoundVolumeView.exe";
        public string? GetSuggestedSpatialToolSearchDirectory(string? currentSpatialToolPath) => null;
        public AudioBackendToolResult InstallSpatialTool(string selectedSourcePath) =>
            new(false, "Error", "Not used", IsError: true);
    }

    private sealed class FallbackPrereqs : IAudioPrerequisitesChecker
    {
        public AudioDiagnosticStatus Check() => new(
            DspBackendName: "Software DSP",
            IsDspBackendReady: false,
            DspBackendPath: null,
            HasDspConfigLinked: false,
            IsMicNoiseSuppressionReady: false,
            MicNoiseSuppressionPluginPath: null,
            IsSpatialToolAvailable: false,
            SpatialToolPath: null,
            Warnings: ["No software audio DSP backend is active on this host."])
        {
            RequiresDspConfigLink = false,
            SupportsSpatialTool = false,
        };
    }

    private sealed class RecordingDspWriter : IDspConfigWriter
    {
        public int WriteCallCount { get; private set; }
        public void SetAudioTarget(HeadsetAudioTarget audioTarget) { }
        public void SetResolvedEndpoints(AudioEndpointInfo? playbackEndpoint, AudioEndpointInfo? captureEndpoint) { }
        public void EnsureMasterConfigIncludes() => WriteCallCount++;
        public Task ApplyEqAsync(EqProfile eqProfile, CancellationToken cancellationToken = default) { WriteCallCount++; return Task.CompletedTask; }
        public Task ApplyPlaybackAsync(EqProfile eqProfile, SpatialMode spatialMode = SpatialMode.Off, string? heSuViWavPath = null, CancellationToken cancellationToken = default) { WriteCallCount++; return Task.CompletedTask; }
        public Task ApplyMicDspAsync(MicDspSettings micSettings, CancellationToken cancellationToken = default) { WriteCallCount++; return Task.CompletedTask; }
        public Task ApplyProfileAsync(UserProfile profile, CancellationToken cancellationToken = default) { WriteCallCount++; return Task.CompletedTask; }
    }

    private sealed class FakeHardwareEqDriver : IHeadsetDriver, IHardwareEqControl
    {
        public string DisplayName => "Mock HW EQ Headset";
        public HeadsetCapabilities Capabilities => HeadsetCapabilities.HardwareEq;
        public HeadsetAudioTarget AudioTarget => HeadsetAudioTarget.Cloud3SWireless;
        public HeadsetConnectionState ConnectionState => HeadsetConnectionState.Connected;
        public bool IsConnected => true;
        public List<EqProfile> HardwareEqWrites { get; } = [];
#pragma warning disable CS0067
        public event EventHandler<bool>? ConnectionChanged;
        public event EventHandler<HeadsetConnectionState>? ConnectionStateChanged;
#pragma warning restore CS0067
        public Task ConnectAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task DisconnectAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<bool?> GetHardwareEqEnabledAsync(CancellationToken cancellationToken = default) => Task.FromResult<bool?>(true);
        public Task SetHardwareEqEnabledAsync(bool enabled, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task ApplyHardwareEqAsync(EqProfile eqProfile, CancellationToken cancellationToken = default) { HardwareEqWrites.Add(eqProfile); return Task.CompletedTask; }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class StubPrereqs(bool apoInstalled) : IAudioPrerequisitesChecker
    {
        public AudioDiagnosticStatus Check()
        {
            AudioDiagnosticWarning[] detailed = apoInstalled
                ? []
                :
                [
                    new("Equalizer APO was not found at 'C:\\Program Files\\EqualizerAPO'. Install Equalizer APO so EQ, HeSuVi convolution, and mic DSP can run.", IsOptionalWhenDspUnused: true),
                    new("Master config 'C:\\Program Files\\EqualizerAPO\\config\\config.txt' does not yet include both 'ungenuity_playback.txt' and 'ungenuity_mic.txt'.", IsOptionalWhenDspUnused: true),
                    new("RNNoise VST2 DLL (rnnoise_mono.dll, rnnoise_stereo.dll, or librnnoise_vst.dll) was not found in 'C:\\Program Files\\EqualizerAPO\\VSTPlugins'.", IsOptionalWhenDspUnused: true),
                ];

            return new AudioDiagnosticStatus(
                DspBackendName: "Equalizer APO",
                IsDspBackendReady: apoInstalled,
                DspBackendPath: apoInstalled ? @"C:\Program Files\EqualizerAPO" : null,
                HasDspConfigLinked: apoInstalled,
                IsMicNoiseSuppressionReady: apoInstalled,
                MicNoiseSuppressionPluginPath: apoInstalled ? @"C:\Program Files\EqualizerAPO\VSTPlugins\rnnoise_mono.dll" : null,
                IsSpatialToolAvailable: true,
                SpatialToolPath: @"C:\Tools\SoundVolumeView.exe",
                Warnings: detailed.Select(static w => w.Message).ToArray())
            {
                DspBackendShortName = "APO",
                RequiresDspConfigLink = true,
                SupportsSpatialTool = true,
                DetailedWarnings = detailed,
            };
        }
    }

    private sealed class SingleProfileStore(UserProfile profile) : IProfileStore
    {
        private string? _activeId = profile.Id;
        public Task<IReadOnlyList<UserProfile>> LoadAllAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<UserProfile>>([profile]);
        public Task<UserProfile?> LoadAsync(string profileId, CancellationToken cancellationToken = default) => Task.FromResult<UserProfile?>(profile);
        public Task SaveAsync(UserProfile p, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task DeleteAsync(string profileId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<string?> GetActiveProfileIdAsync(CancellationToken cancellationToken = default) => Task.FromResult(_activeId);
        public Task SetActiveProfileIdAsync(string? profileId, CancellationToken cancellationToken = default) { _activeId = profileId; return Task.CompletedTask; }
    }

    private sealed class SyncDispatcher : IUiDispatcher
    {
        public void Invoke(Action action) => action();
        public Task InvokeAsync(Action action) { action(); return Task.CompletedTask; }
    }

    private sealed class StubTimer : IPeakMeterTimer
    {
#pragma warning disable CS0067
        public event EventHandler? Tick;
#pragma warning restore CS0067
        public bool IsRunning => false;
        public void Start() { }
        public void Stop() { }
        public void Dispose() { }
    }

    private sealed class StubFileDialog : IFileDialogService
    {
        public Task<string?> PickWavFileAsync(string? initialDirectory = null, CancellationToken cancellationToken = default) => Task.FromResult<string?>(null);
        public Task<string?> PickExecutableFileAsync(string executableFilterName, string? initialDirectory = null, CancellationToken cancellationToken = default) => Task.FromResult<string?>(null);
    }

    private sealed class StubShell : IPlatformShellService
    {
        public bool SupportsLaunchOnStartup => false;
        public bool IsLaunchOnStartupEnabled() => false;
        public void SetLaunchOnStartupEnabled(bool enabled) { }
    }

    private sealed class StubSpatialService : ISpatialAudioService
    {
        public void SetAudioTarget(HeadsetAudioTarget audioTarget) { }
        public void SetResolvedPlaybackEndpoint(AudioEndpointInfo? playbackEndpoint) { }
        public Task<SpatialMode> GetActiveModeAsync(CancellationToken cancellationToken = default) => Task.FromResult(SpatialMode.Off);
        public Task<SpatialSwitchResult> SetModeAsync(SpatialMode mode, CancellationToken cancellationToken = default) => Task.FromResult(new SpatialSwitchResult(true, mode, ExitCode: 0));
        public Task<IReadOnlyList<SpatialMode>> GetAvailableModesAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<SpatialMode>>([SpatialMode.Off]);
    }

    private sealed class StubAudioEndpoints : IAudioEndpointService
    {
#pragma warning disable CS0067
        public event EventHandler<AudioVolumeChangedEventArgs>? EndpointVolumeChanged;
        public event EventHandler? EndpointsChanged;
#pragma warning restore CS0067
        public void SetAudioTarget(HeadsetAudioTarget audioTarget) { }
        public Task<IReadOnlyList<AudioEndpointInfo>> GetPlaybackEndpointsAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<AudioEndpointInfo>>([]);
        public Task<IReadOnlyList<AudioEndpointInfo>> GetCaptureEndpointsAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<AudioEndpointInfo>>([]);
        public Task<AudioEndpointInfo?> FindHeadsetPlaybackEndpointAsync(CancellationToken cancellationToken = default) => Task.FromResult<AudioEndpointInfo?>(null);
        public Task<AudioEndpointInfo?> FindHeadsetCaptureEndpointAsync(CancellationToken cancellationToken = default) => Task.FromResult<AudioEndpointInfo?>(null);
        public Task<float> GetMasterVolumeAsync(string endpointId, CancellationToken cancellationToken = default) => Task.FromResult(0.5f);
        public Task SetMasterVolumeAsync(string endpointId, float volumeScalar, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<bool> GetMuteAsync(string endpointId, CancellationToken cancellationToken = default) => Task.FromResult(false);
        public Task SetMuteAsync(string endpointId, bool muted, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public float GetPeakLevel(string endpointId) => 0f;
        public float GetHeadsetMicPeakLevel() => 0f;
        public void Dispose() { }
    }
}
