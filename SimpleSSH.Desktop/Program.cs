using System;
using Avalonia;
using SimpleSSH.Updater;

namespace SimpleSSH.Desktop;

/// <summary>
/// Cross-platform desktop entry point for SimpleSSH (Windows, macOS, Linux).
/// </summary>
internal static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        UpdaterBootstrap.Initialize();

        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();
}
