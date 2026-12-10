using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Styling;
using SimpleSSH.Views;

namespace SimpleSSH;

/// <summary>
/// Root Avalonia application configuring resources, dark theme defaults, desktop tray lifetime, and mobile single-view lifetime.
/// </summary>
public partial class App : Application
{
    public AppCompositionRoot? Services { get; private set; }

    public override void Initialize()
    {
        RequestedThemeVariant = ThemeVariant.Dark;
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        var root = new AppCompositionRoot();
        Services = root;
        root.ThemeService.ApplyTheme(root.AppSettingsService.Current.ThemeId);

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.MainWindow = new MainWindow(root);
            desktop.ShutdownRequested += (_, _) => root.Dispose();
        }
        else if (ApplicationLifetime is ISingleViewApplicationLifetime singleView)
        {
            singleView.MainView = new MainView(root, isMobileSingleView: true);
        }

        base.OnFrameworkInitializationCompleted();
    }
}
