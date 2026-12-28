using System.Collections.Specialized;
using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using CommunityToolkit.Mvvm.Input;
using Ungenuity.Presentation.Services;
using Ungenuity.Presentation.ViewModels;

namespace Ungenuity.App.Avalonia.Services;

/// <summary>
/// Wires Avalonia's native <see cref="TrayIcon"/> with the simplified 3-bar monochrome mark,
/// Open/Show toggle (supporting lazy MainWindow creation), live device status, quick profile switching, and Exit command.
/// </summary>
public sealed class AvaloniaTrayService : IDisposable
{
    private readonly Application _application;
    private readonly MainViewModel _mainViewModel;
    private readonly Func<Window?> _mainWindowProvider;
    private readonly IPlatformShellService _platformShell;
    private readonly TrayIcon _trayIcon;
    private readonly NativeMenu _menu;
    private readonly NativeMenuItem _statusMenuItem;
    private readonly NativeMenuItem _profilesItem;
    private readonly NativeMenu _profilesSubmenu;
    private NativeMenuItem? _customKeybindsMenuItem;
    private bool _disposed;

    public AvaloniaTrayService(
        Application application,
        MainViewModel mainViewModel,
        Func<Window?> mainWindowProvider,
        IPlatformShellService platformShell)
    {
        _application = application ?? throw new ArgumentNullException(nameof(application));
        _mainViewModel = mainViewModel ?? throw new ArgumentNullException(nameof(mainViewModel));
        _mainWindowProvider = mainWindowProvider ?? throw new ArgumentNullException(nameof(mainWindowProvider));
        _platformShell = platformShell ?? throw new ArgumentNullException(nameof(platformShell));

        var openItem = new NativeMenuItem("Open Ungenuity")
        {
            Command = new RelayCommand(OpenMainWindow),
        };

        _statusMenuItem = new NativeMenuItem(_mainViewModel.TrayToolTip)
        {
            IsEnabled = false,
        };

        _profilesSubmenu = new NativeMenu();
        _profilesItem = new NativeMenuItem("Profiles")
        {
            Menu = _profilesSubmenu,
        };

        var exitItem = new NativeMenuItem("Exit")
        {
            Command = _mainViewModel.ExitApplicationCommand,
        };

        _menu = new NativeMenu();
        _menu.Items.Add(openItem);
        _menu.Items.Add(new NativeMenuItemSeparator());
        _menu.Items.Add(_statusMenuItem);
        _menu.Items.Add(_profilesItem);
        SyncCustomKeybindsMenuItem();
        _menu.Items.Add(new NativeMenuItemSeparator());
        _menu.Items.Add(exitItem);

        _trayIcon = new TrayIcon
        {
            Icon = AvaloniaTrayIconFactory.CreateTrayIcon(_application),
            ToolTipText = _mainViewModel.TrayToolTip,
            Menu = _menu,
            IsVisible = true,
        };
        _trayIcon.Clicked += OnTrayIconClicked;

        _mainViewModel.PropertyChanged += OnMainViewModelPropertyChanged;
        _mainViewModel.TrayProfileItems.CollectionChanged += OnTrayProfilesCollectionChanged;
        RebuildProfileMenuItems();

        TrayIcon.SetIcons(_application, [_trayIcon]);
    }

    private void OnTrayIconClicked(object? sender, EventArgs e) => ToggleWindowVisibility();

    private void OpenMainWindow()
    {
        if (_disposed)
        {
            return;
        }

        _platformShell.RequestShowMainWindow();
    }

    private void ToggleWindowVisibility()
    {
        if (_disposed)
        {
            return;
        }

        Window? mainWindow = _mainWindowProvider();
        if (mainWindow is not null && mainWindow.IsVisible && mainWindow.WindowState != WindowState.Minimized)
        {
            mainWindow.Hide();
            return;
        }

        _platformShell.RequestShowMainWindow();
    }

    private void OnMainViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        if (e.PropertyName is nameof(MainViewModel.TrayToolTip) or null)
        {
            _trayIcon.ToolTipText = _mainViewModel.TrayToolTip;
            _statusMenuItem.Header = _mainViewModel.TrayToolTip;
        }

        if (e.PropertyName is nameof(MainViewModel.IsShortcutsSupported) or null)
        {
            SyncCustomKeybindsMenuItem();
        }

        if (_customKeybindsMenuItem is not null &&
            e.PropertyName is nameof(MainViewModel.IsShortcutsEnabled) or null)
        {
            _customKeybindsMenuItem.IsChecked = _mainViewModel.IsShortcutsEnabled;
        }
    }

    private void SyncCustomKeybindsMenuItem()
    {
        if (_mainViewModel.IsShortcutsSupported)
        {
            if (_customKeybindsMenuItem is null)
            {
                _customKeybindsMenuItem = new NativeMenuItem("Custom Keybinds")
                {
                    ToggleType = MenuItemToggleType.CheckBox,
                    IsChecked = _mainViewModel.IsShortcutsEnabled,
                    Command = _mainViewModel.ToggleShortcutsEnabledCommand,
                };
                int profilesIndex = _menu.Items.IndexOf(_profilesItem);
                if (profilesIndex >= 0)
                {
                    _menu.Items.Insert(profilesIndex + 1, _customKeybindsMenuItem);
                }
                else
                {
                    _menu.Items.Add(_customKeybindsMenuItem);
                }
            }
            else
            {
                _customKeybindsMenuItem.IsChecked = _mainViewModel.IsShortcutsEnabled;
            }
        }
        else if (_customKeybindsMenuItem is not null)
        {
            _menu.Items.Remove(_customKeybindsMenuItem);
            _customKeybindsMenuItem = null;
        }
    }

    private void OnTrayProfilesCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) =>
        RebuildProfileMenuItems();

    private void RebuildProfileMenuItems()
    {
        _profilesSubmenu.Items.Clear();
        foreach (ProfileMenuItemViewModel profile in _mainViewModel.TrayProfileItems)
        {
            _profilesSubmenu.Items.Add(new NativeMenuItem(profile.Name)
            {
                ToggleType = MenuItemToggleType.Radio,
                IsChecked = profile.IsActive,
                Command = profile.SelectCommand,
            });
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _mainViewModel.PropertyChanged -= OnMainViewModelPropertyChanged;
        _mainViewModel.TrayProfileItems.CollectionChanged -= OnTrayProfilesCollectionChanged;
        _trayIcon.Clicked -= OnTrayIconClicked;
        TrayIcon.SetIcons(_application, []);
        _trayIcon.Dispose();
    }
}
