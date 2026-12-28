using Ungenuity.App.Avalonia.Services;
using Ungenuity.Core.Interfaces;
using Ungenuity.Core.Models;
using Ungenuity.Presentation.Services;
using Ungenuity.Presentation.ViewModels;

namespace Ungenuity.Tests;

public sealed class MinimizedStartupTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "UngenuityTests", $"MinStartup_{Guid.NewGuid():N}");

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public void CommandLineOptions_ParsesMinimizedFlagCaseInsensitively()
    {
        AvaloniaCommandLineOptions empty = AvaloniaCommandLineOptions.Parse([]);
        Assert.False(empty.StartMinimized);

        AvaloniaCommandLineOptions min = AvaloniaCommandLineOptions.Parse(["--minimized"]);
        Assert.True(min.StartMinimized);
        Assert.False(min.ShowDesignGallery);
        Assert.False(min.EnableHidTrace);

        AvaloniaCommandLineOptions combo = AvaloniaCommandLineOptions.Parse(["--hid-trace", "--MINIMIZED"]);
        Assert.True(combo.StartMinimized);
        Assert.True(combo.EnableHidTrace);
    }

    [Fact]
    public void FormatWindowsStartupCommand_AppendsMinimizedFlagWhenEnabled()
    {
        Assert.Equal(
            "\"C:\\Program Files\\Ungenuity\\Ungenuity.exe\" --minimized",
            AvaloniaPlatformShellService.FormatWindowsStartupCommand(@"C:\Program Files\Ungenuity\Ungenuity.exe", startMinimized: true));

        Assert.Equal(
            "\"C:\\Program Files\\Ungenuity\\Ungenuity.exe\"",
            AvaloniaPlatformShellService.FormatWindowsStartupCommand(@"C:\Program Files\Ungenuity\Ungenuity.exe", startMinimized: false));
    }

    [Fact]
    public void LinuxDesktopAutostart_WritesUpdatesAndDeletesDesktopFileAtomically()
    {
        string autostartDir = Path.Combine(_tempDir, "autostart");
        Directory.CreateDirectory(autostartDir);
        string legacyDesktopPath = Path.Combine(autostartDir, AvaloniaPlatformShellService.LegacyLinuxDesktopFileName);
        File.WriteAllText(legacyDesktopPath, "[Desktop Entry]\nName=Ungenuity\n");

        var shell = new AvaloniaPlatformShellService(
            topLevelProvider: static () => null,
            enableStartupIntegration: true,
            executablePathOverride: "/opt/ungenuity/Ungenuity",
            linuxAutostartDirectoryOverride: autostartDir,
            isLinuxOverride: true);

        Assert.Equal("io.github.omarafifi_1.Ungenuity.desktop", AvaloniaPlatformShellService.LinuxDesktopFileName);
        Assert.True(shell.SupportsLaunchOnStartup);
        // Legacy ungenuity.desktop is recognized as enabled until migrated or disabled.
        Assert.True(shell.IsLaunchOnStartupEnabled());

        shell.SetLaunchOnStartupEnabled(true, startMinimized: true);
        Assert.True(shell.IsLaunchOnStartupEnabled());
        Assert.False(File.Exists(legacyDesktopPath));

        string desktopPath = Path.Combine(autostartDir, AvaloniaPlatformShellService.LinuxDesktopFileName);
        string minimizedContent = File.ReadAllText(desktopPath);
        Assert.Contains("Exec=\"/opt/ungenuity/Ungenuity\" --minimized", minimizedContent);
        Assert.Contains("StartupWMClass=io.github.omarafifi_1.Ungenuity", minimizedContent);

        shell.SetLaunchOnStartupEnabled(true, startMinimized: false);
        string normalContent = File.ReadAllText(desktopPath);
        Assert.Contains("Exec=\"/opt/ungenuity/Ungenuity\"\n", normalContent);
        Assert.Contains("StartupWMClass=io.github.omarafifi_1.Ungenuity", normalContent);
        Assert.DoesNotContain("--minimized", normalContent);

        // Disabling deletes both reverse-DNS and legacy desktop files if present.
        File.WriteAllText(legacyDesktopPath, "[Desktop Entry]\nName=Ungenuity\n");
        shell.SetLaunchOnStartupEnabled(false, startMinimized: false);
        Assert.False(shell.IsLaunchOnStartupEnabled());
        Assert.False(File.Exists(desktopPath));
        Assert.False(File.Exists(legacyDesktopPath));
    }

    [Fact]
    public void JsonAppSettingsStore_DefaultsStartMinimizedTrue_PersistsChanges_AndHandlesCorruptJson()
    {
        string settingsPath = Path.Combine(_tempDir, "settings.json");

        var store = new JsonAppSettingsStore(settingsPath);
        AppSettings initial = store.Load();
        Assert.True(initial.StartMinimizedToTray);
        Assert.True(initial.CheckForUpdatesAutomatically);
        Assert.Null(initial.SkippedUpdateVersion);

        store.Save(new AppSettings(StartMinimizedToTray: false, CheckForUpdatesAutomatically: false, SkippedUpdateVersion: "2.2.0"));

        var reloaded = new JsonAppSettingsStore(settingsPath).Load();
        Assert.False(reloaded.StartMinimizedToTray);
        Assert.False(reloaded.CheckForUpdatesAutomatically);
        Assert.Equal("2.2.0", reloaded.SkippedUpdateVersion);

        string corruptPath = Path.Combine(_tempDir, "corrupt.json");
        File.WriteAllText(corruptPath, "{ not valid json");
        var corruptLoaded = new JsonAppSettingsStore(corruptPath).Load();
        Assert.True(corruptLoaded.StartMinimizedToTray);
    }

    [Fact]
    public void DeviceDiagnosticsViewModel_RewritesStartupEntryWhenEitherToggleChanges()
    {
        string settingsPath = Path.Combine(_tempDir, "diag-settings.json");
        var settingsStore = new JsonAppSettingsStore(settingsPath);
        var shell = new RecordingShell();
        var dsp = new StubDspWriter();
        var applier = new ProfileApplierService(dsp, new StubSpatialService());

        using var diag = new DeviceDiagnosticsViewModel(
            new StubPrereqs(),
            dsp,
            shell,
            applier,
            new SyncDispatcher(),
            TimeSpan.Zero,
            appSettingsStore: settingsStore);

        Assert.True(diag.StartMinimizedToTray);
        Assert.Empty(shell.Calls);

        // Enable launch on startup -> passes startMinimized: true
        diag.LaunchOnStartup = true;
        Assert.Equal([(true, true)], shell.Calls);

        // Turn off StartMinimizedToTray -> persists false and rewrites startup with startMinimized: false
        diag.StartMinimizedToTray = false;
        Assert.Equal([(true, true), (true, false)], shell.Calls);
        Assert.False(settingsStore.Load().StartMinimizedToTray);

        // Disable launch on startup
        diag.LaunchOnStartup = false;
        Assert.Equal([(true, true), (true, false), (false, false)], shell.Calls);
    }

    private sealed class RecordingShell : IPlatformShellService
    {
        public List<(bool Enabled, bool StartMinimized)> Calls { get; } = [];
        public bool SupportsLaunchOnStartup => true;
        public bool IsLaunchOnStartupEnabled() => false;
        public void SetLaunchOnStartupEnabled(bool enabled) => Calls.Add((enabled, false));
        public void SetLaunchOnStartupEnabled(bool enabled, bool startMinimized) => Calls.Add((enabled, startMinimized));
    }

    private sealed class SyncDispatcher : IUiDispatcher
    {
        public void Invoke(Action action) => action();
        public Task InvokeAsync(Action action) { action(); return Task.CompletedTask; }
    }

    private sealed class StubPrereqs : IAudioPrerequisitesChecker
    {
        public AudioDiagnosticStatus Check() => new("Equalizer APO", true, @"C:\APO", true, true, @"C:\APO\rnnoise.dll", true, @"C:\svv.exe", []);
    }

    private sealed class StubDspWriter : IDspConfigWriter
    {
        public void SetAudioTarget(HeadsetAudioTarget audioTarget) { }
        public void SetResolvedEndpoints(AudioEndpointInfo? playbackEndpoint, AudioEndpointInfo? captureEndpoint) { }
        public void EnsureMasterConfigIncludes() { }
        public Task ApplyEqAsync(EqProfile eqProfile, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task ApplyPlaybackAsync(EqProfile eqProfile, SpatialMode spatialMode = SpatialMode.Off, string? heSuViWavPath = null, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task ApplyMicDspAsync(MicDspSettings micSettings, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task ApplyProfileAsync(UserProfile profile, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class StubSpatialService : ISpatialAudioService
    {
        public void SetAudioTarget(HeadsetAudioTarget audioTarget) { }
        public void SetResolvedPlaybackEndpoint(AudioEndpointInfo? playbackEndpoint) { }
        public Task<SpatialMode> GetActiveModeAsync(CancellationToken cancellationToken = default) => Task.FromResult(SpatialMode.Off);
        public Task<SpatialSwitchResult> SetModeAsync(SpatialMode mode, CancellationToken cancellationToken = default) => Task.FromResult(new SpatialSwitchResult(true, mode, ExitCode: 0));
        public Task<IReadOnlyList<SpatialMode>> GetAvailableModesAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<SpatialMode>>([SpatialMode.Off]);
    }
}
