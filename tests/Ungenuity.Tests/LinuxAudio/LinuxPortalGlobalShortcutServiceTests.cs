using Ungenuity.Audio.Linux.Input;
using Ungenuity.Core.Capabilities;
using Ungenuity.Core.Interfaces;
using Ungenuity.Core.Models;
using Ungenuity.Core.Models.Shortcuts;
using Ungenuity.Presentation.Services;
using Ungenuity.Presentation.ViewModels;

namespace Ungenuity.Tests.LinuxAudio;

public sealed class LinuxPortalGlobalShortcutServiceTests
{
    [Fact]
    public async Task PortalUnavailable_FailsGracefullyWithoutHanging_AndSurfacesReasonInKeybindsViewModel()
    {
        var transport = new FakePortalTransport
        {
            ProbeResult = new PortalProbeResult(
                IsAvailable: false,
                UnavailableReason: "Desktop environment does not expose org.freedesktop.portal.GlobalShortcuts."),
        };

        await using var service = new LinuxPortalGlobalShortcutService(
            transport,
            probeTimeout: TimeSpan.FromMilliseconds(500),
            bindTimeout: TimeSpan.FromMilliseconds(500));

        int availabilityChangedCount = 0;
        service.AvailabilityChanged += (_, _) => availabilityChangedCount++;

        string tempDir = Path.Combine(Path.GetTempPath(), "UngenuityTests", $"PortalUnavailable_{Guid.NewGuid():N}");
        try
        {
            var settingsStore = new JsonAppSettingsStore(Path.Combine(tempDir, "settings.json"));
            var sync = new SyncUiDispatcher();
            var prereqs = new FakePrerequisitesChecker();
            var applier = new ProfileApplierService(new FakeDspConfigWriter(), new FakeSpatialAudioService(), prereqs);
            var diagVm = new DeviceDiagnosticsViewModel(prereqs, new FakeDspConfigWriter(), new FakePlatformShell(), applier, sync, TimeSpan.Zero, appSettingsStore: settingsStore);
            using var dispatcher = new ShortcutDispatcher(
                service,
                new FakeAudioEndpointService(),
                settingsStore,
                sync,
                new AudioEqViewModel(new FakeAudioEndpointService(), applier, sync, TimeSpan.Zero),
                new SpatialAudioViewModel(new FakeFileDialogService()),
                new MicrophoneViewModel(new FakeAudioEndpointService(), applier, sync, new FakePeakMeterTimer(), TimeSpan.Zero),
                diagVm);
            using var keybindsVm = new CustomKeybindsViewModel(dispatcher, diagVm, sync);

            dispatcher.Initialize();
            await service.WaitForPendingSyncAsync();

            Assert.False(service.IsSupported);
            Assert.False(service.IsEnabled);
            Assert.Equal(1, availabilityChangedCount);
            Assert.Contains("org.freedesktop.portal.GlobalShortcuts", service.UnavailableReason, StringComparison.Ordinal);
            Assert.Contains("org.freedesktop.portal.GlobalShortcuts", keybindsVm.UnavailableReason, StringComparison.Ordinal);
            Assert.Equal(LinuxPortalGlobalShortcutService.DefaultUnsupportedBadge, keybindsVm.UnavailableBadgeText);
            Assert.False(keybindsVm.IsShortcutsSupported);
            Assert.Equal(1, transport.DisposeCallCount);
            Assert.Empty(transport.BindCalls);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task CreateSessionFailure_MarksPortalUnavailableGracefully()
    {
        var transport = new FakePortalTransport
        {
            ProbeResult = new PortalProbeResult(IsAvailable: true, Version: 1),
            NextSessionHandle = null,
        };

        await using var service = new LinuxPortalGlobalShortcutService(
            transport,
            probeTimeout: TimeSpan.FromMilliseconds(500));

        service.UpdateConfiguration(
            enabled: true,
            bindings: [new ShortcutBinding(ShortcutAction.ToggleMicMute, new ShortcutTrigger(ShortcutInputKind.Keyboard, ShortcutKey.M))]);
        await service.WaitForPendingSyncAsync();

        Assert.False(service.IsSupported);
        Assert.False(service.IsEnabled);
        Assert.Contains("org.freedesktop.portal.GlobalShortcuts", service.UnavailableReason, StringComparison.Ordinal);
        Assert.Equal(1, transport.DisposeCallCount);
    }

    [Fact]
    public async Task SessionBindAndSignalDispatch_FormatsXdgTriggersAndHandlesActivatedAndDeactivated()
    {
        var transport = new FakePortalTransport
        {
            ProbeResult = new PortalProbeResult(IsAvailable: true, Version: 1),
        };

        await using var service = new LinuxPortalGlobalShortcutService(
            transport,
            probeTimeout: TimeSpan.FromMilliseconds(500),
            bindTimeout: TimeSpan.FromMilliseconds(500));

        var received = new List<(ShortcutAction Action, bool IsPressed)>();
        service.ShortcutTriggered += (_, e) => received.Add((e.Action, e.IsPressed));

        ShortcutBinding[] bindings =
        [
            new(ShortcutAction.ToggleMicMute, new ShortcutTrigger(ShortcutInputKind.Keyboard, ShortcutKey.M, ShortcutModifiers.Ctrl | ShortcutModifiers.Alt)),
            new(ShortcutAction.PushToMuteMic, new ShortcutTrigger(ShortcutInputKind.Keyboard, ShortcutKey.Space, ShortcutModifiers.Shift)),
            new(ShortcutAction.ToggleSpatialAudio, new ShortcutTrigger(ShortcutInputKind.Keyboard, ShortcutKey.F9, ShortcutModifiers.Win)),
            new(ShortcutAction.ToggleEqBypass, new ShortcutTrigger(ShortcutInputKind.MouseButton, ShortcutKey.MouseX1)),
        ];

        service.UpdateConfiguration(enabled: true, bindings);
        await service.WaitForPendingSyncAsync();

        Assert.True(service.IsSupported);
        Assert.True(service.IsEnabled);
        Assert.Null(service.UnavailableReason);

        var bindCall = Assert.Single(transport.BindCalls);
        Assert.Equal("/org/freedesktop/portal/desktop/session/s1", bindCall.SessionHandle);
        Assert.Equal(4, bindCall.Shortcuts.Count);

        PortalShortcutDefinition micDef = bindCall.Shortcuts.Single(s => s.Id == "toggle_mic_mute");
        Assert.Equal("CTRL+ALT+m", micDef.PreferredTrigger);

        PortalShortcutDefinition pushDef = bindCall.Shortcuts.Single(s => s.Id == "push_to_mute_mic");
        Assert.Equal("SHIFT+space", pushDef.PreferredTrigger);

        PortalShortcutDefinition spatialDef = bindCall.Shortcuts.Single(s => s.Id == "toggle_spatial_audio");
        Assert.Equal("LOGO+F9", spatialDef.PreferredTrigger);

        PortalShortcutDefinition eqDef = bindCall.Shortcuts.Single(s => s.Id == "toggle_eq_bypass");
        Assert.Null(eqDef.PreferredTrigger);

        // Wrong session handle is ignored.
        transport.RaiseSignal(new PortalShortcutSignal("/org/freedesktop/portal/desktop/session/other", "toggle_mic_mute", 1, true));
        Assert.Empty(received);

        // Toggle action fires on Activated only (Deactivated ignored).
        transport.RaiseSignal(new PortalShortcutSignal(bindCall.SessionHandle, "toggle_mic_mute", 2, true));
        transport.RaiseSignal(new PortalShortcutSignal(bindCall.SessionHandle, "toggle_mic_mute", 3, false));
        Assert.Single(received);
        Assert.Equal((ShortcutAction.ToggleMicMute, true), received[0]);

        // Hold action (PushToMuteMic) fires both press and release.
        transport.RaiseSignal(new PortalShortcutSignal(bindCall.SessionHandle, "push_to_mute_mic", 4, true));
        transport.RaiseSignal(new PortalShortcutSignal(bindCall.SessionHandle, "push_to_mute_mic", 5, false));
        Assert.Equal(
            [
                (ShortcutAction.ToggleMicMute, true),
                (ShortcutAction.PushToMuteMic, true),
                (ShortcutAction.PushToMuteMic, false),
            ],
            received);

        // Identical UpdateConfiguration must NOT re-bind.
        service.UpdateConfiguration(enabled: true, bindings);
        await service.WaitForPendingSyncAsync();
        Assert.Single(transport.BindCalls);

        // Changing a binding closes old session, creates new session, and re-binds.
        ShortcutBinding[] updatedBindings =
        [
            new(ShortcutAction.ToggleMicMute, new ShortcutTrigger(ShortcutInputKind.Keyboard, ShortcutKey.F8)),
        ];
        service.UpdateConfiguration(enabled: true, updatedBindings);
        await service.WaitForPendingSyncAsync();

        Assert.Equal(2, transport.BindCalls.Count);
        Assert.Contains("/org/freedesktop/portal/desktop/session/s1", transport.ClosedSessions);
        Assert.Equal("/org/freedesktop/portal/desktop/session/s2", transport.BindCalls[1].SessionHandle);
        Assert.Equal("F8", Assert.Single(transport.BindCalls[1].Shortcuts).PreferredTrigger);
    }

    [Fact]
    public async Task DisableAndDispose_ReleaseHeldPushToMute_CloseSession_AndDisposeTransportIdempotently()
    {
        var transport = new FakePortalTransport
        {
            ProbeResult = new PortalProbeResult(IsAvailable: true, Version: 1),
        };

        var service = new LinuxPortalGlobalShortcutService(
            transport,
            probeTimeout: TimeSpan.FromMilliseconds(500),
            bindTimeout: TimeSpan.FromMilliseconds(500));

        var received = new List<(ShortcutAction Action, bool IsPressed)>();
        service.ShortcutTriggered += (_, e) => received.Add((e.Action, e.IsPressed));

        ShortcutBinding[] bindings =
        [
            new(ShortcutAction.PushToMuteMic, new ShortcutTrigger(ShortcutInputKind.Keyboard, ShortcutKey.V, ShortcutModifiers.Ctrl)),
        ];

        service.UpdateConfiguration(enabled: true, bindings);
        await service.WaitForPendingSyncAsync();

        // Hold PushToMuteMic, then disable -> emits failsafe release & closes session s1.
        transport.RaiseSignal(new PortalShortcutSignal("/org/freedesktop/portal/desktop/session/s1", "push_to_mute_mic", 1, true));
        service.UpdateConfiguration(enabled: false, bindings);
        await service.WaitForPendingSyncAsync();

        Assert.Equal(
            [(ShortcutAction.PushToMuteMic, true), (ShortcutAction.PushToMuteMic, false)],
            received);
        Assert.Contains("/org/freedesktop/portal/desktop/session/s1", transport.ClosedSessions);

        // Re-enable, hold PushToMuteMic, then DisposeAsync twice -> releases hold, closes s2, disposes transport once.
        received.Clear();
        service.UpdateConfiguration(enabled: true, bindings);
        await service.WaitForPendingSyncAsync();
        transport.RaiseSignal(new PortalShortcutSignal("/org/freedesktop/portal/desktop/session/s2", "push_to_mute_mic", 2, true));

        await service.DisposeAsync();
        await service.DisposeAsync();

        Assert.Equal(
            [(ShortcutAction.PushToMuteMic, true), (ShortcutAction.PushToMuteMic, false)],
            received);
        Assert.Contains("/org/freedesktop/portal/desktop/session/s2", transport.ClosedSessions);
        Assert.Equal(1, transport.DisposeCallCount);
        Assert.False(service.IsSupported);
        Assert.False(service.IsEnabled);
    }

    private sealed class FakePortalTransport : IPortalGlobalShortcutsTransport
    {
        private int _sessionCounter;

        public PortalProbeResult ProbeResult { get; set; } = new(IsAvailable: true, Version: 1);

        public string? NextSessionHandle { get; set; } = "AUTO";

        public List<(string SessionHandle, IReadOnlyList<PortalShortcutDefinition> Shortcuts)> BindCalls { get; } = [];

        public List<string> ClosedSessions { get; } = [];

        public int DisposeCallCount { get; private set; }

        public event Action<PortalShortcutSignal>? ShortcutSignalReceived;

        public event Action<string>? SessionClosed;

        public Task<PortalProbeResult> ConnectAndProbeAsync(CancellationToken cancellationToken) =>
            Task.FromResult(ProbeResult);

        public Task<string?> CreateSessionAsync(CancellationToken cancellationToken)
        {
            if (NextSessionHandle != "AUTO")
            {
                return Task.FromResult(NextSessionHandle);
            }

            int id = Interlocked.Increment(ref _sessionCounter);
            return Task.FromResult<string?>($"/org/freedesktop/portal/desktop/session/s{id}");
        }

        public Task<PortalBindResult> BindShortcutsAsync(
            string sessionHandle,
            IReadOnlyList<PortalShortcutDefinition> shortcuts,
            CancellationToken cancellationToken)
        {
            BindCalls.Add((sessionHandle, [.. shortcuts]));
            return Task.FromResult(new PortalBindResult(Succeeded: true, ResponseCode: 0));
        }

        public Task CloseSessionAsync(string sessionHandle, CancellationToken cancellationToken)
        {
            ClosedSessions.Add(sessionHandle);
            SessionClosed?.Invoke(sessionHandle);
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            DisposeCallCount++;
            return ValueTask.CompletedTask;
        }

        public void RaiseSignal(PortalShortcutSignal signal) => ShortcutSignalReceived?.Invoke(signal);
    }

    private sealed class FakeAudioEndpointService : IAudioEndpointService
    {
        public event EventHandler<AudioVolumeChangedEventArgs>? EndpointVolumeChanged { add { } remove { } }
        public event EventHandler? EndpointsChanged { add { } remove { } }
        public void SetAudioTarget(HeadsetAudioTarget audioTarget) { }
        public Task<IReadOnlyList<AudioEndpointInfo>> GetPlaybackEndpointsAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<AudioEndpointInfo>>([]);
        public Task<IReadOnlyList<AudioEndpointInfo>> GetCaptureEndpointsAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<AudioEndpointInfo>>([]);
        public Task<AudioEndpointInfo?> FindHeadsetPlaybackEndpointAsync(CancellationToken cancellationToken = default) => Task.FromResult<AudioEndpointInfo?>(null);
        public Task<AudioEndpointInfo?> FindHeadsetCaptureEndpointAsync(CancellationToken cancellationToken = default) => Task.FromResult<AudioEndpointInfo?>(null);
        public Task<float> GetMasterVolumeAsync(string endpointId, CancellationToken cancellationToken = default) => Task.FromResult(1.0f);
        public Task SetMasterVolumeAsync(string endpointId, float volumeScalar, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<bool> GetMuteAsync(string endpointId, CancellationToken cancellationToken = default) => Task.FromResult(false);
        public Task SetMuteAsync(string endpointId, bool muted, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<bool?> GetCaptureMuteAsync(CancellationToken cancellationToken = default) => Task.FromResult<bool?>(false);
        public Task SetCaptureMuteAsync(bool muted, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public float GetPeakLevel(string endpointId) => 0f;
        public float GetHeadsetMicPeakLevel() => 0f;
        public void Dispose() { }
    }

    private sealed class FakeSpatialAudioService : ISpatialAudioService
    {
        public void SetAudioTarget(HeadsetAudioTarget audioTarget) { }
        public void SetResolvedPlaybackEndpoint(AudioEndpointInfo? playbackEndpoint) { }
        public Task<SpatialMode> GetActiveModeAsync(CancellationToken cancellationToken = default) => Task.FromResult(SpatialMode.Off);
        public Task<SpatialSwitchResult> SetModeAsync(SpatialMode mode, CancellationToken cancellationToken = default) =>
            Task.FromResult(new SpatialSwitchResult(true, mode, ExitCode: 0));
        public Task<IReadOnlyList<SpatialMode>> GetAvailableModesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<SpatialMode>>([SpatialMode.Off, SpatialMode.HeSuVi]);
    }

    private sealed class FakeDspConfigWriter : IDspConfigWriter
    {
        public void SetAudioTarget(HeadsetAudioTarget audioTarget) { }
        public void SetResolvedEndpoints(AudioEndpointInfo? playbackEndpoint, AudioEndpointInfo? captureEndpoint) { }
        public void EnsureMasterConfigIncludes() { }
        public Task ApplyEqAsync(EqProfile eqProfile, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task ApplyPlaybackAsync(EqProfile eqProfile, SpatialMode spatialMode = SpatialMode.Off, string? heSuViWavPath = null, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task ApplyMicDspAsync(MicDspSettings micSettings, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task ApplyProfileAsync(UserProfile profile, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class FakePrerequisitesChecker : IAudioPrerequisitesChecker
    {
        public AudioDiagnosticStatus Check() => new("PipeWire", true, "/tmp", true, true, "/tmp/rnnoise.so", true, "pw-cli", []);
    }

    private sealed class SyncUiDispatcher : IUiDispatcher
    {
        public void Invoke(Action action) => action();
        public Task InvokeAsync(Action action) { action(); return Task.CompletedTask; }
    }

    private sealed class FakeFileDialogService : IFileDialogService
    {
        public Task<string?> PickWavFileAsync(string? initialDirectory = null, CancellationToken cancellationToken = default) =>
            Task.FromResult<string?>(null);
    }

    private sealed class FakePeakMeterTimer : IPeakMeterTimer
    {
        public bool IsRunning { get; private set; }
        public event EventHandler? Tick { add { } remove { } }
        public void Start() => IsRunning = true;
        public void Stop() => IsRunning = false;
        public void Dispose() { }
    }

    private sealed class FakePlatformShell : IPlatformShellService
    {
        public bool SupportsLaunchOnStartup => false;
        public bool IsLaunchOnStartupEnabled() => false;
        public void SetLaunchOnStartupEnabled(bool enabled) { }
    }
}
