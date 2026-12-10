using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform;
using Avalonia.Threading;

namespace SimpleSSH.Views;

/// <summary>
/// Desktop main application window hosting <see cref="MainView"/>, system tray integration, and window bounds persistence.
/// </summary>
public partial class MainWindow : Window
{
    private readonly AppCompositionRoot _root;
    private readonly MainView _mainView;
    private TrayIcon? _trayIcon;
    private WindowState _lastActiveWindowState = WindowState.Normal;
    private PixelPoint? _lastNormalPosition;
    private Size? _lastNormalSize;
    private bool _hasShownWindow;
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
        RestoreWindowBounds();

        _mainView = new MainView(root, isMobileSingleView: false);
        Content = _mainView;
        InitializeTrayIcon();

        PropertyChanged += OnMainWindowPropertyChanged;
        PositionChanged += OnMainWindowPositionChanged;
        _root.MainViewModel.PropertyChanged += OnMainViewModelPropertyChanged;
        _root.MainViewModel.SettingsChanged += OnMainViewModelSettingsChanged;

        Opened += async (_, _) =>
        {
            _hasShownWindow = true;
            CaptureNormalBounds();
            await _root.MainViewModel.InitializeAsync();
        };
    }

    private void RestoreWindowBounds()
    {
        try
        {
            var settings = _root.AppSettingsService.Current;

            if (settings.WindowWidth is double savedW && double.IsFinite(savedW) && savedW >= MinWidth &&
                settings.WindowHeight is double savedH && double.IsFinite(savedH) && savedH >= MinHeight)
            {
                Width = savedW;
                Height = savedH;
                _lastNormalSize = new Size(savedW, savedH);
            }

            if (settings.WindowX is int savedX && settings.WindowY is int savedY)
            {
                var clampedPos = ClampBoundsToScreens(new PixelPoint(savedX, savedY), new Size(Width, Height));
                WindowStartupLocation = WindowStartupLocation.Manual;
                Position = clampedPos;
                _lastNormalPosition = clampedPos;
            }

            if (settings.WindowIsMaximized)
            {
                _lastActiveWindowState = WindowState.Maximized;
                WindowState = WindowState.Maximized;
            }
        }
        catch
        {
            // Ignore window placement restoration failures on platforms without screen positioning (e.g., Wayland).
        }
    }

    private PixelPoint ClampBoundsToScreens(PixelPoint desiredPos, Size dipSize)
    {
        var screens = Screens?.All;
        if (screens is null || screens.Count == 0)
        {
            return desiredPos;
        }

        // Check whether at least a grabbable portion of the title bar intersects any active screen working area.
        foreach (var screen in screens)
        {
            var wa = screen.WorkingArea;
            if (wa.Width <= 0 || wa.Height <= 0)
            {
                continue;
            }

            var scale = screen.Scaling > 0 ? screen.Scaling : 1.0;
            var physW = Math.Max(120, (int)Math.Round(dipSize.Width * scale));
            var titleH = Math.Max(40, (int)Math.Round(40 * scale));

            var left = Math.Max(wa.X, desiredPos.X);
            var right = Math.Min(wa.Right, desiredPos.X + physW);
            var top = Math.Max(wa.Y, desiredPos.Y);
            var bottom = Math.Min(wa.Bottom, desiredPos.Y + titleH);

            if (right - left >= 100 && bottom - top >= 24)
            {
                return desiredPos;
            }
        }

        var fallback = Screens?.Primary ?? screens[0];
        var fallbackArea = fallback.WorkingArea;
        if (fallbackArea.Width <= 0 || fallbackArea.Height <= 0)
        {
            return desiredPos;
        }

        var fallbackScale = fallback.Scaling > 0 ? fallback.Scaling : 1.0;
        var maxDipW = Math.Max(MinWidth, fallbackArea.Width / fallbackScale);
        var maxDipH = Math.Max(MinHeight, fallbackArea.Height / fallbackScale);

        if (Width > maxDipW)
        {
            Width = maxDipW;
        }

        if (Height > maxDipH)
        {
            Height = maxDipH;
        }

        _lastNormalSize = new Size(Width, Height);

        var clampedPhysW = Math.Max(120, (int)Math.Round(Width * fallbackScale));
        var clampedPhysH = Math.Max(120, (int)Math.Round(Height * fallbackScale));
        var clampedX = Math.Clamp(desiredPos.X, fallbackArea.X, Math.Max(fallbackArea.X, fallbackArea.Right - clampedPhysW));
        var clampedY = Math.Clamp(desiredPos.Y, fallbackArea.Y, Math.Max(fallbackArea.Y, fallbackArea.Bottom - clampedPhysH));
        return new PixelPoint(clampedX, clampedY);
    }

    private void OnMainWindowPositionChanged(object? sender, PixelPointEventArgs e)
    {
        CaptureNormalBounds();
    }

    private void CaptureNormalBounds()
    {
        if (!_hasShownWindow || _isClosing || _isHiddenInTray || WindowState != WindowState.Normal)
        {
            return;
        }

        _lastNormalPosition = Position;
        if (double.IsFinite(ClientSize.Width) && ClientSize.Width >= MinWidth &&
            double.IsFinite(ClientSize.Height) && ClientSize.Height >= MinHeight)
        {
            _lastNormalSize = ClientSize;
        }
    }

    private void SaveWindowBounds()
    {
        try
        {
            var settings = _root.AppSettingsService.Current;
            var isMaximized = (!_isHiddenInTray && WindowState == WindowState.Maximized) ||
                              (_isHiddenInTray && _lastActiveWindowState == WindowState.Maximized);

            if (_lastNormalSize is { } normalSize &&
                double.IsFinite(normalSize.Width) && normalSize.Width >= MinWidth &&
                double.IsFinite(normalSize.Height) && normalSize.Height >= MinHeight)
            {
                settings.WindowWidth = Math.Round(normalSize.Width, 1);
                settings.WindowHeight = Math.Round(normalSize.Height, 1);
            }

            if (_lastNormalPosition is { } normalPos)
            {
                settings.WindowX = normalPos.X;
                settings.WindowY = normalPos.Y;
            }

            settings.WindowIsMaximized = isMaximized;
            _root.AppSettingsService.Save(settings);
        }
        catch
        {
            // Ignore persistence errors when closing.
        }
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
        if (_isClosing)
        {
            return;
        }

        if (e.Property == ClientSizeProperty)
        {
            CaptureNormalBounds();
            return;
        }

        if (e.Property != WindowStateProperty)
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
            if (WindowState == WindowState.Normal)
            {
                CaptureNormalBounds();
            }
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
        CaptureNormalBounds();
        SaveWindowBounds();

        _isClosing = true;
        PropertyChanged -= OnMainWindowPropertyChanged;
        PositionChanged -= OnMainWindowPositionChanged;
        _root.MainViewModel.PropertyChanged -= OnMainViewModelPropertyChanged;
        _root.MainViewModel.SettingsChanged -= OnMainViewModelSettingsChanged;
        DisposeTrayIcon();
        _mainView.Shutdown();
        _root.Dispose();
        base.OnClosing(e);
    }
}
