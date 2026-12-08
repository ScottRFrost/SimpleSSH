using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform;
using Avalonia.Threading;

namespace SimpleSSH.Views;

public partial class MainWindow : Window
{
    private readonly AppCompositionRoot _root;
    private TrayIcon? _trayIcon;
    private WindowState _lastActiveWindowState = WindowState.Normal;
    private bool _isHiddenInTray;
    private bool _isClosing;
    private bool _trayDisposed;

    public MainWindow()
        : this(new AppCompositionRoot())
    {
    }

    public MainWindow(AppCompositionRoot root)
    {
        _root = root;
        DataContext = root.MainViewModel;
        InitializeComponent();

        Content = new MainView(root, isMobileSingleView: false);
        InitializeTrayIcon();

        PropertyChanged += OnMainWindowPropertyChanged;
        _root.MainViewModel.PropertyChanged += OnMainViewModelPropertyChanged;
        _root.MainViewModel.SettingsChanged += OnMainViewModelSettingsChanged;

        Opened += async (_, _) => await _root.MainViewModel.InitializeAsync();
    }

    private void InitializeTrayIcon()
    {
        if (!IsDesktopTraySupported() || Application.Current is null)
        {
            return;
        }

        try
        {
            var iconUri = OperatingSystem.IsWindows()
                ? new Uri("avares://SimpleSSH/Assets/appicon.ico")
                : new Uri("avares://SimpleSSH/Assets/appicon.png");

            using var iconStream = AssetLoader.Open(iconUri);
            var windowIcon = new WindowIcon(iconStream);

            var showItem = new NativeMenuItem("Show SimpleSSH");
            showItem.Click += (_, _) => RestoreFromTray();

            var exitItem = new NativeMenuItem("Exit");
            exitItem.Click += (_, _) => ExitApplication();

            var menu = new NativeMenu();
            menu.Items.Add(showItem);
            menu.Items.Add(new NativeMenuItemSeparator());
            menu.Items.Add(exitItem);

            _trayIcon = new TrayIcon
            {
                Icon = windowIcon,
                ToolTipText = _root.MainViewModel.WindowTitle,
                Menu = menu,
                IsVisible = _root.AppSettingsService.Current.MinimizeToTray
            };
            _trayIcon.Clicked += (_, _) => RestoreFromTray();

            TrayIcon.SetIcons(Application.Current, new TrayIcons { _trayIcon });
        }
        catch
        {
            // Ignore tray initialization failures on unsupported desktop environments.
            _trayIcon = null;
        }
    }

    private static bool IsDesktopTraySupported() =>
        OperatingSystem.IsWindows() ||
        OperatingSystem.IsMacOS() ||
        (OperatingSystem.IsLinux() && !OperatingSystem.IsAndroid());

    private void OnMainWindowPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property != WindowStateProperty || _isClosing)
        {
            return;
        }

        if (WindowState == WindowState.Minimized)
        {
            if (_trayIcon is not null && _root.AppSettingsService.Current.MinimizeToTray && !_isHiddenInTray)
            {
                Dispatcher.UIThread.Post(HideToTray);
            }
        }
        else if (WindowState == WindowState.Normal || WindowState == WindowState.Maximized)
        {
            _lastActiveWindowState = WindowState;
        }
    }

    private void OnMainViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(_root.MainViewModel.WindowTitle) && _trayIcon is not null)
        {
            _trayIcon.ToolTipText = _root.MainViewModel.WindowTitle;
        }
    }

    private void OnMainViewModelSettingsChanged(object? sender, EventArgs e)
    {
        UpdateTrayVisibility();
    }

    private void UpdateTrayVisibility()
    {
        if (_trayIcon is not null && !_trayDisposed)
        {
            _trayIcon.IsVisible = _root.AppSettingsService.Current.MinimizeToTray || _isHiddenInTray;
        }
    }

    private void HideToTray()
    {
        if (_isClosing || _trayIcon is null || _trayDisposed || !_root.AppSettingsService.Current.MinimizeToTray)
        {
            return;
        }

        _isHiddenInTray = true;
        _trayIcon.IsVisible = true;
        ShowInTaskbar = false;
        Hide();
    }

    private void RestoreFromTray()
    {
        Dispatcher.UIThread.Post(() =>
        {
            _isHiddenInTray = false;
            ShowInTaskbar = true;
            if (!IsVisible)
            {
                Show();
            }

            WindowState = _lastActiveWindowState;
            Activate();
            UpdateTrayVisibility();
        });
    }

    private void ExitApplication()
    {
        Dispatcher.UIThread.Post(() =>
        {
            _isClosing = true;
            DisposeTrayIcon();
            Close();
        });
    }

    private void DisposeTrayIcon()
    {
        if (_trayDisposed)
        {
            return;
        }

        _trayDisposed = true;
        if (_trayIcon is not null)
        {
            try
            {
                _trayIcon.IsVisible = false;
                _trayIcon.Dispose();
            }
            catch
            {
                // Ignore tray disposal issues on shutdown.
            }
            _trayIcon = null;
        }

        if (Application.Current is not null)
        {
            try
            {
                TrayIcon.SetIcons(Application.Current, new TrayIcons());
            }
            catch
            {
                // Ignore during teardown.
            }
        }
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        _isClosing = true;
        PropertyChanged -= OnMainWindowPropertyChanged;
        _root.MainViewModel.PropertyChanged -= OnMainViewModelPropertyChanged;
        _root.MainViewModel.SettingsChanged -= OnMainViewModelSettingsChanged;
        DisposeTrayIcon();
        _root.Dispose();
        base.OnClosing(e);
    }
}
