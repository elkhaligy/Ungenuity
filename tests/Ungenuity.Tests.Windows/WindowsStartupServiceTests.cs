using Microsoft.Win32;
using Ungenuity.App.Avalonia.Services;

namespace Ungenuity.Tests.Windows;

public sealed class WindowsStartupServiceTests : IDisposable
{
    private readonly string _testSubKey = $@"Software\UngenuityTests\Startup_{Guid.NewGuid():N}";

    public void Dispose()
    {
        Registry.CurrentUser.DeleteSubKeyTree(_testSubKey, throwOnMissingSubKey: false);
    }

    [Fact]
    public void SetEnabledTrue_WritesUngenuityValueAndRemovesLegacyCloudControlValue()
    {
        using (RegistryKey legacyKey = Registry.CurrentUser.CreateSubKey(_testSubKey, writable: true))
        {
            legacyKey.SetValue(AvaloniaPlatformShellService.LegacyValueName, "\"C:\\Old\\CloudControl.App.exe\"", RegistryValueKind.String);
        }

        var service = new AvaloniaPlatformShellService(
            topLevelProvider: static () => null,
            enableStartupIntegration: true,
            executablePathOverride: @"C:\Apps\Ungenuity.exe",
            runRegistrySubKeyOverride: _testSubKey);
        service.SetLaunchOnStartupEnabled(true);

        Assert.True(service.IsLaunchOnStartupEnabled());

        using RegistryKey? key = Registry.CurrentUser.OpenSubKey(_testSubKey, writable: false);
        Assert.NotNull(key);
        Assert.Equal("\"C:\\Apps\\Ungenuity.exe\"", key.GetValue(AvaloniaPlatformShellService.ValueName));
        Assert.Null(key.GetValue(AvaloniaPlatformShellService.LegacyValueName));
    }

    [Fact]
    public void SetEnabledFalse_DeletesUngenuityAndLegacyValues()
    {
        using (RegistryKey key = Registry.CurrentUser.CreateSubKey(_testSubKey, writable: true))
        {
            key.SetValue(AvaloniaPlatformShellService.ValueName, "\"C:\\Apps\\Ungenuity.exe\"", RegistryValueKind.String);
            key.SetValue(AvaloniaPlatformShellService.LegacyValueName, "\"C:\\Old\\CloudControl.App.exe\"", RegistryValueKind.String);
        }

        var service = new AvaloniaPlatformShellService(
            topLevelProvider: static () => null,
            enableStartupIntegration: true,
            executablePathOverride: @"C:\Apps\Ungenuity.exe",
            runRegistrySubKeyOverride: _testSubKey);
        service.SetLaunchOnStartupEnabled(false);

        Assert.False(service.IsLaunchOnStartupEnabled());

        using RegistryKey? reopened = Registry.CurrentUser.OpenSubKey(_testSubKey, writable: false);
        Assert.NotNull(reopened);
        Assert.Null(reopened.GetValue(AvaloniaPlatformShellService.ValueName));
        Assert.Null(reopened.GetValue(AvaloniaPlatformShellService.LegacyValueName));
    }

    [Fact]
    public void IsEnabled_WhenOnlyLegacyCloudControlValueExists_ReturnsFalseAndCleansUpLegacyValue()
    {
        using (RegistryKey key = Registry.CurrentUser.CreateSubKey(_testSubKey, writable: true))
        {
            key.SetValue(AvaloniaPlatformShellService.LegacyValueName, "\"C:\\Old\\CloudControl.App.exe\"", RegistryValueKind.String);
        }

        var service = new AvaloniaPlatformShellService(
            topLevelProvider: static () => null,
            enableStartupIntegration: true,
            executablePathOverride: @"C:\Apps\Ungenuity.exe",
            runRegistrySubKeyOverride: _testSubKey);

        Assert.False(service.IsLaunchOnStartupEnabled());

        using RegistryKey? reopened = Registry.CurrentUser.OpenSubKey(_testSubKey, writable: false);
        Assert.NotNull(reopened);
        Assert.Null(reopened.GetValue(AvaloniaPlatformShellService.LegacyValueName));
    }
}
