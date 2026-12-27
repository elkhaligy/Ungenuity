using Ungenuity.Audio.Windows.Dsp;
using Ungenuity.Core.Capabilities;
using Ungenuity.Core.Interfaces;
using Ungenuity.Core.Models;
using Ungenuity.Presentation.Services;
using Ungenuity.Presentation.ViewModels;

namespace Ungenuity.Tests.Windows;

public sealed class EqBypassApoPersistenceTests
{
    [Fact]
    public async Task EqBypass_PersistsAcrossRestartReconnectAndProfileSwitching()
    {
        string tempRoot = Path.Combine(
            Path.GetTempPath(),
            "UngenuityTests",
            $"EqBypassRoundTrip_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);

        try
        {
            string profilesPath = Path.Combine(tempRoot, "profiles.json");
            string apoRoot = Path.Combine(tempRoot, "EqualizerAPO");
            string expectedFlatBands = string.Join(
                "; ",
                EqProfile.DefaultBandFrequenciesHz.Select(f => $"{EqualizerApoConfigWriter.FormatInvariant(f)} 0"));

            // Instance 1: enable EQ Bypass on a non-flat profile and save.
            var store1 = new JsonProfileStore(profilesPath);
            var apoWriter1 = new EqualizerApoConfigWriter(apoRoot);
            using (var harness1 = new TestHarness(
                HeadsetCapabilities.SidetoneToggle | HeadsetCapabilities.SidetoneLevel,
                profileStore: store1,
                dspWriter: apoWriter1))
            {
                await harness1.MainViewModel.InitializeAsync();
                await harness1.MainViewModel.SelectProfileByIdAsync("competitive-fps");
                await WaitUntilAsync(() =>
                    TryReadAllText(apoWriter1.PlaybackConfigPath)?.Contains("4000 4;", StringComparison.Ordinal) == true,
                    timeoutMs: 5000);

                Assert.False(harness1.MainViewModel.AudioEq.IsEqBypassed);
                Assert.False(harness1.MainViewModel.HasUnsavedChanges);

                harness1.MainViewModel.AudioEq.IsEqBypassed = true;
                Assert.True(harness1.MainViewModel.HasUnsavedChanges);
                Assert.Equal(0.0, harness1.MainViewModel.AudioEq.EffectivePreampDb);

                await WaitUntilAsync(() =>
                    TryReadAllText(apoWriter1.PlaybackConfigPath)?.Contains($"GraphicEQ: {expectedFlatBands}\r\n", StringComparison.Ordinal) == true,
                    timeoutMs: 5000);

                string playbackBeforeSave = await File.ReadAllTextAsync(apoWriter1.PlaybackConfigPath);
                Assert.Contains("Preamp: 0 dB\r\n", playbackBeforeSave, StringComparison.Ordinal);

                await harness1.MainViewModel.SaveProfileCommand.ExecuteAsync(null);
                Assert.False(harness1.MainViewModel.HasUnsavedChanges);
                Assert.True(harness1.MainViewModel.SelectedProfile?.EqBypassed);
            }

            string persistedJson = await File.ReadAllTextAsync(profilesPath);
            Assert.Contains("\"eqBypassed\": true", persistedJson, StringComparison.OrdinalIgnoreCase);

            // Instance 2 (fresh restart): reload from disk and verify startup keeps Bypass == true and APO flat.
            var store2 = new JsonProfileStore(profilesPath);
            var apoWriter2 = new EqualizerApoConfigWriter(apoRoot);
            using (var harness2 = new TestHarness(
                HeadsetCapabilities.SidetoneToggle | HeadsetCapabilities.SidetoneLevel,
                profileStore: store2,
                dspWriter: apoWriter2))
            {
                await harness2.MainViewModel.InitializeAsync();

                Assert.Equal("competitive-fps", harness2.MainViewModel.SelectedProfile?.Id);
                Assert.True(harness2.MainViewModel.SelectedProfile?.EqBypassed);
                Assert.True(harness2.MainViewModel.AudioEq.IsEqBypassed);
                Assert.False(harness2.MainViewModel.HasUnsavedChanges);
                Assert.Equal(0.0, harness2.MainViewModel.AudioEq.EffectivePreampDb);
                // Underlying band gains remain preserved even while bypassed.
                EqBandViewModel band4k = Assert.Single(harness2.MainViewModel.AudioEq.Bands, b => Math.Abs(b.FrequencyHz - 4000) < 0.01);
                Assert.Equal(4.0, band4k.GainDb);

                string playbackAfterRestart = await File.ReadAllTextAsync(apoWriter2.PlaybackConfigPath);
                Assert.Contains("Preamp: 0 dB\r\n", playbackAfterRestart, StringComparison.Ordinal);
                Assert.Contains($"GraphicEQ: {expectedFlatBands}\r\n", playbackAfterRestart, StringComparison.Ordinal);

                // USB disconnect & reconnect preserves Bypass == true and keeps Equalizer APO flat.
                File.WriteAllText(apoWriter2.PlaybackConfigPath, "STALE");
                harness2.Driver.SimulateConnectionChanged(false);
                harness2.Driver.SimulateConnectionChanged(true);

                await WaitUntilAsync(() =>
                    TryReadAllText(apoWriter2.PlaybackConfigPath)?.Contains($"GraphicEQ: {expectedFlatBands}\r\n", StringComparison.Ordinal) == true,
                    timeoutMs: 5000);

                Assert.True(harness2.MainViewModel.AudioEq.IsEqBypassed);
                string playbackAfterReconnect = await File.ReadAllTextAsync(apoWriter2.PlaybackConfigPath);
                Assert.Contains("Preamp: 0 dB\r\n", playbackAfterReconnect, StringComparison.Ordinal);

                // Switching to a non-bypassed profile restores active EQ filters; switching back restores Bypass == true.
                await harness2.MainViewModel.SelectProfileByIdAsync("music");
                await WaitUntilAsync(() =>
                    !harness2.MainViewModel.AudioEq.IsEqBypassed &&
                    TryReadAllText(apoWriter2.PlaybackConfigPath)?.Contains("64 3;", StringComparison.Ordinal) == true,
                    timeoutMs: 5000);
                Assert.False(harness2.MainViewModel.AudioEq.IsEqBypassed);

                await harness2.MainViewModel.SelectProfileByIdAsync("competitive-fps");
                await WaitUntilAsync(() =>
                    harness2.MainViewModel.AudioEq.IsEqBypassed &&
                    TryReadAllText(apoWriter2.PlaybackConfigPath)?.Contains($"GraphicEQ: {expectedFlatBands}\r\n", StringComparison.Ordinal) == true,
                    timeoutMs: 5000);
                Assert.True(harness2.MainViewModel.AudioEq.IsEqBypassed);

                // Duplicate preserves EqBypassed == true; New and Reset clear EqBypassed to false.
                await harness2.MainViewModel.DuplicateProfileCommand.ExecuteAsync(null);
                Assert.True(harness2.MainViewModel.AudioEq.IsEqBypassed);
                Assert.True(harness2.MainViewModel.SelectedProfile?.EqBypassed);

                await harness2.MainViewModel.NewProfileCommand.ExecuteAsync(null);
                Assert.False(harness2.MainViewModel.AudioEq.IsEqBypassed);
                Assert.False(harness2.MainViewModel.SelectedProfile?.EqBypassed);

                await harness2.MainViewModel.SelectProfileByIdAsync("competitive-fps");
                await WaitUntilAsync(() => harness2.MainViewModel.AudioEq.IsEqBypassed);
                await harness2.MainViewModel.ResetProfileCommand.ExecuteAsync(null);
                Assert.False(harness2.MainViewModel.AudioEq.IsEqBypassed);
                Assert.False(harness2.MainViewModel.SelectedProfile?.EqBypassed);
                Assert.False(harness2.MainViewModel.HasUnsavedChanges);
            }
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    private static string? TryReadAllText(string path)
    {
        try
        {
            return File.Exists(path) ? File.ReadAllText(path) : null;
        }
        catch (IOException)
        {
            return null;
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 2000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            if (DateTime.UtcNow >= deadline)
            {
                throw new TimeoutException("Timed out waiting for async ViewModel condition.");
            }

            await Task.Delay(10);
        }
    }

    private sealed class TestHarness : IDisposable
    {
        public TestHarness(
            HeadsetCapabilities capabilities,
            IProfileStore profileStore,
            IDspConfigWriter dspWriter)
        {
            Driver = new MockHeadsetDriver(capabilities);
            var spatial = new MockSpatialAudioService();
            var endpoints = new MockAudioEndpointService();
            var prereqs = new MockPrerequisitesChecker();
            var startup = new MockStartupService();
            var peakTimer = new MockPeakMeterTimer();
            var dispatcher = new InlineDispatcherService();

            var applier = new ProfileApplierService(dspWriter, spatial);
            var audioEq = new AudioEqViewModel(endpoints, applier, dispatcher, TimeSpan.Zero);
            var spatialVm = new SpatialAudioViewModel(new MockFileDialogService());
            var mic = new MicrophoneViewModel(endpoints, applier, dispatcher, peakTimer, TimeSpan.Zero);
            var diagnostics = new DeviceDiagnosticsViewModel(
                prereqs,
                dspWriter,
                startup,
                applier,
                dispatcher,
                TimeSpan.Zero);

            MainViewModel = new MainViewModel(
                Driver,
                profileStore,
                endpoints,
                applier,
                dispatcher,
                audioEq,
                spatialVm,
                mic,
                diagnostics);
        }

        public MockHeadsetDriver Driver { get; }
        public MainViewModel MainViewModel { get; }

        public void Dispose() => MainViewModel.Dispose();
    }

    private sealed class InlineDispatcherService : IUiDispatcher
    {
        public void Invoke(Action action) => action();
        public Task InvokeAsync(Action action) { action(); return Task.CompletedTask; }
    }

    private sealed class MockPeakMeterTimer : IPeakMeterTimer
    {
#pragma warning disable CS0067
        public event EventHandler? Tick;
#pragma warning restore CS0067
        public bool IsRunning { get; private set; }
        public void Start() => IsRunning = true;
        public void Stop() => IsRunning = false;
        public void Dispose() => IsRunning = false;
    }

    private sealed class MockFileDialogService : IFileDialogService
    {
        public Task<string?> PickWavFileAsync(string? initialDirectory = null, CancellationToken cancellationToken = default) =>
            Task.FromResult<string?>(null);
    }

    private sealed class MockStartupService : IPlatformShellService
    {
        private bool _enabled;
        public bool SupportsLaunchOnStartup => true;
        public bool IsLaunchOnStartupEnabled() => _enabled;
        public void SetLaunchOnStartupEnabled(bool enabled) => _enabled = enabled;
    }

    private sealed class MockPrerequisitesChecker : IAudioPrerequisitesChecker
    {
        public AudioDiagnosticStatus Check() =>
            new(
                DspBackendName: "Equalizer APO",
                IsDspBackendReady: true,
                DspBackendPath: @"C:\Program Files\EqualizerAPO",
                HasDspConfigLinked: true,
                IsMicNoiseSuppressionReady: true,
                MicNoiseSuppressionPluginPath: @"C:\Program Files\EqualizerAPO\VSTPlugins\rnnoise_mono.dll",
                IsSpatialToolAvailable: true,
                SpatialToolPath: @"C:\Tools\SoundVolumeView.exe",
                Warnings: [])
            {
                DspBackendShortName = "APO",
            };
    }

    private sealed class MockAudioEndpointService : IAudioEndpointService
    {
        private readonly AudioEndpointInfo _playback = new("pb-1", "Headphones (HyperX Cloud III)", true);
        private readonly AudioEndpointInfo _capture = new("cap-1", "Microphone (HyperX Cloud III)", true);

#pragma warning disable CS0067
        public event EventHandler<AudioVolumeChangedEventArgs>? EndpointVolumeChanged;
        public event EventHandler? EndpointsChanged;
#pragma warning restore CS0067

        public void SetAudioTarget(HeadsetAudioTarget audioTarget) { }
        public Task<IReadOnlyList<AudioEndpointInfo>> GetPlaybackEndpointsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AudioEndpointInfo>>([_playback]);
        public Task<IReadOnlyList<AudioEndpointInfo>> GetCaptureEndpointsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AudioEndpointInfo>>([_capture]);
        public Task<AudioEndpointInfo?> FindHeadsetPlaybackEndpointAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<AudioEndpointInfo?>(_playback);
        public Task<AudioEndpointInfo?> FindHeadsetCaptureEndpointAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<AudioEndpointInfo?>(_capture);
        public Task<float> GetMasterVolumeAsync(string endpointId, CancellationToken cancellationToken = default) =>
            Task.FromResult(0.8f);
        public Task SetMasterVolumeAsync(string endpointId, float volumeScalar, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
        public Task<bool> GetMuteAsync(string endpointId, CancellationToken cancellationToken = default) =>
            Task.FromResult(false);
        public Task SetMuteAsync(string endpointId, bool muted, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
        public float GetPeakLevel(string endpointId) => 0f;
        public float GetHeadsetMicPeakLevel() => 0f;
        public void Dispose() { }
    }

    private sealed class MockSpatialAudioService : ISpatialAudioService
    {
        public void SetAudioTarget(HeadsetAudioTarget audioTarget) { }
        public void SetResolvedPlaybackEndpoint(AudioEndpointInfo? playbackEndpoint) { }
        public Task<SpatialMode> GetActiveModeAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(SpatialMode.Off);
        public Task<SpatialSwitchResult> SetModeAsync(SpatialMode mode, CancellationToken cancellationToken = default) =>
            Task.FromResult(new SpatialSwitchResult(Succeeded: true, RequestedMode: mode, ExitCode: 0));
        public Task<IReadOnlyList<SpatialMode>> GetAvailableModesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<SpatialMode>>(
                [SpatialMode.Off, SpatialMode.DtsHeadphoneX, SpatialMode.WindowsSonic, SpatialMode.HeSuVi]);
    }

    private sealed class MockHeadsetDriver(HeadsetCapabilities capabilities)
        : IHeadsetDriver, ISidetoneControl
    {
        public string DisplayName => "Mock Headset";
        public HeadsetCapabilities Capabilities => capabilities;
        public HeadsetAudioTarget AudioTarget => HeadsetAudioTarget.Cloud3Wired;
        public HeadsetConnectionState ConnectionState => IsConnected
            ? HeadsetConnectionState.Connected
            : HeadsetConnectionState.Disconnected;
        public bool IsConnected { get; private set; }

        public event EventHandler<bool>? ConnectionChanged;
        public event EventHandler<HeadsetConnectionState>? ConnectionStateChanged;

        public Task ConnectAsync(CancellationToken cancellationToken = default)
        {
            IsConnected = true;
            ConnectionChanged?.Invoke(this, true);
            ConnectionStateChanged?.Invoke(this, HeadsetConnectionState.Connected);
            return Task.CompletedTask;
        }

        public Task DisconnectAsync(CancellationToken cancellationToken = default)
        {
            IsConnected = false;
            ConnectionChanged?.Invoke(this, false);
            ConnectionStateChanged?.Invoke(this, HeadsetConnectionState.Disconnected);
            return Task.CompletedTask;
        }

        public void SimulateConnectionChanged(bool connected)
        {
            IsConnected = connected;
            ConnectionChanged?.Invoke(this, connected);
            ConnectionStateChanged?.Invoke(
                this,
                connected ? HeadsetConnectionState.Connected : HeadsetConnectionState.Disconnected);
        }

        public Task<bool> GetSidetoneEnabledAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(false);
        public Task SetSidetoneEnabledAsync(bool enabled, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
        public Task<int> GetSidetoneLevelAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(0);
        public Task SetSidetoneLevelAsync(int level, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
