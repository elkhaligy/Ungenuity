using Microsoft.Win32;
using Ungenuity.App.Avalonia.Services;
using Ungenuity.Presentation.Services;

namespace Ungenuity.Tests.Windows;

public sealed class WindowsSingleInstanceAndStartupTests : IDisposable
{
    private readonly string _testStartupSubKey = $@"Software\UngenuityTests\AvaloniaStartup_{Guid.NewGuid():N}";

    public void Dispose()
    {
        if (OperatingSystem.IsWindows())
        {
            Registry.CurrentUser.DeleteSubKeyTree(_testStartupSubKey, throwOnMissingSubKey: false);
        }
    }

    [Fact]
    public async Task WindowsBackend_SecondInstanceDetected_SignalsPrimaryThroughUiDispatcher_AndDisposesCleanly()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        string channel = $"UngenuityTest.Win.{Guid.NewGuid():N}";
        using var primary = SingleInstanceCoordinator.AcquireWindows(channel);
        Assert.True(primary.IsPrimaryInstance);

        using var secondarySameThread = SingleInstanceCoordinator.AcquireWindows(channel);
        Assert.False(secondarySameThread.IsPrimaryInstance);

        bool secondaryBackgroundIsPrimary = await Task.Run(() =>
        {
            using var bg = SingleInstanceCoordinator.AcquireWindows(channel);
            return bg.IsPrimaryInstance;
        });
        Assert.False(secondaryBackgroundIsPrimary);

        var uiDispatcher = new RecordingUiDispatcher();
        using var activatedSignal = new ManualResetEventSlim(false);
        primary.StartListening(uiDispatcher, () => activatedSignal.Set());

        bool signaled = secondarySameThread.TrySignalPrimary(TimeSpan.FromSeconds(2));
        Assert.True(signaled);
        Assert.True(activatedSignal.Wait(TimeSpan.FromSeconds(2)));
        Assert.Equal(1, uiDispatcher.InvokeCount);

        secondarySameThread.Dispose();
        primary.Dispose();

        using var reacquired = SingleInstanceCoordinator.AcquireWindows(channel);
        Assert.True(reacquired.IsPrimaryInstance);
    }

    [Fact]
    public void WindowsBackend_WhenPrimaryDoesNotListen_SecondarySignalTimesOut()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        string channel = $"UngenuityTest.WinTimeout.{Guid.NewGuid():N}";
        using var primary = SingleInstanceCoordinator.AcquireWindows(channel);
        Assert.True(primary.IsPrimaryInstance);

        using var secondary = SingleInstanceCoordinator.AcquireWindows(channel);
        Assert.False(secondary.IsPrimaryInstance);
        Assert.False(secondary.TrySignalPrimary(TimeSpan.FromMilliseconds(100)));
    }

    [Fact]
    public void AvaloniaPlatformShellService_ToggleStartup_WritesQuotedProcessPathAndCleansLegacyValue()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using (RegistryKey legacyKey = Registry.CurrentUser.CreateSubKey(_testStartupSubKey, writable: true))
        {
            legacyKey.SetValue(AvaloniaPlatformShellService.LegacyValueName, "\"C:\\Old\\CloudControl.exe\"", RegistryValueKind.String);
        }

        const string expectedPath = @"C:\Program Files\Ungenuity\Ungenuity.exe";
        var shell = new AvaloniaPlatformShellService(
            topLevelProvider: static () => null,
            enableStartupIntegration: true,
            executablePathOverride: expectedPath,
            runRegistrySubKeyOverride: _testStartupSubKey);

        Assert.True(shell.SupportsLaunchOnStartup);
        Assert.False(shell.IsLaunchOnStartupEnabled());

        shell.SetLaunchOnStartupEnabled(true);
        Assert.True(shell.IsLaunchOnStartupEnabled());

        using (RegistryKey? key = Registry.CurrentUser.OpenSubKey(_testStartupSubKey, writable: false))
        {
            Assert.NotNull(key);
            Assert.Equal($"\"{expectedPath}\"", key.GetValue(AvaloniaPlatformShellService.ValueName));
            Assert.Null(key.GetValue(AvaloniaPlatformShellService.LegacyValueName));
        }

        shell.SetLaunchOnStartupEnabled(false);
        Assert.False(shell.IsLaunchOnStartupEnabled());

        var defaultShell = new AvaloniaPlatformShellService(topLevelProvider: static () => null);
        Assert.False(string.IsNullOrWhiteSpace(defaultShell.ExecutablePath));
        Assert.Equal(Environment.ProcessPath, defaultShell.ExecutablePath);
    }

    [Fact]
    public void AvaloniaPlatformShellService_UsesCanonicalRunRegistryValueName_AndReplacesLegacyV111Entry()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        Assert.Equal(@"Software\Microsoft\Windows\CurrentVersion\Run", AvaloniaPlatformShellService.DefaultRunRegistrySubKey);
        Assert.Equal("Ungenuity", AvaloniaPlatformShellService.ValueName);
        Assert.Equal("CloudControl", AvaloniaPlatformShellService.LegacyValueName);

        using (RegistryKey legacyKey = Registry.CurrentUser.CreateSubKey(_testStartupSubKey, writable: true))
        {
            legacyKey.SetValue(
                AvaloniaPlatformShellService.ValueName,
                "\"C:\\Program Files\\Ungenuity\\Ungenuity.App.exe\"",
                RegistryValueKind.String);
        }

        const string newExePath = @"C:\Program Files\Ungenuity\Ungenuity.exe";
        var avaloniaShell = new AvaloniaPlatformShellService(
            topLevelProvider: static () => null,
            enableStartupIntegration: true,
            executablePathOverride: newExePath,
            runRegistrySubKeyOverride: _testStartupSubKey);

        Assert.True(avaloniaShell.IsLaunchOnStartupEnabled());
        avaloniaShell.SetLaunchOnStartupEnabled(true);

        using RegistryKey? key = Registry.CurrentUser.OpenSubKey(_testStartupSubKey, writable: false);
        Assert.NotNull(key);
        Assert.Equal([AvaloniaPlatformShellService.ValueName], key.GetValueNames());
        Assert.Equal($"\"{newExePath}\"", key.GetValue(AvaloniaPlatformShellService.ValueName));
    }

    private sealed class RecordingUiDispatcher : IUiDispatcher
    {
        private int _invokeCount;
        public int InvokeCount => Volatile.Read(ref _invokeCount);

        public void Invoke(Action action)
        {
            Interlocked.Increment(ref _invokeCount);
            action();
        }

        public Task InvokeAsync(Action action)
        {
            Interlocked.Increment(ref _invokeCount);
            action();
            return Task.CompletedTask;
        }
    }
}
