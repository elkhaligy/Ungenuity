using Avalonia;
using Avalonia.Controls;

namespace Ungenuity.App.Avalonia.Services;

internal readonly record struct WindowChromeLayout(
    CornerRadius CornerRadius,
    Thickness RootBorderThickness,
    Thickness RootPadding,
    bool ShowRoundedOutlineOverlay,
    bool ShowLinuxResizeGrips);

internal static class WindowChromeState
{
    internal const double LinuxRoundedCornerRadius = 12.0;

    internal static CornerRadius ResolveCornerRadius(
        bool isLinux,
        WindowState windowState,
        WindowTransparencyLevel actualTransparencyLevel,
        double roundedRadius = LinuxRoundedCornerRadius)
    {
        if (!isLinux ||
            windowState != WindowState.Normal ||
            actualTransparencyLevel != WindowTransparencyLevel.Transparent)
        {
            return new CornerRadius(0);
        }

        return new CornerRadius(Math.Max(0.0, roundedRadius));
    }

    internal static WindowChromeLayout ResolveLayout(
        bool isLinux,
        WindowState windowState,
        WindowTransparencyLevel actualTransparencyLevel,
        Thickness offScreenMargin,
        bool canResize = true,
        double roundedRadius = LinuxRoundedCornerRadius)
    {
        bool isMaximized = windowState == WindowState.Maximized;

        if (!isLinux)
        {
            return new WindowChromeLayout(
                CornerRadius: new CornerRadius(0),
                RootBorderThickness: isMaximized ? new Thickness(0) : new Thickness(1),
                RootPadding: isMaximized ? offScreenMargin : new Thickness(0),
                ShowRoundedOutlineOverlay: false,
                ShowLinuxResizeGrips: false);
        }

        bool isFlushToScreen = isMaximized || windowState == WindowState.FullScreen;
        bool showLinuxResizeGrips = canResize && windowState == WindowState.Normal;

        if (isFlushToScreen)
        {
            return new WindowChromeLayout(
                CornerRadius: new CornerRadius(0),
                RootBorderThickness: new Thickness(0),
                RootPadding: isMaximized ? offScreenMargin : new Thickness(0),
                ShowRoundedOutlineOverlay: false,
                ShowLinuxResizeGrips: false);
        }

        CornerRadius cornerRadius = ResolveCornerRadius(
            isLinux: true,
            windowState,
            actualTransparencyLevel,
            roundedRadius);

        bool isRounded = cornerRadius.TopLeft > 0.0 ||
                         cornerRadius.TopRight > 0.0 ||
                         cornerRadius.BottomRight > 0.0 ||
                         cornerRadius.BottomLeft > 0.0;

        if (isRounded)
        {
            return new WindowChromeLayout(
                CornerRadius: cornerRadius,
                RootBorderThickness: new Thickness(0),
                RootPadding: new Thickness(1),
                ShowRoundedOutlineOverlay: true,
                ShowLinuxResizeGrips: showLinuxResizeGrips);
        }

        return new WindowChromeLayout(
            CornerRadius: new CornerRadius(0),
            RootBorderThickness: new Thickness(1),
            RootPadding: new Thickness(0),
            ShowRoundedOutlineOverlay: false,
            ShowLinuxResizeGrips: showLinuxResizeGrips);
    }
}
